// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Gpu.Vulkan;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Vulkan;
using Silk.NET.Vulkan;
using Xunit;
using static SharpEmu.Libs.Tests.Gpu.Images.ImageCacheTestSupport;

namespace SharpEmu.Libs.Tests.Gpu.Buffers;

// Zero-copy device-address reads: guest memory imported as device memory, page-table entries pointing
// into it, and the sweep uploads the imports make unnecessary. Runs on its own device because the
// extension is enabled only when the feature is requested.
[Collection(SchedulingStateCollection.Name)]
public sealed class GuestBufferZeroCopyTests : IDisposable
{
    private const ulong Page = GuestBufferCache.CachingPageSize;

    private readonly HeadlessVulkan? _vulkan;

    public GuestBufferZeroCopyTests() => _vulkan = HeadlessVulkan.TryCreate();

    public void Dispose() => _vulkan?.Dispose();

    private bool Ready => _vulkan is { } vulkan && vulkan.DeviceInfo.ExternalHostMemorySupported;

    // The cache reads the flag at construction, so it stays set until the harness exists.
    private CacheHarness CreateHarness()
    {
        var restore = !HostMemoryImports.Requested;
        if (restore)
        {
            Environment.SetEnvironmentVariable("SHARPEMU_ZERO_COPY_READS", "1");
        }

        try
        {
            return new CacheHarness(_vulkan!);
        }
        finally
        {
            if (restore)
            {
                Environment.SetEnvironmentVariable("SHARPEMU_ZERO_COPY_READS", null);
            }
        }
    }

    [Fact]
    public void ZeroCopyReadsSkipTheSweepUploadAndKeepStoresInGuestMemory()
    {
        if (!Ready) return;
        using var harness = CreateHarness();
        harness.Cache.GpuMemory = harness.Gpu;
        var address = harness.MapBacked(2 * Page, ReadWrite);
        harness.Worker.Run(() =>
        {
            harness.Cache.CoverDeviceAddressWindows(address, 2 * Page);
            harness.Cache.PrepareBda([new GuestSpan(address, 2 * Page)]);
        });
        var owner = Assert.IsType<GpuBuffer>(harness.Cache.MarkContents(address, Page).Buffer);
        Assert.True(harness.Cache.IsRegionRegistered(address, Page));
        Assert.True(harness.Cache.ImportPointedForTest(address, 2 * Page),
            $"importPointed=[{harness.Cache.ImportPointedForTest(address, Page)},{harness.Cache.ImportPointedForTest(address + Page, Page)}]");

        // The page's entries point into the imported guest memory, so the BDA sweep uploads nothing:
        // the reader resolves through the import and CPU writes are already visible to it.
        var uploadsBefore = GuestBufferCache.BdaSweepUploads;
        var expected = Pattern(64, 9);
        harness.Write(address, expected);
        Assert.True(harness.Store.MarkCpuWrite(address, 64));
        harness.Worker.Run(() =>
        {
            harness.Cache.PrepareBda([new GuestSpan(address, 2 * Page)]);
            harness.Scheduler.Finish();
        });
        Assert.Equal(uploadsBefore, GuestBufferCache.BdaSweepUploads);

        // A store the page table routed into guest memory (its entry pointed into the import) leaves
        // the guest bytes as the newest: no page becomes GPU-dirty, so no download publishes them and
        // a CPU read sees the store without waiting for a scan.
        harness.Cache.NoteDeviceAddressWriter();
        harness.Worker.Run(() =>
        {
            harness.Cache.NoteDeviceAddressWrites(address + Page, sizeof(uint));
            harness.Scheduler.Finish();
        });
        Assert.False(harness.Cache.HasGpuDirtyBytes(address + Page, sizeof(uint)));

        // A copy-authoritative write (a binding store) retires the import entries at the next
        // preparation: a later device-address store to the page then lands in the copy, GPU-dirty.
        harness.Worker.Run(() =>
        {
            harness.Cache.NoteShaderWriteAfterSubmit(owner, address, sizeof(uint));
            harness.Cache.PrepareBda([new GuestSpan(address, 2 * Page)]);
            harness.Scheduler.Finish();
        });
        harness.Cache.NoteDeviceAddressWriter();
        harness.Worker.Run(() =>
        {
            harness.Cache.NoteDeviceAddressWrites(address, sizeof(uint));
            harness.Scheduler.Finish();
        });
        Assert.True(harness.Cache.HasGpuDirtyBytes(address, sizeof(uint)));

        harness.Shutdown();
    }

