// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Resources;

// Startup policy: changes resource planning and emitted shader code, never a per-dispatch value substitution.
// A compute program's buffer reads whose V# it loads from guest memory keep those loads in the shader, which reads the
// descriptor and then the buffer through the device-address page table, instead of the host reading the V# words to
// bind the buffer. Raw stores and atomics through such a V# do the same: the shader stores through the page table,
// bounded by the descriptor's size, and their pages reach guest memory through the device write scan. Typed stores,
// D16 forms and formatted stores keep their host path. Opt-in with SHARPEMU_GPU_BUFFER_DESCRIPTORS=1: some planned
// shapes do not lower yet.
public static class DeviceBufferDescriptorPolicy
{
    public static bool Enabled { get; } = Environment.GetEnvironmentVariable("SHARPEMU_GPU_BUFFER_DESCRIPTORS") == "1";
    public const uint CacheIdentity = 0x44424402;

    // Diagnostic bisection: SHARPEMU_DIAG_GPU_BUFFER_DESCRIPTOR_HASHES=mask:value keeps the policy only for the compute
    // programs whose hash & mask equals value; the others read their V# on the host. Both values are hexadecimal.
    public static (ulong Mask, ulong Value) HashFilter { get; } = ParseHashFilter();

    public static bool AppliesTo(ulong hash) => (hash & HashFilter.Mask) == HashFilter.Value;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, byte> _reported = new();

    // One line per program planned with device descriptors, so that a bisection knows which programs it splits.
    public static void Report(ulong hash, int accesses, int stores, int atomics)
    {
        if (_reported.TryAdd(hash, 0))
            Console.Error.WriteLine($"[SHADER][INFO] Device buffer descriptors hash=0x{hash:X16} accesses={accesses} stores={stores} atomics={atomics}");
    }

    private static (ulong Mask, ulong Value) ParseHashFilter()
    {
        var parts = (Environment.GetEnvironmentVariable("SHARPEMU_DIAG_GPU_BUFFER_DESCRIPTOR_HASHES") ?? string.Empty).Split(':');
        return parts.Length == 2 &&
            ulong.TryParse(parts[0].Replace("0x", "", StringComparison.OrdinalIgnoreCase), System.Globalization.NumberStyles.HexNumber, null, out var mask) &&
            ulong.TryParse(parts[1].Replace("0x", "", StringComparison.OrdinalIgnoreCase), System.Globalization.NumberStyles.HexNumber, null, out var value)
            ? (mask, value & mask)
            : (0, 0);
    }

    // Buffer accesses the device-descriptor lowering can run. D16 forms and typed stores keep their host-bound
    // descriptor: the lowering has no 16-bit form and no typed store.
    // Diagnostic: SHARPEMU_DIAG_GPU_BUFFER_DESCRIPTOR_ACCESS=read keeps the policy for reads only, =write for stores and
    // atomics only; the other accesses read their V# on the host.
    public static string AccessFilter { get; } = Environment.GetEnvironmentVariable("SHARPEMU_DIAG_GPU_BUFFER_DESCRIPTOR_ACCESS") ?? string.Empty;

    public static bool Eligible(MemoryAccessInfo memory)
    {
        if (AccessFilter == "read" && memory.Access != MemoryAccess.Read) return false;
        if (AccessFilter == "write" && memory.Access == MemoryAccess.Read) return false;

        if (memory.Kind == MemoryResourceKind.ScalarBuffer) return memory.Access == MemoryAccess.Read;
        if (memory.Kind != MemoryResourceKind.Buffer) return false;
        if (memory.Opcode.StartsWith("TBuffer", StringComparison.Ordinal))
            return memory.Access == MemoryAccess.Read && memory.Typed && memory.DataFormat != 0 &&
                !memory.Opcode.Contains("D16", StringComparison.Ordinal) &&
                memory.Opcode.StartsWith("TBufferLoadFormat", StringComparison.Ordinal);
        if (memory.Formatted) return memory.Access == MemoryAccess.Read;
        return memory.Access switch
        {
            MemoryAccess.Read => true,
            MemoryAccess.Write => memory.Opcode.StartsWith("BufferStoreDword", StringComparison.Ordinal),
            MemoryAccess.Atomic => memory.Opcode.StartsWith("BufferAtomic", StringComparison.Ordinal),
            _ => false,
        };
    }

