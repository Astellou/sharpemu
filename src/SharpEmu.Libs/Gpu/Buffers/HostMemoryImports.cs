// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Scheduling;
using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace SharpEmu.Libs.Gpu.Buffers;

// Imports committed guest memory as device-addressable Vulkan memory (VK_EXT_external_memory_host).
// A page-table entry pointing into an imported region reads and writes the guest bytes in place:
// CPU writes are visible to device-address loads without an upload, and device-address stores land
// in guest memory without a download. Regions are imported lazily per aligned block of guest memory;
// a block that cannot be imported (unreadable, out of allocations) keeps its device copy.
public sealed unsafe class HostMemoryImports : IDisposable
{
    // Import granularity: one import covers the contiguous readable run holding the requested page
    // inside one block. Larger blocks mean fewer allocations (each import is one VkDeviceMemory against
    // maxMemoryAllocationCount) but coarser fallback when a block straddles unreadable memory.
    private const int BlockBits = 22;
    private const ulong BlockSize = 1UL << BlockBits;
    private const uint AllocationHeadroom = 256;
    private const ulong MinImportBytes = 1UL << 12;

    // View: the import as a bindable buffer, so a binding that reads import-pointed pages reads the guest bytes in place
    // as device-address loads do, instead of a device copy that would need the CPU's writes uploaded first.
    private readonly record struct Import(VkBuffer Buffer, DeviceMemory Memory, ulong Base, ulong DeviceAddress, ulong Size, GpuBuffer View);

    private readonly GpuDeviceInfo _device;
    private readonly SubmissionScheduler _scheduler;
    private readonly Func<ulong, ulong, bool> _canRead;
    private readonly ulong _step;
    private readonly Dictionary<ulong, Import?> _blocks = [];
    // Imports for bindings over ranges crossing block boundaries, keyed by the first and last block (TryGetImportBuffer).
    private readonly Dictionary<(ulong First, ulong Last), Import?> _spans = [];
    // Imports an unmap dropped: their buffers stay alive because published page-table entries can
    // still point into them, and freeing a referenced VkDeviceMemory faults the device.
    private readonly List<Import> _dropped = [];
    private readonly object _gate = new();
    private uint _imports;
    private static int _invalidateReports;

    // vkGetMemoryHostPointerPropertiesEXT is not generated on Silk.NET's Vk; load it like the other
    // extension commands.
    private readonly delegate* unmanaged<Device, ExternalMemoryHandleTypeFlags, void*, MemoryHostPointerPropertiesEXT*, Result> _getHostPointerProperties;

    public static bool Requested =>
        string.Equals(Environment.GetEnvironmentVariable("SHARPEMU_ZERO_COPY_READS"), "1", StringComparison.Ordinal);

    public HostMemoryImports(GpuDeviceInfo device, SubmissionScheduler scheduler, Func<ulong, ulong, bool> canRead)
    {
        _device = device;
        _scheduler = scheduler;
        _canRead = canRead;
        _step = Math.Max(device.MinImportedHostPointerAlignment, MinImportBytes);
        var proc = device.Vk.GetDeviceProcAddr(device.Device, "vkGetMemoryHostPointerPropertiesEXT");
        _getHostPointerProperties = proc.Handle != null
            ? (delegate* unmanaged<Device, ExternalMemoryHandleTypeFlags, void*, MemoryHostPointerPropertiesEXT*, Result>)proc.Handle
            : null;
    }

    // Resolves the import covering the whole page at pageAddress. Returns false when the page keeps
    // its device copy.
    public bool TryGetImport(ulong pageAddress, ulong pageSize, out ulong importBase, out ulong importAddress)
    {
        importBase = 0;
        importAddress = 0;
        if (pageAddress > ulong.MaxValue - pageSize)
        {
            return false;
        }

        var block = pageAddress >> BlockBits;
        lock (_gate)
        {
            if (!_blocks.TryGetValue(block, out var cached))
            {
                _blocks[block] = cached = ResolveImport(block, pageAddress);
            }

            if (cached is not { } import ||
                import.Base > pageAddress ||
                pageAddress + pageSize > import.Base + import.Size)
            {
                return false;
            }

            importBase = import.Base;
            importAddress = import.DeviceAddress + (pageAddress - import.Base);
            return true;
        }
    }

