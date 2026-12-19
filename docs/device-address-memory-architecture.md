<!--
SPDX-FileCopyrightText: 2026 SharpEmu Emulator Project
SPDX-License-Identifier: GPL-2.0-or-later
-->

# Device-address guest-memory architecture

## Goal

Make guest buffer accesses whose final address is selected by shader data behave as ordinary guest-memory accesses.
The host must preserve guest-visible memory contents, ordering, mapping changes and faults without requiring every
buffer V# to be read and materialized on the CPU.

This does **not** mean removing Vulkan descriptors everywhere. Images, samplers, texel/typed operations and host APIs
which require a descriptor retain their existing materialization path. The target is the raw/scalar buffer and atomic
path that can use physical storage buffer addresses.

## Current implementation

SharpEmu already has the following pieces.

| Component | Current responsibility |
| --- | --- |
| `DeviceAddressPaging` | Defines the shared 16 KiB guest-page granularity and 48-bit guest address space. |
| `GuestBufferCache` | Owns the page table (`BdaPageTableBuffer`), uploads entries when a cached buffer is registered, clears them on retirement, and tracks CPU/GPU dirty contents. |
| `GuestGpuMemory` | Registers mapped guest spans and asks the buffer store to cover AMM mappings before their device-address accesses fault. |
| `PrepareDeviceAddresses` | Prepares mappings and uploads before a device-address stage is submitted. It chooses bounded, windowed or full-span preparation. |
| `ObtainDeviceAddressRanges` | Makes explicitly planned ranges resident and synchronizes their CPU contents before a stage uses them. |
| shader device-descriptor lowering | Reads a runtime V# and then follows its address through the page table. |

The incomplete part is ownership. A guest page-table entry currently points to an individually cached `GpuBuffer`, not a
stable backing for the entire guest address space. Therefore an indirect V# can name a page the CPU did not enumerate.
The full preparation fallback sweeps mapped spans to bring CPU-dirty cached pages up to date. That is correct, but costs
CPU time and makes the experimental GPU V# policy slower in the measured GTA VI run.

## Required invariants

Every migration step must preserve these properties.

1. A shader read observes the newest guest-visible bytes after the guest's required cache/synchronization operations.
2. A shader write is discoverable by subsequent shader accesses, image aliases and CPU reads.
3. A guest map, unmap or protection change cannot leave a page-table entry pointing at retired or reused Vulkan memory.
4. An unmapped read resolves as the existing fault/zero behavior specifies; an unsupported written range remains an
   explicit error, never fabricated success.
5. CPU writes made after an upload are not overwritten by late GPU publication.
6. Page-table updates, uploads and shader execution are ordered on the Vulkan queues that consume them.
7. The cache may evict a page only after removing or redirecting its page-table entry and retiring all submissions that
   can use it.
8. Resource identity used for shader/pipeline caching remains independent of per-dispatch V# contents.

## Access classes

| Access | Long-term path | Reason it may keep a host descriptor |
| --- | --- | --- |
| raw buffer load/store | device address | none once page residency is available |
| scalar buffer load | device address | none once page residency is available |
| raw atomic | device address plus page dirty/write tracking | none once write tracking is complete |
| formatted/texel buffer | descriptor initially | Vulkan format and bounds semantics |
| image/sampler | descriptor or bindless heap | image layout, view and sampler state |
| V# table itself | device address when safely loadable | it is ordinary guest memory |

## Synchronization model

The scheduler must regard an indirect device-address stage as a generic guest-memory reader and/or writer. It may use
precise `DeviceAddressRanges` when they are complete, but a runtime V# makes the final buffer set unknown.

For unknown accesses:

- `DispatchChain` must end or conservatively order a chain around the stage. This is implemented by
  `ShaderProgramInfo.UsesRuntimeBufferDescriptors`.
- page-table writes and CPU uploads must complete before the shader reads the corresponding page;
- GPU writes must mark the affected page ownership/dirty state before CPU reads, image use or conflicting dispatches;
- the generic path must not infer safety merely because the V# table range itself does not overlap a writer.

This is deliberately conservative until page-level read/write provenance can provide a complete and measured
alternative.

## Migration plan