    [Fact]
    public void ABindingStoreRetiresImportEntriesAtTheNextPreparation()
    {
        if (!Ready) return;
        using var harness = CreateHarness();
        harness.Cache.GpuMemory = harness.Gpu;
        var address = harness.MapBacked(2 * Page, ReadWrite);
        harness.Worker.Run(() =>
        {
            harness.Cache.CoverDeviceAddressWindows(address, 2 * Page);
            harness.Cache.PrepareBda([new GuestSpan(address, 2 * Page)]);
        });
        _ = Assert.IsType<GpuBuffer>(harness.Cache.MarkContents(address, Page).Buffer);
        Assert.True(harness.Cache.ImportPointedForTest(address, Page));

        // Guest bytes the skipped sweep upload leaves out of the copy.
        harness.Write(address, Pattern(64, 21));
        Assert.True(harness.Store.MarkCpuWrite(address, 64));

        // A binding the program writes through makes its pages GPU-written: their entries must be
        // retired at the next preparation, after the copy has taken the guest bytes, or a download
        // would publish the copy's stale bytes over the guest.
        harness.Worker.Run(() =>
        {
            harness.Cache.ObtainBuffer(address, 64, isWritten: true);
            harness.Cache.PrepareBda([new GuestSpan(address, 2 * Page)]);
            harness.Scheduler.Finish();
        });
        Assert.False(harness.Cache.ImportPointedForTest(address, Page),
            $"importPointed=[{harness.Cache.ImportPointedForTest(address, Page)},{harness.Cache.ImportPointedForTest(address + Page, Page)}]");

        harness.Shutdown();
    }

    [Fact]
    public void AShaderStoreRepointsItsImportPointedPagesToTheCopy()
    {
        if (!Ready) return;
        using var harness = CreateHarness();
        harness.Cache.GpuMemory = harness.Gpu;
        var address = harness.MapBacked(2 * Page, ReadWrite);
        harness.Worker.Run(() =>
        {
            harness.Cache.CoverDeviceAddressWindows(address, 2 * Page);
            harness.Cache.PrepareBda([new GuestSpan(address, 2 * Page)]);
        });
        var owner = Assert.IsType<GpuBuffer>(harness.Cache.MarkContents(address, Page).Buffer);
        Assert.True(harness.Cache.ImportPointedForTest(address, Page));

        // A store through a copy-bound view makes its page copy-authoritative: its entry pointing into
        // the import is rewritten to the copy right away, so device-address reads see the store, as
        // they would without imports. Retiring instead would upload the guest bytes over the copy and
        // drop the store, and leaving the entry import-pointed would hide the store from every reader.
        harness.Worker.Run(() =>
        {
            harness.Cache.NoteShaderWriteAfterSubmit(owner, address, sizeof(uint));
            harness.Scheduler.Finish();
        });
        Assert.False(harness.Cache.ImportPointedForTest(address, Page),
            $"importPointed=[{harness.Cache.ImportPointedForTest(address, Page)},{harness.Cache.ImportPointedForTest(address + Page, Page)}]");
        Assert.True(harness.Cache.ImportPointedForTest(address + Page, Page),
            $"importPointed=[{harness.Cache.ImportPointedForTest(address, Page)},{harness.Cache.ImportPointedForTest(address + Page, Page)}]");

        // Copy-authoritative again, the page takes device-address stores into the copy, GPU-dirty.
        harness.Cache.NoteDeviceAddressWriter();
        harness.Worker.Run(() =>
        {
            harness.Cache.NoteDeviceAddressWrites(address, sizeof(uint));
            harness.Scheduler.Finish();
        });
        Assert.True(harness.Cache.HasGpuDirtyBytes(address, sizeof(uint)));

        harness.Shutdown();
    }

