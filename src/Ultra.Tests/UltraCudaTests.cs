// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Ultra.Core;
using Ultra.Core.Linux;

namespace Ultra.Tests;

[TestClass]
public class UltraCudaTests : VerifyBase
{
    [TestMethod]
    public async Task LinuxLaunchRegistersTheExecPidAndPreservesArguments()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("Linux launch protocol");

        const string argument = "space ' quote $HOME ; *";
        var target = new ProcessStartInfo("/bin/sh");
        foreach (var arg in new[] { "-c", """printf '%s\n' "$$" "$1" """, "app", argument })
            target.ArgumentList.Add(arg);

        using var launcher = new Process();
        var lines = new List<string>();
        await using var capture = UltraCudaCapture.TryCreate(new() { Cuda = true, ProgramPath = target.FileName,
            ConsoleMode = UltraProfilerConsoleMode.Raw, ProgramLogStdout = lines.Add },
            "/bin/sh", () => true, "sqlite3");
        Assert.IsNotNull(capture);
        capture.WrapLaunch(target);

        // Stand in for nsys: ignore its options, start the real command as a child and wait for it.
        // This exercises the actual launch protocol without requiring hardware or perf permissions in CI.
        launcher.StartInfo = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, UseShellExecute = false };
        launcher.StartInfo.ArgumentList.Add("-c");
        launcher.StartInfo.ArgumentList.Add("""while [ "$#" -gt 0 ] && [ "$1" != /bin/sh ]; do shift; done; "$@" & wait""");
        launcher.StartInfo.ArgumentList.Add("nsys");
        foreach (var arg in target.ArgumentList) launcher.StartInfo.ArgumentList.Add(arg);
        launcher.Start();
        using var child = await capture.GetTargetAsync(launcher, CancellationToken.None);
        try
        {
            Assert.AreNotEqual(launcher.Id, child.Id);
            Assert.IsFalse(child.HasExited);
        }
        finally
        {
            capture.ReleaseTarget();
            await launcher.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        await capture.DisposeAsync();
        CollectionAssert.AreEqual(new[] { child.Id.ToString(), argument }, lines);
        Assert.AreEqual("", await launcher.StandardOutput.ReadToEndAsync());
    }

    [TestMethod]
    public async Task WindowsLaunchPreservesShortLivedTargetPidAndOutput()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows launch protocol");
        var stdout = new List<string>();
        var stderr = new List<string>();
        var warnings = new List<string>();
        var options = new UltraProfilerOptions { ProgramPath = "cmd.exe", ConsoleMode = UltraProfilerConsoleMode.Raw,
            ProgramLogStdout = stdout.Add, ProgramLogStderr = stderr.Add, LogWarning = warnings.Add };
        // The Python of the Nsight that --cuda would use (the newest install): an older one may not even start.
        var nsys = UltraCudaCapture.FindWindowsNsys();
        var python = nsys is null ? null : Path.Combine(Path.GetDirectoryName(UltraCudaCapture.WindowsPython(nsys))!, "python.exe");
        if (python is not null && !File.Exists(python)) (nsys, python) = (null, null);
        python ??=(Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Where(dir => Path.IsPathFullyQualified(dir) && !dir.EndsWith("WindowsApps", StringComparison.OrdinalIgnoreCase))
            .Select(dir => Path.Combine(dir, "python.exe")).FirstOrDefault(File.Exists);
        if (python is null) Assert.Inconclusive("Python is required to exercise the Nsight Windows launch script");
        await using var capture = UltraCudaCapture.TryCreate(options, nsys ?? Path.Combine(Path.GetTempPath(), "nsys.exe"), () => true, "sqlite3");
        Assert.IsNotNull(capture);
        var pythonw = Path.Combine(Path.GetDirectoryName(python)!, "pythonw.exe");
        const string argument = "space ' quote \" and \\";
        var info = new ProcessStartInfo(python);
        const string probe = """
            import ctypes, os, sys
            console = ctypes.windll.kernel32.GetConsoleWindow
            console.restype = ctypes.c_void_p
            visible = ctypes.windll.user32.IsWindowVisible
            visible.argtypes = [ctypes.c_void_p]
            print(visible(console()), os.getpid())
            print(sys.argv[1])
            print('error', file=sys.stderr)
            """;
        foreach (var arg in new[] { "-I", "-c", probe, argument }) info.ArgumentList.Add(arg);
        capture.WrapLaunch(info);
        if (nsys is not null && File.Exists(pythonw)) CollectionAssert.Contains(info.ArgumentList, pythonw);
        var child = new ProcessStartInfo(File.Exists(pythonw) ? pythonw : python) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in info.ArgumentList.SkipWhile(arg => arg != "-I")) child.ArgumentList.Add(arg);
        using var launcher = Process.Start(child)!;
        await launcher.WaitForExitAsync();
        Assert.AreEqual(0, launcher.ExitCode, await launcher.StandardError.ReadToEndAsync());
        await capture.GetTargetAsync(launcher, CancellationToken.None);
        await capture.DisposeAsync();
        CollectionAssert.AreEqual(new[] { $"0 {capture.TargetPid}", argument }, stdout, string.Join("\n", warnings));
        CollectionAssert.AreEqual(new[] { "error" }, stderr);
        Assert.AreNotEqual(launcher.Id, capture.TargetPid);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task WindowsLauncherEndsTheNsightAgentOnlyAfterUltraDetached(bool detached)
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows launch protocol");
        var python = FindWindowsPython();
        if (python is null) Assert.Inconclusive("Python is required to exercise the Nsight Windows launch script");
        var directory = Directory.CreateTempSubdirectory();
        Process? agent = null;
        try
        {
            // Stand in for the Nsight agent, the parent of the launch script: a copy of cmd.exe named nsys.exe that
            // starts the script, then lingers like the real agent does after "nsys shutdown".
            var nsys = Path.Combine(directory.FullName, "nsys.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), nsys);
            var release = Path.Combine(directory.FullName, "release");
            var options = new UltraProfilerOptions { ProgramPath = python, ConsoleMode = UltraProfilerConsoleMode.Silent };
            var capture = UltraCudaCapture.TryCreate(options, nsys, () => true, "sqlite3");
            Assert.IsNotNull(capture);
            await using (capture)
            {
                var info = new ProcessStartInfo(python);
                foreach (var arg in new[] { "-I", "-c", $"import os, time\nwhile not os.path.exists(r'{release}'): time.sleep(0.02)" })
                    info.ArgumentList.Add(arg);
                capture.WrapLaunch(info);
                var script = string.Join(" ", info.ArgumentList.SkipWhile(arg => arg != "-I").Select(arg => $"\"{arg}\""));
                // "set /p" waits on the open stdin pipe in cmd itself: no child process outlives a terminated agent.
                agent = Process.Start(new ProcessStartInfo(nsys, $"/d /s /c \"\"{python}\" {script} & set /p wait=\"")
                    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true })!;

                // An exited stand-in for the nsys CLI: Ultra then reads the published pid and has nothing to stop.
                var control = Path.GetDirectoryName(info.ArgumentList.Single(arg => arg.StartsWith("--output="))["--output=".Length..])!;
                var clock = Stopwatch.StartNew();
                while (!File.Exists(Path.Combine(control, "pid")) && !agent.HasExited && clock.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
                using var cli = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c exit 0") { CreateNoWindow = true })!;
                await cli.WaitForExitAsync();
                await capture.GetTargetAsync(cli, CancellationToken.None);
                using var target = Process.GetProcessById(capture.TargetPid);

                // Ultra removes its control directory when it is done with a target that still runs.
                if (detached) await capture.DisposeAsync();
                File.WriteAllText(release, "");
                await target.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                if (detached)
                {
                    await agent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                else
                {
                    // Nsight still has to write its report: the agent of an attached capture is left alone.
                    await Task.Delay(1000);
                    Assert.IsFalse(agent.HasExited);
                }
            }
        }
        finally
        {
            if (agent is { HasExited: false }) agent.Kill(entireProcessTree: true);
            agent?.StandardInput.Close();
            agent?.WaitForExit();
            agent?.Dispose();
            directory.Delete(recursive: true);
        }
    }

    // The Python of the Nsight that --cuda would use (the newest install), or one on PATH.
    private static string? FindWindowsPython()
    {
        var nsys = UltraCudaCapture.FindWindowsNsys();
        var python = nsys is null ? null : Path.Combine(Path.GetDirectoryName(UltraCudaCapture.WindowsPython(nsys))!, "python.exe");
        if (python is not null && File.Exists(python)) return python;
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Where(dir => Path.IsPathFullyQualified(dir) && !dir.EndsWith("WindowsApps", StringComparison.OrdinalIgnoreCase))
            .Select(dir => Path.Combine(dir, "python.exe")).FirstOrDefault(File.Exists);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public async Task RunKeepsCpuProfileAndUsesTargetPidWhenCudaReportFails(bool delayed, bool reportExists)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) Assert.Inconclusive("CUDA launch platforms");
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var warnings = new List<string>();
            string? control = null;
            int? publishedPid = null;
            using var profiler = new RecordingProfiler(directory.FullName);
            var options = new UltraProfilerOptions
            {
                Cuda = true, ProgramPath = OperatingSystem.IsWindows() ? "app.exe" : "/bin/true",
                CheckDeltaTimeInMs = 1, DelayInSeconds = delayed ? 0.05 : 0,
                BaseOutputFileName = Path.Combine(directory.FullName, "result"), LogWarning = warnings.Add,
                ProgramStarter = info =>
                {
                    profiler.Events.Add("launch");
                    control = Path.GetDirectoryName(info.ArgumentList.Single(arg => arg.StartsWith("--output="))["--output=".Length..])!;
                    if (reportExists) File.WriteAllText(Path.Combine(control, "capture.nsys-rep"), "test report");
                    if (OperatingSystem.IsWindows())
                    {
                        // Publish a pid independently of the short-lived Nsight stand-in.
                        using var target = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c exit 0") { CreateNoWindow = true })!;
                        publishedPid = target.Id;
                        File.WriteAllText(Path.Combine(control, "pid"), target.Id.ToString());
                        target.WaitForExit();
                        return Task.FromResult(Process.Start(new ProcessStartInfo("cmd.exe", "/d /c exit 0") { CreateNoWindow = true })!);
                    }
                    var shell = new ProcessStartInfo("/bin/sh");
                    foreach (var arg in info.ArgumentList.SkipWhile(arg => arg != "/bin/sh").Skip(1)) shell.ArgumentList.Add(arg);
                    return Task.FromResult(Process.Start(shell)!);
                },
            };
            await using var cuda = UltraCudaCapture.TryCreate(options, Path.Combine(directory.FullName, "missing-nsys"), () => true, "missing-sqlite");
            Assert.IsNotNull(cuda);
            profiler.TargetPid = () => cuda.TargetPid;
            profiler.OnEnable = () =>
            {
                if (OperatingSystem.IsLinux()) Assert.AreEqual(delayed, File.Exists(Path.Combine(control!, "ready")));
            };
            var files = await profiler.Run(options, cuda);
            var pid = cuda.TargetPid;
            Assert.IsGreaterThan(0, pid);
            if (OperatingSystem.IsWindows()) Assert.AreEqual(publishedPid, pid);
            var early = delayed || OperatingSystem.IsLinux();
            CollectionAssert.AreEqual(early ? new[] { "launch", "enable", "stop", "cleanup" } : new[] { "enable", "launch", "stop", "cleanup" }, profiler.Events);
            StringAssert.EndsWith(profiler.StoppedBaseName!, $"_pid_{pid}");
            CollectionAssert.AreEqual(new[] { pid }, profiler.CleanupPids);
            Assert.IsTrue(warnings.Any(w => w.Contains("Continuing with the CPU profile")));
            using var compressed = File.OpenRead(files.Single());
            using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
            using var json = JsonDocument.Parse(gzip);
            var threads = json.RootElement.GetProperty("threads").EnumerateArray().ToArray();
            Assert.IsTrue(threads.Any(t => t.GetProperty("pid").GetString() == pid.ToString()));
            Assert.IsFalse(threads.Any(t => t.GetProperty("name").GetString()!.StartsWith("CUDA")));
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task NsightLaunchFailureStartsTargetOnceUnderCpuProfiler()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) Assert.Inconclusive("CUDA launch platforms");
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var profiler = new RecordingProfiler(directory.FullName);
            var target = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/true";
            var options = new UltraProfilerOptions { ProgramPath = target, CheckDeltaTimeInMs = 1,
                BaseOutputFileName = Path.Combine(directory.FullName, "cpu") };
            if (OperatingSystem.IsWindows()) options.Arguments.AddRange(["/d", "/c", "exit", "0"]);
            options.ProgramStarter = info =>
            {
                if (info.FileName != target) throw new InvalidOperationException("nsys could not start");
                profiler.Events.Add("launch");
                var process = Process.Start(info)!;
                profiler.TargetPid = () => process.Id;
                return Task.FromResult(process);
            };
            profiler.OnEnable = () => { };
            await using var cuda = UltraCudaCapture.TryCreate(options, Path.Combine(directory.FullName, "nsys"), () => true, "sqlite");
            Assert.IsNotNull(cuda);
            var files = await profiler.Run(options, cuda);
            Assert.IsTrue(File.Exists(files.Single()));
            CollectionAssert.AreEqual(new[] { "enable", "launch", "stop", "cleanup" }, profiler.Events);
            CollectionAssert.AreEqual(new[] { profiler.TargetPid() }, profiler.CleanupPids);
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class RecordingProfiler(string directory) : UltraProfiler
    {
        internal List<string> Events { get; } = [];
        internal List<int> CleanupPids = [];
        internal string? StoppedBaseName;
        internal Func<int> TargetPid = null!;
        internal Action OnEnable = null!;
        private protected override void DisposeImpl() { }

        private protected override ProfilerRunner CreateRunner(UltraProfilerOptions options, List<Process> processes, string baseName, Process? singleProcess)
        {
            var file = Path.Combine(directory, "cpu.ultraperf");
            ProfilerRunner runner = null!;
            runner = new(baseName)
            {
                OnStart = () => Task.CompletedTask,
                OnEnablingProfiling = () => { Events.Add("enable"); OnEnable(); return Task.CompletedTask; },
                OnProfiling = () => 0,
                OnStop = () =>
                {
                    Events.Add("stop");
                    StoppedBaseName = runner.BaseFileName;
                    var header = new UltraPerfHeader { CpuCount = 1, SamplingPeriodNs = 1_000_000,
                        SampleType = PerfEventCollector.SampleType, StartUtcTicks = DateTime.UtcNow.Ticks };
                    using var writer = new UltraPerfFileWriter(file, header);
                    var pid = TargetPid();
                    writer.WriteFrame(UltraPerfFrameKind.CommSnapshot, 0, 0, UltraPerfPayload.EncodeComm(new(pid, pid, "app")));
                    writer.WriteFrame(UltraPerfFrameKind.End, 0, 0, UltraPerfPayload.EncodeEnd(new(0, 0, 0, 30_000_000)));
                    return Task.CompletedTask;
                },
                OnCatch = () => { File.Delete(file); return Task.CompletedTask; },
                OnFinally = () => Task.CompletedTask,
                FinishFileToConvert = () => Task.FromResult<List<UltraProfilerTraceFile>>([new(file)]),
                OnFinalCleanup = pids => { Events.Add("cleanup"); CleanupPids = pids; return Task.CompletedTask; },
            };
            return runner;
        }
    }

    [TestMethod]
    public void LinuxConverterPlacesCudaEventsOnThePerfClockForTheCapturedPid()
    {
        const int pid = 314;
        var startUtc = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc).AddTicks(1234);
        var header = new UltraPerfHeader
        {
            CpuCount = 1, SamplingPeriodNs = 1_000_000, SampleType = PerfEventCollector.SampleType,
            StartMonotonicNs = 17_000_000, StartUtcTicks = startUtc.Ticks,
        };
        var file = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.ultraperf");
        try
        {
            using (var writer = new UltraPerfFileWriter(file, header))
            {
                writer.WriteFrame(UltraPerfFrameKind.CommSnapshot, 0, 0, UltraPerfPayload.EncodeComm(new(pid, pid, "app")));
                writer.WriteFrame(UltraPerfFrameKind.End, 0, 0, UltraPerfPayload.EncodeEnd(new(0, 0, 0, 30_000_000)));
            }
            var start = UltraCudaTrace.UnixNanoseconds(startUtc) + 2_500_000;
            var cuda = new UltraCudaTrace(pid);
            cuda.Add(start, start + 1250, 0, 1, 7, "kernel", 10, null);
            cuda.Add(start + 3000, start + 4000, 0, 1, 7, "Memcpy Device-to-Host", 11, 4);
            var trace = new UltraProfilerTraceFile(file) { CudaTrace = cuda };
            var profile = UltraConverterToFirefox.Convert([trace], new(), [pid]);
            var gpu = profile.Threads.Single(thread => thread.Name.StartsWith("CUDA", StringComparison.Ordinal));
            Assert.AreEqual("314", gpu.Pid);
            Assert.AreEqual(2.5, gpu.Markers.StartTime[0]!.Value, 1e-10);
            Assert.AreEqual(2.50125, gpu.Markers.EndTime[0]!.Value, 1e-10);
            CollectionAssert.AreEqual(new[] { "kernel", "Memcpy Device-to-Host" }, gpu.StringArray);
            var sidecar = file + UltraCudaTrace.FileSuffix;
            File.WriteAllLines(sidecar, [
                """{"version":1,"pid":314}""",
                FormattableString.Invariant($"[{start},{start + 1250},0,1,7,\"kernel\",10,null]"),
                FormattableString.Invariant($"[{start + 3000},{start + 4000},0,1,7,\"Memcpy Device-to-Host\",11,4]"),
            ]);
            var inputs = new List<UltraProfilerTraceFile> { new(file), new(sidecar) };
            var replay = UltraConverterToFirefox.Convert(inputs, new(), [pid]);
            Assert.AreEqual(JsonSerializer.Serialize(profile, FirefoxProfiler.JsonProfilerContext.Default.Profile),
                JsonSerializer.Serialize(replay, FirefoxProfiler.JsonProfilerContext.Default.Profile));
            var other = UltraConverterToFirefox.Convert(inputs, new(), [pid + 1]);
            Assert.IsFalse(other.Threads.Any(thread => thread.Name.StartsWith("CUDA", StringComparison.Ordinal)));
        }
        finally { File.Delete(file); File.Delete(file + UltraCudaTrace.FileSuffix); }
    }

    [TestMethod]
    public async Task LockedCudaScratchFileLeavesOriginalErrorIntact()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows file sharing");
        var warnings = new List<string>();
        var options = new UltraProfilerOptions { ProgramPath = "app.exe", LogWarning = warnings.Add };
        var capture = UltraCudaCapture.TryCreate(options, Path.Combine(Path.GetTempPath(), "nsys.exe"), () => true, "sqlite3");
        Assert.IsNotNull(capture);
        var launch = new ProcessStartInfo(options.ProgramPath);
        capture.WrapLaunch(launch);
        var directory = Path.GetDirectoryName(launch.ArgumentList.Single(arg => arg.EndsWith("launch.py")))!;
        try
        {
            using var locked = File.Open(Path.Combine(directory, "locked"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            {
                await using (capture) throw new InvalidDataException("original failure");
            });
            Assert.AreEqual("original failure", error.Message);
            Assert.IsTrue(warnings.Any(w => w.Contains(directory)));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [TestMethod]
    public async Task FailedCudaControlCommandDoesNotReplaceTheCaptureError()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) Assert.Inconclusive("CUDA launch platforms");
        var warnings = new List<string>();
        var options = new UltraProfilerOptions { ProgramPath = "app.exe", LogWarning = warnings.Add };
        var capture = UltraCudaCapture.TryCreate(options, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), () => true, "sqlite3");
        Assert.IsNotNull(capture);
        using var launcher = Process.GetCurrentProcess();
        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
        {
            await using var lifetime = capture;
            var launch = new ProcessStartInfo(options.ProgramPath);
            capture.WrapLaunch(launch);
            var directory = Path.GetDirectoryName(launch.ArgumentList.Single(arg => arg.StartsWith("--output="))["--output=".Length..])!;
            File.WriteAllText(Path.Combine(directory, "pid"), launcher.Id.ToString());
            using var target = await capture.GetTargetAsync(launcher, CancellationToken.None);
            throw new InvalidDataException("CPU capture failed first");
        });
        Assert.AreEqual("CPU capture failed first", error.Message);
        Assert.IsTrue(warnings.Any(w => w.Contains("Could not stop")));
    }

    [TestMethod]
    public async Task SqliteFailureDiscardsPartialGpuRowsAndPreservesCpuFallback()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Uses executable shell tools");
            return;
        }
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var sqlite = Path.Combine(directory.FullName, "sqlite3");
            File.WriteAllText(sqlite, "#!/bin/sh\necho '[1,2,0,1,7,\"partial\",1,null]'\necho 'query failed' >&2\nexit 1\n");
            File.SetUnixFileMode(sqlite, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var warnings = new List<string>();
            var options = new UltraProfilerOptions { ProgramPath = "/bin/true", LogWarning = warnings.Add };
            await using var capture = UltraCudaCapture.TryCreate(options, "/bin/true", () => true, sqlite);
            Assert.IsNotNull(capture);
            var launch = new ProcessStartInfo(options.ProgramPath);
            capture.WrapLaunch(launch);
            var output = launch.ArgumentList.Single(arg => arg.StartsWith("--output="))["--output=".Length..];
            File.WriteAllText(output + ".nsys-rep", "report");
            Assert.IsNull(await capture.FinishAsync(DateTime.UtcNow, DateTime.UtcNow, "unused", CancellationToken.None));
            StringAssert.Contains(warnings.Single(), "query failed");
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task LinuxGateTimeoutReportsThatTheTargetNeverStarted()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("Linux launch protocol");
        var options = new UltraProfilerOptions { ProgramPath = "/bin/true" };
        await using var capture = UltraCudaCapture.TryCreate(options, "/bin/false", () => true, "sqlite3");
        Assert.IsNotNull(capture);
        var info = new ProcessStartInfo(options.ProgramPath);
        capture.WrapLaunch(info);
        var shell = new ProcessStartInfo("/bin/sh");
        var args = info.ArgumentList.SkipWhile(x => x != "/bin/sh").Skip(1).ToArray();
        args[1] = "sleep() { :; }\n" + args[1];
        foreach (var arg in args) shell.ArgumentList.Add(arg);
        using var launcher = Process.Start(shell)!;
        await launcher.WaitForExitAsync();
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            capture.FinishAsync(DateTime.UtcNow, DateTime.UtcNow, "unused", CancellationToken.None));
        StringAssert.Contains(error.Message, "timed out waiting for Ultra to release the target");
    }

    [TestMethod]
    public async Task StreamTracksAlignWithEtwAndKeepGpuIntervalsOutOfCpuSamples()
    {
        var epoch = DateTime.UnixEpoch.AddYears(55);
        var origin = (epoch.Ticks - DateTime.UnixEpoch.Ticks) * 100;
        var trace = new UltraCudaTrace(42);
        trace.Add(origin + 200, origin + 1400, 0, 1, 7, "vectorAdd", 17, null);
        trace.Add(origin + 900, origin + 2100, 0, 2, 7, "Memcpy Device-to-Host", 18, 4096);
        trace.Add(origin + 3200, origin + 4000, 0, 1, 7, "vectorAdd", 19, null);
        var profile = new FirefoxProfiler.Profile();
        profile.Meta.Categories = [];
        profile.Meta.InitialVisibleThreads = [0];
        profile.Threads.Add(new() { Name = "CPU" });

        trace.AddTracks(profile, "workload", epoch);

        Assert.AreEqual(3, profile.Threads.Count);
        var kernel = profile.Threads[1];
        Assert.AreNotEqual(kernel.Tid, profile.Threads[2].Tid);
        Assert.AreEqual("42", kernel.Pid);
        Assert.AreEqual(0, kernel.Samples.Length);
        Assert.AreEqual(2, kernel.Markers.Length);
        Assert.AreEqual(0.0002, kernel.Markers.StartTime[0]!.Value, 1e-10);
        Assert.AreEqual(0.0014, kernel.Markers.EndTime[0]!.Value, 1e-10);
        CollectionAssert.AreEqual(new[] { "vectorAdd" }, kernel.StringArray);
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, profile.Meta.InitialVisibleThreads);
        Assert.AreEqual(4096L, profile.Threads[2].Markers.Data[0]!.ExtensionData!["bytes"]);
        await Verify(JsonSerializer.Serialize(profile, new JsonSerializerOptions(FirefoxProfiler.JsonProfilerContext.Default.Options) { WriteIndented = true }));
    }

    [TestMethod]
    public void MissingCudaPrerequisitesLogAndFallBack()
    {
        var messages = new List<string>();
        var options = new UltraProfilerOptions { Cuda = true, ProgramPath = "app.exe", LogWarning = messages.Add };
        Assert.IsNull(UltraCudaCapture.TryCreate(options, null, () => throw new AssertFailedException(), null));
        StringAssert.Contains(messages.Single(), "Nsight Systems");
        messages.Clear();
        Assert.IsNull(UltraCudaCapture.TryCreate(options, "nsys", () => false, "sqlite3"));
        StringAssert.Contains(messages.Single(), "CUDA-capable GPU");
        messages.Clear();
        Assert.IsNull(UltraCudaCapture.TryCreate(options, "nsys", () => true, null));
        StringAssert.Contains(messages.Single(), "sqlite3");
    }

    [TestMethod]
    public void EmptyCudaCaptureLeavesCpuTracksAndMarkerSchemaIntact()
    {
        var profile = new FirefoxProfiler.Profile();
        profile.Threads.Add(new() { Name = "CPU" });
        new UltraCudaTrace(42).AddTracks(profile, "app", DateTime.UnixEpoch);
        Assert.AreEqual(1, profile.Threads.Count);
        Assert.AreEqual(0, profile.Meta.MarkerSchema.Count);
    }

    [TestMethod]
    public void CudaCaptureRejectsPausedBeforeCheckingPrerequisites()
    {
        var options = new UltraProfilerOptions { Cuda = true, ProgramPath = "app.exe", Paused = true };
        var error = Assert.ThrowsExactly<ArgumentException>(() => UltraCudaCapture.TryCreate(options, null, () => throw new AssertFailedException(), null));
        StringAssert.Contains(error.Message, "--paused");
    }

    [TestMethod]
    public async Task LaunchNeverClaimedCanBeWithdrawnEvenWithoutItsPendingFile()
    {
        var options = new UltraProfilerOptions { ProgramPath = "app.exe" };
        await using var capture = UltraCudaCapture.TryCreate(options, "nsys", () => true, "sqlite3");
        Assert.IsNotNull(capture);
        var launch = new ProcessStartInfo(options.ProgramPath);
        capture.WrapLaunch(launch);
        var control = Path.GetDirectoryName(launch.ArgumentList.Single(arg => arg.StartsWith("--output="))["--output=".Length..])!;

        // Writing "pending" failed (or it was already withdrawn): nothing can start the target, Ultra may fall back.
        File.Delete(Path.Combine(control, "pending"));
        Assert.IsTrue(capture.TryWithdrawLaunch());

        // The wrapper claimed the launch: the target may run, Ultra must not start a second one.
        File.WriteAllText(Path.Combine(control, "claimed"), "");
        Assert.IsFalse(capture.TryWithdrawLaunch());
    }

    [TestMethod]
    public void CudaCaptureRequiresALaunchBeforeCheckingPrerequisites()
    {
        var options = new UltraProfilerOptions { Cuda = true };
        options.ProcessIds.Add(42);
        var error = Assert.ThrowsExactly<ArgumentException>(() => UltraCudaCapture.TryCreate(options, null, () => throw new AssertFailedException(), null));
        StringAssert.Contains(error.Message, "--cuda requires launching");
    }
}
