// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Symbols;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Ultra.Core.Markers;

namespace Ultra.Core;

/// <summary>
/// Converts an ETW trace file to a Firefox profile.
/// </summary>
internal class UltraConverterToFirefoxEtw : UltraConverterToFirefox
{
    private const int MaxIncompleteStackDepthForRepair = 4;
    private const int MaxBrokenStackFragmentDepthForRepair = 16;
    private const int MinCommonPrefixDepthForRepair = 4;
    private const int MinCommonPrefixDepthAdvantageForRepair = 2;

    private readonly Dictionary<ModuleFileIndex, int> _mapModuleFileIndexToFirefox;
    private readonly HashSet<ModuleFileIndex> _setManagedModules;
    private readonly SymbolReader _symbolReader;
    private readonly UltraSymbolServerGuard? _symbolGuard;   // null: --symbol-timeout 0, TraceEvent's own waiting
    private readonly TraceLog _traceLog;
    private ModuleFileIndex _clrJitModuleIndex = ModuleFileIndex.Invalid;
    private ModuleFileIndex _coreClrModuleIndex = ModuleFileIndex.Invalid;
    private int _profileThreadIndex;
    private Dictionary<int, (string Name, int Interval)>? _counterSources;
    private readonly HashSet<int> _counterSourcesWithSamples = new();
    private UltraEtwCodeVersions _codeVersions = UltraEtwCodeVersions.Empty;   // of the process being converted
    private readonly ILookup<int, UltraEtwFastFilter.CodeVersion> _filteredCodeVersions;   // by process: the rundown's too (see UltraEtwFastFilter)

    public UltraConverterToFirefoxEtw(List<UltraProfilerTraceFile> traceFiles, UltraProfilerOptions options) : base(traceFiles, options)
    {
        _traceLog = TraceLog.OpenOrConvert(traceFiles[0].FileName);
        _filteredCodeVersions = UltraEtwFastFilter.ReadCodeVersions(traceFiles[0].FileName).ToLookup(x => x.ProcessId);

        ProfilerResult = CreateProfile();

        var symbolPath = options.GetCachedSymbolPath();
        var symbolPathText = symbolPath.ToString();

        // A symbol server that does not answer is skipped after its first timeout instead of being waited for module after module
        // (UltraSymbolServerGuard); the reader owns and disposes the handler
        if (options.SymbolServerTimeoutInSeconds > 0)
        {
            _symbolGuard = new UltraSymbolServerGuard(TimeSpan.FromSeconds(options.SymbolServerTimeoutInSeconds),
                serverOut: text => (Options.LogWarning ?? Options.LogProgress)?.Invoke($"Warning: symbol server {text}; it is skipped for the modules that follow"));
        }

        _symbolReader = new SymbolReader(TextWriter.Null, symbolPathText, _symbolGuard);
        _symbolReader.Options = SymbolReaderOptions.None;
        _symbolReader.SecurityCheck = (pdbPath) => true;

        _mapModuleFileIndexToFirefox = new();
        _setManagedModules = new();
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _symbolReader.Dispose();
        _traceLog.Dispose();
    }

    private protected override void ConvertImpl(List<int> processIds)
    {
        _profileThreadIndex = 0;

        // Profiled with hardware counters: the sources of the trace are read up front, so that a counter that gave no
        // sample at all can be reported (Windows lists sources that the CPU or the hypervisor does not count)
        if (Options.HardwareCounters.Count > 0)
        {
            _counterSources = ReadCounterSources([]);
        }

        foreach (var processId in processIds)
        {
            var process = _traceLog.Processes.LastProcessWithID(processId);

            ConvertProcess(process);
            if (TraceFiles[0].CudaTrace is { } cuda && cuda.ProcessId == processId)
            {
                cuda.AddTracks(ProfilerResult, process.Name, _traceLog.SessionStartTime);
                _profileThreadIndex = ProfilerResult.Threads.Count;
            }
        }

        if (_counterSources is not null)
        {
            foreach (var (sourceId, (name, _)) in _counterSources.OrderBy(x => x.Key))
            {
                if (!_counterSourcesWithSamples.Contains(sourceId))
                {
                    (Options.LogWarning ?? Options.LogProgress)?.Invoke($"Warning: the hardware counter {name} gave no samples in the profiled processes: this CPU or its hypervisor may not count it");
                }
            }
        }
    }

    /// <summary>
    /// Gets the name and the interval of a hardware counter source, read by <see cref="ReadCounterSources"/>.
    /// </summary>
    private (string Name, int Interval) GetCounterSource(int sourceId)
        => _counterSources is not null && _counterSources.TryGetValue(sourceId, out var source) ? source : ($"PMC{sourceId}", 1);

    /// <summary>
    /// Reads the hardware counter sources of the trace: the kernel logs a PerfInfo CollectionStart event with the interval of each
    /// source when the session starts, so only the first seconds of the trace are read. The names are the profile sources of this
    /// machine (the trace only has the ids); a source the machine does not list is named <c>PMC{id}</c>.
    /// </summary>
    private Dictionary<int, (string Name, int Interval)> ReadCounterSources(IEnumerable<int> sourceIds)
    {
        var intervals = new Dictionary<int, int>();
        double? firstTime = null;
        foreach (var evt in _traceLog.Events)
        {
            firstTime ??= evt.TimeStampRelativeMSec;
            if (evt.TimeStampRelativeMSec - firstTime.Value > 5000)
            {
                break;
            }
            if (evt is SampledProfileIntervalTraceData interval && interval.SampleSource != UltraEtwHardwareCounter.TimerSourceId)
            {
                intervals.TryAdd(interval.SampleSource, interval.NewInterval);
            }
        }

        var machineSources = UltraEtwHardwareCounter.GetSources();
        var result = new Dictionary<int, (string Name, int Interval)>();
        foreach (var sourceId in sourceIds.Union(intervals.Keys))
        {
            var machineSource = machineSources.FirstOrDefault(x => x.Id == sourceId);
            var name = machineSource.Name ?? $"PMC{sourceId}";
            if (!intervals.TryGetValue(sourceId, out var sourceInterval) || sourceInterval <= 0)
            {
                (Options.LogWarning ?? Options.LogProgress)?.Invoke($"Warning: no interval found in the trace for the hardware counter {name}, its samples count as 1 event each");
                sourceInterval = 1;
            }
            result[sourceId] = (name, sourceInterval);
        }
        return result;
    }