    // The import holding the whole range [address, address + size), as a bindable buffer and the range's offset in it. The
    // range must lie inside one import: a binding is one buffer.
    public bool TryGetImportBuffer(ulong address, ulong size, out GpuBuffer buffer, out ulong offset)
    {
        buffer = null!;
        offset = 0;
        if (size == 0 || address > ulong.MaxValue - size)
        {
            return false;
        }

        var block = address >> BlockBits;
        var lastBlock = (address + size - 1) >> BlockBits;
        lock (_gate)
        {
            Import? cached;
            if (block == lastBlock)
            {
                if (!_blocks.TryGetValue(block, out cached))
                {
                    _blocks[block] = cached = ResolveImport(block, address);
                }
            }
            else if (!_spans.TryGetValue((block, lastBlock), out cached))
            {
                _spans[(block, lastBlock)] = cached = ResolveSpanningImport(block, lastBlock, address, address + size);
            }

            if (cached is not { } import || import.Base > address || address + size > import.Base + import.Size)
            {
                return false;
            }

            buffer = import.View;
            offset = address - import.Base;
            return true;
        }
    }

    // A binding over a range that crosses a block boundary (a 4 MiB buffer not aligned to 4 MiB always does) is one buffer,
    // so it takes an import of the readable run of those blocks holding the range. Only bindings use it: page-table
    // entries keep pointing into the block imports. It is the same guest memory, so the stores a device-address writer
    // makes through a block import are the bytes this binding reads, ordered by the same barriers.
    private Import? ResolveSpanningImport(ulong firstBlock, ulong lastBlock, ulong address, ulong end)
    {
        var runBase = address & ~(_step - 1);
        var runEnd = (end + _step - 1) & ~(_step - 1);
        if (runEnd < end || !_canRead(runBase, runEnd - runBase))
        {
            return null;
        }

        return FindRunAndImport(runBase, runEnd, firstBlock << BlockBits, (lastBlock + 1) << BlockBits);
    }

    // Drops the imports a guest unmap removed the backing of: a block imported over one mapping keeps
    // the host pointer of that mapping, and a remap of the same guest range to different memory would
    // otherwise serve its old bytes to device-address loads forever. Kept imports stay alive in the
    // dropped list until Dispose; the caller retires the entries of the pages it unmaps, and no new
    // entry is written against a dropped import.
    public void Invalidate(ulong address, ulong size)
    {
        if (address > ulong.MaxValue - size)
        {
            return;
        }

        var end = address + size;
        lock (_gate)
        {
            var dropped = 0;
            List<ulong>? emptied = null;
            foreach (var (block, cached) in _blocks)
            {
                if (cached is not { } import || import.Base >= end || import.Base + import.Size <= address)
                {
                    continue;
                }

                _dropped.Add(import);
                _imports--;
                dropped++;
                (emptied ??= []).Add(block);
            }

            if (emptied is not null)
            {
                foreach (var block in emptied)
                {
                    _blocks.Remove(block);
                }
            }

            List<(ulong, ulong)>? emptiedSpans = null;
            foreach (var (key, cached) in _spans)
            {
                if (cached is not { } import || import.Base >= end || import.Base + import.Size <= address)
                {
                    continue;
                }

                _dropped.Add(import);
                _imports--;
                dropped++;
                (emptiedSpans ??= []).Add(key);
            }

            if (emptiedSpans is not null)
            {
                foreach (var key in emptiedSpans)
                {
                    _spans.Remove(key);
                }
            }

            if (dropped != 0 && Interlocked.Increment(ref _invalidateReports) <= 32)
            {
                Console.Error.WriteLine(
                    $"[GPU][INFO][IMPORT_INVALIDATE] dropped={dropped} range=0x{address:X16}-0x{end:X16} imports={_imports} kept={_dropped.Count}");
            }
        }
    }

    // The import of the readable run inside the block holding the requested page; the caller caches the
    // result per block either way.
    private Import? ResolveImport(ulong block, ulong requested)
    {
        var blockBase = block << BlockBits;
        var runBase = requested & ~(_step - 1);
        if (runBase < blockBase || !_canRead(runBase, _step))
        {
            return null;
        }

        return FindRunAndImport(runBase, runBase + _step, blockBase, blockBase + BlockSize);
    }

