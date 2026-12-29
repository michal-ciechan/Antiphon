namespace Antiphon.Checkpoints;

public sealed class ProcessDriver : IDriver
{
    internal static readonly string[] TelemetryOptOuts = ["TESTINGPLATFORM_TELEMETRY_OPTOUT", "DOTNET_CLI_TELEMETRY_OPTOUT"];

    private readonly IProcessHandleFactory _factory;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<IProcessHandle, byte> _running = new();

    public ProcessDriver(IProcessHandleFactory? factory = null) => _factory = factory ?? new SystemProcessHandleFactory();

    public string? DotnetShim { get; init; }

    // Test harness only (internal; reached through InternalsVisibleTo, never set by the tool): adjusts a
    // non-clean child's start info after the production build policy, for example to let a test session's
    // real builds share one warm compiler server. Unset, every child keeps the cold production environment.
    internal Func<ProcessStartInfo, CancellationToken, Task>? TestStartOverride { get; init; }

    // The bound on the post-kill pipe drain runs on this clock. Tests pass a controlled clock so the
    // drain timeout is advanced, not waited out; the tool always uses the system clock.
    internal TimeProvider KillDrainClock { get; init; } = TimeProvider.System;

    private static string WorkingDirectoryOf(DriverRequest request) =>
        string.IsNullOrWhiteSpace(request.WorkingDirectory) ? Environment.CurrentDirectory : request.WorkingDirectory;