    /// <summary>
    /// Converts an ETW trace process to a Firefox profile.
    /// </summary>
    /// <param name="process">The process to convert.</param>
    private void ConvertProcess(TraceProcess process)
    {
        if (ProfilerResult.Meta.Product == string.Empty)
        {
            ProfilerResult.Meta.Product = process.Name;
        }

        var processStartTime = new DateTimeOffset(process.StartTime.ToUniversalTime()).ToUnixTimeMilliseconds();
        var processEndTime = new DateTimeOffset(process.EndTime.ToUniversalTime()).ToUnixTimeMilliseconds();
        if (processStartTime < ProfilerResult.Meta.StartTime)
        {
            ProfilerResult.Meta.StartTime = processStartTime;
        }
        if (processEndTime > ProfilerResult.Meta.EndTime)
        {
            ProfilerResult.Meta.EndTime = processEndTime;
        }

        var profilingStartTime = process.StartTimeRelativeMsec;
        if (profilingStartTime < ProfilerResult.Meta.ProfilingStartTime)
        {
            ProfilerResult.Meta.ProfilingStartTime = profilingStartTime;
        }
        var profilingEndTime = process.EndTimeRelativeMsec;
        if (profilingEndTime > ProfilerResult.Meta.ProfilingEndTime)
        {
            ProfilerResult.Meta.ProfilingEndTime = profilingEndTime;
        }

        LoadModules(process);

        // Sort threads by CPU time
        var threads = process.Threads.ToList();
        threads.Sort((a, b) => b.CPUMSec.CompareTo(a.CPUMSec));

        double maxCpuTime = threads.Count > 0 ? threads[0].CPUMSec : 0;
        int threadIndexWithMaxCpuTime = threads.Count > 0 ? _profileThreadIndex : -1;

        var processName = $"{process.Name} ({process.ProcessID})";

        var threadConverters = new ThreadConverter[threads.Count];
        var mapThreadIndexToConverter = new Dictionary<ThreadIndex, ThreadConverter>(threads.Count);
        var gcStartEventsByCount = new Dictionary<int, (double, GCEvent)>();
        for (var threadIndex = 0; threadIndex < threads.Count; threadIndex++)
        {
            var threadConverter = new ThreadConverter(this, threads[threadIndex], threadIndex, _profileThreadIndex + threadIndex, gcStartEventsByCount);
            threadConverters[threadIndex] = threadConverter;
            mapThreadIndexToConverter.Add(threads[threadIndex].ThreadIndex, threadConverter);
        }

        // A single pass over the events of the process, dispatched to the thread that owns each event.
        // (TraceThread.EventsInThread filters all the events of the process again for every thread.)
        // Thread IDs can be reused during a trace. TraceThread carries the timestamped
        // lifetime; ThreadID alone can merge unrelated lifetimes into one Firefox thread.
        // Thread names come from the events of this process only (a ThreadID of another process can be the same number).
        // A context switch belongs to the process of the thread switched in: the switch-outs of the threads of this process (to
        // another process, or to idle) are read from all the events of the process lifetime, for the CPU time of the threads.
        Options.LogProgress?.Invoke($"Reading Events for {threads.Count} Threads");
        var threadSetNames = new Dictionary<int, string>();
        var convertersByThreadId = threadConverters.ToLookup(x => x.ThreadId);
        // The code versions read by the fast filter, the rundown's included (TraceLog does not write the rundown to the ETLX)
        var codeVersions = _filteredCodeVersions[process.ProcessID].ToList();
        var readCodeVersionsFromEtlx = codeVersions.Count == 0;
        foreach (var evt in _traceLog.Events.FilterByTime(process.StartTimeRelativeMsec, process.EndTimeRelativeMsec))
        {
            if (evt.Opcode == (TraceEventOpcode) 0x24 && evt is CSwitchTraceData switchOut && switchOut.OldThreadID != evt.ThreadID && convertersByThreadId.Contains(switchOut.OldThreadID))
            {
                foreach (var oldThreadConverter in convertersByThreadId[switchOut.OldThreadID])
                {
                    oldThreadConverter.ReadSwitchOut(evt.TimeStampRelativeMSec);
                }
            }

            if (evt.ProcessID != process.ProcessID)
            {
                continue;
            }

            // The code versions of the methods (each tier, OSR, instrumented: a code block of its own) from their load and unload
            // events in the ETLX when there is no sidecar (e.g. --nofilter). The fast filter already kept these events along with
            // the rundown, so do not add them twice. The frames are converted after this pass.
            if (readCodeVersionsFromEtlx && evt is MethodLoadUnloadTraceDataBase methodCode && methodCode.MethodStartAddress != 0 && methodCode.MethodSize > 0)
            {
                codeVersions.Add(UltraEtwFastFilter.CodeVersionOf(methodCode));
            }

            if (evt is ThreadSetNameTraceData threadSetName)
            {
                if (!string.IsNullOrEmpty(threadSetName.ThreadName))
                {
                    threadSetNames[threadSetName.ThreadID] = threadSetName.ThreadName;
                }
                continue;
            }

            var thread = evt.Thread();
            if (thread is not null && mapThreadIndexToConverter.TryGetValue(thread.ThreadIndex, out var threadConverter))
            {
                threadConverter.ReadEvent(evt);
            }
        }

        // Hardware counter (--pmc) samples: the names and intervals of their sources, read once for the whole trace
        var counterSourceIds = threadConverters.SelectMany(x => x.CounterSourceIds).Distinct().ToList();
        _counterSourcesWithSamples.UnionWith(counterSourceIds);
        if (counterSourceIds.Count > 0 && (_counterSources is null || counterSourceIds.Any(x => !_counterSources.ContainsKey(x))))
        {
            _counterSources = ReadCounterSources(counterSourceIds.Union(_counterSources?.Keys ?? Enumerable.Empty<int>()));
        }

        _codeVersions = new UltraEtwCodeVersions(codeVersions, process.StartTimeRelativeMsec, process.EndTimeRelativeMsec);

        // Each thread has its own Firefox tables and only reads the TraceLog, so threads are converted in parallel
        Options.LogProgress?.Invoke($"Converting Events for {threads.Count} Threads");
        var threadNames = new string[threads.Count];
        for (var threadIndex = 0; threadIndex < threads.Count; threadIndex++)
        {
            var thread = threads[threadIndex];
            string threadBaseName;
            if (!threadSetNames.TryGetValue(thread.ThreadID, out var dynamicThreadName))
            {
                threadBaseName = thread.ThreadInfo is not null
                    ? $"{thread.ThreadInfo} ({thread.ThreadID})"
                    : $"Thread ({thread.ThreadID})";
            }
            else
            {
                threadBaseName = $"{dynamicThreadName} ({thread.ThreadID})";
            }
            threadNames[threadIndex] = $"{threadIndex} - {threadBaseName}";
        }

        var convertedThreadCount = 0;
        var progressLock = new object();
        Parallel.For(0, threads.Count, threadIndex =>
        {
            threadConverters[threadIndex].Convert(processName, threadNames[threadIndex]);

            var count = Interlocked.Increment(ref convertedThreadCount);
            lock (progressLock)
            {
                Options.LogStepProgress?.Invoke($"Converted Events [{count}/{threads.Count}] for Thread: {threadNames[threadIndex]}");
            }
        });

        // Add threads
        List<(double, GCHeapStatsEvent)> gcHeapStatsEvents = new();
        for (var threadIndex = 0; threadIndex < threads.Count; threadIndex++)
        {
            var thread = threads[threadIndex];
            var threadConverter = threadConverters[threadIndex];

            gcHeapStatsEvents.AddRange(threadConverter.GCHeapStatsEvents);

            ProfilerResult.Threads.Add(threadConverter.ProfileThread);

            // Make visible threads in the UI that consume a minimum amount of CPU time
            if (thread.CPUMSec > Options.MinimumCpuTimeBeforeThreadIsVisibleInMs)
            {
                ProfilerResult.Meta.InitialVisibleThreads!.Add(_profileThreadIndex);
            }

            // We will select by default the thread that has the maximum activity
            if (thread.CPUMSec > maxCpuTime)
            {
                maxCpuTime = thread.CPUMSec;
                threadIndexWithMaxCpuTime = _profileThreadIndex;
            }

            _profileThreadIndex++;
        }

        // The hardware counter tracks after all the threads, so the thread indices of the markers above stay right;
        // a track is visible when its thread is
        for (var threadIndex = 0; threadIndex < threads.Count; threadIndex++)
        {
            foreach (var counterThread in threadConverters[threadIndex].CounterThreads)
            {
                ProfilerResult.Threads.Add(counterThread);
                if (threads[threadIndex].CPUMSec > Options.MinimumCpuTimeBeforeThreadIsVisibleInMs)
                {
                    ProfilerResult.Meta.InitialVisibleThreads!.Add(_profileThreadIndex);
                }
                _profileThreadIndex++;
            }
        }

        // If we have GCHeapStatsEvents, we can create a Memory track
        if (gcHeapStatsEvents.Count > 0)
        {
            gcHeapStatsEvents.Sort((a, b) => a.Item1.CompareTo(b.Item1));

            var gcHeapStatsCounter = new FirefoxProfiler.Counter()
            {
                Name = "GCHeapStats",
                Category = "Memory", // Category must be Memory otherwise it won't be displayed
                Description = "GC Heap Stats",
                Color = FirefoxProfiler.ProfileColor.Orange, // Doesn't look like it is used
                Pid = $"{process.ProcessID}",
                MainThreadIndex = threadIndexWithMaxCpuTime,
            };

            //gcHeapStatsCounter.Samples.Number = new();
            gcHeapStatsCounter.Samples.Time = new();

            ProfilerResult.Counters ??= new();
            ProfilerResult.Counters.Add(gcHeapStatsCounter);

            long previousTotalHeapSize = 0;

            // Bug in Memory, they discard the first sample
            // and it is then not recording the first TotalHeapSize which is the initial value
            // So we force to create a dummy empty entry
            // https://github.com/firefox-devtools/profiler/blob/e9fe870f2a85b1c8771b1d671eb316bd1f5723ec/src/profile-logic/profile-data.js#L1732-L1753
            gcHeapStatsCounter.Samples.Time!.Add(0);
            gcHeapStatsCounter.Samples.Count.Add(0);
            gcHeapStatsCounter.Samples.Length++;
                
            foreach (var evt in gcHeapStatsEvents)
            {
                gcHeapStatsCounter.Samples.Time!.Add(evt.Item1);
                // The memory track is special and is assuming a delta
                var deltaMemory = evt.Item2.TotalHeapSize - previousTotalHeapSize;
                gcHeapStatsCounter.Samples.Count.Add(deltaMemory);
                gcHeapStatsCounter.Samples.Length++;
                previousTotalHeapSize = evt.Item2.TotalHeapSize;
            }
        }

        if (threads.Count > 0)
        {
            // Always make at least the first thread visible (that is taking most of the CPU time)
            if (!ProfilerResult.Meta.InitialVisibleThreads!.Contains(threadIndexWithMaxCpuTime))
            {
                ProfilerResult.Meta.InitialVisibleThreads.Add(threadIndexWithMaxCpuTime);
            }

            ProfilerResult.Meta.InitialSelectedThreads!.Add(threadIndexWithMaxCpuTime);
        }
    }