    // A specialization recorded while the host read every V# (hostPlan), carried onto the plan of this policy
    // (devicePlan): each buffer the device plan keeps is the host plan's buffer first used at the same pc, with the
    // same descriptor and so the same specialization. Null, with the reason, when a formatted buffer has no single
    // counterpart (the host plan's binding budget left it unbound), or
    // when the recorded state holds candidate buffers or indirect image mappings, whose offsets follow the host plan's
    // flattened table.
    public static ResourceSpecialization? Project(ShaderResourcePlan hostPlan, ShaderResourcePlan devicePlan,
        ResourceSpecialization recorded, out string reason)
    {
        var hostBuffers = hostPlan.Info.Buffers;
        reason = recorded.BaseBufferCount != hostBuffers.Count
                ? $"recorded_buffers={recorded.BaseBufferCount} host_plan_buffers={hostBuffers.Count}"
            : recorded.Buffers.Count != recorded.BaseBufferCount || recorded.BufferCandidateTables.Count != 0
                ? $"candidate_buffers={recorded.Buffers.Count - recorded.BaseBufferCount} candidate_tables={recorded.BufferCandidateTables.Count}"
            : recorded.Images.Any(image => image.IndirectMappingOffset != 0) ? "indirect_image_mapping"
            : string.Empty;
        if (reason.Length != 0)
        {
            return null;
        }

        var buffers = new List<BufferSpecialization>(devicePlan.Info.Buffers.Count);
        for (var deviceIndex = 0; deviceIndex < devicePlan.Info.Buffers.Count; deviceIndex++)
        {
            var match = HostBufferOf(hostPlan, devicePlan, (uint)deviceIndex);
            if (match < 0 && !devicePlan.Info.Buffers[deviceIndex].Formatted)
            {
                // A buffer past the host plan's binding budget has no recorded state. Unformatted, its specialization
                // does not depend on its V# (ResourceMaterializer): the default one is what a session takes.
                buffers.Add(new BufferSpecialization(DescriptorConstants.InvalidFormat, DescriptorConstants.IdentityDestinationSelect));
                continue;
            }

            if (match < 0)
            {
                reason = $"unmatched_buffer={deviceIndex} first_use_pc=0x{devicePlan.Info.Buffers[deviceIndex].FirstUsePc:X}";
                return null;
            }
            buffers.Add(recorded.Buffers[match]);
        }

        return new ResourceSpecialization
        {
            BaseBufferCount = buffers.Count,
            StableImageBindings = recorded.StableImageBindings,
            Buffers = buffers,
            Images = [.. recorded.Images],
            ImageDescriptorGroups = [.. recorded.ImageDescriptorGroups],
            SamplerDescriptorGroups = [.. recorded.SamplerDescriptorGroups],
        };
    }

    // The host plan's buffer that the device plan's buffer is: the one its accesses use in the host plan. A buffer that a
    // moved read used first starts at a later pc in the device plan, so the first use alone does not identify it. -1 when
    // its accesses name different host buffers, or none.
    private static int HostBufferOf(ShaderResourcePlan hostPlan, ShaderResourcePlan devicePlan, uint deviceIndex)
    {
        var match = -1;
        foreach (var memory in devicePlan.Memory.Entries)
        {
            if (memory.Kind is not (MemoryResourceKind.Buffer or MemoryResourceKind.ScalarBuffer) || memory.Resource != deviceIndex)
                continue;

            var host = hostPlan.Memory.Entries.FirstOrDefault(entry => entry.Pc == memory.Pc && entry.Kind == memory.Kind);
            if (host is null || host.Resource >= hostPlan.Info.Buffers.Count || (match >= 0 && match != host.Resource))
                return -1;
            match = (int)host.Resource;
        }

        if (match >= 0) return match;
        var firstUse = devicePlan.Info.Buffers[(int)deviceIndex].FirstUsePc;
        for (var index = 0; index < hostPlan.Info.Buffers.Count; index++)
        {
            if (hostPlan.Info.Buffers[index].FirstUsePc != firstUse) continue;
            if (match >= 0) return -1;
            match = index;
        }

        return match;
    }
}
