// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

// Phase 1 of the device-address memory architecture: a guest unmap is an explicit page-state transition. The pages
// that lost their mapping stop publishing their owner through the page table (an unmapped read faults instead of
// returning a retired mapping's bytes), and a remap of a surviving owner republishes its entries.
[Collection(SchedulingStateCollection.Name)]
public sealed class GuestBufferUnmapCoverageTests : IClassFixture<HeadlessVulkanFixture>
{
    private const ulong Page = GuestBufferCache.CachingPageSize;

    private readonly HeadlessVulkan? _vulkan;

    public GuestBufferUnmapCoverageTests(HeadlessVulkanFixture fixture) => _vulkan = fixture.Vulkan;

    [Fact]
    public void AnUnmappedPageStopsPublishingItsOwnerWhileItsNeighboursKeepPublishing()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.GpuMemory = harness.Gpu;
        var address = harness.MapBacked(3 * Page, ReadWrite);
        harness.Write(address, Pattern(64, 3));
        harness.Worker.Run(() =>
        {
            harness.Cache.CoverDeviceAddressWindows(address, 3 * Page);
            harness.Cache.PrepareBda([new GuestSpan(address, 3 * Page)]);
        });

        var owner = Assert.IsType<GpuBuffer>(harness.Cache.MarkContents(address, Page).Buffer);
        AssertPte(harness, address, 3, owner);

        harness.Gpu.Unregister(address + Page, Page);
        harness.Worker.Run(() => harness.Cache.PrepareBda([new GuestSpan(address, Page)]));

        AssertPte(harness, address, 1, owner);
        Assert.Equal(0UL, ReadPte(harness, address + Page));
        AssertPte(harness, address + 2 * Page, 1, owner);
        // The owner keeps its registration, so a remap reuses it instead of allocating a replacement.
        Assert.IsType<GpuBuffer>(harness.Cache.MarkContents(address + Page, Page).Buffer);
        harness.Shutdown();
    }

    [Fact]
    public void ARemappedRangeRepublishesTheRetiredEntriesAndUploadsItsNewContent()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.GpuMemory = harness.Gpu;
        var address = harness.MapBacked(2 * Page, ReadWrite);
        harness.Write(address, Pattern(64, 3));
        harness.Worker.Run(() =>
        {
            harness.Cache.CoverDeviceAddressWindows(address, 2 * Page);
            harness.Cache.PrepareBda([new GuestSpan(address, 2 * Page)]);
        });

        var owner = Assert.IsType<GpuBuffer>(harness.Cache.MarkContents(address, Page).Buffer);
        AssertPte(harness, address, 2, owner);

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
        Assert.Equal(expected, harness.ReadBack(owner, owner.Offset(address), 64));
        harness.Shutdown();
    }

    [Fact]
    public void ARetiredPageRegainsCoverageWhenTheFaultPathCoversItAgain()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        using var harness = new CacheHarness(_vulkan);
        harness.Cache.GpuMemory = harness.Gpu;
        var address = harness.MapBacked(2 * Page, ReadWrite);
        harness.Write(address, Pattern(64, 5));
        harness.Worker.Run(() =>
        {
            harness.Cache.CoverDeviceAddressWindows(address, 2 * Page);
            harness.Cache.PrepareBda([new GuestSpan(address, 2 * Page)]);
        });

        var owner = Assert.IsType<GpuBuffer>(harness.Cache.MarkContents(address, Page).Buffer);
        harness.Gpu.Unregister(address, 2 * Page);
        harness.Worker.Run(() => harness.Cache.PrepareBda([new GuestSpan(address, Page)]));
        Assert.Equal(0UL, ReadPte(harness, address));

        Assert.True(harness.Memory.TryUnmapBacked(address, 2 * Page));
        Assert.True(harness.Memory.TryMapBacked(address, 2 * Page, 0, ReadWrite, out _));
        harness.Gpu.Register(address, 2 * Page, ReadWrite);
        var expected = Pattern(64, 9);
        harness.Write(address, expected);
        // The fault path the shader's missed read reaches: the range resolves to its window, whose owner
        // survived the unmap, so only the republished entries make the page reachable again.
        harness.Worker.Run(() =>
        {
            var range = harness.Cache.DeviceAddressFaultRange(address, Page);
            _ = harness.Cache.FindBuffer(range.Address, range.Size);
            Assert.True(harness.Cache.RepublishRetiredCoverage(range.Address, range.Size));
            harness.Cache.PrepareBda([new GuestSpan(range.Address, range.Size)]);
        });

        AssertPte(harness, address, 2, owner);
        Assert.Equal(expected, harness.ReadBack(owner, owner.Offset(address), 64));
        harness.Shutdown();
    }

    [Fact]
    public void AnUnmapKeepsPublishingWhenTheRetirementSwitchIsOff()
    {
        if (!GatePrerequisites.Ready(_vulkan)) return;
        var previous = GuestBufferCache.RetireUnmappedCoverage;
        GuestBufferCache.RetireUnmappedCoverage = false;
        try
        {
            using var harness = new CacheHarness(_vulkan);
            harness.Cache.GpuMemory = harness.Gpu;
            var address = harness.MapBacked(2 * Page, ReadWrite);
            harness.Worker.Run(() =>
            {
                harness.Cache.CoverDeviceAddressWindows(address, 2 * Page);
                harness.Cache.PrepareBda([new GuestSpan(address, 2 * Page)]);
            });

            var owner = Assert.IsType<GpuBuffer>(harness.Cache.MarkContents(address, Page).Buffer);
            harness.Gpu.Unregister(address, 2 * Page);
            harness.Worker.Run(() => harness.Cache.PrepareBda([new GuestSpan(address, Page)]));
            AssertPte(harness, address, 2, owner);
            harness.Shutdown();
        }
        finally
        {
            GuestBufferCache.RetireUnmappedCoverage = previous;
        }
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