    // ETW stack walking can occasionally produce a very short user stack, or a short broken
    // native/kernel fragment, between two samples that share a deep caller prefix. Graft useful
    // partial stacks onto the surrounding common prefix, and discard fragments that only contain
    // an unresolved/kernel root, so Firefox Profiler does not render a single broken sample as a
    // full call-stack change.
    internal static int RepairIsolatedIncompleteStacks(FirefoxProfiler.Thread profileThread)
    {
        var samples = profileThread.Samples;
        var sampleStacks = samples.Stack;
        var sampleCount = Math.Min(samples.Length, sampleStacks.Count);
        if (sampleCount < 3)
        {
            return 0;
        }

        var stackTable = profileThread.StackTable;
        var originalStackTableLength = stackTable.Length;
        if (originalStackTableLength == 0)
        {
            return 0;
        }

        var originalSampleStacks = new int?[sampleCount];
        for (var i = 0; i < sampleCount; i++)
        {
            originalSampleStacks[i] = sampleStacks[i];
        }

        var stackDepths = new int[originalStackTableLength];
        Array.Fill(stackDepths, -1);

        Dictionary<StackEntryKey, int>? stackEntryMap = null;
        var repairedCount = 0;

        var sampleIndex = 1;
        while (sampleIndex < sampleCount - 1)
        {
            if (!IsIncompleteStackRepairCandidate(originalSampleStacks[sampleIndex], originalStackTableLength, stackDepths, profileThread))
            {
                sampleIndex++;
                continue;
            }

            var runStart = sampleIndex;
            do
            {
                sampleIndex++;
            }
            while (sampleIndex < sampleCount - 1 && IsIncompleteStackRepairCandidate(originalSampleStacks[sampleIndex], originalStackTableLength, stackDepths, profileThread));

            var runEnd = sampleIndex;
            if (runStart == 0 || runEnd >= sampleCount)
            {
                continue;
            }

            var leftStack = originalSampleStacks[runStart - 1];
            var rightStack = originalSampleStacks[runEnd];
            if (leftStack is null || rightStack is null)
            {
                continue;
            }

            if (IsIncompleteStackRepairCandidate(leftStack, originalStackTableLength, stackDepths, profileThread) ||
                IsIncompleteStackRepairCandidate(rightStack, originalStackTableLength, stackDepths, profileThread))
            {
                continue;
            }

            var commonPrefix = FindCommonPrefixStack(leftStack.Value, rightStack.Value, profileThread);
            if (commonPrefix.StackIndex < 0 || commonPrefix.Depth < MinCommonPrefixDepthForRepair)
            {
                continue;
            }

            var commonPrefixNodes = GetStackNodes(commonPrefix.StackIndex, profileThread);
            var canRepairRun = true;
            for (var i = runStart; i < runEnd; i++)
            {
                var stackIndex = originalSampleStacks[i]!.Value;
                var stackDepth = GetStackDepth(stackIndex, stackDepths, profileThread);
                if (stackDepth + MinCommonPrefixDepthAdvantageForRepair > commonPrefix.Depth)
                {
                    canRepairRun = false;
                    break;
                }

                if (IsStackPrefix(GetStackNodes(stackIndex, profileThread), commonPrefixNodes, profileThread))
                {
                    canRepairRun = false;
                    break;
                }
            }

            if (!canRepairRun)
            {
                continue;
            }

            for (var i = runStart; i < runEnd; i++)
            {
                var stackIndex = originalSampleStacks[i]!.Value;
                var incompleteStackNodes = GetStackNodes(stackIndex, profileThread);
                int repairedStackIndex;
                if (ShouldDiscardIncompleteStackFragment(incompleteStackNodes, profileThread))
                {
                    repairedStackIndex = commonPrefix.StackIndex;
                }
                else
                {
                    stackEntryMap ??= CreateStackEntryMap(profileThread);
                    repairedStackIndex = GraftIncompleteStack(stackIndex, commonPrefix.StackIndex, commonPrefixNodes, profileThread, stackEntryMap);
                }

                if (repairedStackIndex != stackIndex)
                {
                    sampleStacks[i] = repairedStackIndex;
                    repairedCount++;
                }
            }
        }

        return repairedCount;
    }

    private static bool IsIncompleteStackRepairCandidate(int? stackIndex, int originalStackTableLength, int[] stackDepths, FirefoxProfiler.Thread profileThread)
    {
        if (stackIndex is null || stackIndex.Value < 0 || stackIndex.Value >= originalStackTableLength)
        {
            return false;
        }

        var depth = GetStackDepth(stackIndex.Value, stackDepths, profileThread);
        if (depth <= 0)
        {
            return false;
        }

        if (depth <= MaxIncompleteStackDepthForRepair)
        {
            return true;
        }

        return depth <= MaxBrokenStackFragmentDepthForRepair &&
               ShouldDiscardIncompleteStackFragment(GetStackNodes(stackIndex.Value, profileThread), profileThread);
    }

    private static bool ShouldDiscardIncompleteStackFragment(List<int> stackNodes, FirefoxProfiler.Thread profileThread)
    {
        if (stackNodes.Count == 0)
        {
            return false;
        }

        foreach (var stackNode in stackNodes)
        {
            var category = GetStackNodeCategory(stackNode, profileThread);
            if (category is CategoryManaged or CategoryGc or CategoryJit or CategoryClr)
            {
                return false;
            }
        }

        var rootStackNode = stackNodes[0];
        var rootCategory = GetStackNodeCategory(rootStackNode, profileThread);
        return rootCategory == CategoryKernel || IsUnknownModuleAddressFrame(rootStackNode, profileThread);
    }

    private static int? GetStackNodeCategory(int stackIndex, FirefoxProfiler.Thread profileThread)
    {
        var stackTable = profileThread.StackTable;
        var category = stackTable.Category[stackIndex];
        if (category is not null)
        {
            return category;
        }

        return profileThread.FrameTable.Category[stackTable.Frame[stackIndex]];
    }

    private static bool IsUnknownModuleAddressFrame(int stackIndex, FirefoxProfiler.Thread profileThread)
    {
        var stackTable = profileThread.StackTable;
        var frameIndex = stackTable.Frame[stackIndex];
        var funcIndex = profileThread.FrameTable.Func[frameIndex];
        var stringIndex = profileThread.FuncTable.Name[funcIndex];
        var frameName = profileThread.StringArray[stringIndex];
        return frameName.StartsWith("!0x", StringComparison.OrdinalIgnoreCase);
    }

    private static int GetStackDepth(int stackIndex, int[] stackDepths, FirefoxProfiler.Thread profileThread)
    {
        if (stackDepths[stackIndex] >= 0)
        {
            return stackDepths[stackIndex];
        }

        var stackTable = profileThread.StackTable;
        var depth = 0;
        var currentStackIndex = stackIndex;
        while (currentStackIndex >= 0)
        {
            if (currentStackIndex < stackDepths.Length && stackDepths[currentStackIndex] >= 0)
            {
                depth += stackDepths[currentStackIndex];
                break;
            }

            depth++;
            currentStackIndex = stackTable.Prefix[currentStackIndex] ?? -1;
        }

        stackDepths[stackIndex] = depth;
        return depth;
    }

    private static StackPrefix FindCommonPrefixStack(int leftStackIndex, int rightStackIndex, FirefoxProfiler.Thread profileThread)
    {
        var leftStackNodes = GetStackNodes(leftStackIndex, profileThread);
        var rightStackNodes = GetStackNodes(rightStackIndex, profileThread);
        var commonDepth = 0;
        var commonStackIndex = -1;
        var count = Math.Min(leftStackNodes.Count, rightStackNodes.Count);
        for (var i = 0; i < count; i++)
        {
            if (!SameStackFrame(leftStackNodes[i], rightStackNodes[i], profileThread))
            {
                break;
            }

            commonDepth++;
            commonStackIndex = leftStackNodes[i];
        }

        return new StackPrefix(commonStackIndex, commonDepth);
    }

    private static int GraftIncompleteStack(int incompleteStackIndex, int prefixStackIndex, List<int> prefixStackNodes, FirefoxProfiler.Thread profileThread, Dictionary<StackEntryKey, int> stackEntryMap)
    {
        var incompleteStackNodes = GetStackNodes(incompleteStackIndex, profileThread);
        var overlap = FindPrefixOverlap(prefixStackNodes, incompleteStackNodes, profileThread);
        var currentPrefixStackIndex = prefixStackIndex;
        for (var i = overlap; i < incompleteStackNodes.Count; i++)
        {
            currentPrefixStackIndex = GetOrCreateStackEntry(incompleteStackNodes[i], currentPrefixStackIndex, profileThread, stackEntryMap);
        }

        return currentPrefixStackIndex;
    }

    private static int FindPrefixOverlap(List<int> prefixStackNodes, List<int> incompleteStackNodes, FirefoxProfiler.Thread profileThread)
    {
        var maximumOverlap = Math.Min(prefixStackNodes.Count, incompleteStackNodes.Count);
        for (var overlap = maximumOverlap; overlap > 0; overlap--)
        {
            var prefixStart = prefixStackNodes.Count - overlap;
            var same = true;
            for (var i = 0; i < overlap; i++)
            {
                if (!SameStackFrame(prefixStackNodes[prefixStart + i], incompleteStackNodes[i], profileThread))
                {
                    same = false;
                    break;
                }
            }

            if (same)
            {
                return overlap;
            }
        }

        return 0;
    }

    private static bool IsStackPrefix(List<int> possiblePrefixStackNodes, List<int> stackNodes, FirefoxProfiler.Thread profileThread)
    {
        if (possiblePrefixStackNodes.Count >= stackNodes.Count)
        {
            return false;
        }

        for (var i = 0; i < possiblePrefixStackNodes.Count; i++)
        {
            if (!SameStackFrame(possiblePrefixStackNodes[i], stackNodes[i], profileThread))
            {
                return false;
            }
        }

        return true;
    }