### Phase 0: correctness boundary

Keep the host-bound V# path as the default. Mark runtime V# programs as non-enumerable for dispatch chaining and test
both writer -> runtime reader and runtime reader -> writer orderings. This prevents missed hazards while preserving the
existing policy switch for experimentation.

Status: implemented locally; `DispatchChainTests` covers the two orderings.

### Phase 1: persistent page coverage

Make coverage an explicit page-state transition driven by guest map/unmap events, not by a per-dispatch full mapped-span
sweep. A covered mapped page must have either:

- a live backing buffer and page-table entry, or
- an explicit unmapped/fault entry.

The transition needs tests for map-before-queue-start, mapping while the GPU queue is active, unmap before queued work,
and remapping a retired page. It must retain the current AMM policy until broader eager coverage is measured for memory
and VRAM impact.

Status: the unmap transition is implemented. `GuestGpuMemory.Unregister` calls
`IGuestBufferStore.RetireDeviceAddressCoverage` after its queued work drained: the pages that lost their mapping stop
being covered (`PageCoverage`), and the next BDA preparation zeroes their page-table entries on the render thread, so a
device-address read of an unmapped page faults instead of returning a retired mapping's bytes. The owners keep their
registrations; a remap republishes the retired entries (`CoverDeviceAddressWindows` and the fault pass call
`RepublishRetiredCoverage`), so a surviving owner is reused instead of faulting forever. `SHARPEMU_UNMAP_COVERAGE=0`
restores the previous behavior for a same-binary comparison. The transition tests live in
`GuestBufferUnmapCoverageTests`; the map-side transitions remain covered by `GuestGpuMemoryTests`.

A first version republished per fault range and was reverted: in GTA VI it device-lost at the loading-to-gameplay
transition twice (`vkQueueSubmit2(readback)` failed), while the same binary with `SHARPEMU_UNMAP_COVERAGE=0` reached
gameplay. Adjacent fault windows of neighboring owners join into one range (`SpanSet` merges them), so a whole-range
republish found no single owner, returned without rewriting any entry, and the zeroed pages faulted forever. The fix
republishes per fault window and splits per owner, writing only the pages that are still uncovered; the fixed build
reached gameplay with no device lost and no fault on readable memory (`guest=1`), the signature the broken runs showed.

### Phase 2: page-level publication and invalidation

Create one common path for indirect device reads/writes to publish page ownership to `GuestBufferCache` and
`IGuestImageCache`. The path must account for copies, CPU demand readback, image aliases and GPU-dirty ranges. Do not
mark an entire mapped span dirty for a small known range; do not silently lose an unknown write.

Required tests include CPU write -> indirect shader read, indirect shader write -> CPU read, indirect write -> image
read, and unmap/reuse after an indirect write.

Status: the write-scan publication is page-precise on the buffer side (provisional marks at bind, the scan confirms or
refines) and invalidates memory-copying images at page granularity. The CPU demand-readback path
(`TrySynchronizeCpuRead`, `DownloadToCpu`) treats the pages of a read that overlaps a registered buffer as GPU-dirty
while the newest write scan is still pending (`MarkPendingDeviceWrites`): the store's bytes already sit in the backing
buffer, so the download publishes them instead of reading stale bytes, and CPU-dirty pages keep CPU ownership.
`GuestBufferDevicePublicationTests` covers the four required transitions; a device store into a GPU-modified image's
pages still keeps the image's contents (documented in `InvalidateMemoryCopiesFromDeviceWrite`), which remains open.

### Phase 3: generic raw/scalar lowering

Move eligible raw/scalar reads, then writes and atomics, to the device-address route. Each class needs shader tests,
resource-materialization tests, page-table residency tests and dispatch hazard tests. Typed/format-sensitive accesses
remain on the descriptor path until their Vulkan semantics are represented exactly.

