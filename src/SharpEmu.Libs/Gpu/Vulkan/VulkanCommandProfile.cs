// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Vulkan;

internal sealed unsafe class VulkanCommandProfile : IDisposable
{
    internal const int QueryCapacity = 8192;
    // A worker segment records a slice of a pass, so a smaller pool covers it.
    internal const int WorkerQueryCapacity = 1024;
    private const int KeyCapacity = 4096;
    private const int ReportedKeys = 20;
    // Without per-command markers a buffer holds only its begin and tail timestamps, so every buffer can be profiled.
    private const int BufferCapacity = 16384;
    // Workers record and the render thread submits and collects concurrently.
    private readonly object _gate = new();
    private readonly double[] _kindMilliseconds = new double[Enum.GetValues<IntervalKind>().Length];
    private readonly Vk _vulkan;
    private readonly Device _device;
    private readonly float _timestampPeriod;
    private readonly uint _timestampBits;
    private readonly Dictionary<nint, BufferQueries> _buffers = new();
    private readonly Dictionary<IntervalKey, IntervalTotal> _totals = new();
    private readonly Action<string> _write;
    private long _reportStart = Stopwatch.GetTimestamp();
    private ulong _skippedMarkers;
    private ulong _unavailableBuffers;
    internal bool PerCommandMarkers { get; set; } = Environment.GetEnvironmentVariable("SHARPEMU_PROFILE_GPU_DRAWS") == "1";
    private readonly List<(ulong Start, ulong End)> _spans = new();
    private readonly ulong[] _values = new ulong[QueryCapacity * 2];
    private Marker _heaviestMarker;
    private double _heaviestMilliseconds;

    internal enum IntervalKind { Preparation, Draw, DrawIndexed, Dispatch, Tail, Overflow, MeshDraw, DispatchIndirect }
    private readonly record struct IntervalKey(IntervalKind Kind, ulong Pipeline);
    internal readonly record struct MeshDrawState(uint Width, uint Height, float ViewportWidth, float ViewportHeight,
        uint ScissorWidth, uint ScissorHeight, bool DepthTest, bool DepthWrite);
    private readonly record struct Marker(IntervalKey Key, uint First, uint Second, uint Third, MeshDrawState MeshState);
    private sealed class IntervalTotal
    {
        public ulong Count;
        public double Milliseconds;
        public double MaximumMilliseconds;
        public Marker MaximumMarker;
        public double MeshGroups;
    }

    private sealed class BufferQueries(QueryPool pool, int capacity)
    {
        public readonly QueryPool Pool = pool;
        public readonly int Capacity = capacity;
        public readonly Marker[] Markers = new Marker[capacity];
        public int Count;
        public bool Submitted;
    }

    public VulkanCommandProfile(Vk vulkan, PhysicalDevice physical, Device device, uint queueFamily, Action<string>? write = null)
    {
        _vulkan = vulkan;
        _device = device;
        _write = write ?? Console.Error.WriteLine;
        vulkan.GetPhysicalDeviceProperties(physical, out var properties);
        _timestampPeriod = properties.Limits.TimestampPeriod;
        uint familyCount = 0;
        vulkan.GetPhysicalDeviceQueueFamilyProperties(physical, &familyCount, null);
        var families = new QueueFamilyProperties[familyCount];
        fixed (QueueFamilyProperties* pointer = families)
            vulkan.GetPhysicalDeviceQueueFamilyProperties(physical, &familyCount, pointer);
        _timestampBits = families[queueFamily].TimestampValidBits;
        _write($"[PERF][GPU_INTERVAL] timestamp_bits={_timestampBits} timestamp_period_ns={_timestampPeriod} queries_per_buffer={QueryCapacity} max_buffers={BufferCapacity}");
    }

    internal ulong CollectedIntervals { get; private set; }
    internal int ProfiledBufferCount => _buffers.Count;
    internal bool Supported => _timestampBits > 0 && _timestampPeriod > 0;