    private static int GetOrCreateStackEntry(int sourceStackIndex, int prefixStackIndex, FirefoxProfiler.Thread profileThread, Dictionary<StackEntryKey, int> stackEntryMap)
    {
        var stackTable = profileThread.StackTable;
        var key = new StackEntryKey(
            stackTable.Frame[sourceStackIndex],
            prefixStackIndex,
            stackTable.Category[sourceStackIndex],
            stackTable.Subcategory[sourceStackIndex]);

        if (stackEntryMap.TryGetValue(key, out var existingStackIndex))
        {
            return existingStackIndex;
        }

        var stackIndex = stackTable.Length;
        stackEntryMap.Add(key, stackIndex);
        stackTable.Frame.Add(key.Frame);
        stackTable.Category.Add(key.Category);
        stackTable.Subcategory.Add(key.Subcategory);
        stackTable.Prefix.Add(key.Prefix);
        stackTable.Length++;
        return stackIndex;
    }

    private static List<int> GetStackNodes(int stackIndex, FirefoxProfiler.Thread profileThread)
    {
        var stackTable = profileThread.StackTable;
        var stackNodes = new List<int>();
        var currentStackIndex = stackIndex;
        while (currentStackIndex >= 0)
        {
            stackNodes.Add(currentStackIndex);
            currentStackIndex = stackTable.Prefix[currentStackIndex] ?? -1;
        }

        stackNodes.Reverse();
        return stackNodes;
    }

    private static Dictionary<StackEntryKey, int> CreateStackEntryMap(FirefoxProfiler.Thread profileThread)
    {
        var stackTable = profileThread.StackTable;
        var stackEntryMap = new Dictionary<StackEntryKey, int>(stackTable.Length);
        for (var i = 0; i < stackTable.Length; i++)
        {
            stackEntryMap.TryAdd(new StackEntryKey(stackTable.Frame[i], stackTable.Prefix[i], stackTable.Category[i], stackTable.Subcategory[i]), i);
        }

        return stackEntryMap;
    }

    private static bool SameStackFrame(int leftStackIndex, int rightStackIndex, FirefoxProfiler.Thread profileThread)
    {
        var stackTable = profileThread.StackTable;
        return stackTable.Frame[leftStackIndex] == stackTable.Frame[rightStackIndex] &&
               stackTable.Category[leftStackIndex] == stackTable.Category[rightStackIndex] &&
               stackTable.Subcategory[leftStackIndex] == stackTable.Subcategory[rightStackIndex];
    }

    private readonly record struct StackPrefix(int StackIndex, int Depth);

    private readonly record struct StackEntryKey(int Frame, int? Prefix, int? Category, int? Subcategory);

    /// <summary>
    /// Loads the modules - and symbols for a given process.
    /// </summary>
    /// <param name="process">The process to load the modules.</param>
    private void LoadModules(TraceProcess process)
    {
        Options.LogProgress?.Invoke($"Loading Modules for process {process.Name} ({process.ProcessID})");

        _setManagedModules.Clear();
        _clrJitModuleIndex = ModuleFileIndex.Invalid;
        _coreClrModuleIndex = ModuleFileIndex.Invalid;

        var allModules = process.LoadedModules.ToList();
        var withSamples = new List<TraceLoadedModule>();   // the modules to look symbols up for, after the loop
        for (var i = 0; i < allModules.Count; i++)
        {
            var module = allModules[i];
            if (!_mapModuleFileIndexToFirefox.ContainsKey(module.ModuleFile.ModuleFileIndex))
            {
                var lib = new FirefoxProfiler.Lib
                {
                    Name = module.Name,
                    AddressStart = module.ImageBase,
                    AddressEnd = module.ModuleFile.ImageEnd,
                    Path = module.ModuleFile.FilePath,
                    DebugPath = module.ModuleFile.PdbName,
                    DebugName = module.ModuleFile.PdbName,
                    BreakpadId = $"0x{module.ModuleID:X16}",
                    Arch = "x64" // TODO
                };

                // No sampled stack has an address in this module: no symbols to look up (and no PDB to download)
                if (module.ModuleFile.CodeAddressesInModule > 0)
                {
                    withSamples.Add(module);
                }

                _mapModuleFileIndexToFirefox.Add(module.ModuleFile.ModuleFileIndex, ProfilerResult.Libs.Count);
                ProfilerResult.Libs.Add(lib);
            }

            var fileName = Path.GetFileName(module.FilePath);
            if (fileName.Equals("clrjit.dll", StringComparison.OrdinalIgnoreCase))
            {
                _clrJitModuleIndex = module.ModuleFile.ModuleFileIndex;
            }
            else if (fileName.Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase))
            {
                _coreClrModuleIndex = module.ModuleFile.ModuleFileIndex;
            }

            if (module is TraceManagedModule managedModule)
            {
                _setManagedModules.Add(managedModule.ModuleFile.ModuleFileIndex);

                foreach (var otherModule in allModules.Where(x => x is not TraceManagedModule))
                {
                    if (string.Equals(managedModule.FilePath, otherModule.FilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        _setManagedModules.Add(otherModule.ModuleFile.ModuleFileIndex);
                    }
                }
            }
        }

        // The symbols, module by module, and once more at the end for those a symbol server did not answer for
        // (UltraSymbolLookup.Run). Nothing of the loop above depends on them.
        if (withSamples.Count > 0)
        {
            var summary = UltraSymbolLookup.Run(withSamples,
                module => module.Name,
                module => _traceLog!.CodeAddresses.LookupSymbolsForModule(_symbolReader, module.ModuleFile),
                _symbolGuard,
                // the reader remembers the PDBs it did not find: setting its path, to the same, makes it forget
                forgetFailures: () => _symbolReader.SymbolPath = _symbolReader.SymbolPath,
                progress: Options.LogProgress,
                step: Options.LogStepProgress);
            Options.LogProgress?.Invoke(summary.ToString());
        }
    }

    private enum ThreadItemKind : byte
    {
        Sample,
        SwitchIn,
        SwitchOut,
        Marker,
    }

    private sealed record PendingMarker(double StartTime, double EndTime, int Category, FirefoxProfiler.MarkerPhase Phase, string Name, FirefoxProfiler.MarkerPayload? Data);

    private readonly record struct ThreadItem(ThreadItemKind Kind, double Time, CallStackIndex CallStackIndex, PendingMarker? Marker);

    /// <summary>
    /// Converts the events of one ETW thread to a Firefox thread.
    /// <see cref="ReadEvent"/> receives the events of the thread in order (the TraceEvent object is reused, so
    /// everything needed is copied out), then <see cref="Convert"/> builds the Firefox tables. Convert only reads
    /// the TraceLog, so several threads can be converted in parallel.
    /// </summary>
    private sealed class ThreadConverter
    {
        //const TraceEventID GCStartEventID = (TraceEventID) 1;
        //const TraceEventID GCStopEventID = (TraceEventID) 2;
        private const TraceEventID GCRestartEEStopEventID = (TraceEventID) 3;
        //const TraceEventID GCHeapStatsEventID = (TraceEventID) 4;
        //const TraceEventID GCCreateSegmentEventID = (TraceEventID) 5;
        //const TraceEventID GCFreeSegmentEventID = (TraceEventID) 6;
        private const TraceEventID GCRestartEEStartEventID = (TraceEventID) 7;
        private const TraceEventID GCSuspendEEStopEventID = (TraceEventID) 8;
        //const TraceEventID GCSuspendEEStartEventID = (TraceEventID) 9;
        //const TraceEventID GCAllocationTickEventID = (TraceEventID) 10;

        private readonly UltraConverterToFirefoxEtw _converter;
        private readonly TraceLog _traceLog;
        private readonly TraceThread _thread;
        private readonly int _threadIndex;
        private readonly int _profileThreadIndex;
        private List<ThreadItem> _items;
        private readonly Dictionary<long, (JitCompileEvent, double)> _jitCompilePendingMethodId;
        private readonly Stack<(double, GCSuspendExecutionEngineEvent)> _gcSuspendEEEvents;
        private readonly Stack<double> _gcRestartEEEvents;
        private readonly Dictionary<int, (double, GCEvent)> _gcStartEventsByCount;
        private (double StartTime, LockContentionEvent Event)? _pendingContention;
        private readonly Dictionary<CallStackIndex, int> _mapCallStackIndexToFirefox;
        private readonly Dictionary<CodeAddressIndex, int> _mapCodeAddressIndexToFirefox;
        private readonly Dictionary<CodeAddressIndex, int> _mapCodeAddressIndexToMethodIndexFirefox;
        private readonly Dictionary<MethodIndex, int> _mapMethodIndexToFirefox;
        private readonly Dictionary<string, int> _mapStringToFirefox;
        private FirefoxProfiler.Thread? _profileThread;
        // A counter sample: its call stack (--pmc-stacks), else the code address where the counter fired (Invalid stack)
        private readonly Dictionary<int, List<(double Time, CallStackIndex CallStackIndex, CodeAddressIndex CodeAddressIndex)>> _counterItems = new();
        // The one-frame Firefox stack of a code address, for the counter samples without a stack (per Firefox thread, as the others)
        private readonly Dictionary<CodeAddressIndex, int> _mapLeafCodeAddressToFirefox = new();
        // The time (ms) of the sample or marker whose stack is being converted: which code version its frames were in
        private double _frameTime;

