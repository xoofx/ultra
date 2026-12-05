// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;

namespace Ultra.Core;

internal sealed class UltraCudaTrace(int processId)
{
    internal const string FileSuffix = ".cuda.jsonl";
    internal const string MarkerType = "CUDA";
    internal const string StreamTidPrefix = "cuda-";
    internal int ProcessId { get; } = processId;
    private readonly Dictionary<(int Device, int Context, int Stream), List<Activity>> _streams = new();
    private readonly record struct Activity(long Start, long End, string Name, long? CorrelationId, long? Bytes);

    internal static UltraCudaTrace Read(string file)
    {
        using var reader = File.OpenText(file);
        using var header = JsonDocument.Parse(reader.ReadLine() ?? throw new InvalidDataException($"Empty CUDA activity file: {file}"));
        if (header.RootElement.GetProperty("version").GetInt32() != 1)
            throw new InvalidDataException($"Unsupported CUDA activity file version: {file}");
        var trace = new UltraCudaTrace(header.RootElement.GetProperty("pid").GetInt32());
        while (reader.ReadLine() is { } line) trace.AddRow(line);
        return trace;
    }

    internal void AddRow(string line)
    {
        using var json = JsonDocument.Parse(line);
        var row = json.RootElement;
        Add(row[0].GetInt64(), row[1].GetInt64(), row[2].GetInt32(), row[3].GetInt32(), row[4].GetInt32(), row[5].GetString()!,
            row[6].ValueKind == JsonValueKind.Null ? null : row[6].GetInt64(), row[7].ValueKind == JsonValueKind.Null ? null : row[7].GetInt64());
    }

    internal void Add(long start, long end, int device, int context, int stream, string name, long? correlationId, long? bytes)
    {
        var key = (device, context, stream);
        if (!_streams.TryGetValue(key, out var events))
        {
            events = [];
            _streams.Add(key, events);
        }
        events.Add(new(start, end, name, correlationId, bytes));
    }

    internal void AddTracks(FirefoxProfiler.Profile profile, string processName, DateTime cpuTraceStart)
    {
        if (_streams.Count == 0) return;
        // CPU samples and markers are relative to the ETW or perf session. Subtract the epoch
        // in integer nanoseconds before converting to double to retain sub-microsecond intervals.
        var origin = UnixNanoseconds(cpuTraceStart);
        var categories = profile.Meta.Categories!;
        var category = categories.Count;
        categories.Add(new() { Name = "CUDA", Color = FirefoxProfiler.ProfileColor.Purple, Subcategories = ["Other"] });
        profile.Meta.MarkerSchema.Add(new()
        {
            Name = MarkerType,
            ChartLabel = "{marker.name}",
            TooltipLabel = "{marker.name}",
            TableLabel = "{marker.name}",
            Display = { FirefoxProfiler.MarkerDisplayLocation.TimelineOverview, FirefoxProfiler.MarkerDisplayLocation.MarkerChart, FirefoxProfiler.MarkerDisplayLocation.MarkerTable },
            Data =
            {
                new() { Key = "correlationId", Label = "CUDA correlation ID", Format = FirefoxProfiler.MarkerFormatType.Integer },
                new() { Key = "bytes", Label = "Transfer size", Format = FirefoxProfiler.MarkerFormatType.Bytes },
            },
        });

        foreach (var ((device, context, stream), events) in _streams.OrderBy(pair => pair.Key))
        {
            var index = profile.Threads.Count;
            var track = new FirefoxProfiler.Thread
            {
                Name = $"CUDA GPU {device} / context {context} / stream {stream}",
                Pid = $"{ProcessId}", Tid = $"{StreamTidPrefix}{ProcessId}-{device}-{context}-{stream}",
                ProcessName = processName, ProcessType = "default", ShowMarkersInTimeline = true,
            };
            track.Samples.TimeDeltas = [];
            track.Samples.WeightType = "samples";
            var names = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var activity in events)
            {
                if (!names.TryGetValue(activity.Name, out var nameIndex))
                {
                    nameIndex = track.StringArray.Count;
                    names.Add(activity.Name, nameIndex);
                    track.StringArray.Add(activity.Name);
                }
                var data = new Dictionary<string, object?>();
                if (activity.CorrelationId is { } id) data.Add("correlationId", id);
                if (activity.Bytes is { } bytes) data.Add("bytes", bytes);
                var markers = track.Markers;
                markers.StartTime.Add((activity.Start - origin) / 1_000_000.0);
                markers.EndTime.Add((activity.End - origin) / 1_000_000.0);
                markers.Phase.Add(FirefoxProfiler.MarkerPhase.Interval);
                markers.Category.Add(category);
                markers.Name.Add(nameIndex);
                markers.Data.Add(new() { Type = MarkerType, ExtensionData = data });
                markers.ThreadId.Add(index);
                markers.Length++;
            }
            profile.Threads.Add(track);
            profile.Meta.InitialVisibleThreads!.Add(index);
        }
    }

    internal static long UnixNanoseconds(DateTime time) => (time.ToUniversalTime().Ticks - DateTime.UnixEpoch.Ticks) * 100;
}
