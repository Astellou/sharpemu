// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.GpuMemory;

public interface IGuestBufferStore
{
    // Returns true when recovery completes, even if a later operation adds a new watch.
    bool MarkCpuWrite(ulong address, ulong size);

    // Called on the GPU queue before changing a mapping. Unknown stores retain the lifetime barrier.
    bool IsRangeUncached(ulong address, ulong size) => false;

    // After a managed write has landed: pages an upload cleaned between MarkCpuWrite and the write
    // turn CPU-dirty again. Never recovers GPU data, which would replace the new bytes.
    void MarkCpuWriteLanded(ulong address, ulong size)
    {
    }

    bool DownloadToCpu(ulong address, ulong size);

    bool NoteEmulatorWrite(ulong address, ulong size)
    {
        MarkCpuWriteLanded(address, size);
        return true;
    }

    bool MayHoldGpuData(ulong address, ulong size) => true;

    // On the GPU queue, after a range of GPU memory was mapped: gives it buffer owners now, so a shader that reaches it
    // through a device address before any binding names it reads and writes the memory instead of faulting.
    void EnsureDeviceAddressCoverage(ulong address, ulong size)
    {
    }

    // On the GPU queue, after a guest range was unmapped and its queued work drained: the page-table entries of pages
    // that lost their mapping stop publishing their owner, so a device-address read of an unmapped page faults instead
    // of returning a retired mapping's bytes. The owners keep their registrations; a remap republishes its entries.
    void RetireDeviceAddressCoverage(ulong address, ulong size)
    {
    }

    // True for current CPU data or an untracked range; false when required recovery fails.
    bool TrySynchronizeCpuRead(ulong address, ulong size) => DownloadToCpu(address, size);
}
