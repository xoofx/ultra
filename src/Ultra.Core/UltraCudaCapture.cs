// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Ultra.Core;

/// <summary>One target-scoped Nsight Systems collection alongside ETW or Linux perf.</summary>
internal sealed class UltraCudaCapture : IAsyncDisposable
{
    private readonly string _nsys;
    private readonly string _sqlite;
    private readonly string _directory;
    private readonly UltraProfilerOptions _options;
    private readonly string _session = $"UltraCuda{Guid.NewGuid():N}";
    private Process? _launcher;
    internal int TargetPid { get; private set; }
    private bool _finished;
    private volatile bool _outputComplete;
    private readonly CancellationTokenSource _outputCancellation = new();
    private Task _programOutput = Task.CompletedTask;

    private UltraCudaCapture(UltraProfilerOptions options, string nsys, string sqlite)
    {
        _options = options;
        _nsys = nsys;
        _sqlite = sqlite;
        _directory = Directory.CreateTempSubdirectory("ultra-cuda-").FullName;
    }

    internal static UltraCudaCapture? TryCreate(UltraProfilerOptions options)
    {
        ValidateLaunch(options);
        try
        {
            return Discover(options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Finding Nsight or creating the control directory must not prevent the CPU profile.
            (options.LogWarning ?? options.LogProgress)?.Invoke($"--cuda: {ex.Message} Continuing with CPU profiling.");
            return null;
        }
    }

    private static UltraCudaCapture? Discover(UltraProfilerOptions options)
    {
        if (OperatingSystem.IsLinux())
        {
            var nsysPath = FindOnPath("nsys");
            string? sqlitePath = null;
            if (nsysPath is not null)
            {
                var binary = File.ResolveLinkTarget(nsysPath, returnFinalTarget: true)?.FullName ?? nsysPath;
                var directory = Path.GetDirectoryName(binary)!;
                var target = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "target-linux-sbsa-armv8" : "target-linux-x64";
                // Nsight ships a sqlite3 beside the real CLI. Some installations expose a wrapper in bin/.
                sqlitePath = new[] { Path.Combine(directory, "sqlite3"), Path.Combine(directory, "..", target, "sqlite3") }
                    .FirstOrDefault(IsLinuxExecutable) ?? FindOnPath("sqlite3");
            }
            return TryCreate(options, nsysPath, HasCudaDevice, sqlitePath);
        }
        if (!OperatingSystem.IsWindows())
        {
            (options.LogWarning ?? options.LogProgress)?.Invoke("--cuda is available on Windows and Linux. Continuing with CPU profiling.");
            return null;
        }
        var nsys = FindWindowsNsys();
        if (nsys is not null && !File.Exists(WindowsPython(nsys)))
        {
            (options.LogWarning ?? options.LogProgress)?.Invoke("--cuda: the Nsight Systems Python launcher is missing. Continuing with CPU profiling.");
            return null;
        }
        return TryCreate(options, nsys, HasCudaDevice, nsys is null ? null : Path.Combine(Path.GetDirectoryName(nsys)!, "sqlite3.exe"));
    }

    /// <summary>The nsys.exe of the newest Nsight Systems installed in its standard location that has its sqlite3, or null.</summary>
    /// <remarks>Uses the NVIDIA installation, including its matching sqlite3, even when the CLI is absent from PATH.</remarks>
    internal static string? FindWindowsNsys()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation");
        var architecture = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "armv8" : "x64";
        return Directory.Exists(root) ? Directory.EnumerateDirectories(root, "Nsight Systems *")
            .OrderByDescending(path => Version.TryParse(Path.GetFileName(path)["Nsight Systems ".Length..], out var version) ? version : null)
            .Select(path => Path.Combine(path, $"target-windows-{architecture}", "nsys.exe"))
            .FirstOrDefault(path => File.Exists(path) && File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "sqlite3.exe"))) : null;
    }

    /// <summary>The Python bundled with an Nsight Systems nsys.exe: pythonw.exe when it ships one, otherwise python.exe.</summary>
    internal static string WindowsPython(string nsys)
    {
        var bin = Path.Combine(Path.GetDirectoryName(nsys)!, "python", "bin");
        var windowless = Path.Combine(bin, "pythonw.exe");
        return File.Exists(windowless) ? windowless : Path.Combine(bin, "python.exe");
    }

    internal static void ValidateLaunch(UltraProfilerOptions options)
    {
        if (options.ProgramPath is null || options.ProcessIds.Count != 0)
            throw new ArgumentException("--cuda requires launching one executable after --. CUDA PID attach is unsupported.");
        // Nsight collects from the launch: a pause of any length would grow its report without bound.
        if (options.Paused)
            throw new ArgumentException("--cuda cannot be used with --paused: use --delay instead.");
    }

    private static string? FindOnPath(string name) => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
        .Where(Path.IsPathFullyQualified).Select(directory => Path.Combine(directory, name)).FirstOrDefault(IsLinuxExecutable);

    [DllImport("libc", EntryPoint = "access")]
    private static extern int Access(string path, int mode);

    private static bool IsLinuxExecutable(string path) => File.Exists(path) && Access(path, 1) == 0; // X_OK

    internal static UltraCudaCapture? TryCreate(UltraProfilerOptions options, string? nsys, Func<bool> hasDevice, string? sqlite)
    {
        ValidateLaunch(options);
        var missing = nsys is null ? "Nsight Systems CLI" : !hasDevice() ? "a CUDA-capable GPU" : sqlite is null ? "sqlite3 for the Nsight Systems export" : null;
        if (missing is not null)
        {
            (options.LogWarning ?? options.LogProgress)?.Invoke($"--cuda: could not find {missing}. Continuing with CPU profiling.");
            return null;
        }
        return new UltraCudaCapture(options, nsys!, sqlite!);
    }

    [DllImport("nvcuda.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int cuInit(uint flags);
    [DllImport("nvcuda.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int cuDeviceGetCount(out int count);

    [DllImport("libcuda.so.1", EntryPoint = "cuInit")]
    private static extern int LinuxCudaInit(uint flags);
    [DllImport("libcuda.so.1", EntryPoint = "cuDeviceGetCount")]
    private static extern int LinuxCudaDeviceGetCount(out int count);

    private static bool HasCudaDevice()
    {
        try
        {
            if (OperatingSystem.IsLinux()) return LinuxCudaInit(0) == 0 && LinuxCudaDeviceGetCount(out var devices) == 0 && devices > 0;
            return cuInit(0) == 0 && cuDeviceGetCount(out var count) == 0 && count > 0;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    private static string KeepTargetAlive => OperatingSystem.IsLinux() ? "--kill=none" : "--kill=false";

    internal void WrapLaunch(ProcessStartInfo info)
    {
        File.WriteAllText(Path.Combine(_directory, "pending"), "");
        var target = info.FileName;
        var arguments = info.ArgumentList.ToArray();
        if (_options.ConsoleMode != UltraProfilerConsoleMode.Silent)
        {
            _programOutput = Task.WhenAll(ReadOutputAsync("stdout", _options.ProgramLogStdout), ReadOutputAsync("stderr", _options.ProgramLogStderr));
        }
        info.FileName = _nsys;
        info.ArgumentList.Clear();
        foreach (var arg in new[] { "profile", "--trace=cuda", "--sample=none", "--cpuctxsw=none",
            KeepTargetAlive, "--wait=primary", "--show-output=false", $"--session-new={_session}",
            $"--output={Path.Combine(_directory.Replace("%", "%%"), "capture")}" })
        {
            info.ArgumentList.Add(arg);
        }
        if (OperatingSystem.IsLinux())
        {
            // exec preserves the shell's pid. Pass paths/arguments positionally, never as shell source.
            // Hold even a short-lived target until perf has its pid and the CLR port watcher is installed.
            info.ArgumentList.Add("/bin/sh");
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("""
                trap 'printf "%s\n" "${failure:-exec failed with status $?}" > "$0/exec-error"' 0
                mv "$0/pending" "$0/claimed" || exit 125
                printf '%s\n' "$$" > "$0/pid" || exit 125
                i=0
                while [ ! -f "$0/ready" ]; do
                    [ -d "$0" ] || exit 125
                    [ "$i" -lt 600 ] || { failure="timed out waiting for Ultra to release the target"; exit 125; }
                    i=$((i + 1))
                    sleep 0.05
                done
                if [ "$1" = silent ]; then
                    shift
                    exec "$@" >/dev/null 2>&1
                fi
                shift
                mkfifo "$0/app-out" "$0/app-err" || exit 125
                # If Ultra detaches, keep draining the target's pipes so later writes still succeed.
                (cat >"$0/stdout" || cat >/dev/null) <"$0/app-out" 2>/dev/null &
                (cat >"$0/stderr" || cat >/dev/null) <"$0/app-err" 2>/dev/null &
                exec "$@" >"$0/app-out" 2>"$0/app-err"
                """);
            info.ArgumentList.Add(_directory);
            info.ArgumentList.Add(_options.ConsoleMode == UltraProfilerConsoleMode.Silent ? "silent" : "output");
        }
        else
        {
            // Nsight traces the process tree. Its bundled Python starts the executable directly
            // and records the child's pid even when it exits before the first poll or report export.
            var script = Path.Combine(_directory, "launch.py");
            File.WriteAllText(script, """
                import json, os, pathlib, shutil, subprocess, sys, threading
                directory = pathlib.Path(__file__).parent
                silent = sys.argv[1] == "silent"
                nsys = sys.argv[2]

                def end_detached_agent():
                    # Ultra removes this directory once it has the report. When it is gone as the target exits,
                    # Ultra detached from a running target (duration limit or stop): "nsys shutdown" ended the
                    # session, but its agent, the parent of this launcher, keeps waiting forever. End it.
                    if directory.exists():
                        return
                    try:
                        import ctypes
                        from ctypes import wintypes
                        kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
                        kernel32.OpenProcess.restype = wintypes.HANDLE
                        kernel32.OpenProcess.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
                        kernel32.GetCurrentProcess.restype = wintypes.HANDLE
                        time = ctypes.POINTER(ctypes.c_ulonglong)
                        kernel32.GetProcessTimes.argtypes = (wintypes.HANDLE, time, time, time, time)
                        kernel32.QueryFullProcessImageNameW.argtypes = (wintypes.HANDLE, wintypes.DWORD, wintypes.LPWSTR, ctypes.POINTER(wintypes.DWORD))
                        kernel32.TerminateProcess.argtypes = (wintypes.HANDLE, wintypes.UINT)
                        kernel32.CloseHandle.argtypes = (wintypes.HANDLE,)

                        def created(handle):
                            times = [ctypes.c_ulonglong() for _ in range(4)]
                            return times[0].value if kernel32.GetProcessTimes(handle, *map(ctypes.byref, times)) else None

                        # PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION
                        parent = kernel32.OpenProcess(0x1001, False, os.getppid())
                        if not parent:
                            return
                        try:
                            image = ctypes.create_unicode_buffer(32768)
                            size = wintypes.DWORD(len(image))
                            parent_created, own_created = created(parent), created(kernel32.GetCurrentProcess())
                            # Only the nsys Ultra started, and not a later process that reused its pid.
                            if (parent_created is not None and own_created is not None and parent_created <= own_created
                                    and kernel32.QueryFullProcessImageNameW(parent, 0, image, ctypes.byref(size))
                                    and os.path.samefile(image.value, nsys)):
                                kernel32.TerminateProcess(parent, 0)
                        finally:
                            kernel32.CloseHandle(parent)
                    except Exception:
                        pass

                def forward(source, name):
                    with source:
                        try:
                            with open(r"\\.\pipe" + os.sep + directory.name + "-" + name, "wb", buffering=0) as dest:
                                shutil.copyfileobj(source, dest)
                        except OSError as error:
                            # Ultra detached. Keep the target's pipe open until its normal exit.
                            if directory.exists():
                                try:
                                    (directory / (name + "-error")).write_text(str(error), encoding="utf-8")
                                except OSError:
                                    pass
                            while source.read(65536):
                                pass

                try:
                    # The Windows collector otherwise replaces the child's explicit handles.
                    env = os.environ.copy()
                    env.pop("NSYS_TARGET_STD_REDIRECT_ACTION", None)
                    args = json.loads((directory / "args.json").read_text(encoding="utf-8"))
                    dest = subprocess.DEVNULL if silent else subprocess.PIPE
                    (directory / "pending").rename(directory / "claimed")
                    child = subprocess.Popen(args, stdout=dest, stderr=dest, env=env, bufsize=0,
                                             creationflags=subprocess.CREATE_NO_WINDOW)
                    (directory / "pid.tmp").write_text(str(child.pid))
                    (directory / "pid.tmp").replace(directory / "pid")
                    if not silent:
                        for name in ("stdout", "stderr"):
                            threading.Thread(target=forward, args=(getattr(child, name), name)).start()
                    exit_code = child.wait()
                    end_detached_agent()
                    sys.exit(exit_code)
                except OSError as error:
                    (directory / "exec-error").write_text(str(error), encoding="utf-8")
                    sys.exit(125)
                """);
            // Nsight only has to quote our script path. Keep the exact Windows argv, including
            // empty arguments, embedded quotes and trailing backslashes, out of its command line.
            using (var stream = File.Create(Path.Combine(_directory, "args.json")))
            using (var json = new Utf8JsonWriter(stream))
            {
                json.WriteStartArray();
                json.WriteStringValue(target);
                foreach (var argument in arguments) json.WriteStringValue(argument);
                json.WriteEndArray();
            }
            info.ArgumentList.Add(WindowsPython(_nsys));
            info.ArgumentList.Add("-I");
            info.ArgumentList.Add(script);
            info.ArgumentList.Add(_options.ConsoleMode == UltraProfilerConsoleMode.Silent ? "silent" : "output");
            info.ArgumentList.Add(_nsys);
            return;
        }
        info.ArgumentList.Add(target);
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
    }

    internal async Task<Process> GetTargetAsync(Process launcher, CancellationToken token)
    {
        _launcher = launcher;
        var pidFile = Path.Combine(_directory, "pid");
        var clock = Stopwatch.StartNew();
        do
        {
            ThrowIfLaunchFailed();
            if (File.Exists(pidFile) && int.TryParse(await File.ReadAllTextAsync(pidFile, token).ConfigureAwait(false), out var pid) && pid > 0)
            {
                TargetPid = pid;
                // Linux perf attaches before exec. ETW can convert a target that has already
                // exited, using its published pid and the launcher only as a completion signal.
                if (OperatingSystem.IsWindows() && launcher.HasExited) return launcher;
                try { return Process.GetProcessById(pid); }
                catch (ArgumentException) when (OperatingSystem.IsWindows()) { return launcher; }
                catch (ArgumentException) { ThrowIfLaunchFailed(); throw; }
            }
            if (launcher.HasExited && !File.Exists(pidFile)) break;
            await Task.Delay(10, token).ConfigureAwait(false);
        } while (clock.Elapsed < TimeSpan.FromSeconds(30));
        ThrowIfLaunchFailed();
        throw new InvalidOperationException($"Nsight Systems did not start the target program '{_options.ProgramPath}'.");
    }

    internal void ReleaseTarget()
    {
        if (OperatingSystem.IsLinux()) File.WriteAllText(Path.Combine(_directory, "ready"), "");
    }

    // Both sides rename the same file before launching. Only one can win, even if a
    // timed-out ProgramStarter starts the Nsight wrapper after Ultra has fallen back.
    internal bool TryWithdrawLaunch()
    {
        try
        {
            File.Move(Path.Combine(_directory, "pending"), Path.Combine(_directory, "withdrawn"));
            return true;
        }
        // Without "pending", the wrapper cannot claim the launch: only its "claimed" file means the target may run.
        catch (FileNotFoundException) { return !File.Exists(Path.Combine(_directory, "claimed")); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal bool LauncherExited => _launcher?.HasExited == true;

    private void ThrowIfLaunchFailed()
    {
        var error = Path.Combine(_directory, "exec-error");
        if (File.Exists(error))
            throw new InvalidOperationException($"Nsight Systems could not start the target program '{_options.ProgramPath}' ({File.ReadAllText(error).Trim()}).");
    }

    internal async Task<UltraCudaTrace?> FinishAsync(DateTime start, DateTime end, string baseName, CancellationToken token)
    {
        ThrowIfLaunchFailed();
        try
        {
            await StopAsync(token).ConfigureAwait(false);
            ThrowIfLaunchFailed();
            return await ReadReportAsync(start, end, baseName, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            ThrowIfLaunchFailed();
            Warn($"--cuda: {ex.Message} Continuing with the CPU profile for process {TargetPid}.");
            return null;
        }
    }

    private async Task<UltraCudaTrace> ReadReportAsync(DateTime start, DateTime end, string baseName, CancellationToken token)
    {
        _options.LogProgress?.Invoke("Reading CUDA kernels and memory copies from Nsight Systems");
        var report = Path.Combine(_directory, "capture.nsys-rep");
        if (!File.Exists(report)) throw new InvalidOperationException("Nsight Systems did not write a CUDA report.");
        var keep = _options.KeepMergedEtl || _options.KeepEtlIntermediateFiles;
        var output = _options.BaseOutputFileName ?? baseName;
        if (keep) KeepFile(report, output + ".nsys-rep");
        var pid = TargetPid;
        var database = Path.Combine(_directory, "capture.sqlite");
        await RunToolAsync(_nsys, ["export", "--type=sqlite", "--lazy=false", "--ts-normalize=true", $"--output={database}", report], token).ConfigureAwait(false);
        if (_options.KeepEtlIntermediateFiles) KeepFile(database, output + ".cuda.sqlite");
        var from = UltraCudaTrace.UnixNanoseconds(start);
        var to = UltraCudaTrace.UnixNanoseconds(end);
        // --lazy=false creates both activity tables even for a run that did only copies or no GPU work.
        var sql = FormattableString.Invariant($"""
            WITH activity AS (
                SELECT k.start, k.end, deviceId, contextId, streamId, s.value AS name, correlationId, NULL AS bytes, globalPid
                FROM CUPTI_ACTIVITY_KIND_KERNEL k LEFT JOIN StringIds s ON s.id=k.demangledName
                UNION ALL
                SELECT m.start, m.end, deviceId, contextId, streamId, 'Memcpy ' || coalesce(e.label, 'unknown'), correlationId, bytes, globalPid
                FROM CUPTI_ACTIVITY_KIND_MEMCPY m LEFT JOIN ENUM_CUDA_MEMCPY_OPER e ON e.id=m.copyKind
            )
            SELECT json_array(max(start,{from}),min(end,{to}),deviceId,contextId,streamId,coalesce(name,'CUDA kernel'),correlationId,bytes)
            FROM activity WHERE ((globalPid >> 24) & 16777215)={pid} AND end>=start AND end>={from} AND start<={to}
            ORDER BY start;
            """);
        var trace = new UltraCudaTrace(pid);
        var count = 0;
        var emptyInit = OperatingSystem.IsLinux() ? "/dev/null" : "NUL";
        var activities = Path.Combine(_directory, "activities.jsonl");
        using (var rows = keep ? File.CreateText(activities) : null)
        {
            rows?.WriteLine(FormattableString.Invariant($"{{\"version\":1,\"pid\":{pid}}}"));
            await RunToolAsync(_sqlite, ["-batch", "-init", emptyInit, "-readonly", database, sql], token, line =>
            {
                trace.AddRow(line);
                rows?.WriteLine(line);
                count++;
            }).ConfigureAwait(false);
        }
        if (keep) KeepFile(activities, output + UltraCudaTrace.FileSuffix);
        _options.LogProgress?.Invoke($"Captured {count:N0} CUDA activities for process {pid}");
        return trace;
    }

    private void KeepFile(string source, string destination)
    {
        var staging = destination + "." + _session + ".tmp";
        try
        {
            File.Copy(source, staging);
            File.Move(staging, destination, overwrite: true);
            _options.LogProgress?.Invoke($"Kept {destination}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warn($"Could not keep {destination}: {ex.Message}");
        }
        finally
        {
            try { File.Delete(staging); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Warn($"Could not remove {staging}: {ex.Message}"); }
        }
    }

    internal Process? OpenLiveTarget(DateTime captureEnd)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(TargetPid);
            // A pid may have been reused while Nsight was generating the report.
            if (process.StartTime.ToUniversalTime() <= captureEnd) return process;
        }
        catch (ArgumentException) { /* Process already exited. */ }
        catch (InvalidOperationException) { /* Process exited while opening it. */ }
        process?.Dispose();
        Warn($"No GC heap snapshot: the CUDA application (pid {TargetPid}) has exited.");
        return null;
    }

    private async Task StopAsync(CancellationToken token = default)
    {
        if (_launcher is null || _finished) return;
        _finished = true;
        // A very short duration can expire before nsys registers its named session. An application
        // exit can also race the stop request: nsys then writes the report by itself.
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            while (!_launcher.HasExited)
            {
                try
                {
                    await RunToolAsync(_nsys, ["stop", $"--session={_session}"], timeout.Token).ConfigureAwait(false);
                    break;
                }
                catch (InvalidOperationException) when (!timeout.IsCancellationRequested)
                {
                    await Task.Delay(150, timeout.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out stopping the Nsight Systems session.");
        }
        // After "stop", Nsight keeps its launcher and the named session alive until the target exits.
        // Detach them explicitly for a duration limit, stop file or early cancellation.
        finally
        {
            if (!_launcher.HasExited)
            {
                try
                {
                    // Detach even when the capture was cancelled: Nsight must not keep the target.
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    await RunToolAsync(_nsys, ["shutdown", KeepTargetAlive, $"--session={_session}"], timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (!_launcher.WaitForExit(1000)) Warn($"Could not shut down the Nsight Systems session {_session}: {ex.Message}");
                }
            }
        }
    }

    private static async Task RunToolAsync(string executable, string[] arguments, CancellationToken token, Action<string>? readLine = null)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        token.ThrowIfCancellationRequested();
        using var tool = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {executable}.");
        var errors = tool.StandardError.ReadToEndAsync();
        string? lastLine = null;
        try
        {
            while (await tool.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                lastLine = line;
                readLine?.Invoke(line);
            }
            await tool.WaitForExitAsync(token).ConfigureAwait(false);
        }
        catch
        {
            // This process is the export/query/control command. The target and its launcher are separate.
            try
            {
                if (!tool.HasExited) tool.Kill();
                await tool.WaitForExitAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* Preserve the original failure. */ }
            throw;
        }
        var error = (await errors.ConfigureAwait(false)).Trim();
        if (tool.ExitCode != 0) throw new InvalidOperationException($"{Path.GetFileName(executable)} {arguments[0]} failed ({tool.ExitCode}): {(error.Length == 0 ? lastLine : error)}");
    }

    public async ValueTask DisposeAsync()
    {
        if (_outputComplete) return;
        try { await StopAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Warn($"Could not stop the Nsight Systems session: {ex.Message}"); }
        _outputComplete = true;
        // A detached target may still hold its pipe. Give pending lines a chance to drain.
        _outputCancellation.CancelAfter(TimeSpan.FromMilliseconds(150));
        try { await _programOutput.ConfigureAwait(false); }
        catch (OperationCanceledException) when (_outputCancellation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Warn($"Could not read the target output: {ex.Message}"); }
        _outputCancellation.Dispose();
        foreach (var channel in new[] { "stdout", "stderr" })
        {
            try
            {
                var error = Path.Combine(_directory, channel + "-error");
                if (File.Exists(error)) Warn($"Could not forward the target's {channel}: {File.ReadAllText(error)}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Warn(ex.Message); }
        }
        try { Directory.Delete(_directory, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Warn($"Could not remove {_directory}: {ex.Message}"); }
    }

    private void Warn(string message) => (_options.LogWarning ?? _options.LogProgress)?.Invoke(message);

    private async Task ReadOutputAsync(string name, Action<string>? log)
    {
        Stream stream;
        if (OperatingSystem.IsWindows())
        {
            // --elevate runs the launcher with this user's filtered token. The default pipe ACL
            // of the elevated process can grant write access only to the Administrators group.
            using var identity = WindowsIdentity.GetCurrent();
            var security = new PipeSecurity();
            var user = identity.User ?? throw new InvalidOperationException("Could not identify the Windows user for target output.");
            security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
            var pipe = NamedPipeServerStreamAcl.Create(Path.GetFileName(_directory) + "-" + name, PipeDirection.In, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
            try { await pipe.WaitForConnectionAsync(_outputCancellation.Token).ConfigureAwait(false); }
            catch { pipe.Dispose(); throw; }
            stream = pipe;
        }
        else
        {
            var path = Path.Combine(_directory, name);
            if (MakeFifo(path, (uint)(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
                throw new IOException($"Could not create {path}", new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
            stream = new OutputFifo(path, () => _outputComplete);
        }
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(_outputCancellation.Token).ConfigureAwait(false) is { } line) log?.Invoke(line);
    }

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MakeFifo(string path, uint mode);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int BytesAvailable(SafeFileHandle fd, nuint request, out int bytes);

    // O_RDWR opens a Linux FIFO without blocking on the target. Read only available bytes so
    // stopping can drain partial lines and return even when the target keeps its writer open.
    private sealed class OutputFifo(string path, Func<bool> complete)
        : FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, bufferSize: 1)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            while (true)
            {
                if (BytesAvailable(SafeFileHandle, 0x541B, out var bytes) != 0) // Linux FIONREAD
                    throw new IOException($"Could not read the target pipe {Name}", new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
                if (bytes > 0) return Read(buffer.Span[..Math.Min(bytes, buffer.Length)]);
                if (complete()) return 0;
                await Task.Delay(20, token).ConfigureAwait(false);
            }
        }
    }
}