        // gcStartEventsByCount: the collections started and not ended yet in the process, by GC count; shared by its threads, as a
        // background GC starts on the thread that triggers it and ends on the background GC thread
        public ThreadConverter(UltraConverterToFirefoxEtw converter, TraceThread thread, int threadIndex, int profileThreadIndex, Dictionary<int, (double, GCEvent)> gcStartEventsByCount)
        {
            _converter = converter;
            _traceLog = converter._traceLog;
            _thread = thread;
            _threadIndex = threadIndex;
            _profileThreadIndex = profileThreadIndex;
            _items = new();
            _jitCompilePendingMethodId = new();
            _gcSuspendEEEvents = new();
            _gcRestartEEEvents = new();
            _gcStartEventsByCount = gcStartEventsByCount;
            _mapCallStackIndexToFirefox = new();
            _mapCodeAddressIndexToFirefox = new();
            _mapCodeAddressIndexToMethodIndexFirefox = new();
            _mapMethodIndexToFirefox = new();
            _mapStringToFirefox = new(StringComparer.Ordinal);
            GCHeapStatsEvents = new();
        }

        /// <summary>
        /// The converted Firefox thread, available after <see cref="Convert"/>.
        /// </summary>
        public FirefoxProfiler.Thread ProfileThread => _profileThread!;

        /// <summary>
        /// The OS id of the thread.
        /// </summary>
        public int ThreadId => _thread.ThreadID;

        /// <summary>
        /// Reads a switch-out of the thread (the context switch event of the thread switched in, which can be of another process).
        /// Must be passed in trace order with the events of <see cref="ReadEvent"/>.
        /// </summary>
        public void ReadSwitchOut(double timeStamp)
        {
            if (timeStamp >= _thread.StartTimeRelativeMSec && timeStamp <= _thread.EndTimeRelativeMSec)
            {
                _items.Add(new ThreadItem(ThreadItemKind.SwitchOut, timeStamp, CallStackIndex.Invalid, null));
            }
        }

        /// <summary>
        /// The GC heap stats events of this thread, in event order.
        /// </summary>
        public List<(double, GCHeapStatsEvent)> GCHeapStatsEvents { get; }

        /// <summary>
        /// The profile sources of the hardware counter samples read for this thread.
        /// </summary>
        public IEnumerable<int> CounterSourceIds => _counterItems.Keys;

        /// <summary>
        /// The counter tracks of this thread (one per hardware counter, ordered by source id), available after <see cref="Convert"/>.
        /// </summary>
        public List<FirefoxProfiler.Thread> CounterThreads { get; } = new();

        /// <summary>
        /// Reads an event of this thread. Events must be passed in trace order.
        /// </summary>
        /// <param name="evt">The event to read.</param>
        public void ReadEvent(TraceEvent evt)
        {
            var thread = _thread;

            // Same lifetime window as TraceThread.EventsInThread
            var timeStamp = evt.TimeStampRelativeMSec;
            if (timeStamp < thread.StartTimeRelativeMSec || timeStamp > thread.EndTimeRelativeMSec)
            {
                return;
            }

            // A hardware counter (--pmc) sample: kept per profile source for the counter tracks of the thread
            if (evt is PMCCounterProfTraceData pmc)
            {
                if (evt.ProcessID == thread.Process.ProcessID && evt.ThreadID == thread.ThreadID)
                {
                    // With --pmc-stacks the sample's stack; without (the default) the code address of its instruction pointer, which
                    // TraceLog resolves like a stack frame (PMCCounterProfTraceData logs it as a code address)
                    var pmcCallStackIndex = evt.CallStackIndex();
                    var pmcCodeAddressIndex = pmcCallStackIndex == CallStackIndex.Invalid ? pmc.IntructionPointerCodeAddressIndex() : CodeAddressIndex.Invalid;
                    if (pmcCallStackIndex != CallStackIndex.Invalid || pmcCodeAddressIndex != CodeAddressIndex.Invalid)
                    {
                        var sourceId = pmc.ProfileSource;
                        if (!_counterItems.TryGetValue(sourceId, out var counterItems))
                        {
                            counterItems = new();
                            _counterItems.Add(sourceId, counterItems);
                        }
                        counterItems.Add((timeStamp, pmcCallStackIndex, pmcCodeAddressIndex));
                    }
                }
                return;
            }

            if (evt is not SampledProfileTraceData)
            {
                if (evt.Opcode == (TraceEventOpcode) 0x24 && evt is CSwitchTraceData switchTraceData)
                {
                    if (evt.ThreadID == thread.ThreadID && switchTraceData.OldThreadID != thread.ThreadID)
                    {
                        // Old Thread -> This Thread
                        // Switch-in
                        _items.Add(new ThreadItem(ThreadItemKind.SwitchIn, evt.TimeStampRelativeMSec, CallStackIndex.Invalid, null));
                    }
                    //else if (evt.ThreadID != thread.ThreadID && switchTraceData.OldThreadID == thread.ThreadID)
                    //{
                    //    // This Thread -> Other Thread
                    //    // Switch-out
                    //}
                }

                if (evt.ThreadID == thread.ThreadID)
                {
                    ReadMarkerEvent(evt);
                }

                return;
            }

            if (evt.ProcessID != thread.Process.ProcessID || evt.ThreadID != thread.ThreadID)
            {
                return;
            }

            var callStackIndex = evt.CallStackIndex();
            if (callStackIndex == CallStackIndex.Invalid)
            {
                return;
            }

            _items.Add(new ThreadItem(ThreadItemKind.Sample, evt.TimeStampRelativeMSec, callStackIndex, null));
        }