    [Fact]
    public void AReadBindingOverImportPointedPagesReadsTheGuestBytesInPlace()
    {
        if (!Ready) return;
        using var harness = CreateHarness();
        harness.Cache.GpuMemory = harness.Gpu;
        var address = harness.MapBacked(2 * Page, ReadWrite);
        harness.Worker.Run(() =>
        {
            harness.Cache.CoverDeviceAddressWindows(address, 2 * Page);
            harness.Cache.PrepareBda([new GuestSpan(address, 2 * Page)]);
        });
        _ = harness.Cache.MarkContents(address, Page);
        Assert.True(harness.Cache.ImportPointedForTest(address, Page));

        // The sweep leaves the import-pointed page alone: it uploads nothing for it.
        var first = Pattern(64, 3);
        harness.Write(address, first);
        Assert.True(harness.Store.MarkCpuWrite(address, 64));
        var uploadsBefore = GuestBufferCache.BdaSweepUploads;
        harness.Worker.Run(() =>
        {
            harness.Cache.PrepareBda([new GuestSpan(address, 2 * Page)]);
            harness.Scheduler.Finish();
        });
        Assert.Equal(uploadsBefore, GuestBufferCache.BdaSweepUploads);

        // A binding that takes the import reads the guest bytes, then later CPU writes, with no upload.
        var (view, offset) = harness.Worker.Run(() =>
            harness.Cache.ObtainBuffer(address, 64, isWritten: false, allowImportView: true));
        Assert.True(view.IsHostImport);
        Assert.Equal(first, harness.ReadBack(view, offset, 64));
        var second = Pattern(64, 41);
        harness.Write(address, second);
        Assert.True(harness.Store.MarkCpuWrite(address, 64));
        Assert.Equal(second, harness.ReadBack(view, offset, 64));

        // A binding that keeps the copy still receives those CPU writes: the sweep did not take their dirty bits.
        var (copy, copyOffset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 64, isWritten: false));
        Assert.False(copy.IsHostImport);
        Assert.Equal(second, harness.ReadBack(copy, copyOffset, 64));