Status: with `SHARPEMU_GPU_BUFFER_DESCRIPTORS=1`, raw `BufferStoreDword*` stores and raw `BufferAtomic*` atomics whose
V# is loaded from memory now take the device route like the reads before them (`DeviceBufferDescriptorPolicy.Eligible`,
cache identity bumped so recompiled programs pick the change). The device descriptor lowering already emitted the
store (`StoreDeviceBufferWord`), the atomic (`TryEmitDeviceDescriptorBufferAtomic`) and the write-scan mark
(`MarkDeviceAddressWrite`), so the Phase 2 publication covers their bytes. Bound checks use the descriptor's size, as
the hardware's record count does. Plan-level tests pin the routing (`ARawStoreThroughADeviceDescriptorStaysOnTheDevice`,
`ARawAtomicThroughADeviceDescriptorStaysOnTheDevice`); end-to-end shader tests prove a store and an atomic through a
loaded V# land in guest memory through the page table, mark the page GPU-written and fault nothing
(`TableDescriptorStoreOnTheDevice_WritesGuestMemory`, `TableDescriptorAtomicOnTheDevice_UpdatesGuestMemory`).

### Phase 4: incremental preparation

Replace the full sweep for stages with unknown indirect reads by an incremental dirty-page upload set. It must be
derived from the same page-state transitions as Phase 1, not from a best-effort cache. Keep bounded/windowed planning as
an optimization only after it has the same observable results as the generic path.

Measure separately: number of pages visited, bytes uploaded, page-table writes, residency changes, CPU preparation
time, shader translation time, replay rate, GPU waits and total frame time. A lower CPU phase time alone is not a win.

Status (measured in GTA VI, 4 profiled runs, `SHARPEMU_PROFILE_RENDER=1`): the epoch-driven sweep reached 7.2-7.3 s per
30 s window late in the run (~24% of wall time, at 2.8 fps), of which the covered-block walk is ~89% and the staged
flush ~11%. ~25k sweeps per window re-probe ~85-276 covered blocks each; 80% of the probes hold dirty pages that
another buffer owns. The tracker therefore records every clean-to-dirty page run in a journal
(`GuestPageTracker.JournalCpuDirty`, fed from the same transitions that maintain the block summary) and a sweep whose
registered set is unchanged consumes exactly the transitions recorded since its last sweep, merging them per block in
bounded batches (`TakeJournalCpuDirtyPages`, the same candidates the full walk takes, one flush per batch). An
overwritten entry, a first sweep or a registration change falls back to the full walk, so a coverage change that grows
over pages dirtied before the anchor still uploads. Measured at equal report windows (~13.5 min): sweep time 5.9-6.1 s
per window while the game advances faster (3.2 fps, +14%, ~1.25M consumed transitions and ~29 GB staged per window
versus ~0.6M and ~19-21 GB for the baseline), 4.8 us per consumed transition versus 8.6 us for the full walk; 0 device
lost and 0 slice failure in every run. Tests: `TheJournalRecordsACpuWriteAndTheSweepConsumesItOnce`,
`TheJournalSweepUploadsWhatTheFullWalkUploads`, `TheJournalReportsAnOverwrittenEntrySoTheCallerFallsBack`.

### Phase 5: policy promotion

Enable each migrated access class only after native PS5 and GnmMode paths have been verified where they share the
infrastructure, all focused tests pass, and an in-game comparison reports both rendering and performance. The policy
must remain opt-in until then.

Status (verified for the migrated classes — reads, raw stores, atomics — through the shared infrastructure):
`SharpEmu.GnmMode` references only Core; the PS4 path reaches the same `ShaderProgramCache`/`ShaderResourcePlan`
planning through the shared `GpuCommandInterpreter` → `RenderExecutor` host, so a migrated class changes both modes.
With `SHARPEMU_GPU_BUFFER_DESCRIPTORS=1`: the ShaderCompiler suite is 2410/2411 (the helpers pin
`bufferDescriptorsOnDevice: false` for their host-plan pins, the device route keeps its dedicated tests), the Gnm,
DeviceAddress, GuestBuffer, EagerReadback and GpuMemory sets 945/945, Pipelines 686/687, and the full Libs suite
reports the 29 pre-existing failures plus one understood difference:
`ComputeRejectionPolicyTests.FailedResourceReadsRemainFatalWithSkippingEnabled` — under the device plan the V# load is
no longer a host read, so the host materialization guard cannot fire; an unmapped descriptor pointer resolves through
the page table like any generic access (zero read, branched around), which is the migrated semantics. In GTA VI, a
same-build A/B over two ~15-minute runs per side (`SHARPEMU_PROFILE_RENDER=1`, 30 s windows, pad-driven): 0 device
lost and 0 slice failures in all four runs; the same intro and cutscene render in both configurations
(`phase5-base-ingame.png`, `phase5-dev-ingame.png`); mean of the last 20 in-game windows 3.50 fps host plan
(3.39, 3.62) versus 3.22 fps device plan (3.24, 3.20), a consistent ~8% frame cost in this stage; per-window host
components average lower on the device path in both pairs (DescriptorPreparation 7.25 → 6.39 ms,
DrawResourcePreparation 0.99 → 0.71 ms, BufferCacheLookup 1.66 → 1.50 ms). The policy therefore stays opt-in pending
a user decision on the default flip: the promotion changes the host fatal-rejection semantics above and trades a
measured frame cost for consistently lower host-side work in this pair set.

