// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;

namespace SharpEmu.Libs.Gpu.Buffers;

// A buffer binding whose program marks the pages its stores write (BindingLayout.UsesBufferWriteMarks) marks its whole range
// GPU-written when it is bound, as every written binding does, so a CPU access before its pages are known still waits for the
// dispatch and downloads. The bytes it marks that held no GPU data are provisional. A write scan recorded at a later tick lists
// every page the dispatch wrote (BdaFaultProcessor): the provisional bytes on no listed page, that no binding still waiting for
// its scan marked, return to the CPU without a download, as the GPU copy holds the bytes the binding uploaded. Any other GPU
// write over provisional bytes, and a listed page, makes them GPU data until they are downloaded.
public sealed unsafe partial class GuestBufferCache
{
    public static long ProvisionalBytesReturned;
    private readonly AvlSpanSet _provisionalWrites = new();
    private readonly Queue<ProvisionalWriter> _provisionalWriters = new();

    private readonly record struct ProvisionalWriter(ulong Tick, ulong Address, ulong Size);

    // Before the range is marked GPU-written: its bytes that hold GPU data of another writer stay GPU data.
    private void NoteProvisionalWrite(ulong address, ulong size)
    {
        var held = _gpuModifiedRanges.Overlaps(address, size) ? HeldGpuData(address, size) : null;
        _provisionalWrites.Add(address, size);
        if (held is not null)
        {
            foreach (var span in held)
            {
                _provisionalWrites.Remove(span.Address, span.Size);
            }
        }

        _provisionalWriters.Enqueue(new ProvisionalWriter(_scheduler.CurrentTick, address, size));
        _faults.RequestRefinementScan();
    }

    // The GPU-written bytes of the range that are not provisional.
    private List<GuestSpan> HeldGpuData(ulong address, ulong size)
    {
        var held = new List<GuestSpan>();
        foreach (var dirty in _gpuModifiedRanges.GetOverlappingRanges(address, size))
        {
            Subtract(dirty, _provisionalWrites, held);
        }

        return held;
    }

    private static void Subtract(GuestSpan span, AvlSpanSet set, List<GuestSpan> result)
    {
        var cursor = span.Address;
        var end = span.Address + span.Size;
        if (set.Overlaps(span.Address, span.Size))
        {
            foreach (var covered in set.GetOverlappingRanges(span.Address, span.Size))
            {
                if (covered.Address > cursor)
                {
                    result.Add(new GuestSpan(cursor, covered.Address - cursor));
                }

                cursor = covered.Address + covered.Size;
            }
        }

        if (cursor < end)
        {
            result.Add(new GuestSpan(cursor, end - cursor));
        }
    }

    // A GPU write that no scan refines, or a page a scan listed.
    internal void ConfirmProvisionalWrites(ulong address, ulong size)
    {
        if (!_provisionalWrites.IsEmpty && _provisionalWrites.Overlaps(address, size))
        {
            _provisionalWrites.Remove(address, size);
        }
    }

    // After a complete write scan recorded at scanTick was processed: its list covers every writer recorded at an earlier
    // tick. Returns whether writers still wait for a scan.
    internal bool RefineProvisionalWrites(ulong scanTick)
    {
        if (_provisionalWriters.Count == 0)
        {
            return false;
        }

        List<ProvisionalWriter>? listed = null;
        while (_provisionalWriters.TryPeek(out var writer) && writer.Tick < scanTick)
        {
            (listed ??= []).Add(_provisionalWriters.Dequeue());
        }

        if (listed is null)
        {
            return true;
        }

        AvlSpanSet? waiting = null;
        foreach (var writer in _provisionalWriters)
        {
            (waiting ??= new AvlSpanSet()).Add(writer.Address, writer.Size);
        }

        var returned = new List<GuestSpan>();
        foreach (var writer in listed)
        {
            if (!_provisionalWrites.Overlaps(writer.Address, writer.Size))
            {
                continue;
            }

            foreach (var provisional in _provisionalWrites.GetOverlappingRanges(writer.Address, writer.Size))
            {
                if (waiting is null)
                {
                    returned.Add(provisional);
                }
                else
                {
                    Subtract(provisional, waiting, returned);
                }
            }
        }

        foreach (var span in returned)
        {
            if (!_provisionalWrites.Overlaps(span.Address, span.Size))
            {
                continue;
            }

            _provisionalWrites.Remove(span.Address, span.Size);
            if (!_gpuModifiedRanges.Overlaps(span.Address, span.Size))
            {
                continue;
            }

            foreach (var dirty in _gpuModifiedRanges.GetOverlappingRanges(span.Address, span.Size))
            {
                using (WriteGpuModified())
                {
                    _gpuModifiedRanges.Remove(dirty.Address, dirty.Size);
                }

                ClearGpuDirtyPagesOfRemovedRange(dirty.Address, dirty.Size);
                Interlocked.Add(ref ProvisionalBytesReturned, (long)dirty.Size);
            }

            BumpGpuModifiedVersion();
        }

        return _provisionalWriters.Count != 0;
    }
}
