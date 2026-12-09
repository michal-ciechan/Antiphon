using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Antiphon.AppHost;
using Antiphon.Nightly;
using Antiphon.Tests.Application;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Antiphon.TestSupport;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Unit")]
[WindowsOnly("Requires native Windows process lifetime and PATH semantics")]
public sealed class DesktopAppHostProcessLifetimeTests
{
    [Test]
    [NotInParallel]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Windows_AppHost_starts_and_stops_the_native_client_tree_with_long_path()
    {
        NativeWindowsGate.Require("Aspire must start native node.exe under a long Windows PATH");
        using var fixture = NightlyFixture.Create("aspire-client-lifetime");
        var previousPath = Environment.GetEnvironmentVariable("PATH");
        var node = ClientNodeExecutable.Resolve(previousPath);
        var padding = 16000 / (Environment.SystemDirectory.Length + 1) + 1;
        var inheritedDirectories = previousPath!.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists).Take(32);
        var longPath = string.Join(Path.PathSeparator, Enumerable.Repeat(Environment.SystemDirectory, padding)
            .Append(Path.GetDirectoryName(node)).Concat(inheritedDirectories));
        var clientDirectory = PrepareClient(fixture);
        var testStarted = DateTime.UtcNow;

        Environment.SetEnvironmentVariable("PATH", longPath);
        try
        {
            Environment.GetEnvironmentVariable("PATH")!.Length.ShouldBeGreaterThanOrEqualTo(16000);
            var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
            {
                AssemblyName = typeof(DesktopAppHostProcessLifetimeTests).Assembly.GetName().Name,
                DisableDashboard = true,
                AllowUnsecuredTransport = true,
                Args = [],
            });
            IResourceBuilder<ExecutableResource> client = builder.AddDesktopClient(clientDirectory, port: null)
                .WithEnvironment("ANTIPHON_CLIENT_WATCH", "1");
            client.Resource.Command.ShouldBe(node);
            File.Exists(fixture.PathOf("logs", "client.mode")).ShouldBeFalse();
            await using var app = builder.Build();
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            using var shutdown = new CancellationTokenSource();
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };
            var nodes = new List<Process>();
            try
            {
                Uri address;
                ClientRun run;
                try
                {
                    await app.StartAsync(startup.Token);
                    await app.ResourceNotifications.WaitForResourceAsync(client.Resource.Name, KnownResourceStates.Running, startup.Token);
                    address = new Uri(client.GetEndpoint("http").Url);
                    address.Port.ShouldBeGreaterThan(17209);
                    run = await ReadClient(http, address, startup.Token);
                    new[] { run.ShimPid, run.PreviewPid, run.WatcherPid }.Distinct().Count().ShouldBe(3);
                    nodes.Add(OpenNode(run.ShimPid, testStarted));
                    nodes.Add(OpenNode(run.PreviewPid, testStarted));
                    nodes.Add(OpenNode(run.WatcherPid, testStarted));
                    run.PathLength.ShouldBeGreaterThanOrEqualTo(16000);
                    run.Port.ShouldBeGreaterThan(17209);
                }
                finally
                {
                    shutdown.CancelAfter(TimeSpan.FromSeconds(15));
                    await app.StopAsync(shutdown.Token);
                }

                await Task.WhenAll(nodes.Select(nodeProcess => nodeProcess.WaitForExitAsync(shutdown.Token)));
                await WaitForListenerRelease(address.Port, shutdown.Token);
                await WaitForListenerRelease(run.Port, shutdown.Token);
            }
            finally
            {
                foreach (var nodeProcess in nodes)
                {
                    using (nodeProcess)
                    {
                        if (!nodeProcess.HasExited) nodeProcess.Kill(entireProcessTree: true);
                    }
                }
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", previousPath);
        }
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Windows_git_deadline_terminates_the_live_process_tree()
    {
        NativeWindowsGate.Require("The Git deadline witness tracks a native Windows Node child");
        using var fixture = NightlyFixture.Create("apphost-git-deadline");
        var node = ClientNodeExecutable.Resolve(Environment.GetEnvironmentVariable("PATH"));
        var script = fixture.PathOf("hold.cjs");
        var pidFile = fixture.PathOf("node.pid");
        File.WriteAllText(script, "require('node:fs').writeFileSync('node.pid', String(process.pid));\n" +
            "setTimeout(() => process.exit(27), 20000);\n");
        static string Quote(string path) => "'" + path.Replace('\\', '/').Replace("'", "'\\''") + "'";
        var alias = "alias.antiphon-deadline=!exec " + Quote(node) + " " + Quote(script);
        var host = NightlyHost.Production(TextWriter.Null, TextWriter.Null);
        var testStarted = DateTime.UtcNow;
        var run = Task.Run(() => Should.Throw<TimeoutException>(() =>
            host.RunGit(fixture.Root, TimeSpan.FromSeconds(5), "-c", alias, "antiphon-deadline")));
        Process? child = null;
        try
        {
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            int pid;
            while (!File.Exists(pidFile) || !int.TryParse(File.ReadAllText(pidFile), out pid))
            {
                if (run.IsCompleted) await run;
                await Task.Delay(TimeSpan.FromMilliseconds(50), startup.Token);
            }
            child = OpenNode(pid, testStarted);
            await run;
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await child.WaitForExitAsync(cleanup.Token);
        }
        finally
        {
            using (child)
            {
                if (child is { HasExited: false }) child.Kill(entireProcessTree: true);
            }
            await run;
        }
    }

    private static string PrepareClient(NightlyFixture fixture)
    {
        var clientDirectory = fixture.PathOf("client");
        Directory.CreateDirectory(fixture.PathOf("client", "scripts"));
        Directory.CreateDirectory(fixture.PathOf("client", "node_modules", "vite", "bin"));
        var serve = File.ReadAllText(Path.Combine(DelegateScriptRunner.RepoRoot, "client", "scripts", "serve.mjs"));
        // Fail before the real shim can use its desktop-port fallback if DCP omits VITE_PORT.
        File.WriteAllText(fixture.PathOf("client", "scripts", "serve.mjs"),
            "const assignedPort = Number(process.env.VITE_PORT);\n" +
            "if (!Number.isInteger(assignedPort) || assignedPort <= 17209 || assignedPort > 65535) {\n" +
            "  throw new Error('DCP did not assign an isolated VITE_PORT');\n" +
            "}\n" + serve);
        File.WriteAllText(fixture.PathOf("client", "node_modules", "vite", "bin", "vite.js"),
            "const fs = require('node:fs');\n" +
            "if (process.argv.includes('--watch')) {\n" +
            "  fs.writeFileSync('watcher.pid', String(process.pid));\n" +
            "  setInterval(() => {}, 1000);\n" +
            "} else if (process.argv[2] === 'preview') {\n" +
            "  const http = require('node:http');\n" +
            "  const port = Number(process.env.VITE_PORT);\n" +
            "  http.createServer((_, response) => {\n" +
            "    if (!fs.existsSync('watcher.pid')) { response.writeHead(503).end(); return; }\n" +
            "    const run = { Port: port, PathLength: process.env.PATH.length, PreviewPid: process.pid,\n" +
            "      ShimPid: process.ppid, WatcherPid: Number(fs.readFileSync('watcher.pid', 'utf8')) };\n" +
            "    response.end(JSON.stringify(run));\n" +
            "  }).listen(port, '127.0.0.1');\n" +
            "}\n");
        return clientDirectory;
    }

    private static async Task<ClientRun> ReadClient(HttpClient http, Uri address, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                var body = await http.GetStringAsync(address, cancellationToken);
                return JsonSerializer.Deserialize<ClientRun>(body).ShouldNotBeNull();
            }
            catch (HttpRequestException) when (!cancellationToken.IsCancellationRequested) { }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        }
    }

    private static Process OpenNode(int pid, DateTime testStarted)
    {
        var process = Process.GetProcessById(pid);
        try
        {
            // Open the handle while the fixture is answering, and verify this generation before adopting it.
            _ = process.SafeHandle;
            process.StartTime.ToUniversalTime().ShouldBeGreaterThanOrEqualTo(testStarted);
            process.ProcessName.ShouldBe("node");
            process.HasExited.ShouldBeFalse();
            return process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    private static async Task WaitForListenerRelease(int port, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var client = new TcpClient();
            try { await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken); }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused) { return; }
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }
    }

    private sealed record ClientRun(int Port, int PathLength, int PreviewPid, int ShimPid, int WatcherPid);
}