    // CARD-1981. One private TMPDIR per dotnet child, including a shimmed child.
    // Graph evaluation, version, and the slot hold process stay on the ambient temp.
    // An explicit request TMPDIR is left as the caller set it.
    private static bool OwnsLeaseTemp(DriverRequest request)
    {
        if (!request.FileName.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return false;
        if (request.Environment is not null)
        {
            foreach (var key in request.Environment.Keys)
            {
                if (key.Equals("TMPDIR", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
        }
        if (request.Arguments.Count > 0)
        {
            var first = request.Arguments[0];
            if (first.Equals("msbuild", StringComparison.OrdinalIgnoreCase)
                || first.Equals("--version", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        foreach (var argument in request.Arguments)
        {
            if (argument.Equals("hold", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    public async Task<DriverResult> RunAsync(DriverRequest request, CancellationToken cancellationToken)
    {
        var workingDirectory = WorkingDirectoryOf(request);
        var (fileName, resolved) = Resolve(request);
        var psi = CreateStartInfo(fileName, workingDirectory);
        if (fileName.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase)
            && resolved is ["/d", "/s", "/c", var command])
        {
            // cmd /s strips the outer quotes and parses the command verbatim.
            psi.Arguments = "/d /s /c \"" + command + "\"";
        }
        else
        {
            foreach (var argument in resolved)
                psi.ArgumentList.Add(argument);
        }
        Antiphon.Build.BuildChildEnvironment.RemoveProductionSettings(psi.Environment, request.PreserveCheckpointBinding);
        foreach (var prefix in request.ClearedEnvironmentPrefixes)
        {
            foreach (var inherited in psi.Environment.Keys.Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                psi.Environment.Remove(inherited);
        }
        if (request.Environment is not null)
            foreach (var (name, value) in request.Environment)
                if (request.PreserveCheckpointBinding || !Antiphon.Build.BuildChildEnvironment.IsCheckpointBinding(name))
                    psi.Environment[name] = value;

        // A test host that sends telemetry waits up to three seconds for it on exit. A value the caller set is kept.
        foreach (var name in TelemetryOptOuts)
            if (string.IsNullOrEmpty(psi.Environment.TryGetValue(name, out var chosen) ? chosen : null))
                psi.Environment[name] = "1";

        var buildEnvironment = new Antiphon.Build.BuildDriverEnvironment();
        buildEnvironment.Apply(psi);
        if (TestStartOverride is not null)
            await TestStartOverride(psi, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(buildEnvironment.Preparation))
            AppendLog(request.LogPath, buildEnvironment.Preparation);

        using var process = _factory.Create(psi);
        var stdout = new System.Text.StringBuilder();
        var stderr = new System.Text.StringBuilder();
        StreamWriter? log = null;
        if (!string.IsNullOrWhiteSpace(request.LogPath))
        {
            var logDirectory = Path.GetDirectoryName(Path.GetFullPath(request.LogPath))!;
            var logReason = SafeWrite.OpenAppend(request.LogPath, SafeWrite.Under(logDirectory), out var logStream);
            if (logReason is not null || logStream is null)
                return new DriverResult(ExitCodes.Invalid, "", "refused: " + logReason);
            log = new StreamWriter(logStream) { AutoFlush = true };
        }

        Antiphon.Build.LeaseTempHandle? leaseTemp = null;
        if (OwnsLeaseTemp(request))
        {
            leaseTemp = Antiphon.Build.LeaseTempDirectory.TryCreate();
            if (leaseTemp is not null)
                psi.Environment["TMPDIR"] = leaseTemp.DirectoryPath;
        }

        var outputGate = new object();
        var started = false;
        var processExit = 0;
        DateTimeOffset? exitedAt = null;
        string? earlyDetail = null;
        DriverResult? prelaunch = null;
        OperationCanceledException? cancelled = null;
        string? outputError = null;
        try
        {
            if (request.BeforeBuildStart is not null)
                prelaunch = await request.BeforeBuildStart(cancellationToken).ConfigureAwait(false);

            if (prelaunch is null && !process.Start())
            {
                earlyDetail = "process did not start";
            }
            else if (prelaunch is null)
            {
                started = true;
                if (request.BuildObservation is { } observation)
                    observation.LaunchedAt = DateTimeOffset.UtcNow;
                _running.TryAdd(process, 0);
                process.BeginRead(
                    line => { lock (outputGate) Capture(line, stdout, log, request.OnOutput); },
                    line => { lock (outputGate) Capture(line, stderr, log, request.OnOutput); });
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                processExit = process.ExitCode;
                exitedAt = DateTimeOffset.UtcNow;
                if (request.BuildObservation is { } completed)
                    completed.ExitedAt = exitedAt;
            }
        }
        catch (OperationCanceledException ex)
        {
            if (started)
            {
                KillProcess(process, entireProcessTree: true);
                // WaitForExitAsync also waits for redirected pipes. A descendant can retain a pipe
                // after its parent dies, even when the requested tree kill has returned.
                using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(10), KillDrainClock);
                try
                {
                    await process.WaitForExitAsync(drain.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (drain.IsCancellationRequested)
                {
                    if (process is IRowEndReport report) report.NoteDrainTimeout();
                    const string message = "process kill drain timed out after 10s; abandoning redirected output";
                    lock (outputGate)
                    {
                        log?.WriteLine(message);
                        request.OnOutput?.Invoke(message);
                    }
                }
                catch (RowOutputException) { } // The cancellation stays the outcome.
            }

            cancelled = ex;
        }
        catch (RowOutputException ex)
        {
            outputError = ex.Message;
            stderr.AppendLine(ex.Message);
        }
        finally
        {
            if (started && process is IRowEndReport ended)
            {
                try
                {
                    if (outputError is not null) request.OnPipeHeld?.Invoke(outputError);
                    var held = ended.HeldPipe;
                    if (held is not null) (request.OnPipeHeld ?? request.OnOutput)?.Invoke(held);
                    lock (outputGate)
                        foreach (var text in new[] { held, ended.Ended })
                            if (text is not null) log?.WriteLine(text);
                }
                catch (IOException) { } // The row has its outcome; a full disk only costs this note.
            }
            try { leaseTemp?.Dispose(); }
            catch (Exception) { }
            _running.TryRemove(process, out _);
            try { log?.Dispose(); }
            catch (IOException) when (outputError is not null) { }
        }

        if (prelaunch is not null)
            return prelaunch;
        if (earlyDetail is not null)
            return new DriverResult(ExitCodes.Invalid, "", earlyDetail);
        if (cancelled is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cancelled).Throw();
        if (!started)
            return new DriverResult(ExitCodes.Invalid, "", "process did not start");
        if (outputError is not null)
            return new DriverResult(ExitCodes.Invalid, stdout.ToString(), stderr.ToString());
        return new DriverResult(processExit, stdout.ToString(), stderr.ToString()) { Exited = exitedAt };
    }

    internal static void AppendLog(string? logPath, string text)
    {
        if (string.IsNullOrWhiteSpace(logPath) || string.IsNullOrEmpty(text))
            return;
        try
        {
            var logDirectory = Path.GetDirectoryName(Path.GetFullPath(logPath))!;
            var reason = SafeWrite.OpenAppend(logPath, SafeWrite.Under(logDirectory), out var stream);
            if (reason is not null || stream is null)
                return;
            using var writer = new StreamWriter(stream) { AutoFlush = true };
            writer.Write(text);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public void Kill(bool entireProcessTree)
    {
        foreach (var process in _running.Keys)
            KillProcess(process, entireProcessTree);
    }

    private static void KillProcess(IProcessHandle process, bool entireProcessTree)
    {
        try
        {
            process.Kill(entireProcessTree);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    public static ProcessStartInfo CreateStartInfo(string fileName, string workingDirectory) =>
        new()
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

    private (string FileName, IReadOnlyList<string> Arguments) Resolve(DriverRequest request)
    {
        var shim = DotnetShim;
        if (string.IsNullOrWhiteSpace(shim) || !request.FileName.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return (request.FileName, request.Arguments);
        if (shim.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
        {
            var args = new List<string> { "-NoProfile", "-NonInteractive", "-File", shim };
            args.AddRange(request.Arguments);
            return ("pwsh", args);
        }

        return (shim, request.Arguments);
    }

    private static void Capture(string? line, System.Text.StringBuilder sink, StreamWriter? log, Action<string>? onOutput)
    {
        if (line is null)
            return;
        sink.AppendLine(line);
        log?.WriteLine(line);
        onOutput?.Invoke(line);
    }
}