        private void ReadMarkerEvent(TraceEvent evt)
        {
            if (evt is MethodJittingStartedTraceData methodJittingStarted)
            {
                var signature = methodJittingStarted.MethodSignature;
                var indexOfParent = signature.IndexOf('(');
                if (indexOfParent >= 0)
                {
                    signature = signature.Substring(indexOfParent);
                }

                var jitCompile = new JitCompileEvent
                {
                    FullName =
                        $"{methodJittingStarted.MethodNamespace}.{methodJittingStarted.MethodName}{signature}",
                    MethodILSize = methodJittingStarted.MethodILSize
                };

                _jitCompilePendingMethodId[methodJittingStarted.MethodID] =
                    (jitCompile, evt.TimeStampRelativeMSec);
            }
            else if (evt is MethodLoadUnloadTraceDataBase methodLoadUnloadVerbose)
            {
                if (_jitCompilePendingMethodId.TryGetValue(methodLoadUnloadVerbose.MethodID,
                        out var jitCompilePair))
                {
                    _jitCompilePendingMethodId.Remove(methodLoadUnloadVerbose.MethodID);

                    AddMarker(jitCompilePair.Item2, evt.TimeStampRelativeMSec, CategoryJit, FirefoxProfiler.MarkerPhase.Interval, "JitCompile", jitCompilePair.Item1);
                }
            }
            else if (evt is GCHeapStatsTraceData gcHeapStats)
            {
                var heapStatEvent = new GCHeapStatsEvent
                {
                    TotalHeapSize = gcHeapStats.TotalHeapSize,
                    TotalPromoted = gcHeapStats.TotalPromoted,
                    GenerationSize0 = gcHeapStats.GenerationSize0,
                    TotalPromotedSize0 = gcHeapStats.TotalPromotedSize0,
                    GenerationSize1 = gcHeapStats.GenerationSize1,
                    TotalPromotedSize1 = gcHeapStats.TotalPromotedSize1,
                    GenerationSize2 = gcHeapStats.GenerationSize2,
                    TotalPromotedSize2 = gcHeapStats.TotalPromotedSize2,
                    GenerationSize3 = gcHeapStats.GenerationSize3,
                    TotalPromotedSize3 = gcHeapStats.TotalPromotedSize3,
                    GenerationSize4 = gcHeapStats.GenerationSize4,
                    TotalPromotedSize4 = gcHeapStats.TotalPromotedSize4,
                    FinalizationPromotedSize = gcHeapStats.FinalizationPromotedSize,
                    FinalizationPromotedCount = gcHeapStats.FinalizationPromotedCount,
                    PinnedObjectCount = gcHeapStats.PinnedObjectCount,
                    SinkBlockCount = gcHeapStats.SinkBlockCount,
                    GCHandleCount = gcHeapStats.GCHandleCount
                };

                GCHeapStatsEvents.Add((evt.TimeStampRelativeMSec, heapStatEvent));

                AddMarker(evt.TimeStampRelativeMSec, evt.TimeStampRelativeMSec, CategoryGc, FirefoxProfiler.MarkerPhase.Instance, "GCHeapStats", heapStatEvent);
            }
            else if (evt is GCAllocationTickTraceData allocationTick)
            {
                var allocationTickEvent = new GCAllocationTickEvent
                {
                    AllocationAmount = allocationTick.AllocationAmount,
                    AllocationKind = allocationTick.AllocationKind switch
                    {
                        GCAllocationKind.Small => "Small",
                        GCAllocationKind.Large => "Large",
                        GCAllocationKind.Pinned => "Pinned",
                        _ => "Unknown"
                    },
                    TypeName = allocationTick.TypeName,
                    HeapIndex = allocationTick.HeapIndex
                };

                AddMarker(evt.TimeStampRelativeMSec, evt.TimeStampRelativeMSec, CategoryGc, FirefoxProfiler.MarkerPhase.Instance, $"{_threadIndex} - GC Alloc ({_thread.ThreadID})", allocationTickEvent);
            }
            else if (evt is ContentionStartTraceData contentionStart)
            {
                // --locks: the wait starts on this thread; its stack (the one CLR event with a stack) is where it waits
                _pendingContention = (evt.TimeStampRelativeMSec, new LockContentionEvent
                {
                    Kind = contentionStart.ContentionFlags.ToString(),
                    LockId = contentionStart.LockID,
                    ObjectId = contentionStart.AssociatedObjectID,
                    OwnerThreadId = contentionStart.LockOwnerThreadID,
                    PendingCallStack = (int)evt.CallStackIndex(),
                });
            }
            else if (evt is ContentionStopTraceData contentionStop)
            {
                if (_pendingContention is var (startTime, contention))
                {
                    _pendingContention = null;
                    contention.DurationMs = contentionStop.DurationNs > 0 ? contentionStop.DurationNs / 1_000_000.0 : evt.TimeStampRelativeMSec - startTime;
                    AddMarker(startTime, evt.TimeStampRelativeMSec, CategoryClr, FirefoxProfiler.MarkerPhase.Interval, LockContentionEvent.MarkerName, contention);
                }
            }
            else if (evt.ProviderGuid == ClrTraceEventParser.ProviderGuid)
            {
                if (evt is GCStartTraceData gcStart)
                {
                    var gcEvent = new GCEvent
                    {
                        Reason = gcStart.Reason.ToString(),
                        Count = gcStart.Count,
                        Depth = gcStart.Depth,
                        GCType = gcStart.Type.ToString()
                    };

                    _gcStartEventsByCount[gcStart.Count] = (evt.TimeStampRelativeMSec, gcEvent);
                }
                else if (evt is GCEndTraceData gcEnd && _gcStartEventsByCount.Remove(gcEnd.Count, out var gcStartEvent))
                {
                    // On the thread that ends the collection (for a background GC, the background GC thread)
                    var (gcEventStartTime, gcEvent) = gcStartEvent;

                    AddMarker(gcEventStartTime, evt.TimeStampRelativeMSec, CategoryGc, FirefoxProfiler.MarkerPhase.Interval, "GC Event", gcEvent);
                }
                else if (evt is GCSuspendEETraceData gcSuspendEE)
                {
                    var gcSuspendEEEvent = new GCSuspendExecutionEngineEvent
                    {
                        Reason = gcSuspendEE.Reason.ToString(),
                        Count = gcSuspendEE.Count
                    };

                    _gcSuspendEEEvents.Push((evt.TimeStampRelativeMSec, gcSuspendEEEvent));
                }
                else if (evt.ID == GCSuspendEEStopEventID && evt is GCNoUserDataTraceData &&
                         _gcSuspendEEEvents.Count > 0)
                {
                    var (gcSuspendEEEventStartTime, gcSuspendEEEvent) = _gcSuspendEEEvents.Pop();

                    AddMarker(gcSuspendEEEventStartTime, evt.TimeStampRelativeMSec, CategoryGc, FirefoxProfiler.MarkerPhase.Interval, "GC Suspend EE", gcSuspendEEEvent);
                }
                else if (evt.ID == GCRestartEEStartEventID && evt is GCNoUserDataTraceData)
                {
                    _gcRestartEEEvents.Push(evt.TimeStampRelativeMSec);
                }
                else if (evt.ID == GCRestartEEStopEventID && evt is GCNoUserDataTraceData &&
                         _gcRestartEEEvents.Count > 0)
                {
                    var gcRestartEEEventStartTime = _gcRestartEEEvents.Pop();

                    AddMarker(gcRestartEEEventStartTime, evt.TimeStampRelativeMSec, CategoryGc, FirefoxProfiler.MarkerPhase.Interval, "GC Restart EE", null);
                }
            }
        }

        private void AddMarker(double startTime, double endTime, int category, FirefoxProfiler.MarkerPhase phase, string name, FirefoxProfiler.MarkerPayload? data)
        {
            _items.Add(new ThreadItem(ThreadItemKind.Marker, startTime, CallStackIndex.Invalid, new PendingMarker(startTime, endTime, category, phase, name, data)));
        }

        /// <summary>
        /// Builds the Firefox thread from the events read.
        /// </summary>
        /// <param name="processName">The name of the process.</param>
        /// <param name="threadName">The name of the thread.</param>
        public void Convert(string processName, string threadName)
        {
            var thread = _thread;
            var profileThread = new FirefoxProfiler.Thread
            {
                Name = threadName,
                ProcessName = processName,
                ProcessStartupTime = thread.StartTimeRelativeMSec,
                RegisterTime = thread.StartTimeRelativeMSec,
                ProcessShutdownTime = thread.EndTimeRelativeMSec,
                UnregisterTime = thread.EndTimeRelativeMSec,
                ProcessType = "default",
                Pid = $"{thread.Process.ProcessID}",
                Tid = $"{thread.ThreadID}",
                ShowMarkersInTimeline = true
            };
            _profileThread = profileThread;

            var samples = profileThread.Samples;
            var markers = profileThread.Markers;

            samples.ThreadCPUDelta = new List<int?>();
            samples.TimeDeltas = new List<double>();
            samples.WeightType = "samples";

            // The CPU time of a sample: the time the thread ran since the previous sample, summed over its run slices (switch-in to
            // switch-out). Counting only from the last switch-in lost the time a thread ran before it was preempted.
            double startTime = 0;
            double? runningSince = null;
            double ranMsec = 0.0;
            foreach (var item in _items)
            {
                switch (item.Kind)
                {
                    case ThreadItemKind.SwitchIn:
                        runningSince = item.Time;
                        break;

                    case ThreadItemKind.SwitchOut:
                        if (runningSince is { } switchedIn)
                        {
                            ranMsec += item.Time - switchedIn;
                            runningSince = null;
                        }
                        break;

                    case ThreadItemKind.Marker:
                        var marker = item.Marker!;
                        // The stack of a lock contention, in the tables of this thread (the stack where it waited)
                        if (marker.Data is LockContentionEvent { PendingCallStack: >= 0 } contention)
                        {
                            var callStackIndex = (CallStackIndex)contention.PendingCallStack;
                            if (_traceLog.CallStacks.ThreadIndex(callStackIndex) == thread.ThreadIndex)
                            {
                                _frameTime = item.Time;
                                contention.CauseStack = ConvertCallStack(callStackIndex);
                            }
                            contention.PendingCallStack = -1;
                        }

                        markers.StartTime.Add(marker.StartTime);
                        markers.EndTime.Add(marker.EndTime);
                        markers.Category.Add(marker.Category);
                        markers.Phase.Add(marker.Phase);
                        markers.ThreadId.Add(_profileThreadIndex);
                        markers.Name.Add(GetOrCreateString(marker.Name));
                        markers.Data.Add(marker.Data);
                        markers.Length++;
                        break;

                    case ThreadItemKind.Sample:
                        if (_traceLog.CallStacks.ThreadIndex(item.CallStackIndex) != thread.ThreadIndex)
                        {
                            break;
                        }

                        // Add sample
                        _frameTime = item.Time;
                        var firefoxCallStackIndex = ConvertCallStack(item.CallStackIndex);

                        var deltaTime = item.Time - startTime;
                        samples.TimeDeltas.Add(deltaTime);
                        samples.Stack.Add(firefoxCallStackIndex);
                        // Running since a switch-in not in the trace (the first sample of the thread): nothing counted before it
                        var cpuDeltaNs = (ranMsec + (runningSince is { } since ? item.Time - since : 0.0)) * 1_000_000.0;
                        samples.ThreadCPUDelta.Add(cpuDeltaNs > 0 ? (int) Math.Min(cpuDeltaNs, int.MaxValue) : 0);

                        // The thread is running at the sample
                        ranMsec = 0.0;
                        runningSince = item.Time;
                        samples.Length++;
                        startTime = item.Time;
                        break;
                }
            }

            // Release the events and the maps, they are not needed anymore
            _items = new();
            _mapCallStackIndexToFirefox.Clear();
            _mapCodeAddressIndexToFirefox.Clear();
            _mapMethodIndexToFirefox.Clear();
            _mapStringToFirefox.Clear();
            _mapCodeAddressIndexToMethodIndexFirefox.Clear();

            RepairIsolatedIncompleteStacks(profileThread);

            ConvertCounterThreads(processName, threadName);
            _profileThread = profileThread;
        }

