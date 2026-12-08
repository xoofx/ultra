// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using ByteSizeLib;

namespace Ultra.Core;

/// <summary>
/// A profiler that uses Event Tracing for Windows (ETW) to collect performance data.
/// </summary>
public abstract class UltraProfiler : IDisposable
{
    private protected bool CancelRequested;
    private protected ManualResetEvent? CleanCancel;
    private protected bool StopRequested;
    private protected readonly Stopwatch ProfilerClock;
    private protected TimeSpan LastTimeProgress;
    // On Linux, perf can start after Nsight has published the application's pid, just before exec.
    private protected bool TargetWaitingForExec { get; private set; }
    private readonly CancellationTokenSource _cancellationTokenSource;
    private bool _disposed;

    /// <summary>
    /// The postfix name for the sampler events for a nettrace file.
    /// </summary>
    public const string NettracePostfixNameSampler = "_sampler";

    /// <summary>
    /// The postfix name for the CLR events for a nettrace file.
    /// </summary>
    public const string NettracePostfixNameClr = "_clr";

    /// <summary>
    /// Initializes a new instance of the <see cref="UltraProfiler"/> class.
    /// </summary>
    private protected UltraProfiler()
    {
        ProfilerClock = new Stopwatch();
        _cancellationTokenSource = new CancellationTokenSource();
    }

    private protected CancellationToken CancellationToken => _cancellationTokenSource.Token;

    /// <summary>
    /// Creates a new instance of the <see cref="UltraProfiler"/> class.
    /// </summary>
    /// <returns>A new instance of the <see cref="UltraProfiler"/> class.</returns>
    /// <exception cref="PlatformNotSupportedException">Thrown when the current platform is not supported.</exception>
    public static UltraProfiler Create()
    {
        if (OperatingSystem.IsWindows())
        {
            return new UltraProfilerEtw();
        }

        if (OperatingSystem.IsLinux())
        {
            return new UltraProfilerLinux();
        }

        if (OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
        {
            return new UltraProfilerEventPipe();
        }

        throw new PlatformNotSupportedException("Only Windows, Linux or macOS+ARM64 are supported");
    }

    /// <summary>
    /// Requests to cancel the profiling session.
    /// </summary>
    /// <returns>True if the profiling session was already canceled; otherwise, false.</returns>
    public bool Cancel()
    {
        if (!CancelRequested)
        {
            CleanCancel = new ManualResetEvent(false);
            CancelRequested = true;
            return false;
        }
        else
        {
            StopRequested = true;

            // Make sure that we cancel any pending operations
            _cancellationTokenSource.Cancel();

            // Before really canceling, wait for the clean cancel to be done
            WaitForCleanCancel();
            return true;
        }
    }

    /// <summary>
    /// Releases all resources used by the <see cref="UltraProfiler"/> class.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        DisposeImpl();
        _cancellationTokenSource.Dispose();
        CleanCancel?.Dispose();
        CleanCancel = null;
    }

    private protected abstract void DisposeImpl();

    /// <summary>
    /// Determines whether the current process is running with elevated privileges.
    /// </summary>
    /// <returns>True if the current process is running with elevated privileges; otherwise, false.</returns>
    public static bool IsElevated()
    {
        if (OperatingSystem.IsMacOS()) return true;

        // Root, or a kernel that allows system-wide perf events to everyone
        if (OperatingSystem.IsLinux()) return Linux.PerfEventCollector.HasPerfAccess();

        return IsElevatedWindows();
    }

    /// <summary>
    /// The message explaining the privileges required by <see cref="IsElevated"/> on the current platform.
    /// </summary>
    public static string ElevationRequirement => OperatingSystem.IsLinux()
        ? "This command requires to run as root (sudo), or kernel.perf_event_paranoid <= 0"
        : "This command requires to run with administrator rights";

    private static bool IsElevatedWindows()
    {
        var isElevated = Microsoft.Diagnostics.Tracing.Session.TraceEventSession.IsElevated();
        return isElevated.HasValue && isElevated.Value;
    }