    // Imports the maximal contiguous readable run inside [windowBase, windowEnd) holding the readable [runBase, end),
    // stepped at the import alignment so both boundaries satisfy minImportedHostPointerAlignment.
    private Import? FindRunAndImport(ulong runBase, ulong end, ulong windowBase, ulong windowEnd)
    {
        if (_getHostPointerProperties is null ||
            _imports + (uint)_dropped.Count + AllocationHeadroom >= _device.MaxMemoryAllocationCount)
        {
            return null;
        }

        while (runBase - _step >= windowBase && _canRead(runBase - _step, _step))
        {
            runBase -= _step;
        }

        while (end + _step <= windowEnd && _canRead(end, _step))
        {
            end += _step;
        }

        var size = end - runBase;
        if (size < MinImportBytes)
        {
            return null;
        }

        var vk = _device.Vk;
        var properties = new MemoryHostPointerPropertiesEXT
        {
            SType = StructureType.MemoryHostPointerPropertiesExt,
        };
        var result = _getHostPointerProperties(_device.Device,
            ExternalMemoryHandleTypeFlags.HostAllocationBitExt, (void*)runBase, &properties);
        if (result != Result.Success || properties.MemoryTypeBits == 0)
        {
            return null;
        }

        // Imported host memory is host-visible by definition; pick a coherent type the pointer supports.
        var typeIndex = -1;
        for (uint type = 0; type < _device.MemoryTypeCount; type++)
        {
            if ((properties.MemoryTypeBits & (1u << (int)type)) == 0)
            {
                continue;
            }

            var flags = _device.GetMemoryTypeFlags(type);
            if ((flags & MemoryPropertyFlags.HostVisibleBit) != 0 &&
                (flags & MemoryPropertyFlags.HostCoherentBit) != 0)
            {
                typeIndex = (int)type;
                break;
            }
        }

        if (typeIndex < 0)
        {
            return null;
        }

        // A buffer bound to imported memory names the handle type it imports (VUID-vkBindBufferMemory-memory-02726). It
        // takes the usages of a guest buffer's copy, so a binding can read it, and is shared across the queue families as
        // the copies are.
        var externalInfo = new ExternalMemoryBufferCreateInfo
        {
            SType = StructureType.ExternalMemoryBufferCreateInfo,
            HandleTypes = ExternalMemoryHandleTypeFlags.HostAllocationBitExt,
        };
        var sharedFamilies = _device.SharedQueueFamilies;
        VkBuffer buffer;
        fixed (uint* families = sharedFamilies)
        {
            var bufferInfo = new BufferCreateInfo
            {
                SType = StructureType.BufferCreateInfo,
                PNext = &externalInfo,
                Size = size,
                Usage = GpuBuffer.AddressedFlags,
                SharingMode = sharedFamilies is { Length: > 1 } ? SharingMode.Concurrent : SharingMode.Exclusive,
                QueueFamilyIndexCount = sharedFamilies is { Length: > 1 } ? (uint)sharedFamilies.Length : 0,
                PQueueFamilyIndices = sharedFamilies is { Length: > 1 } ? families : null,
            };
            if (vk.CreateBuffer(_device.Device, &bufferInfo, null, out buffer) != Result.Success)
            {
                return null;
            }
        }

        var importInfo = new ImportMemoryHostPointerInfoEXT
        {
            SType = StructureType.ImportMemoryHostPointerInfoExt,
            HandleType = ExternalMemoryHandleTypeFlags.HostAllocationBitExt,
            PHostPointer = (void*)runBase,
        };
        var flagsInfo = new MemoryAllocateFlagsInfo
        {
            SType = StructureType.MemoryAllocateFlagsInfo,
            Flags = MemoryAllocateFlags.DeviceAddressBit,
            PNext = &importInfo,
        };
        var allocateInfo = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            PNext = &flagsInfo,
            AllocationSize = size,
            MemoryTypeIndex = (uint)typeIndex,
        };
        if (vk.AllocateMemory(_device.Device, &allocateInfo, null, out var memory) != Result.Success)
        {
            vk.DestroyBuffer(_device.Device, buffer, null);
            return null;
        }

        if (vk.BindBufferMemory(_device.Device, buffer, memory, 0) != Result.Success)
        {
            vk.FreeMemory(_device.Device, memory, null);
            vk.DestroyBuffer(_device.Device, buffer, null);
            return null;
        }

        var addressInfo = new BufferDeviceAddressInfo
        {
            SType = StructureType.BufferDeviceAddressInfo,
            Buffer = buffer,
        };
        var deviceAddress = vk.GetBufferDeviceAddress(_device.Device, &addressInfo);
        if (deviceAddress == 0)
        {
            vk.FreeMemory(_device.Device, memory, null);
            vk.DestroyBuffer(_device.Device, buffer, null);
            return null;
        }

        _imports++;
        return new Import(buffer, memory, runBase, deviceAddress, size,
            new GpuBuffer(_device, _scheduler, buffer, runBase, size, deviceAddress));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            var vk = _device.Vk;
            FreeRange(vk, _blocks.Values);
            FreeRange(vk, _spans.Values);
            foreach (var import in _dropped)
            {
                vk.DestroyBuffer(_device.Device, import.Buffer, null);
                vk.FreeMemory(_device.Device, import.Memory, null);
            }

            _blocks.Clear();
            _spans.Clear();
            _dropped.Clear();
            _imports = 0;
        }
    }

    private void FreeRange(Silk.NET.Vulkan.Vk vk, IEnumerable<Import?> imports)
    {
        foreach (var cached in imports)
        {
            if (cached is not { } import)
            {
                continue;
            }

            vk.DestroyBuffer(_device.Device, import.Buffer, null);
            vk.FreeMemory(_device.Device, import.Memory, null);
        }
    }
}