        /// <summary>
        /// Converts the hardware counter samples of the thread to a Firefox thread per counter (a track under the thread),
        /// each sample weighted by the interval of its source (the counter events it stands for), as the Linux converter does.
        /// </summary>
        private void ConvertCounterThreads(string processName, string threadName)
        {
            var thread = _thread;
            var counterOrdinal = 0;
            foreach (var (sourceId, items) in _counterItems.OrderBy(x => x.Key))
            {
                counterOrdinal++;
                var (counterName, interval) = _converter.GetCounterSource(sourceId);
                var counterThread = new FirefoxProfiler.Thread
                {
                    Name = $"{threadName} [{counterName}]",
                    ProcessName = processName,
                    ProcessStartupTime = thread.StartTimeRelativeMSec,
                    RegisterTime = thread.StartTimeRelativeMSec,
                    ProcessShutdownTime = thread.EndTimeRelativeMSec,
                    UnregisterTime = thread.EndTimeRelativeMSec,
                    ProcessType = "default",
                    Pid = $"{thread.Process.ProcessID}",
                    // A distinct tid per track, the profiler UI keys some of its state on it
                    Tid = $"{thread.ThreadID}.{counterOrdinal}",
                    ShowMarkersInTimeline = false
                };

                // The Firefox tables are per thread: start the maps afresh for this track
                _profileThread = counterThread;
                _mapCallStackIndexToFirefox.Clear();
                _mapCodeAddressIndexToFirefox.Clear();
                _mapMethodIndexToFirefox.Clear();
                _mapStringToFirefox.Clear();
                _mapCodeAddressIndexToMethodIndexFirefox.Clear();
                _mapLeafCodeAddressToFirefox.Clear();

                var samples = counterThread.Samples;
                samples.TimeDeltas = new List<double>();
                samples.Weight = new List<long>();
                samples.WeightType = "samples";

                double previousTime = 0;
                foreach (var (time, callStackIndex, codeAddressIndex) in items)
                {
                    // a stack of another thread is not this one's (a sample without a stack was read for this thread's id)
                    if (callStackIndex != CallStackIndex.Invalid && _traceLog.CallStacks.ThreadIndex(callStackIndex) != thread.ThreadIndex)
                    {
                        continue;
                    }

                    samples.TimeDeltas.Add(time - previousTime);
                    _frameTime = time;
                    samples.Stack.Add(callStackIndex != CallStackIndex.Invalid ? ConvertCallStack(callStackIndex) : ConvertLeafCodeAddress(codeAddressIndex));
                    samples.Weight.Add(interval);
                    samples.Length++;
                    previousTime = time;
                }

                CounterThreads.Add(counterThread);
            }

            _counterItems.Clear();
            _mapCallStackIndexToFirefox.Clear();
            _mapCodeAddressIndexToFirefox.Clear();
            _mapMethodIndexToFirefox.Clear();
            _mapStringToFirefox.Clear();
            _mapCodeAddressIndexToMethodIndexFirefox.Clear();
            _mapLeafCodeAddressToFirefox.Clear();
        }

        /// <summary>
        /// The one-frame Firefox stack of a code address: a counter sample recorded without its stack (no --pmc-stacks), at the code
        /// address where the counter fired. Its frame is the frame of that address in a stack (same function, offset and code version).
        /// </summary>
        private int ConvertLeafCodeAddress(CodeAddressIndex codeAddressIndex)
        {
            if (_mapLeafCodeAddressToFirefox.TryGetValue(codeAddressIndex, out var index))
            {
                return index;
            }

            var stackTable = _profileThread!.StackTable;
            index = stackTable.Length;
            _mapLeafCodeAddressToFirefox.Add(codeAddressIndex, index);

            var frameTableIndex = ConvertFrame(codeAddressIndex, out var category, out var subCategory);
            stackTable.Frame.Add(frameTableIndex);
            stackTable.Category.Add(category);
            stackTable.Subcategory.Add(subCategory);
            stackTable.Prefix.Add(null);
            stackTable.Length++;

            return index;
        }

        /// <summary>
        /// Converts an ETW call stack to a Firefox call stack.
        /// </summary>
        /// <param name="callStackIndex">The ETW callstack index to convert.</param>
        /// <returns>The converted Firefox call stack index.</returns>
        private int ConvertCallStack(CallStackIndex callStackIndex)
        {
            if (callStackIndex == CallStackIndex.Invalid) return -1;

            // A known stack has all its callers known too, no need to walk up
            if (_mapCallStackIndexToFirefox.TryGetValue(callStackIndex, out var index))
            {
                return index;
            }

            var parentCallStackIndex = _traceLog.CallStacks.Caller(callStackIndex);
            var fireFoxParentCallStackIndex = ConvertCallStack(parentCallStackIndex);

            return ConvertCallStack(callStackIndex, fireFoxParentCallStackIndex);
        }

        /// <summary>
        /// Converts an ETW call stack to a Firefox call stack.
        /// </summary>
        /// <param name="callStackIndex">The ETW callstack index to convert.</param>
        /// <param name="firefoxParentCallStackIndex">The parent Firefox callstack index.</param>
        /// <returns>The converted Firefox call stack index.</returns>
        private int ConvertCallStack(CallStackIndex callStackIndex, int firefoxParentCallStackIndex)
        {
            var stackTable = _profileThread!.StackTable;

            var firefoxCallStackIndex = stackTable.Length;
            _mapCallStackIndexToFirefox.Add(callStackIndex, firefoxCallStackIndex);

            var codeAddressIndex = _traceLog.CallStacks.CodeAddressIndex(callStackIndex);
            var frameTableIndex = ConvertFrame(codeAddressIndex, out var category, out var subCategory);

            stackTable.Frame.Add(frameTableIndex);
            stackTable.Category.Add(category);
            stackTable.Subcategory.Add(subCategory);
            stackTable.Prefix.Add(firefoxParentCallStackIndex < 0 ? null : (int)firefoxParentCallStackIndex);
            stackTable.Length++;

            return firefoxCallStackIndex;
        }

        /// <summary>
        /// Converts an ETW code address to a Firefox frame.
        /// </summary>
        /// <param name="codeAddressIndex">The ETW code address index.</param>
        /// <param name="category">The category of the frame.</param>
        /// <param name="subCategory">The subcategory of the frame.</param>
        /// <returns></returns>
        private int ConvertFrame(CodeAddressIndex codeAddressIndex, out int category, out int subCategory)
        {
            var profileThread = _profileThread!;
            var frameTable = profileThread.FrameTable;

            if (_mapCodeAddressIndexToFirefox.TryGetValue(codeAddressIndex, out var firefoxFrameTableIndex))
            {
                category = frameTable.Category[firefoxFrameTableIndex]!.Value;
                subCategory = frameTable.Subcategory[firefoxFrameTableIndex]!.Value;
                return firefoxFrameTableIndex;
            }

            firefoxFrameTableIndex = frameTable.Length;
            _mapCodeAddressIndexToFirefox.Add(codeAddressIndex, firefoxFrameTableIndex);

            var module = _traceLog.CodeAddresses.ModuleFile(codeAddressIndex);
            var absoluteAddress = _traceLog.CodeAddresses.Address(codeAddressIndex);
            var offsetIntoModule = module is not null ? (int)(absoluteAddress - module.ImageBase) : 0;

            // JIT'd code is not in its module's image, so the offset into the module was an arbitrary distance cut to 32 bits: the
            // offset from the start of the frame's code version instead, as the Linux converter does, which matches the offsets of a
            // DOTNET_JitDisasm listing and compares across runs of the same build. The version's optimization tier (Tier0, Tier1,
            // OSR...) goes in the frame's implementation, so that the versions of a method keep their offsets apart.
            // A frame is named by its version only when its offset is in the version's code: a JIT'd frame whose version is not known
            // (with --nofilter, a method compiled before the profiling) keeps the offset into the module, unnamed.
            // The version is the one that was at the address when the frame was sampled (_frameTime): the memory of an unloaded
            // method is used again by another. TraceLog gives an address that was sampled after such an unload a code address of its
            // own, so the first sample of a code address tells for all of them.
            var tier = OptimizationTier.Unknown;
            if (_converter._codeVersions.TryFind(absoluteAddress, _frameTime, out var codeStart, out tier))
            {
                offsetIntoModule = (int)(absoluteAddress - codeStart);
                if (tier == OptimizationTier.Unknown)
                {
                    tier = _traceLog.CodeAddresses.OptimizationTier(codeAddressIndex);
                }
            }
            // Precompiled (ReadyToRun) code, the framework's mostly, has no load event: .NET code inside its module's image can only be
            // that (JIT'd code is never in an image). Its offset into the image stays: real, and the same for every run of the image.
            else if (module is not null && module.ImageSize > 0 && _converter._setManagedModules.Contains(module.ModuleFileIndex)
                && absoluteAddress >= module.ImageBase && absoluteAddress - module.ImageBase < (ulong)module.ImageSize)
            {
                tier = OptimizationTier.ReadyToRun;
            }
            var tierName = TierName(tier);

            // Address
            // InlineDepth
            // Category
            // Subcategory
            // Func
            // NativeSymbol
            // InnerWindowID
            // Implementation
            // Line
            // Column

            frameTable.Address.Add(offsetIntoModule);
            frameTable.InlineDepth.Add(0);

            bool isManaged = false;
            if (module is not null)
            {
                isManaged = _converter._setManagedModules.Contains(module.ModuleFileIndex);
            }

            subCategory = 0;

            if (isManaged)
            {
                category = CategoryManaged;
            }
            else
            {
                bool isKernel = (absoluteAddress >> 56) == 0xFF;
                category = isKernel ? CategoryKernel : CategoryNative;

                if (module != null)
                {
                    if (module.ModuleFileIndex == _converter._clrJitModuleIndex)
                    {
                        category = CategoryJit;
                    }
                    else if (module.ModuleFileIndex == _converter._coreClrModuleIndex)
                    {
                        category = CategoryClr;
                    }
                }
            }

            var methodIndex = _traceLog.CodeAddresses.MethodIndex(codeAddressIndex);
            var firefoxMethodIndex = ConvertMethod(codeAddressIndex, methodIndex);

            if (methodIndex != MethodIndex.Invalid)
            {
                var nameIndex = profileThread.FuncTable.Name[firefoxMethodIndex];
                var fullMethodName = profileThread.StringArray[nameIndex];
                // Hack to distinguish GC methods
                // https://github.com/dotnet/runtime/blob/af3393d3991b7aab608e514e4a4be3ae2bbafbf8/src/coreclr/gc/gc.cpp#L49-L53
                var isGC = fullMethodName.StartsWith("WKS::gc", StringComparison.OrdinalIgnoreCase) || fullMethodName.StartsWith("SVR::gc", StringComparison.OrdinalIgnoreCase);
                if (isGC)
                {
                    category = CategoryGc;
                }
            }

            frameTable.Category.Add(category);
            frameTable.Subcategory.Add(subCategory);

            frameTable.Func.Add(firefoxMethodIndex);

            // Set other fields to null
            frameTable.NativeSymbol.Add(null);
            frameTable.InnerWindowID.Add(null);
            frameTable.Implementation.Add(tierName is null ? null : GetOrCreateString(tierName));

            //var sourceLine = log.CodeAddresses.GetSourceLine(_symbolReader, codeAddressIndex);
            //if (sourceLine != null)
            //{
            //    ft.Line.Add(sourceLine.LineNumber);
            //    ft.Column.Add(sourceLine.ColumnNumber);
            //}
            //else
            {
                frameTable.Line.Add(null);
                frameTable.Column.Add(null);
            }
            frameTable.Length++;

            return firefoxFrameTableIndex;
        }