    public void BeginBuffer(CommandBuffer command, int capacity = QueryCapacity)
    {
        if (!Supported)
            return;
        if (!PerCommandMarkers)
            capacity = 2;
        lock (_gate)
        {
            if (!_buffers.TryGetValue(command.Handle, out var queries))
            {
                if (_buffers.Count == BufferCapacity)
                    return;
                var createInfo = new QueryPoolCreateInfo
                {
                    SType = StructureType.QueryPoolCreateInfo,
                    QueryType = QueryType.Timestamp,
                    QueryCount = (uint)capacity,
                };
                var result = _vulkan.CreateQueryPool(_device, &createInfo, null, out var pool);
                if (result != Result.Success)
                {
                    _write($"[PERF][GPU_INTERVAL] query_pool_failed={result}");
                    return;
                }
                queries = new BufferQueries(pool, capacity);
                _buffers.Add(command.Handle, queries);
            }

            // The command ring reuses a buffer only after its submission completes.
            Collect(queries);
            queries.Count = 1;
            queries.Submitted = false;
            _vulkan.CmdResetQueryPool(command, queries.Pool, 0, (uint)queries.Capacity);
            _vulkan.CmdWriteTimestamp2(command, PipelineStageFlags2.TopOfPipeBit, queries.Pool, 0);
        }
    }

    // A buffer is freed only once its submission completed, so its results are collected before the pool goes.
    public void ReleaseBuffer(nint command)
    {
        lock (_gate)
        {
            if (!_buffers.Remove(command, out var queries))
                return;
            Collect(queries);
            _vulkan.DestroyQueryPool(_device, queries.Pool, null);
        }
    }

    public void WriteMarker(CommandBuffer command, IntervalKind kind, ulong pipeline = 0, uint first = 0, uint second = 0, uint third = 0, MeshDrawState meshState = default)
    {
        if (!PerCommandMarkers && kind != IntervalKind.Tail)
        {
            return;
        }

        lock (_gate)
        {
            if (!_buffers.TryGetValue(command.Handle, out var queries))
            {
                _skippedMarkers++;
                return;
            }
            if (queries.Count >= queries.Capacity - (kind == IntervalKind.Tail ? 0 : 1))
            {
                _skippedMarkers++;
                return;
            }

            var index = queries.Count++;
            queries.Markers[index] = new Marker(new IntervalKey(kind, pipeline), first, second, third, meshState);
            // Completion intervals do not isolate shader stages or eliminate overlap with later work.
            _vulkan.CmdWriteTimestamp2(command, PipelineStageFlags2.BottomOfPipeBit, queries.Pool, (uint)index);
        }
    }

    public void MarkSubmitted(nint command)
    {
        lock (_gate)
        {
            if (_buffers.TryGetValue(command, out var queries))
                queries.Submitted = true;
        }
    }

    internal static ulong ElapsedTicks(ulong start, ulong end, uint validBits) =>
        unchecked(end - start) & (validBits == 64 ? ulong.MaxValue : (1UL << (int)validBits) - 1);

    private void Collect(BufferQueries queries)
    {
        if (!queries.Submitted)
            return;
        queries.Submitted = false;
        var values = _values;
        fixed (ulong* pointer = values)
        {
            var result = _vulkan.GetQueryPoolResults(_device, queries.Pool, 0, (uint)queries.Count,
                (nuint)(queries.Count * 2 * sizeof(ulong)), pointer, 2 * sizeof(ulong),
                QueryResultFlags.Result64Bit | QueryResultFlags.ResultWithAvailabilityBit);
            if (result != Result.Success)
            {
                _unavailableBuffers++;
                return;
            }
        }

        var last = queries.Count - 1;
        if (last > 0 && values[1] != 0 && values[last * 2 + 1] != 0)
        {
            _spans.Add((values[0], values[last * 2]));
        }

        for (var index = 1; index < queries.Count; index++)
        {
            if (values[index * 2 + 1] == 0 || values[(index - 1) * 2 + 1] == 0)
                continue;
            var marker = queries.Markers[index];
            var key = marker.Key;
            if (!_totals.ContainsKey(key) && _totals.Count >= KeyCapacity)
                key = new IntervalKey(IntervalKind.Overflow, 0);
            if (!_totals.TryGetValue(key, out var total))
                _totals.Add(key, total = new IntervalTotal());
            var milliseconds = ElapsedTicks(values[(index - 1) * 2], values[index * 2], _timestampBits) * (double)_timestampPeriod / 1_000_000;
            total.Count++;
            total.Milliseconds += milliseconds;
            _kindMilliseconds[(int)marker.Key.Kind] += milliseconds;
            if (marker.Key.Kind == IntervalKind.MeshDraw)
                total.MeshGroups += (double)marker.First * marker.Second * marker.Third;
            if (milliseconds >= _heaviestMilliseconds)
            {
                _heaviestMilliseconds = milliseconds;
                _heaviestMarker = marker;
            }
            if (milliseconds >= total.MaximumMilliseconds)
            {
                total.MaximumMilliseconds = milliseconds;
                total.MaximumMarker = marker;
            }
            CollectedIntervals++;
        }
        if (Stopwatch.GetElapsedTime(_reportStart).TotalSeconds >= 5)
            Report();
    }

