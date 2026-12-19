// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.VideoOut;
using System.Runtime.InteropServices;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.ShaderCompiler.Vulkan;
using SharpEmu.Libs.Gpu.Vulkan;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Buffers;

// Turns the GPU fault bitmap into buffers: a compute pass lists faulted pages per area.
public sealed unsafe class BdaFaultProcessor : IDisposable
{
    private const int MaxPendingFaults = 8;
    private const uint MaxPageFaults = 1024;
    private const ulong PageFaultAreaSize = MaxPageFaults * sizeof(ulong);
    // The write bitmap after the fault bitmap: pages that device-address stores and atomics wrote. Each scan lists them and
    // the cache takes their bytes as GPU data (downloaded before a collection, not uploaded over by a CPU sync); pages that
    // do not fit stay for the next scan.
    private const uint MaxPageWrites = 16384;
    private const ulong PageWriteAreaSize = MaxPageWrites * sizeof(ulong);
    public static long DeviceAddressWritePages;
    // The buffer-write bitmap after the write bitmap: pages that stores and atomics to buffer bindings wrote
    // (BindingLayout.UsesBufferWriteMarks). Their bytes are GPU data already; the list only tells the cache which provisional
    // pages a dispatch really wrote (GuestBufferCache.RefineProvisionalWrites).
    public static long BufferWritePages;

    // The trace records after the fault, write and buffer-write bitmaps, in words: [16..23] the first device-address fault, [24..31] the
    // first unlinked call; [0..15] are unused. Shaders address them, and the write bitmap before them, from the buffer's end.
    private const ulong TraceRecordBytes = 128;
    private static long _reportedFaults;
    private static long _unlinkedCalls;
    public static long FaultsOnGuestMemory;
    public static long FaultsOffGuestMemory;
    private static readonly bool StrictCompute = Environment.GetEnvironmentVariable("SHARPEMU_STRICT_COMPUTE") != "0";
    private readonly GpuDeviceInfo _device;
    private readonly SubmissionScheduler _scheduler;
    private readonly GuestBufferCache _cache;
    private readonly SpanSet _faultRanges = new();
    private readonly List<GuestSpan> _faultWindows = new();
    private readonly ulong _pageSize;
    private readonly ulong _pageCount;
    private readonly ulong _faultBufferSize;
    private readonly GpuBuffer _faultBuffer;
    private readonly GpuBuffer _downloadBuffer;
    private readonly GpuBuffer _writeDownloadBuffer;
    private readonly GpuBuffer _markDownloadBuffer;
    private readonly DescriptorSet[] _markSets = new DescriptorSet[MaxPendingFaults];
    private readonly SpanSet _writeRanges = new();
    private readonly DescriptorSet[] _writeSets = new DescriptorSet[MaxPendingFaults];
    private readonly Pipeline _writePipeline;
    private bool _bitmapInitialized;
    private ulong TraceOffset => 3 * _faultBufferSize;
    private readonly GpuBuffer? _traceDownloadBuffer;
    private readonly ulong[] _faultAreas = new ulong[MaxPendingFaults];
    private readonly DescriptorSet[] _sets = new DescriptorSet[MaxPendingFaults];
    private readonly DescriptorSetLayout _layout;
    private readonly PipelineLayout _pipelineLayout;
    private readonly Pipeline _pipeline;
    private readonly DescriptorPool _pool;
    private uint _currentArea;

    // The scheduler tick of the newest scan recorded, and of the newest scan whose lists the host has processed. Writes of
    // dispatches recorded before a scan are known once its tick is processed.
    public ulong LastRecordedScanTick { get; private set; }
    public ulong LastProcessedScanTick { get; private set; }
    private volatile bool _writeScanRequested;
    // A scan that only lists the pages buffer bindings marked (GuestBufferCache.RefineProvisionalWrites): it publishes no
    // device-address write the cache does not already hold, so it leaves HasUnpublishedWrites alone.
    private volatile bool _refinementScanRequested;
    private volatile int _writeScansInFlight;
    private bool _retryFaultScan;
    private bool _writeListOverflowed;
    private bool _markListOverflowed;
    public bool ScanPending => _writeScansInFlight != 0;