    /// <summary>
    /// Runs the profiler with the specified options.
    /// </summary>
    /// <param name="ultraProfilerOptions">The options for the profiler.</param>
    /// <returns>A task that represents the asynchronous operation. The task result contains the paths to the generated JSON files (one per process when profiling several processes).</returns>
    /// <exception cref="ArgumentException">Thrown when the options are invalid.</exception>
    /// <exception cref="InvalidOperationException">Thrown when a cancel request is received.</exception>
    public async Task<List<string>> Run(UltraProfilerOptions ultraProfilerOptions)
    {
        await using var cuda = ultraProfilerOptions.Cuda ? UltraCudaCapture.TryCreate(ultraProfilerOptions) : null;
        return await Run(ultraProfilerOptions, cuda).ConfigureAwait(false);
    }

    internal async Task<List<string>> Run(UltraProfilerOptions ultraProfilerOptions, UltraCudaCapture? cuda)
    {
        if (ultraProfilerOptions.Paused && ultraProfilerOptions.ShouldStartProfiling is null)
        {
            throw new ArgumentException("ShouldStartProfiling is required when Paused is set to true");
        }

        if (ultraProfilerOptions.DurationInSeconds < 0)
        {
            throw new ArgumentException("DurationInSeconds must be greater or equal to 0");
        }

        if (ultraProfilerOptions.DelayInSeconds < 0)
        {
            throw new ArgumentException("DelayInSeconds must be greater or equal to 0");
        }

        List<System.Diagnostics.Process> processList = new List<System.Diagnostics.Process>();
        if (ultraProfilerOptions.ProcessIds.Count > 0)
        {
            foreach (var pidToAttach in ultraProfilerOptions.ProcessIds)
            {
                try
                {
                    var process = System.Diagnostics.Process.GetProcessById(pidToAttach);
                    processList.Add(process);
                }
                catch (ArgumentException)
                {
                    throw new ArgumentException($"Unable to find Process with pid {pidToAttach}");
                }
            }
        }

        if (processList.Count == 0 && ultraProfilerOptions.ProgramPath is null)
        {
            throw new ArgumentException("pid is required or an executable with optional arguments");
        }

        string? processName = null;

        System.Diagnostics.Process? singleProcess = null;

        if (processList.Count == 1 && ultraProfilerOptions.ProgramPath is null)
        {
            singleProcess = processList[0];
            processName = singleProcess.ProcessName;
        }
        else if (ultraProfilerOptions.ProgramPath != null)
        {
            if (OperatingSystem.IsWindows() && !ultraProfilerOptions.ProgramPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Executable path {ultraProfilerOptions.ProgramPath} must end with .exe");
            }

            processName = Path.GetFileNameWithoutExtension(ultraProfilerOptions.ProgramPath);
        }

        TargetWaitingForExec = cuda is not null && OperatingSystem.IsLinux() && ultraProfilerOptions.DelayInSeconds == 0 && !ultraProfilerOptions.Paused;
        var currentTime = DateTime.Now;
        var baseName = processName != null ? $"ultra_{processName}_{currentTime:yyyy-MM-dd_HH_mm_ss}" : $"ultra_{currentTime:yyyy-MM-dd_HH_mm_ss}";

        // Append the pid for a single process that we are attaching to
        if (singleProcess is not null)
        {
            baseName = $"{baseName}_pid_{singleProcess.Id}";
        }

        ProfilerClock.Restart();
        LastTimeProgress = ProfilerClock.Elapsed;

        var runner = CreateRunner(ultraProfilerOptions, processList, baseName, singleProcess);
        var heapSnapshotFiles = new List<string>();
        DateTime captureStart, captureEnd;
        try
        {
            await runner.OnStart();
            {
                async Task<bool> StartRequestedProgram(bool deferCpuLaunch = false)
                {
                    // Start a command line process if needed
                    if (ultraProfilerOptions.ProgramPath is not null)
                    {
                        ProcessState processState;
                        try
                        {
                            processState = await StartProcess(runner, ultraProfilerOptions, cuda);
                        }
                        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException)
                            && !CancelRequested && cuda is not null)
                        {
                            if (!cuda.TryWithdrawLaunch()) throw;
                            (ultraProfilerOptions.LogWarning ?? ultraProfilerOptions.LogProgress)?.Invoke($"--cuda: {ex.Message} Starting the target with CPU profiling.");
                            await cuda.DisposeAsync().ConfigureAwait(false);
                            cuda = null;
                            TargetWaitingForExec = false;
                            if (deferCpuLaunch) return false;
                            processState = await StartProcess(runner, ultraProfilerOptions, null);
                        }
                        processList.Add(processState.Process);
                        // Append the pid for a single process that we are attaching to
                        if (singleProcess is null)
                        {
                            baseName = $"{baseName}_pid_{cuda?.TargetPid ?? processState.Process.Id}";
                            runner.BaseFileName = baseName;
                        }

                        singleProcess ??= processState.Process;
                    }
                    return true;
                }

                // If we have a delay, or we are asked to start paused, we start the process before the profiling starts
                // On macOS we always need to start the program before enabling profiling
                bool hasExplicitProgramHasStarted = ultraProfilerOptions.DelayInSeconds != 0.0 || ultraProfilerOptions.Paused || OperatingSystem.IsMacOS() || TargetWaitingForExec;
                if (hasExplicitProgramHasStarted)
                {
                    hasExplicitProgramHasStarted = await StartRequestedProgram(deferCpuLaunch: TargetWaitingForExec);
                    if (!TargetWaitingForExec) cuda?.ReleaseTarget();
                }

                // Wait for the process to start
                if (ultraProfilerOptions.Paused)
                {
                    while (!ultraProfilerOptions.ShouldStartProfiling!() && !CancelRequested && !StopRequested)
                    {
                    }

                    // If we have a cancel request, we don't start the profiling
                    if (CancelRequested || StopRequested)
                    {
                        throw new InvalidOperationException("CTRL+C requested");
                    }
                }

                await EnableProfiling(runner, ultraProfilerOptions);
                captureStart = DateTime.UtcNow;
                if (TargetWaitingForExec)
                {
                    cuda?.ReleaseTarget();
                    TargetWaitingForExec = false;
                }

                // If we haven't started the program yet, we start it now (for explicit program path)
                if (!hasExplicitProgramHasStarted)
                {
                    await StartRequestedProgram();
                }

                string DescribeProcess(Process process) => cuda is null
                    ? $"Process {(process == singleProcess ? processName : process.ProcessName)} ({process.Id})"
                    : $"{processName} ({cuda.TargetPid}) with Nsight Systems";
                foreach (var process in processList)
                {
                    ultraProfilerOptions.LogProgress?.Invoke($"Start Profiling {DescribeProcess(process)}");
                }

                // Collect the data until all processes have exited or there is a cancel request
                HashSet<Process> exitedProcessList = new();
                while (!CancelRequested)
                {
                    // Exit if we have reached the duration
                    if (ProfilerClock.Elapsed.TotalSeconds > ultraProfilerOptions.DurationInSeconds)
                    {
                        ultraProfilerOptions.LogProgress?.Invoke($"Stopping profiling, max duration reached at {ultraProfilerOptions.DurationInSeconds}s");
                        break;
                    }

                    if (ProfilerClock.Elapsed.TotalMilliseconds - LastTimeProgress.TotalMilliseconds > ultraProfilerOptions.UpdateLogAfterInMs)
                    {
                        var totalFileNameLength = runner.OnProfiling();

                        ultraProfilerOptions.LogStepProgress?.Invoke(singleProcess is not null
                            ? $"Profiling {DescribeProcess(singleProcess)} - {(int)ProfilerClock.Elapsed.TotalSeconds}s - {ByteSize.FromBytes(totalFileNameLength)}"
                            : $"Profiling {processList.Count} Processes - {(int)ProfilerClock.Elapsed.TotalSeconds}s - {ByteSize.FromBytes(totalFileNameLength)}");
                        LastTimeProgress = ProfilerClock.Elapsed;
                    }

                    await Task.Delay(ultraProfilerOptions.CheckDeltaTimeInMs);

                    foreach (var process in processList)
                    {
                        if (process.HasExited && (cuda is null || cuda.LauncherExited) && exitedProcessList.Add(process))
                        {
                            ultraProfilerOptions.LogProgress?.Invoke(cuda is null ? $"{DescribeProcess(process)} has exited" : "Nsight Systems has finished recording");
                        }
                    }

                    if (exitedProcessList.Count == processList.Count)
                    {
                        break;
                    }

                } // Needed for JIT Compile code that was already compiled.

                ultraProfilerOptions.LogProgress?.Invoke(singleProcess is not null ? $"End Profiling Process" : $"End Profiling {processList.Count} Processes");

                captureEnd = DateTime.UtcNow;
                await runner.OnStop();

                // After the profiling sessions stopped: the induced GC and the heap walk are not in the profile
                if (ultraProfilerOptions.HeapSnapshot && !StopRequested)
                {
                    // The monitored process for CUDA can be nsys. The heap walk belongs to its target.
                    using var cudaTarget = cuda?.OpenLiveTarget(captureEnd);
                    List<Process> heapTargets = cuda is null ? processList : cudaTarget is null ? [] : [cudaTarget];
                    foreach (var process in heapTargets)
                    {
                        // ..._pid_{pid}_heap.nettrace: the pid is the number before the postfix
                        var pidPostfix = $"_pid_{process.Id}";
                        var heapFile = $"{runner.BaseFileName}{(runner.BaseFileName.EndsWith(pidPostfix, StringComparison.Ordinal) ? "" : pidPostfix)}{UltraHeapSnapshot.FilePostfix}";
                        if (await UltraHeapSnapshot.TakeAsync(process, heapFile, ultraProfilerOptions, CancellationToken))
                        {
                            heapSnapshotFiles.Add(heapFile);
                        }
                    }
                }
            }
        }
        catch
        {
            await runner.OnCatch();
            throw;
        }
        finally
        {
            await runner.OnFinally();
            CleanCancel?.Set();
        }

        if (StopRequested)
        {
            throw new InvalidOperationException("CTRL+C requested");
        }

        // The CPU trace first (the Windows CLR rundown needs the target alive): exporting the Nsight report can take a while.
        var traceFiles = await runner.FinishFileToConvert();

        if (StopRequested)
        {
            throw new InvalidOperationException("CTRL+C requested");
        }

        // CPU capture has succeeded. Optional report processing cannot invoke the runner's capture-error cleanup.
        var cudaTrace = cuda is null ? null : await cuda.FinishAsync(captureStart, captureEnd, baseName, CancellationToken).ConfigureAwait(false);

        var jsonFinalFiles = new List<string>();
        List<int> capturedPids = cuda is null ? processList.Select(x => x.Id).ToList() : [cuda.TargetPid];
        if (traceFiles.Count > 0)
        {
            // With several processes, each gets its own file named like a single process profile
            try
            {
                if (cudaTrace is not null) traceFiles[0] = traceFiles[0] with { CudaTrace = cudaTrace };
                jsonFinalFiles = await Convert(baseName, [.. traceFiles, .. heapSnapshotFiles.Select(x => new UltraProfilerTraceFile(x))], capturedPids, ultraProfilerOptions,
                    (pid, name) => ultraProfilerOptions.BaseOutputFileName is { } output ? $"{output}_pid_{pid}" : $"ultra_{(name.Length > 0 ? $"{name}_" : "")}{currentTime:yyyy-MM-dd_HH_mm_ss}_pid_{pid}");
            }
            finally
            {
                if (!ultraProfilerOptions.KeepEtlIntermediateFiles)
                {
                    foreach (var heapFile in heapSnapshotFiles)
                    {
                        try
                        {
                            File.Delete(heapFile);
                        }
                        catch
                        {
                            // Ignore
                        }
                    }
                }
            }
        }

        await runner.OnFinalCleanup(capturedPids);

        return jsonFinalFiles;
    }


    private protected abstract ProfilerRunner CreateRunner(UltraProfilerOptions ultraProfilerOptions, List<Process> processList, string baseName, Process? singleProcess);

    /// <summary>
    /// Converts the ETL file to a compressed JSON file in the Firefox Profiler format.
    /// </summary>
    /// <param name="baseFileNameOutput">The base name of the output file.</param>
    /// <param name="traceFiles">The list of trace files to include in the conversion.</param>
    /// <param name="pIds">The list of process IDs to include in the conversion. With more than one, each process gets its own JSON file.</param>
    /// <param name="ultraProfilerOptions">The options for the profiler.</param>
    /// <param name="getProcessFileName">The base name of the output file of a process (pid, process name), when there is more than one process. Default is <c>{base}_pid_{pid}</c>.</param>
    /// <returns>A task that represents the asynchronous operation. The task result contains the paths to the generated JSON files.</returns>
    /// <exception cref="InvalidOperationException">Thrown when a stop request is received.</exception>
    public async Task<List<string>> Convert(string baseFileNameOutput, List<UltraProfilerTraceFile> traceFiles, List<int> pIds, UltraProfilerOptions ultraProfilerOptions, Func<int, string, string>? getProcessFileName = null)
    {
        var baseName = ultraProfilerOptions.BaseOutputFileName ?? baseFileNameOutput;
        if (pIds.Count <= 1)
        {
            var profile = UltraConverterToFirefox.Convert(traceFiles, ultraProfilerOptions, pIds);
            return [await WriteProfile($"{baseName}.json.gz", profile, ultraProfilerOptions)];
        }

        getProcessFileName ??= (pid, _) => $"{baseName}_pid_{pid}";
        var jsonFiles = new List<string>();
        foreach (var (pid, profile) in UltraConverterToFirefox.ConvertEachProcess(traceFiles, ultraProfilerOptions, pIds))
        {
            jsonFiles.Add(await WriteProfile($"{getProcessFileName(pid, profile.Meta.Product)}.json.gz", profile, ultraProfilerOptions));
        }

        return jsonFiles;
    }

    private async Task<string> WriteProfile(string jsonFinalFile, FirefoxProfiler.Profile profile, UltraProfilerOptions ultraProfilerOptions)
    {
        if (StopRequested)
        {
            throw new InvalidOperationException("CTRL+C requested");
        }

        ultraProfilerOptions.LogProgress?.Invoke($"Converting to Firefox Profiler JSON {Path.GetFileName(jsonFinalFile)}");
        await using var stream = File.Create(jsonFinalFile);
        await using var gzipStream = new GZipStream(stream, CompressionLevel.Optimal);
        await JsonSerializer.SerializeAsync(gzipStream, profile, FirefoxProfiler.JsonProfilerContext.Default.Profile);
        gzipStream.Flush();

        return jsonFinalFile;
    }

    private async Task EnableProfiling(ProfilerRunner runner, UltraProfilerOptions ultraProfilerOptions)
    {
        ProfilerClock.Restart();
        while (!CancelRequested)
        {
            var deltaInSecondsBeforeProfilingCanStart = ultraProfilerOptions.DelayInSeconds - ProfilerClock.Elapsed.TotalSeconds;

            if (deltaInSecondsBeforeProfilingCanStart <= 0)
            {
                break;
            }

            if (ProfilerClock.Elapsed.TotalMilliseconds - LastTimeProgress.TotalMilliseconds > ultraProfilerOptions.UpdateLogAfterInMs)
            {
                ultraProfilerOptions.LogStepProgress?.Invoke($"Delay before starting the profiler {deltaInSecondsBeforeProfilingCanStart:0.0}s");
                LastTimeProgress = ProfilerClock.Elapsed;
            }

            // We don't handle the case of the process being killed during the delay
            // As it complicates the check when we start the process right after enabling the profiling

            // The loop checking for the process to be killed will happen after anyway

            await Task.Delay(ultraProfilerOptions.CheckDeltaTimeInMs);
        }

        // In case of a cancel request during the delay, we assume that it is a CTRL+C and not a stop of the profiler, as we haven't started profiling yet
        if (CancelRequested)
        {
            throw new InvalidOperationException("CTRL+C requested");
        }

        await runner.OnEnablingProfiling();

        if (ultraProfilerOptions.LockContention)
        {
            ultraProfilerOptions.LogProgress?.Invoke(OperatingSystem.IsWindows()
                ? "Lock contention events enabled (--locks), with the stack of each wait"
                : "Lock contention events enabled (--locks), without the stacks of the waits (not recorded on Linux and macOS)");
        }

        // Reset the clock to account for the duration of the profiler
        ProfilerClock.Restart();
    }

    private protected async Task WaitForStaleFile(string file, UltraProfilerOptions options)
    {
        var clock = Stopwatch.StartNew();
        var startTime = clock.ElapsedMilliseconds;
        var fileInfo = new FileInfo(file);
        if (!fileInfo.Exists) return;
        var length = 0L;
        long lastTimeLogInMs = -1;
        while (true)
        {
            fileInfo.Refresh();
            var newLength = fileInfo.Length;
            if (newLength != length)
            {
                length = newLength;
            }
            else
            {
                break;
            }

            if (lastTimeLogInMs < 0 || (clock.ElapsedMilliseconds - lastTimeLogInMs) > options.UpdateLogAfterInMs)
            {
                options.WaitingFileToComplete?.Invoke(file);
                lastTimeLogInMs = clock.ElapsedMilliseconds;
            }

            if (clock.ElapsedMilliseconds - startTime > options.TimeOutAfterInMs)
            {
                options.WaitingFileToCompleteTimeOut?.Invoke(file);
                break;
            }

            await Task.Delay(options.CheckDeltaTimeInMs);
        }
    }

    private async Task<ProcessState> StartProcess(ProfilerRunner runner, UltraProfilerOptions ultraProfilerOptions, UltraCudaCapture? cuda)
    {
        var mode = ultraProfilerOptions.ConsoleMode;

        var process = new Process();

        var startInfo = process.StartInfo;
        startInfo.FileName = ultraProfilerOptions.ProgramPath;

        foreach (var arg in ultraProfilerOptions.Arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        ultraProfilerOptions.LogProgress?.Invoke($"Starting Process {startInfo.FileName} {string.Join(" ", startInfo.ArgumentList)}");
        cuda?.WrapLaunch(startInfo);

        if (ultraProfilerOptions.ProgramStarter is { } programStarter)
        {
            // The CUDA launcher routes the application's two streams separately.
            if (cuda is not null) startInfo.WindowStyle = ProcessWindowStyle.Hidden;
            // The program is started by someone else (e.g. the non-elevated ultra that started this elevated one):
            // the console mode and the output redirection are its responsibility
            if (runner.OnPrepareStartProcess != null)
            {
                await runner.OnPrepareStartProcess(startInfo);
            }

            process.Dispose();
            process = await programStarter(startInfo);
        }
        else if (mode == UltraProfilerConsoleMode.Silent && cuda is null)
        {
            startInfo.UseShellExecute = true;
            startInfo.CreateNoWindow = true;
            startInfo.WindowStyle = ProcessWindowStyle.Hidden;

            if (runner.OnPrepareStartProcess != null)
            {
                await runner.OnPrepareStartProcess(startInfo);
            }

            process.Start();
        }
        else
        {
            startInfo.UseShellExecute = false;
            startInfo.CreateNoWindow = true;
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;
            startInfo.RedirectStandardInput = true;

            process.OutputDataReceived += (sender, args) =>
            {
                if (args.Data != null)
                {
                    if (cuda is null) ultraProfilerOptions.ProgramLogStdout?.Invoke(args.Data);
                    else ultraProfilerOptions.LogProgress?.Invoke($"Nsight Systems: {args.Data}");
                }
            };

            process.ErrorDataReceived += (sender, args) =>
            {
                if (args.Data != null)
                {
                    if (cuda is null) ultraProfilerOptions.ProgramLogStderr?.Invoke(args.Data);
                    else ultraProfilerOptions.LogProgress?.Invoke($"Nsight Systems: {args.Data}");
                }
            };

            if (runner.OnPrepareStartProcess != null)
            {
                await runner.OnPrepareStartProcess(startInfo);
            }

            process.Start();

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }

        // Wait on the process Ultra started (nsys exits on detach even when the target continues).
        var target = cuda is null ? process : await cuda.GetTargetAsync(process, CancellationToken).ConfigureAwait(false);
        var state = new ProcessState(target);

        // Make sure to call WaitForExit
        var thread = new Thread(() =>
        {
            try
            {
                process.WaitForExit();
                state.HasExited = true;
            }
            catch
            {
                // ignore
            }
        })
        {
            Name = "Ultra-ProcessWaitForExit",
            IsBackground = true
        };
        thread.Start();

        if (runner.OnProcessStarted != null)
        {
            await runner.OnProcessStarted(target);
        }

        return state;
    }

    private void WaitForCleanCancel()
    {
        if (CleanCancel is not null)
        {
            CleanCancel.WaitOne();
            CleanCancel.Dispose();
            CleanCancel = null;
        }
    }

    private protected class ProfilerRunner(string baseFileName)
    {
        // Can be updated after the profiled process is started (to append the pid)
        public string BaseFileName { get; set; } = baseFileName;

        public required Func<Task> OnStart;

        public required Func<Task> OnEnablingProfiling;

        public required Func<long> OnProfiling;

        public required Func<Task> OnStop;

        public Func<ProcessStartInfo, Task>? OnPrepareStartProcess;

        public Func<Process, Task>? OnProcessStarted;

        public required Func<Task> OnCatch;

        public required Func<Task> OnFinally;

        public required Func<Task<List<UltraProfilerTraceFile>>> FinishFileToConvert;

        public required Func<List<int>, Task> OnFinalCleanup;
    }

    private protected class ProcessState
    {
        public ProcessState(Process process)
        {
            Process = process;
        }

        public readonly Process Process;

        public bool HasExited;
    }
}