using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Antiphon.Tests.TestHelpers;
using Shouldly;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-0502: shared random-port session runner, extracted from
/// <c>RunnerCustodyCrashTests.HttpRunner</c>. Never binds 17204.
/// </summary>
public sealed class LocalHttpRunner : IAsyncDisposable
{
    private readonly Process _process;
    private readonly ConcurrentQueue<string> _output = new();
    private readonly TaskCompletionSource<string> _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _evidence;
    public HttpClient Http { get; private set; } = null!;
    public Uri Address { get; private set; } = null!;

    private LocalHttpRunner(ProcessStartInfo info)
    {
        _evidence = Path.Combine(AppContext.BaseDirectory, "TestOutput", "Logs", "LocalHttpRunner", Guid.NewGuid().ToString("N") + ".log");
        Directory.CreateDirectory(Path.GetDirectoryName(_evidence)!);
        _process = new Process { StartInfo = info };
        _process.OutputDataReceived += (_, e) => Capture(e.Data);
        _process.ErrorDataReceived += (_, e) => Capture(e.Data);
    }

    internal static ProcessStartInfo Prepare(string fixtureRoot, SessionRunnerSettings settings) =>
        Prepare(RunnerChildDirectories.Create(fixtureRoot, settings.SessionLogPath, settings.ResolvedPtyHostDir));

    internal static ProcessStartInfo Prepare(RunnerChildDirectories directories)
    {
        Directory.CreateDirectory(directories.LogPath);
        var windows = OperatingSystem.IsWindows();
        var info = new ProcessStartInfo(windows ? Path.Combine(AppContext.BaseDirectory, "Antiphon.SessionRunner.exe") : "dotnet")
        {
            WorkingDirectory = directories.LogPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (!windows) info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Antiphon.SessionRunner.dll"));
        foreach (var arg in new[]
                 {
                     "--urls", "http://127.0.0.1:0",
                     "--SessionRunner:Herdr:Enabled", "false",
                     "--SessionRunner:PtyBackend", "modern",
                     "--SessionRunner:CpuWatchdogEnabled", "false",
                     "--SessionRunner:PtyHostLingerHours", "0.02",
                     "--Serilog:LogPath", Path.Combine(directories.LogPath, "server-logs"),
                 })
            info.ArgumentList.Add(arg);
        directories.ApplyTo(info);
        return info;
    }

    private void Capture(string? line)
    {
        if (line is null) return;
        _output.Enqueue(line);
        var match = Regex.Match(line, @"Now listening on:\s+(http://127\.0\.0\.1:\d+)");
        if (match.Success) _listening.TrySetResult(match.Groups[1].Value);
    }

    internal static async Task<LocalHttpRunner> StartAsync(ProcessStartInfo info, CancellationToken ct = default)
    {
        var runner = new LocalHttpRunner(info);
        bool started = false;
        try
        {
            using (TestTrace.Span("LocalHttpRunner spawn"))
                started = runner._process.Start();
            started.ShouldBeTrue();
            runner._process.BeginOutputReadLine();
            runner._process.BeginErrorReadLine();
            using (TestTrace.Span("LocalHttpRunner readiness"))
                runner.Address = new Uri(await runner._listening.Task.WaitAsync(TimeSpan.FromSeconds(30), ct));
            runner.Address.Port.ShouldBeGreaterThan(0);
            runner.Address.Port.ShouldNotBe(17204);
            runner.Http = new HttpClient { BaseAddress = runner.Address, Timeout = TimeSpan.FromSeconds(20) };
            return runner;
        }
        catch
        {
            if (started) await runner.DisposeAsync();
            else runner._process.Dispose();
            throw;
        }
    }

    public async Task CrashAsync()
    {
        using var span = TestTrace.Span("LocalHttpRunner exit and output drain");
        if (!_process.HasExited) _process.Kill();
        await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
    }

    public async ValueTask DisposeAsync()
    {
        await CrashAsync();
        Http?.Dispose();
        _process.Dispose();
        using var span = TestTrace.Span("LocalHttpRunner save output");
        await File.WriteAllLinesAsync(_evidence, _output);
    }
}