        harness.Shutdown();
    }

    [Fact]
    public void ACopyReadAfterAnUnscannedDeviceAddressStoreSeesTheStore()
    {
        if (!Ready) return;
        using var harness = CreateHarness();
        harness.Cache.GpuMemory = harness.Gpu;
        var address = harness.MapBacked(2 * Page, ReadWrite);
        harness.Worker.Run(() =>
        {
            harness.Cache.CoverDeviceAddressWindows(address, 2 * Page);
            harness.Cache.PrepareBda([new GuestSpan(address, 2 * Page)]);
        });
        _ = harness.Cache.MarkContents(address, Page);
        Assert.True(harness.Cache.ImportPointedForTest(address, Page));

        // The copy holds the guest bytes of a CPU write.
        var first = Pattern(12, 5);
        harness.Write(address, first);
        Assert.True(harness.Store.MarkCpuWrite(address, 12));
        var (copy, offset) = harness.Worker.Run(() => harness.Cache.ObtainBuffer(address, 12, isWritten: false));
        Assert.False(copy.IsHostImport);
        Assert.Equal(first, harness.ReadBack(copy, offset, 12));

        // A device-address store through the import-pointed entry lands in the guest bytes when the GPU runs it, and
        // no write scan has listed it yet. A read recorded after it that keeps the copy (indirect arguments, a slice,
        // a texel view) must see the store, as it would if the entry pointed into the copy: guest bytes staged when
        // the read is recorded predate the store.
        var (import, importOffset) = harness.Worker.Run(() =>
            harness.Cache.ObtainBuffer(address, 12, isWritten: false, allowImportView: true));
        Assert.True(import.IsHostImport);
        const uint storedWord = 0xA1B2C3D4;
        var stored = new byte[12];
        for (var word = 0; word < 3; word++)
        {
            BitConverter.TryWriteBytes(stored.AsSpan(word * sizeof(uint)), storedWord);
        }

        var (reread, rereadOffset) = harness.Worker.Run(() =>
        {
            var command = harness.Scheduler.Current;
            command.EndRendering();
            harness.Vulkan.DeviceInfo.Vk.CmdFillBuffer(new CommandBuffer(command.TransferHandle), import.Handle, importOffset, 12, storedWord);
            harness.Cache.NoteDeviceAddressWriter();
            return harness.Cache.ObtainBuffer(address, 12, isWritten: false);
        });
        Assert.False(reread.IsHostImport);
        Assert.Equal(stored, harness.ReadBack(reread, rereadOffset, 12));

        // A later writer's store reaches the next read again.
        const uint laterWord = 0x0F1E2D3C;
        var later = new byte[12];
        for (var word = 0; word < 3; word++)
        {
            BitConverter.TryWriteBytes(later.AsSpan(word * sizeof(uint)), laterWord);
        }

        var (third, thirdOffset) = harness.Worker.Run(() =>
        {
            var command = harness.Scheduler.Current;
            command.EndRendering();
            harness.Vulkan.DeviceInfo.Vk.CmdFillBuffer(new CommandBuffer(command.TransferHandle), import.Handle, importOffset, 12, laterWord);
            harness.Cache.NoteDeviceAddressWriter();
            return harness.Cache.ObtainBuffer(address, 12, isWritten: false);
        });
        Assert.Equal(later, harness.ReadBack(third, thirdOffset, 12));

        harness.Shutdown();
    }

    [Fact]
    public void AReadBindingAcrossImportBlocksReadsTheGuestBytesInPlace()
    {
        if (!Ready) return;
        const ulong Block = 4UL << 20;
        using var harness = CreateHarness();
        harness.Cache.GpuMemory = harness.Gpu;
        var mapping = harness.MapBacked(3 * Block, ReadWrite);
        // A 4 MiB buffer that starts half a block before a block boundary, as a buffer not aligned to 4 MiB does.
        var address = ((mapping + Block - 1) & ~(Block - 1)) + Block / 2;
        harness.Worker.Run(() =>
        {
            harness.Cache.CoverDeviceAddressWindows(mapping, 3 * Block);
            harness.Cache.PrepareBda([new GuestSpan(address, Block)]);
        });
        _ = harness.Cache.MarkContents(address, Block);
        Assert.True(harness.Cache.ImportPointedForTest(address, Block));

        var expected = Pattern(64, 13);
        var tail = address + Block - 64;
        harness.Write(tail, expected);
        Assert.True(harness.Store.MarkCpuWrite(tail, 64));
        var (view, offset) = harness.Worker.Run(() =>
            harness.Cache.ObtainBuffer(address, Block, isWritten: false, allowImportView: true));
        Assert.True(view.IsHostImport);
        Assert.Equal(expected, harness.ReadBack(view, offset + Block - 64, 64));

        // A store a device-address writer makes through the block import is the guest bytes this binding reads.
        var (blockImport, blockOffset) = harness.Worker.Run(() =>
            harness.Cache.ObtainBuffer(tail, 64, isWritten: false, allowImportView: true));
        Assert.True(blockImport.IsHostImport);
        Assert.NotSame(view, blockImport);
        const uint storedWord = 0x5A6B7C8D;
        harness.Worker.Run(() =>
        {
            var command = harness.Scheduler.Current;
            command.EndRendering();
            harness.Vulkan.DeviceInfo.Vk.CmdFillBuffer(new CommandBuffer(command.TransferHandle), blockImport.Handle, blockOffset, 64, storedWord);
        });
        var stored = new byte[64];
        for (var word = 0; word < 16; word++)
        {
            BitConverter.TryWriteBytes(stored.AsSpan(word * sizeof(uint)), storedWord);
        }

        Assert.Equal(stored, harness.ReadBack(view, offset + Block - 64, 64));

        harness.Shutdown();
    }

    [Fact]
    public void ACpuReadWaitsForADeviceAddressStoreRecordedIntoTheImport()
    {
        if (!Ready) return;
        using var harness = CreateHarness();
        harness.Cache.GpuMemory = harness.Gpu;
        var address = harness.MapBacked(2 * Page, ReadWrite);
        harness.Worker.Run(() =>
        {
            harness.Cache.CoverDeviceAddressWindows(address, 2 * Page);
            harness.Cache.PrepareBda([new GuestSpan(address, 2 * Page)]);
        });
        _ = harness.Cache.MarkContents(address, Page);
        Assert.True(harness.Cache.ImportPointedForTest(address, Page));
        harness.Write(address, Pattern(12, 5));
        var (import, importOffset) = harness.Worker.Run(() =>
            harness.Cache.ObtainBuffer(address, 12, isWritten: false, allowImportView: true));
        Assert.True(import.IsHostImport);

        // A device-address writer recorded, not yet run: its store lands in the guest bytes only when the GPU runs it. A
        // CPU read that synchronizes with the command stream (a descriptor table, a pointer) must see the store, as the
        // download of a copy-pointed page would; the guest bytes alone predate it.
        const uint storedWord = 0x13572468;
        harness.Worker.Run(() =>
        {
            var command = harness.Scheduler.Current;
            command.EndRendering();
            harness.Vulkan.DeviceInfo.Vk.CmdFillBuffer(new CommandBuffer(command.TransferHandle), import.Handle, importOffset, 12, storedWord);
            harness.Cache.NoteDeviceAddressWriter();
        });
        Assert.True(harness.Cache.TrySynchronizeCpuRead(address, 12));
        var stored = new byte[12];
        for (var word = 0; word < 3; word++)
        {
            BitConverter.TryWriteBytes(stored.AsSpan(word * sizeof(uint)), storedWord);
        }

        Assert.Equal(stored, harness.ReadBacking(address, 12));

        harness.Shutdown();
    }

    private static byte[] Pattern(int length, int seed)
    {
        var bytes = new byte[length];
        for (var index = 0; index < length; index++)
        {
            bytes[index] = (byte)(seed + index * 7);
        }

        return bytes;
    }
}