Shader-side lowering cost (option 2, measured before promotion): the store path was brought to the load path's shape —
`StoreDeviceDwordRange` resolves a range's first and last pages once and marks the pages it touches once, and compact
programs call shared DontInline `storeDeviceDword`/`storeDeviceDwords{2..16}` functions instead of inlining page
lookups, per-dword stores and write marks at every store. On the representative compute probe
(`DeviceLoweringCostProbe`) the device plan went 9869 → 9470 SPIR-V words in the branchy form and 4343 → 4264 in the
compact form (one store site; the shared form's saving grows with the store count). In-game, a third A/B pair on the
same stage (`gpuvs-vibe-p5s-base/dev.log`, 0 device lost, 0 slice failures) did not close the gap: 3.65 fps host plan
versus 3.22 device plan. Per-frame GPU work is equal in both (the heaviest pipeline interval averages 0.35 ms in
both); the difference is host-side: GpuCompletionWait +22.6 ms/frame, CommandStream +13.1 ms/frame and
CommandDispatchTranslation +8.9 ms/frame on the device path, while DescriptorPreparation stays slightly lower
(22.4 → 21.2 ms/frame). The remaining cost is therefore not the shader lowering but the per-submission handling the
device path adds — the prime suspect is the write-bitmap scan and the page downloads it triggers
(`BdaFaultProcessor`), which run per submission tick once device stores mark pages.

Root cause of the remaining host cost (per-submission sweeps, measured on the same pair): a program that reads a
device descriptor is unbounded and unwindowed by construction (`DeviceAddressRangePlanner.Plan` clears both on
`memory.DeviceDescriptor`), so every slice that binds one runs a full BDA sweep of all mapped memory before its
submission. Per 30-second interval the device path runs 29,200 sweeps against the host plan's 12,100 (2.4x), for the
same cost per sweep (~160 µs): sweep walk 3.8 s versus 1.6 s of host time, sweep re-protection of 12.4M guest pages
versus 5.3M, and 15.3 GB versus 7.3 GB of sweep uploads. That is the ~24 ms/frame of extra host work the pair shows
(300 slices per frame at ~160 µs), plus the completion waits the extra uploads cause. Reducing it means either
accepting the conservative boundary sync as the cost of the architecture (the current design), widening the windowed
or bounded paths to descriptor programs (unsound: the pointers a descriptor yields are unplannable), or pointing the
page table at the guest memory itself for reads so uploads are not needed before reads (zero-copy reads; a redesign
of the cache's read path).

## Explicit non-goals

- Do not replace unsupported device-address instructions with zero/no-op results.
- Do not use game IDs, shader hashes or guest addresses as eligibility workarounds.
- Do not remove descriptor materialization for images or formatted operations before their Vulkan behavior is covered.
- Do not claim a performance gain without same-binary, warm-cache measurements.

## Evidence still required

- Whether the GTA VI dark image is entirely a missing dispatch barrier or also exposes stale page publication.
- Whether persistent coverage of all mapped GPU spans is acceptable for VRAM, buffer count and retirement pressure.
- The smallest page-level provenance representation that reduces conservative barriers without missing aliasing.
- Whether compact device-descriptor lowering reduces the measured SPIR-V and driver compilation cost.