    public BdaFaultProcessor(GpuDeviceInfo device, SubmissionScheduler scheduler, GuestBufferCache cache, int pageBits, ulong pageCount)
    {
        _device = device;
        _scheduler = scheduler;
        _cache = cache;
        _pageSize = 1UL << pageBits;
        _pageCount = pageCount;
        _faultBufferSize = pageCount / 8;
        _faultBuffer = new GpuBuffer(device, scheduler, GpuBufferUsage.DeviceLocal, 0, GpuBuffer.AllFlags,
            3 * _faultBufferSize + TraceRecordBytes);
        _traceDownloadBuffer = new GpuBuffer(device, scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, MaxPendingFaults * 256);
        _downloadBuffer = new GpuBuffer(device, scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, MaxPendingFaults * PageFaultAreaSize);
        _writeDownloadBuffer = new GpuBuffer(device, scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, MaxPendingFaults * PageWriteAreaSize);
        _markDownloadBuffer = new GpuBuffer(device, scheduler, GpuBufferUsage.Download, 0, GpuBuffer.AllFlags, MaxPendingFaults * PageWriteAreaSize);

        var vk = device.Vk;
        var bindings = stackalloc DescriptorSetLayoutBinding[2];
        for (uint index = 0; index < 2; index++)
        {
            bindings[index] = new DescriptorSetLayoutBinding
            {
                Binding = index,
                DescriptorType = DescriptorType.StorageBuffer,
                DescriptorCount = 1,
                StageFlags = ShaderStageFlags.ComputeBit,
            };
        }

        var layoutInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 2,
            PBindings = bindings,
        };
        RequireSuccess(vk.CreateDescriptorSetLayout(device.Device, &layoutInfo, null, out _layout), "Fault-buffer descriptor layout creation");

        var spirv = SpirvFixedShaders.CreateFaultBufferProcess();
        ShaderModule module;
        fixed (byte* code = spirv)
        {
            var moduleInfo = new ShaderModuleCreateInfo
            {
                SType = StructureType.ShaderModuleCreateInfo,
                CodeSize = (nuint)spirv.Length,
                PCode = (uint*)code,
            };
            RequireSuccess(vk.CreateShaderModule(device.Device, &moduleInfo, null, out module), "Fault-buffer shader module creation");
        }