        /// <summary>
        /// Converts an ETW method to a Firefox method.
        /// </summary>
        /// <param name="codeAddressIndex">The original code address.</param>
        /// <param name="methodIndex">The method index. Can be invalid.</param>
        /// <returns>The converted Firefox method index.</returns>
        private int ConvertMethod(CodeAddressIndex codeAddressIndex, MethodIndex methodIndex)
        {
            var profileThread = _profileThread!;
            var funcTable = profileThread.FuncTable;
            int firefoxMethodIndex;
            if (methodIndex == MethodIndex.Invalid)
            {
                if (_mapCodeAddressIndexToMethodIndexFirefox.TryGetValue(codeAddressIndex, out var index))
                {
                    return index;
                }
                firefoxMethodIndex = funcTable.Length;
                _mapCodeAddressIndexToMethodIndexFirefox[codeAddressIndex] = firefoxMethodIndex;
            }
            else if (_mapMethodIndexToFirefox.TryGetValue(methodIndex, out var index))
            {
                return index;
            }
            else
            {
                firefoxMethodIndex = funcTable.Length;
                _mapMethodIndexToFirefox.Add(methodIndex, firefoxMethodIndex);
            }

            //public List<int> Name { get; }
            //public List<bool> IsJS { get; }
            //public List<bool> RelevantForJS { get; }
            //public List<int> Resource { get; }
            //public List<int?> FileName { get; }
            //public List<int?> LineNumber { get; }
            //public List<int?> ColumnNumber { get; }

            if (methodIndex == MethodIndex.Invalid)
            {
                var module = _traceLog.CodeAddresses.ModuleFile(codeAddressIndex);
                string? moduleName = module?.Name;
                var absoluteAddress = _traceLog.CodeAddresses.Address(codeAddressIndex);

                funcTable.Name.Add(GetOrCreateString($"{moduleName}!0x{absoluteAddress:X16}"));
                funcTable.IsJS.Add(false);
                funcTable.RelevantForJS.Add(false);
                funcTable.Resource.Add(-1);
                funcTable.FileName.Add(null);
                funcTable.LineNumber.Add(null);
                funcTable.ColumnNumber.Add(null);
            }
            else
            {
                var fullMethodName = _traceLog.CodeAddresses.Methods.FullMethodName(methodIndex) ?? $"0x{_traceLog.CodeAddresses.Address(codeAddressIndex):X16}";

                var firefoxMethodNameIndex = GetOrCreateString(fullMethodName);
                funcTable.Name.Add(firefoxMethodNameIndex);
                funcTable.IsJS.Add(false);
                funcTable.RelevantForJS.Add(false);
                funcTable.FileName.Add(null); // TODO
                funcTable.LineNumber.Add(null);
                funcTable.ColumnNumber.Add(null);

                var moduleIndex = _traceLog.CodeAddresses.ModuleFileIndex(codeAddressIndex);
                if (moduleIndex != ModuleFileIndex.Invalid && _converter._mapModuleFileIndexToFirefox.TryGetValue(moduleIndex, out var firefoxModuleIndex))
                {
                    funcTable.Resource.Add(profileThread.ResourceTable.Length);

                    var moduleName = Path.GetFileName(_traceLog.ModuleFiles[moduleIndex].FilePath);
                    profileThread.ResourceTable.Name.Add(GetOrCreateString(moduleName));
                    profileThread.ResourceTable.Lib.Add(firefoxModuleIndex);
                    profileThread.ResourceTable.Length++;
                }
                else
                {
                    funcTable.Resource.Add(-1);
                }
            }

            funcTable.Length++;

            return firefoxMethodIndex;
        }

        /// <summary>
        /// Gets or creates a string for the current Firefox profile thread.
        /// </summary>
        /// <param name="text">The string to create.</param>
        /// <returns>The index of the string in the Firefox profile thread.</returns>
        private int GetOrCreateString(string text)
        {
            if (_mapStringToFirefox.TryGetValue(text, out var index))
            {
                return index;
            }
            var profileThread = _profileThread!;
            var firefoxStringIndex = profileThread.StringArray.Count;
            _mapStringToFirefox.Add(text, firefoxStringIndex);

            profileThread.StringArray.Add(text);
            return firefoxStringIndex;
        }
    }

    /// <summary>
    /// Creates a new Firefox profile.
    /// </summary>
    /// <returns>A new Firefox profile.</returns>
    private FirefoxProfiler.Profile CreateProfile()
    {
        var profile = new FirefoxProfiler.Profile
        {
            Meta =
            {
                StartTime = double.MaxValue,
                EndTime = 0.0f,
                ProfilingStartTime = double.MaxValue,
                ProfilingEndTime = 0.0f,
                Version = 29,
                PreprocessedProfileVersion = 51,
                Product = string.Empty,
                InitialSelectedThreads = [],
                Platform = $"{_traceLog.OSName} {_traceLog.OSVersion} {_traceLog.OSBuild}",
                Oscpu = $"{_traceLog.OSName} {_traceLog.OSVersion} {_traceLog.OSBuild}",
                LogicalCPUs = _traceLog.NumberOfProcessors,
                DoesNotUseFrameImplementation = true,
                Symbolicated = true,
                SampleUnits = new FirefoxProfiler.SampleUnits
                {
                    Time = "ms",
                    EventDelay = "ms",
                    ThreadCPUDelta = "ns"
                },
                InitialVisibleThreads = [],
                Stackwalk = 1,
                Interval = _traceLog.SampleProfileInterval.TotalMilliseconds,
                Categories =
                [
                    new FirefoxProfiler.Category()
                    {
                        Name = "Other",
                        Color = FirefoxProfiler.ProfileColor.Grey,
                        Subcategories =
                        {
                            "Other",
                        }
                    },
                    new FirefoxProfiler.Category()
                    {
                        Name = "Kernel",
                        Color = FirefoxProfiler.ProfileColor.Orange,
                        Subcategories =
                        {
                            "Other",
                        }
                    },
                    new FirefoxProfiler.Category()
                    {
                        Name = "Native",
                        Color = FirefoxProfiler.ProfileColor.Blue,
                        Subcategories =
                        {
                            "Other",
                        }
                    },
                    new FirefoxProfiler.Category()
                    {
                        Name = ".NET",
                        Color = FirefoxProfiler.ProfileColor.Green,
                        Subcategories =
                        {
                            "Other",
                        }
                    },
                    new FirefoxProfiler.Category()
                    {
                        Name = ".NET GC",
                        Color = FirefoxProfiler.ProfileColor.Yellow,
                        Subcategories =
                        {
                            "Other",
                        }
                    },
                    new FirefoxProfiler.Category()
                    {
                        Name = ".NET JIT",
                        Color = FirefoxProfiler.ProfileColor.Purple,
                        Subcategories =
                        {
                            "Other",
                        }
                    },
                    new FirefoxProfiler.Category()
                    {
                        Name = ".NET CLR",
                        Color = FirefoxProfiler.ProfileColor.Grey,
                        Subcategories =
                        {
                            "Other",
                        }
                    },
                ],
                Abi = RuntimeInformation.RuntimeIdentifier,
                MarkerSchema =
                {
                    JitCompileEvent.Schema(),
                    GCEvent.Schema(),
                    GCHeapStatsEvent.Schema(),
                    GCAllocationTickEvent.Schema(),
                    GCSuspendExecutionEngineEvent.Schema(),
                    GCRestartExecutionEngineEvent.Schema(),
                    LockContentionEvent.Schema(),
                }
            }
        };

        return profile;
    }
}
