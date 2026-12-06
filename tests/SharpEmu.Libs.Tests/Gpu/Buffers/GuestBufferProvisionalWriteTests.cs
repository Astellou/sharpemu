// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

// A binding whose program marks the pages it writes keeps only the pages a later write scan lists GPU-written.
[Collection(SchedulingStateCollection.Name)]
public sealed class GuestBufferProvisionalWriteTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const ulong Page = GuestBufferCache.CachingPageSize;
    private readonly HeadlessVulkan? _vulkan = fixture.Vulkan;

    // A buffer-binding store's mark: the buffer-write bitmap follows the fault and device-address write bitmaps.
    private static void MarkWrittenPage(GuestBufferCache cache, ulong address)
    {
        var page = address >> GuestBufferCache.CachingPageBits;
        cache.FaultBuffer.Fill(2 * (GuestBufferCache.CachingPageCount / 8) + page / 32 * 4, 4, 1u << (int)(page % 32));
    }

    // Records a write scan at a tick after every binding so far and processes it.
    private static void ScanAfterBindings(CacheHarness harness)
    {
        harness.Scheduler.Finish();
        harness.Cache.ProcessPendingFaultBuffer();
        harness.Scheduler.Finish();
    }

    [Fact]
    public void PagesNoScanListsReturnToTheCpu()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Worker.Run(() =>
        {
            _ = cache.ObtainBuffer(address, 0x8000, isWritten: true, marksWrittenPages: true);
            Assert.True(cache.HasGpuDirtyPages(address, 0x8000));
            ScanAfterBindings(harness);
            Assert.False(cache.HasGpuDirtyPages(address, 0x8000));
        });
        harness.Shutdown();
    }

    // A listed page keeps the GPU's bytes: a collection downloads them before it drops the owner.
    [Fact]
    public void AListedPageKeepsTheGpuBytes()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Worker.Run(() =>
        {
            var (buffer, offset) = cache.ObtainBuffer(address, 0x8000, isWritten: true, marksWrittenPages: true);
            buffer.Fill(offset + Page, 16, 0xA5A5A5A5);
            MarkWrittenPage(cache, address + Page);
            ScanAfterBindings(harness);
            Assert.False(cache.HasGpuDirtyPages(address, Page));
            Assert.True(cache.HasGpuDirtyPages(address + Page, 16));
            cache.SetCollectionThresholds(1, 1);
            for (var collection = 0; collection < 170; collection++)
                cache.RunGarbageCollector();
            harness.Scheduler.Finish();
            Assert.False(cache.IsRegionRegistered(address + Page, 16));
        });
        Assert.Equal((byte)0xA5, harness.Read(address + Page, 16)[0]);
        harness.Shutdown();
    }

    // A buffer-write mark only tells which provisional pages a dispatch wrote: it makes no page GPU-written by itself, so a
    // page a readback already returned does not have to be downloaded again.
    [Fact]
    public void ABufferWriteMarkAloneLeavesAPageClean()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Worker.Run(() =>
        {
            _ = cache.ObtainBuffer(address, 0x8000, isWritten: false);
            _ = cache.ObtainBuffer(address + 0x10000, Page, isWritten: true, marksWrittenPages: true);
            MarkWrittenPage(cache, address);
            ScanAfterBindings(harness);
            Assert.False(cache.HasGpuDirtyPages(address, 0x8000));
            Assert.False(cache.HasGpuDirtyPages(address + 0x10000, Page));
        });
        harness.Shutdown();
    }

    // Bytes another writer left GPU-written stay so, whatever the scan lists.
    [Fact]
    public void EarlierGpuDataStaysGpuData()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Worker.Run(() =>
        {
            _ = cache.ObtainBuffer(address, Page, isWritten: true);
            _ = cache.ObtainBuffer(address, 0x8000, isWritten: true, marksWrittenPages: true);
            ScanAfterBindings(harness);
            Assert.True(cache.HasGpuDirtyPages(address, Page));
            Assert.False(cache.HasGpuDirtyPages(address + Page, Page));
        });
        harness.Shutdown();
    }

    // A later writer that does not mark its pages makes the provisional bytes GPU data.
    [Fact]
    public void AnUnmarkedWriterConfirmsProvisionalBytes()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Worker.Run(() =>
        {
            _ = cache.ObtainBuffer(address, 0x8000, isWritten: true, marksWrittenPages: true);
            _ = cache.ObtainBuffer(address + Page, Page, isWritten: true);
            ScanAfterBindings(harness);
            Assert.False(cache.HasGpuDirtyPages(address, Page));
            Assert.True(cache.HasGpuDirtyPages(address + Page, Page));
        });
        harness.Shutdown();
    }

    // A scan recorded at the binding's own tick may precede its dispatch: the bytes wait for a scan at a later tick.
    [Fact]
    public void AScanAtTheBindingTickLeavesItsBytesGpuWritten()
    {
        if (_vulkan is null || !GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        var cache = harness.Cache;
        var address = harness.MapBacked(0x20000, ReadWrite);
        harness.Worker.Run(() =>
        {
            _ = cache.ObtainBuffer(address, 0x8000, isWritten: true, marksWrittenPages: true);
            harness.Scheduler.Finish();
            _ = cache.ObtainBuffer(address, 0x8000, isWritten: true, marksWrittenPages: true);
            cache.ProcessFaultBuffer();
            harness.Scheduler.Finish();
            Assert.True(cache.HasGpuDirtyPages(address, 0x8000));
            cache.ProcessPendingFaultBuffer();
            harness.Scheduler.Finish();
            Assert.False(cache.HasGpuDirtyPages(address, 0x8000));
        });
        harness.Shutdown();
    }
}