        var setLayout = _layout;
        var pipelineLayoutInfo = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &setLayout,
        };
        RequireSuccess(vk.CreatePipelineLayout(device.Device, &pipelineLayoutInfo, null, out _pipelineLayout), "Fault-buffer pipeline layout creation");

        ReadOnlySpan<byte> entryPoint = "main\0"u8;
        Result created;
        fixed (byte* entry = entryPoint)
        {
            var pipelineInfo = new ComputePipelineCreateInfo
            {
                SType = StructureType.ComputePipelineCreateInfo,
                Layout = _pipelineLayout,
                Stage = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.ComputeBit,
                    Module = module,
                    PName = entry,
                },
            };
            created = vk.CreateComputePipelines(device.Device, default, 1, &pipelineInfo, null, out _pipeline);
        }

        vk.DestroyShaderModule(device.Device, module, null);
        RequireSuccess(created, "Fault-buffer pipeline creation");
        _writePipeline = CreateProcessPipeline(SpirvFixedShaders.CreateFaultBufferProcess(MaxPageWrites));

        // One pre-written set per area replaces push descriptors; the bindings never change.
        var poolSize = new DescriptorPoolSize { Type = DescriptorType.StorageBuffer, DescriptorCount = 6 * MaxPendingFaults };
        var poolInfo = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = 3 * MaxPendingFaults,
            PoolSizeCount = 1,
            PPoolSizes = &poolSize,
        };
        RequireSuccess(vk.CreateDescriptorPool(device.Device, &poolInfo, null, out _pool), "Fault-buffer descriptor pool creation");
        var layouts = stackalloc DescriptorSetLayout[MaxPendingFaults];
        for (var index = 0; index < MaxPendingFaults; index++)
        {
            layouts[index] = _layout;
        }

        var allocateInfo = new DescriptorSetAllocateInfo
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _pool,
            DescriptorSetCount = MaxPendingFaults,
            PSetLayouts = layouts,
        };
        fixed (DescriptorSet* sets = _sets)
        {
            RequireSuccess(vk.AllocateDescriptorSets(device.Device, &allocateInfo, sets), "Fault-buffer descriptor set allocation");
        }
        fixed (DescriptorSet* sets = _writeSets)
        {
            RequireSuccess(vk.AllocateDescriptorSets(device.Device, &allocateInfo, sets), "Write-bitmap descriptor set allocation");
        }
        fixed (DescriptorSet* sets = _markSets)
        {
            RequireSuccess(vk.AllocateDescriptorSets(device.Device, &allocateInfo, sets), "Buffer-write-bitmap descriptor set allocation");
        }

        var infos = stackalloc DescriptorBufferInfo[2 * MaxPendingFaults];
        var writes = stackalloc WriteDescriptorSet[2 * MaxPendingFaults];
        for (var area = 0; area < MaxPendingFaults; area++)
        {
            infos[2 * area] = new DescriptorBufferInfo(_faultBuffer.Handle, 0, _faultBufferSize);
            infos[2 * area + 1] = new DescriptorBufferInfo(_downloadBuffer.Handle, (ulong)area * PageFaultAreaSize, PageFaultAreaSize);
            for (uint binding = 0; binding < 2; binding++)
            {
                writes[2 * area + binding] = new WriteDescriptorSet
                {
                    SType = StructureType.WriteDescriptorSet,
                    DstSet = _sets[area],
                    DstBinding = binding,
                    DescriptorCount = 1,
                    DescriptorType = DescriptorType.StorageBuffer,
                    PBufferInfo = infos + 2 * area + binding,
                };
            }
        }

        vk.UpdateDescriptorSets(device.Device, 2 * MaxPendingFaults, writes, 0, null);
        for (var area = 0; area < MaxPendingFaults; area++)
        {
            infos[2 * area] = new DescriptorBufferInfo(_faultBuffer.Handle, _faultBufferSize, _faultBufferSize);
            infos[2 * area + 1] = new DescriptorBufferInfo(_writeDownloadBuffer.Handle, (ulong)area * PageWriteAreaSize, PageWriteAreaSize);
            for (uint binding = 0; binding < 2; binding++)
            {
                writes[2 * area + binding] = new WriteDescriptorSet
                {
                    SType = StructureType.WriteDescriptorSet,
                    DstSet = _writeSets[area],
                    DstBinding = binding,
                    DescriptorCount = 1,
                    DescriptorType = DescriptorType.StorageBuffer,
                    PBufferInfo = infos + 2 * area + binding,
                };
            }
        }

        vk.UpdateDescriptorSets(device.Device, 2 * MaxPendingFaults, writes, 0, null);
        for (var area = 0; area < MaxPendingFaults; area++)
        {
            infos[2 * area] = new DescriptorBufferInfo(_faultBuffer.Handle, 2 * _faultBufferSize, _faultBufferSize);
            infos[2 * area + 1] = new DescriptorBufferInfo(_markDownloadBuffer.Handle, (ulong)area * PageWriteAreaSize, PageWriteAreaSize);
            for (uint binding = 0; binding < 2; binding++)
            {
                writes[2 * area + binding] = new WriteDescriptorSet
                {
                    SType = StructureType.WriteDescriptorSet,
                    DstSet = _markSets[area],
                    DstBinding = binding,
                    DescriptorCount = 1,
                    DescriptorType = DescriptorType.StorageBuffer,
                    PBufferInfo = infos + 2 * area + binding,
                };
            }
        }

        vk.UpdateDescriptorSets(device.Device, 2 * MaxPendingFaults, writes, 0, null);
    }

    private Pipeline CreateProcessPipeline(byte[] spirv)
    {
        var vk = _device.Vk;
        ShaderModule module;
        fixed (byte* code = spirv)
        {
            var moduleInfo = new ShaderModuleCreateInfo
            {
                SType = StructureType.ShaderModuleCreateInfo,
                CodeSize = (nuint)spirv.Length,
                PCode = (uint*)code,
            };
            RequireSuccess(vk.CreateShaderModule(_device.Device, &moduleInfo, null, out module), "Write-bitmap shader module creation");
        }

        ReadOnlySpan<byte> entryPoint = "main\0"u8;
        Result created;
        Pipeline pipeline;
        fixed (byte* entry = entryPoint)
        {
            var pipelineInfo = new ComputePipelineCreateInfo
            {
                SType = StructureType.ComputePipelineCreateInfo,
                Layout = _pipelineLayout,
                Stage = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.ComputeBit,
                    Module = module,
                    PName = entry,
                },
            };
            created = vk.CreateComputePipelines(_device.Device, default, 1, &pipelineInfo, null, out pipeline);
        }

        vk.DestroyShaderModule(_device.Device, module, null);
        RequireSuccess(created, "Write-bitmap pipeline creation");
        return pipeline;
    }

    public GpuBuffer FaultBuffer
    {
        get
        {
            if (!Volatile.Read(ref _bitmapInitialized))
            {
                if (SubmissionScheduler.ReadOnlyThread)
                    throw SubmissionScheduler.ReadOnlyViolation("fault bitmap initialization");
                _faultBuffer.Fill(0, _faultBuffer.Size, 0);
                Volatile.Write(ref _bitmapInitialized, true);
            }
            return _faultBuffer;
        }
    }

    // A refinement scan is recorded at most once per tick: one scan covers every writer recorded at an earlier tick.
    internal bool NeedsRescan => _retryFaultScan || _writeScanRequested ||
        (_refinementScanRequested && LastRecordedScanTick < _scheduler.CurrentTick);
    internal bool WriteScanRequiredForRetirement => _writeScanRequested || _writeListOverflowed;
    internal bool HasUnpublishedWrites => _writeScanRequested || ScanPending;
    internal void NoteDeviceAddressWriter() => _writeScanRequested = true;
    internal void RequestRefinementScan() => _refinementScanRequested = true;

    // Waits for the write scan in flight and processes its completion, so every device-address store
    // recorded before this point has marked its pages in the cache. The conservative boundary a CPU
    // read of memory the GPU may have written obeys before it trusts the tracker's page states.
    internal void AwaitPendingWriteScan()
    {
        if (!ScanPending)
        {
            return;
        }

        var waitTick = LastRecordedScanTick;
        if (waitTick == 0)
        {
            return;
        }

        _scheduler.Wait(waitTick);
        _scheduler.RunCompletedOperations();
        HarvestCompletedScans();
    }

    // Whether the write bitmap has a bit for every page of the range: a store outside it is not listed by any scan.
    internal bool CoversWrites(ulong address, ulong size) =>
        size != 0 && address <= _pageCount * _pageSize && size <= _pageCount * _pageSize - address;

    public void ProcessFaultBuffer()
    {
        var waitTick = _faultAreas[_currentArea];
        if (waitTick != 0)
        {
            _scheduler.Wait(waitTick);
            _scheduler.RunCompletedOperations();
            HarvestCompletedScans();
            if (_faultAreas[_currentArea] != 0)
            {
                _retryFaultScan = true;
                return;
            }
        }

        _retryFaultScan = false;
        var deviceWrites = _writeScanRequested;
        var scanMarks = _refinementScanRequested && LastRecordedScanTick < _scheduler.CurrentTick;
        // A refinement also lists the device-address writes up to its tick, which confirm the pages they wrote.
        var scanWrites = deviceWrites || scanMarks;

        var offset = _currentArea * PageFaultAreaSize;
        _downloadBuffer.Mapped.Slice((int)offset, sizeof(ulong)).Clear();
        _downloadBuffer.Flush(offset, sizeof(ulong));
        var writeOffset = _currentArea * PageWriteAreaSize;
        if (scanWrites)
        {
            _writeDownloadBuffer.Mapped.Slice((int)writeOffset, sizeof(ulong)).Clear();
            _writeDownloadBuffer.Flush(writeOffset, sizeof(ulong));
        }

        if (scanMarks)
        {
            _markDownloadBuffer.Mapped.Slice((int)writeOffset, sizeof(ulong)).Clear();
            _markDownloadBuffer.Flush(writeOffset, sizeof(ulong));
        }

        _ = FaultBuffer;
        var preBarrier = new BufferMemoryBarrier2
        {
            SType = StructureType.BufferMemoryBarrier2,
            SrcAccessMask = AccessFlags2.ShaderWriteBit,
            // The scan reads and clears the words; the next markers read and modify them.
            DstAccessMask = AccessFlags2.ShaderReadBit | AccessFlags2.ShaderWriteBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = _faultBuffer.Handle,
            Offset = 0,
            Size = (scanMarks ? 3UL : scanWrites ? 2UL : 1UL) * _faultBufferSize,
        };

        _scheduler.EndRendering();
        var vk = _device.Vk;
        var command = new CommandBuffer(_scheduler.Current.Handle);
        VulkanSynchronization.PipelineBarrier(vk,
            command, PipelineStageFlags.AllCommandsBit, PipelineStageFlags.ComputeShaderBit, DependencyFlags.ByRegionBit,
            0, null, 1, &preBarrier, 0, null);
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
        {
            vk.CmdBindPipeline(command, PipelineBindPoint.Compute, _pipeline);
        }
        var set = _sets[_currentArea];
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
        {
            vk.CmdBindDescriptorSets(command, PipelineBindPoint.Compute, _pipelineLayout, 0, 1, &set, 0, null);
        }
        NativeBindingEpoch.Advance();
        var threads = _pageCount / 32;
        using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
        {
            vk.CmdDispatch(command, (uint)((threads + 63) / 64), 1, 1);
        }
        if (scanWrites)
        {
            var writeSet = _writeSets[_currentArea];
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                vk.CmdBindPipeline(command, PipelineBindPoint.Compute, _writePipeline);
                vk.CmdBindDescriptorSets(command, PipelineBindPoint.Compute, _pipelineLayout, 0, 1, &writeSet, 0, null);
                vk.CmdDispatch(command, (uint)((threads + 63) / 64), 1, 1);
            }
        }
        if (scanMarks)
        {
            var markSet = _markSets[_currentArea];
            using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
            {
                vk.CmdBindPipeline(command, PipelineBindPoint.Compute, _writePipeline);
                vk.CmdBindDescriptorSets(command, PipelineBindPoint.Compute, _pipelineLayout, 0, 1, &markSet, 0, null);
                vk.CmdDispatch(command, (uint)((threads + 63) / 64), 1, 1);
            }
        }
        // The next shaders see the cleared bitmaps and the host sees the completed lists after the tick.
        var postBarriers = stackalloc BufferMemoryBarrier2[4];
        postBarriers[0] = preBarrier;
        postBarriers[1] = new BufferMemoryBarrier2
        {
            SType = StructureType.BufferMemoryBarrier2,
            SrcAccessMask = AccessFlags2.ShaderWriteBit,
            DstAccessMask = AccessFlags2.HostReadBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = _downloadBuffer.Handle,
            Offset = offset,
            Size = PageFaultAreaSize,
        };
        if (scanWrites)
        {
            postBarriers[2] = postBarriers[1];
            postBarriers[2].Buffer = _writeDownloadBuffer.Handle;
            postBarriers[2].Offset = writeOffset;
            postBarriers[2].Size = PageWriteAreaSize;
        }
        var postBarrierCount = scanWrites ? 3u : 2u;
        if (scanMarks)
        {
            postBarriers[postBarrierCount] = postBarriers[1];
            postBarriers[postBarrierCount].Buffer = _markDownloadBuffer.Handle;
            postBarriers[postBarrierCount].Offset = writeOffset;
            postBarriers[postBarrierCount].Size = PageWriteAreaSize;
            postBarrierCount++;
        }
        VulkanSynchronization.PipelineBarrier(vk,
            command, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.AllCommandsBit | PipelineStageFlags.HostBit, 0,
            0, null, postBarrierCount, postBarriers, 0, null);

        var area = _currentArea;
        var scanTick = _scheduler.CurrentTick;
        if (scanWrites)
        {
            LastRecordedScanTick = scanTick;
            if (deviceWrites) _writeScansInFlight++;
            _writeScanRequested = false;
            _refinementScanRequested = false;
        }
        if (_traceDownloadBuffer is not null)
        {
            _traceDownloadBuffer.CopyFrom(_scheduler.Current, _faultBuffer, TraceOffset, area * 256UL, TraceRecordBytes,
                destinationAfter: AccessFlags.HostReadBit);
            _faultBuffer.Fill(TraceOffset, TraceRecordBytes, 0);
        }
        var harvest = new ScanHarvest(area, scanTick, scanWrites, deviceWrites, scanMarks);
        _unharvested.Enqueue(harvest);
        _scheduler.QueueCompletionAction(() =>
        {
            Harvest(harvest);
            if (harvest.Trace is { } record)
            {
                if (record[24] == 2)
                {
                    var message = $"The shader called an unlinked function: hash=0x{((ulong)record[26] << 32 | record[25]):X16} pc=0x{record[27]:X} target=0x{((ulong)record[29] << 32 | record[28]):X16}.";
                    if (StrictCompute) throw SubmissionScheduler.Fatal(message);
                    // The wave that found no record ended at the call; like any other compute failure outside strict mode
                    // the dispatch's result can be incomplete.
                    var unlinked = Interlocked.Increment(ref _unlinkedCalls);
                    if (unlinked <= 16 || (unlinked & (unlinked - 1)) == 0)
                        Console.Error.WriteLine($"[GPU][WARN][UNLINKED_CALL] {message} count={unlinked}. The waves that made the call were ended; images can be incorrect. SHARPEMU_STRICT_COMPUTE=0 is set.");
                }
                if (record[16] != 0)
                    Console.Error.WriteLine($"[GPU][DEVICE_ADDRESS_FAULT] scan_tick={scanTick} hash=0x{((ulong)record[18] << 32 | record[17]):X16} pc=0x{record[19]:X} address=0x{((ulong)record[21] << 32 | record[20]):X16} stage={record[22]}");
            }
            if (harvest.Marks is { } marks)
            {
                _markListOverflowed = harvest.MarkListOverflowed;
                foreach (var page in marks)
                    _cache.ConfirmProvisionalWrites(page, _pageSize);
                Interlocked.Add(ref BufferWritePages, marks.Length);
                // Pages a full list left in a bitmap are listed by a later scan, which refines instead.
                if (_writeListOverflowed || _markListOverflowed || _cache.RefineProvisionalWrites(scanTick))
                    _refinementScanRequested = true;
            }
            _faultRanges.Clear();
            _faultWindows.Clear();
            var faults = harvest.Faults;
            var count = (uint)(faults.Length - 1);
            for (var index = 1; index <= count; index++)
            {
                var range = _cache.DeviceAddressFaultRange(faults[index], _pageSize);
                _faultRanges.Add(range.Address, range.Size);
                _faultWindows.Add(range);
                GuestGpuMemoryHook.SelectDeviceFaultTracePage(faults[index]);
                if (SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.Traces(faults[index], _pageSize))
                    SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.Trace(faults[index], _pageSize,
                        $"device-address-fault scan_tick={scanTick} callback_tick={_scheduler.CurrentTick} registered={(new GuestSpan(faults[index], _pageSize).IsValid && _cache.IsRegionRegistered(faults[index], _pageSize) ? 1 : 0)} reported_count={(uint)faults[0]} retained_count={count}");
                var reported = Interlocked.Increment(ref _reportedFaults);
                // Whether the faulted page is guest memory at all: a page that is mapped lost its reads and stores until
                // now; one that is not is an address no mapping backs.
                var guest = _cache.CanReadGuest(faults[index], _pageSize);
                if (guest) Interlocked.Increment(ref FaultsOnGuestMemory);
                else Interlocked.Increment(ref FaultsOffGuestMemory);
                if (reported <= 16 || (reported & (reported - 1)) == 0)
                {
                    Console.Error.WriteLine($"[GPU][INFO] Accessed non-GPU cached memory at 0x{faults[index]:X16} count={reported} guest={(guest ? 1 : 0)}");
                }
            }

            _faultRanges.ForEach((start, size) =>
            {
                if (size > uint.MaxValue)
                {
                    throw SubmissionScheduler.Fatal("The fault range exceeds the buffer.");
                }

                // Adjacent fault ranges of two mappings join into a range one read cannot cover; each keeps its own buffer.
                // The republish splits by window: a joined range spans owners no single buffer backs, and a whole-range
                // republish would skip every page of it.
                if (_cache.CanReadGuest(start, size))
                {
                    _ = _cache.FindBuffer(start, size);
                    foreach (var window in _faultWindows)
                    {
                        if (window.Address >= start && window.End <= start + size)
                        {
                            _cache.RepublishRetiredCoverage(window.Address, window.Size);
                        }
                    }
                }
                else
                {
                    foreach (var window in _faultWindows)
                    {
                        if (window.Address >= start && window.End <= start + size)
                        {
                            _ = _cache.FindBuffer(window.Address, window.Size);
                            _cache.RepublishRetiredCoverage(window.Address, window.Size);
                        }
                    }
                }

                if (SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.Traces(start, size))
                    SharpEmu.HLE.GpuMemory.GuestGpuMemoryHook.Trace(start, size,
                        $"device-address-fault-prepared scan_tick={scanTick} submission_tick={_scheduler.CurrentTick} registered={(new GuestSpan(start, size).IsValid && _cache.IsRegionRegistered(start, size) ? 1 : 0)}");
            });
        });

        _faultAreas[_currentArea++] = _scheduler.CurrentTick;
        _currentArea %= MaxPendingFaults;
    }

    // A scan's lists, taken from its area once the GPU completed it. The completion action that handles faults and
    // buffer marks waits behind unjoined slices (SubmissionScheduler.BeginSliceCut), which are recorded ahead of the
    // stream: their writers come after the scan, so the scan's write list is complete for every read made before
    // they join. Harvesting publishes the write list and copies the other lists as soon as the tick completes, which
    // frees the area for the next scan; the completion action then handles the copies in its own order.
    private sealed class ScanHarvest(uint area, ulong tick, bool scanWrites, bool deviceWrites, bool scanMarks)
    {
        public uint Area { get; } = area;
        public ulong Tick { get; } = tick;
        public bool ScanWrites { get; } = scanWrites;
        public bool DeviceWrites { get; } = deviceWrites;
        public bool ScanMarks { get; } = scanMarks;
        public bool Done { get; set; }
        public uint[]? Trace { get; set; }
        public ulong[]? Marks { get; set; }
        public bool MarkListOverflowed { get; set; }
        // The fault list as the scan wrote it: the reported count, then the retained pages.
        public ulong[] Faults { get; set; } = [];
    }

    private readonly Queue<ScanHarvest> _unharvested = new();

    // Harvests, in recording order, every scan whose tick completed. Queue owner only, outside completion callbacks
    // or from the scan's own completion action.
    internal void HarvestCompletedScans()
    {
        while (_unharvested.Count != 0)
        {
            var next = _unharvested.Peek();
            if (next.Done)
            {
                _unharvested.Dequeue();
                continue;
            }

            if (!_scheduler.IsTickComplete(next.Tick))
            {
                return;
            }

            Harvest(next);
        }
    }

    private void Harvest(ScanHarvest harvest)
    {
        if (harvest.Done)
        {
            return;
        }

        // Earlier scans publish first: a later write list must not be overtaken by an older one.
        while (_unharvested.Count != 0 && !ReferenceEquals(_unharvested.Peek(), harvest))
        {
            var earlier = _unharvested.Peek();
            if (!earlier.Done)
            {
                Harvest(earlier);
            }
            else
            {
                _unharvested.Dequeue();
            }
        }

        if (_unharvested.Count != 0)
        {
            _unharvested.Dequeue();
        }

        harvest.Done = true;
        var area = harvest.Area;
        if (_traceDownloadBuffer is not null)
        {
            _traceDownloadBuffer.Invalidate(area * 256UL, TraceRecordBytes);
            harvest.Trace = MemoryMarshal.Cast<byte, uint>(_traceDownloadBuffer.Mapped.Slice((int)area * 256, (int)TraceRecordBytes)).ToArray();
        }

        var writeOffset = area * PageWriteAreaSize;
        if (harvest.ScanWrites)
        {
            _writeDownloadBuffer.Invalidate(writeOffset, PageWriteAreaSize);
            var pages = MemoryMarshal.Cast<byte, ulong>(_writeDownloadBuffer.Mapped.Slice((int)writeOffset, (int)PageWriteAreaSize));
            _writeListOverflowed = pages[0] >= MaxPageWrites;
            if (_writeListOverflowed) _writeScanRequested = true;
            var written = Math.Min((uint)pages[0], MaxPageWrites - 1);
            _writeRanges.Clear();
            for (var index = 1; index <= written; index++)
                _writeRanges.Add(pages[index], _pageSize);
            Interlocked.Add(ref DeviceAddressWritePages, written);
            _writeRanges.ForEach((start, size) => _cache.NoteDeviceAddressWrites(start, size));
            _writeRanges.Clear();
            LastProcessedScanTick = Math.Max(LastProcessedScanTick, harvest.Tick);
            if (harvest.DeviceWrites) _writeScansInFlight--;
        }

        if (harvest.ScanMarks)
        {
            _markDownloadBuffer.Invalidate(writeOffset, PageWriteAreaSize);
            var pages = MemoryMarshal.Cast<byte, ulong>(_markDownloadBuffer.Mapped.Slice((int)writeOffset, (int)PageWriteAreaSize));
            harvest.MarkListOverflowed = pages[0] >= MaxPageWrites;
            var written = Math.Min((uint)pages[0], MaxPageWrites - 1);
            harvest.Marks = pages.Slice(1, (int)written).ToArray();
        }

        var offset = area * PageFaultAreaSize;
        _downloadBuffer.Invalidate(offset, PageFaultAreaSize);
        var faults = MemoryMarshal.Cast<byte, ulong>(_downloadBuffer.Mapped.Slice((int)offset, (int)PageFaultAreaSize));
        var count = Math.Min((uint)faults[0], MaxPageFaults - 1);
        harvest.Faults = faults.Slice(0, (int)count + 1).ToArray();
        _faultAreas[area] = 0;
    }

    public void Dispose()
    {
        var vk = _device.Vk;
        vk.DestroyPipeline(_device.Device, _pipeline, null);
        vk.DestroyPipeline(_device.Device, _writePipeline, null);
        vk.DestroyPipelineLayout(_device.Device, _pipelineLayout, null);
        vk.DestroyDescriptorPool(_device.Device, _pool, null);
        vk.DestroyDescriptorSetLayout(_device.Device, _layout, null);
        _downloadBuffer.Dispose();
        _writeDownloadBuffer.Dispose();
        _markDownloadBuffer.Dispose();
        _traceDownloadBuffer?.Dispose();
        _faultBuffer.Dispose();
    }

    private static void RequireSuccess(Result result, string operation)
    {
        if (result != Result.Success)
        {
            throw SubmissionScheduler.Fatal($"{operation} failed with {result}");
        }
    }
}
