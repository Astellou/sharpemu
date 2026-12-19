// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

// Phase 2 of the device-address memory architecture: an indirect device write is a generic memory access. Its bytes sit
// in the buffer backing its page from the moment the store executes, so a CPU read of the range publishes them even when
// the newest write scan has not listed the page yet, and an unmap retires the owner instead of resurrecting its bytes.
[Collection(SchedulingStateCollection.Name)]
public sealed class GuestBufferDevicePublicationTests : IClassFixture<HeadlessVulkanFixture>
{
    private const ulong Page = GuestBufferCache.CachingPageSize;

    private readonly HeadlessVulkan? _vulkan;

    public GuestBufferDevicePublicationTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    [Fact]
    public void ACpuReadPublishesADeviceStoreTheWriteScanHasNotListedYet()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.GpuMemory = harness.Gpu;
        var address = harness.MapBacked(2 * Page, ReadWrite);
        harness.Worker.Run(() =>
        {
            harness.Cache.CoverDeviceAddressWindows(address, 2 * Page);
            harness.Cache.PrepareBda([new GuestSpan(address, 2 * Page)]);
        });
        var owner = Assert.IsType<GpuBuffer>(harness.Cache.MarkContents(address, Page).Buffer);

        // The shader stored through the page table and the scan has not run: the bytes sit in the owner, unlisted.
        harness.Cache.NoteDeviceAddressWriter();
        const uint stored = 0xCAFE_F00Du;
        harness.Worker.Run(() =>
        {
            owner.Fill(owner.Offset(address), sizeof(uint), stored);
            harness.Scheduler.Finish();
        });
        Assert.False(harness.Cache.HasGpuDirtyBytes(address, sizeof(uint)));

        Assert.True(harness.Cache.DownloadToCpu(address, 2 * Page));

        Assert.Equal(stored, BitConverter.ToUInt32(harness.Read(address, sizeof(uint)), 0));
        harness.Shutdown();
    }

    [Fact]
    public void ACpuWriteReachesADeviceAddressReaderThroughThePageTable()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.GpuMemory = harness.Gpu;
        var address = harness.MapBacked(2 * Page, ReadWrite);
        harness.Worker.Run(() =>
        {
            harness.Cache.CoverDeviceAddressWindows(address, 2 * Page);
            harness.Cache.PrepareBda([new GuestSpan(address, 2 * Page)]);
        });
        var owner = Assert.IsType<GpuBuffer>(harness.Cache.MarkContents(address, Page).Buffer);

        // A device-address program is bound: its reads resolve through the entries the preparation published.
        harness.Cache.NoteDeviceAddressWriter();
        var expected = Pattern(64, 9);
        harness.Write(address, expected);
        Assert.True(harness.Store.MarkCpuWrite(address, 64));
        harness.Worker.Run(() =>
        {
            harness.Cache.PrepareBda([new GuestSpan(address, 2 * Page)]);
            harness.Scheduler.Finish();
        });

        AssertPte(harness, address, 2, owner);
        Assert.Equal(expected, harness.ReadBack(owner, owner.Offset(address), 64));
        harness.Shutdown();
    }

    [Fact]
    public void AReportedDeviceStoreIntoAnImagesPageReachesTheImage()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.GpuMemory = harness.Gpu;
        var address = harness.MapBacked(0x10000, ReadWrite);
        harness.Write(address, Pattern(0x10, 0x01));
        var request = Color32(address, 4);
        var imageIdentifier = harness.Acquire(ref request);
        harness.Worker.Run(() =>
        {
            harness.Cache.CoverDeviceAddressWindows(address, Page);
            harness.Cache.PrepareBda([new GuestSpan(address, Page)]);
        });
        var owner = Assert.IsType<GpuBuffer>(harness.Cache.MarkContents(address, Page).Buffer);

        // The store lands unlisted, then the write scan reports the page: the image reads the bytes again.
        harness.Cache.NoteDeviceAddressWriter();
        harness.Worker.Run(() =>
        {
            owner.Fill(owner.Offset(address), 0x10, 0x33333333);
            harness.Scheduler.Finish();
            harness.Cache.NoteDeviceAddressWrites(address, Page);
        });
        Assert.True(harness.Image(imageIdentifier).IsBufferModified);

        Assert.Equal(imageIdentifier, harness.Acquire(ref request));
        Assert.False(harness.Image(imageIdentifier).IsBufferModified);
        Assert.Equal(Bytes(0x33333333u, 0x33333333u, 0x33333333u, 0x33333333u), harness.ReadImageBytes(harness.Image(imageIdentifier)));
        harness.Shutdown();
    }

    [Fact]
    public void AnUnlistedDeviceStoreDoesNotSurviveTheOwnersUnmap()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.GpuMemory = harness.Gpu;
        var address = harness.MapBacked(2 * Page, ReadWrite);
        harness.Worker.Run(() =>
        {
            harness.Cache.CoverDeviceAddressWindows(address, 2 * Page);
            harness.Cache.PrepareBda([new GuestSpan(address, 2 * Page)]);
        });
        var owner = Assert.IsType<GpuBuffer>(harness.Cache.MarkContents(address, Page).Buffer);

        // The store lands unlisted, then the guest unmaps the range: the entries retire and the owner keeps nothing.
        harness.Cache.NoteDeviceAddressWriter();
        harness.Worker.Run(() =>
        {
            owner.Fill(owner.Offset(address), sizeof(uint), 0xCAFE_F00Du);
            harness.Scheduler.Finish();
        });
        harness.Gpu.Unregister(address, 2 * Page);
        harness.Worker.Run(() => harness.Cache.PrepareBda([new GuestSpan(address, Page)]));
        Assert.Equal(0UL, ReadPte(harness, address));

        Assert.True(harness.Memory.TryUnmapBacked(address, 2 * Page));
        Assert.True(harness.Memory.TryMapBacked(address, 2 * Page, 0, ReadWrite, out _));
        harness.Gpu.Register(address, 2 * Page, ReadWrite);
        var expected = Pattern(64, 8);
        harness.Write(address, expected);
        harness.Worker.Run(() =>
        {
            harness.Cache.CoverDeviceAddressWindows(address, 2 * Page);
            harness.Cache.PrepareBda([new GuestSpan(address, 2 * Page)]);
        });

        AssertPte(harness, address, 2, owner);
        Assert.Equal(expected, harness.Read(address, 64));
        Assert.Equal(expected, harness.ReadBack(owner, owner.Offset(address), 64));
        harness.Shutdown();
    }

    private static ulong ReadPte(CacheHarness harness, ulong address) =>
        BitConverter.ToUInt64(harness.ReadBack(harness.Cache.BdaPageTableBuffer,
            (address >> GuestBufferCache.CachingPageBits) * sizeof(ulong), sizeof(ulong)), 0);

    private static void AssertPte(CacheHarness harness, ulong address, ulong pages, GpuBuffer owner)
    {
        for (var page = 0UL; page < pages; page++)
        {
            var pageAddress = address + page * Page;
            Assert.Equal(owner.DeviceAddress + owner.Offset(pageAddress), ReadPte(harness, pageAddress));
        }
    }

    private static byte[] Pattern(int size, byte seed) =>
        Enumerable.Range(0, size).Select(index => (byte)(seed * 37 + index)).ToArray();
}
