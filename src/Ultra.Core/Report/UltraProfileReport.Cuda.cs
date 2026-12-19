// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace Ultra.Core.Report;

public sealed partial class UltraProfileReport
{
    private sealed partial class Tally
    {
        public int CudaStreams;
        public readonly Dictionary<string, (long Nanoseconds, long Launches)> CudaKernels = new(StringComparer.Ordinal);

        public void AddCudaStream(string name, string[] strings, GcMarkers? markers)
        {
            Threads++;
            if (threadFilter is not null && !name.Contains(threadFilter, StringComparison.OrdinalIgnoreCase)) return;
            CudaStreams++;
            if (markers?.Name is null || markers.Start is null || markers.End is null) return;

            var count = Math.Min(Math.Min(markers.NameCount, markers.Data.Count), Math.Min(markers.StartCount, markers.EndCount));
            for (var i = 0; i < count; i++)
            {
                if (markers.Data[i]?.Kind != GcMarkerKind.CudaKernel) continue;
                var nameIndex = markers.Name[i];
                var start = markers.Start[i];
                var end = markers.End[i];
                if ((uint)nameIndex >= (uint)strings.Length || !double.IsFinite(start) || !double.IsFinite(end) || end < start) continue;
                if (Windowed && !window.Contains(start)) continue;

                var kernel = strings[nameIndex];
                var (nanoseconds, launches) = CudaKernels.GetValueOrDefault(kernel);
                CudaKernels[kernel] = (nanoseconds + (long)Math.Round((end - start) * 1_000_000), launches + 1);
            }
        }
    }

    private void PrintCudaKernels(Tally[] tallies, TextWriter o)
    {
        var rows = tallies.SelectMany(t => t.CudaKernels).GroupBy(p => p.Key, StringComparer.Ordinal)
            .Select(g => (Name: g.Key, Nanoseconds: g.Sum(p => p.Value.Nanoseconds), Launches: g.Sum(p => p.Value.Launches)))
            .OrderByDescending(k => k.Nanoseconds).ThenBy(k => k.Name, StringComparer.Ordinal).ToList();
        var total = rows.Sum(k => k.Nanoseconds);
        var launches = rows.Sum(k => k.Launches);
        void Line(FormattableString line) => o.WriteLine(FormattableString.Invariant(line));

        o.WriteLine();
        o.WriteLine(Compact ? "## CUDA kernels" : "CUDA kernels");
        Line($"total: {total / 1e6:0.######} ms summed kernel time, {Count(launches, "launch", "launches")}");
        o.WriteLine("kernel_ms pct launches kernel");
        foreach (var row in rows.Take(Top))
            Line($"{row.Nanoseconds / 1e6:0.######} {Pct(row.Nanoseconds, total)} {row.Launches} {row.Name}");
        if (Compact)
            Omitted(o, rows.Count - Top, "kernel", $"{rows.Skip(Top).Sum(k => k.Nanoseconds) / 1e6:0.######} ms");
    }
}