    internal static (ulong Busy, ulong Longest) MergeSpans(List<(ulong Start, ulong End)> spans)
    {
        spans.Sort(static (left, right) => left.Start.CompareTo(right.Start));
        ulong busy = 0;
        ulong longest = 0;
        ulong runStart = 0;
        ulong runEnd = 0;
        var open = false;
        foreach (var (start, end) in spans)
        {
            if (end < start)
            {
                continue;
            }

            longest = Math.Max(longest, end - start);
            if (open && start <= runEnd)
            {
                runEnd = Math.Max(runEnd, end);
                continue;
            }

            if (open)
            {
                busy += runEnd - runStart;
            }

            runStart = start;
            runEnd = end;
            open = true;
        }

        if (open)
        {
            busy += runEnd - runStart;
        }

        return (busy, longest);
    }

    private void Report()
    {
        var windowSeconds = Stopwatch.GetElapsedTime(_reportStart).TotalSeconds;
        if (_spans.Count != 0 && windowSeconds > 0)
        {
            var (busy, longest) = MergeSpans(_spans);
            var busyMilliseconds = busy * (double)_timestampPeriod / 1_000_000;
            _write(FormattableString.Invariant(
                $"[PERF][GPU_BUSY] window_s={windowSeconds:F1} submissions={_spans.Count} busy_ms={busyMilliseconds:F1} busy_pct={busyMilliseconds / (windowSeconds * 10):F1} longest_submission_ms={longest * (double)_timestampPeriod / 1_000_000:F2} per_draw_markers={PerCommandMarkers} profiled_buffers={_buffers.Count}"));
        }

        _spans.Clear();
        if (_totals.Count != 0 || _skippedMarkers != 0 || _unavailableBuffers != 0)
        {
            _write($"[PERF][GPU_INTERVAL] completed_ms={_totals.Values.Sum(total => total.Milliseconds):F3} intervals={_totals.Values.Sum(total => (long)total.Count)} skipped_markers={_skippedMarkers} unavailable_buffers={_unavailableBuffers}");
            var kinds = new System.Text.StringBuilder("[PERF][GPU_INTERVAL] by_kind");
            foreach (var kind in Enum.GetValues<IntervalKind>())
                kinds.Append(FormattableString.Invariant($" {kind}={_kindMilliseconds[(int)kind]:F1}"));
            kinds.Append(FormattableString.Invariant($" profiled_buffers={_buffers.Count}"));
            _write(kinds.ToString());
            _write($"[PERF][GPU_INTERVAL] heaviest kind={_heaviestMarker.Key.Kind} pipeline={_heaviestMarker.Key.Pipeline} ms={_heaviestMilliseconds:F3} args={_heaviestMarker.First},{_heaviestMarker.Second},{_heaviestMarker.Third} keys={_totals.Count}");
            foreach (var (key, total) in _totals.OrderByDescending(pair => pair.Value.Milliseconds).Take(ReportedKeys))
            {
                _write($"[PERF][GPU_INTERVAL] kind={key.Kind} pipeline={key.Pipeline} count={total.Count} total_ms={total.Milliseconds:F3} avg_ms={total.Milliseconds / total.Count:F3} max_ms={total.MaximumMilliseconds:F3} max_args={total.MaximumMarker.First},{total.MaximumMarker.Second},{total.MaximumMarker.Third} mesh_groups={total.MeshGroups:F0}");
                if (key.Kind == IntervalKind.MeshDraw)
                {
                    var state = total.MaximumMarker.MeshState;
                    _write($"[PERF][GPU_MESH_MAX] pipeline={key.Pipeline} target={state.Width}x{state.Height} " +
                        $"viewport={state.ViewportWidth}x{state.ViewportHeight} scissor={state.ScissorWidth}x{state.ScissorHeight} " +
                        $"depth_test={state.DepthTest} depth_write={state.DepthWrite}");
                }
            }
        }
        _totals.Clear();
        Array.Clear(_kindMilliseconds);
        _heaviestMarker = default;
        _heaviestMilliseconds = 0;
        _skippedMarkers = 0;
        _unavailableBuffers = 0;
        _reportStart = Stopwatch.GetTimestamp();
    }

    public void Dispose()
    {
        // The scheduler drains submissions before it releases device resources.
        lock (_gate)
        {
            foreach (var queries in _buffers.Values)
            {
                Collect(queries);
                _vulkan.DestroyQueryPool(_device, queries.Pool, null);
            }
            _buffers.Clear();
            Report();
        }
    }
}
