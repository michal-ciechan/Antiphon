using System.Diagnostics;
using System.Management;
using System.Text.Json;
using Antiphon.Agents.Pty;
using Antiphon.FakeLlmApi;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;

namespace Antiphon.Tests.Agents;

/// <summary>CARD-0497 interactive canaries. Opt-in: <c>ANTIPHON_REAL_CLI_STUB_TESTS=1</c>.</summary>
[Explicit]
[Category("RealCliStubProxy")]
[NotInParallel("RealCliStubProxy")]
[ParallelLimiter<ProcessSpawnLimit>]
[Category("Integration")]
public sealed class CodexCommandLengthSessionTests
{
    private const int PerTestBudgetSeconds = 420;

    [Test]
    [Timeout(PerTestBudgetSeconds * 1000)]
    public async Task Incident_fixture_launches_through_node_and_delivers_the_whole_developer_block(
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        await RunInteractiveAsync(
            CodexInstructionFixtures.ShortControl,
            CodexInstructionFixtures.Incident,
            ptyBackend: "modern",
            compareBaseInstructions: true);
    }

    [Test]
    [Timeout(PerTestBudgetSeconds * 1000)]
    public async Task Near_cap_fixture_launches_and_arrives_intact(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        await RunInteractiveAsync(ptyBackend: "modern", hop2Target: 29_990);
    }

    [Test]
    [Timeout(PerTestBudgetSeconds * 1000)]
    public async Task Incident_fixture_launches_on_the_inbox_backend(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        await RunInteractiveAsync(developer: CodexInstructionFixtures.Incident, ptyBackend: "inbox");
    }

    [Test]
    [Timeout(60_000)]
    public async Task Legacy_batch_launcher_still_dies_on_the_incident_fixture()
    {
        RealCliStubGate.SkipIfNotEligible(AgentKind.Codex);
        var shim = NpmShimPath();
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var control = new string('x', 6_700);
        var controlResult = await RealCliStubProcess.RunAsync(
            cmd,
            ["/d", "/c", $"{Quote(shim)} --version -c developer_instructions={control}"],
            new Dictionary<string, string>(),
            TimeSpan.FromSeconds(20));
        controlResult.ExitCode.ShouldBe(0, controlResult.Combined);

        var fail = await RealCliStubProcess.RunAsync(
            cmd,
            ["/d", "/c", $"{Quote(shim)} --version -c developer_instructions={CodexInstructionFixtures.Incident}"],
            new Dictionary<string, string>(),
            TimeSpan.FromSeconds(20));
        fail.ExitCode.ShouldBe(1);
        fail.Combined.ShouldContain("The command line is too long");
    }

    private static async Task RunInteractiveAsync(
        string? controlDeveloper = null,
        string? developer = null,
        string ptyBackend = "modern",
        bool compareBaseInstructions = false,
        int? hop2Target = null)
    {
        RealCliStubGate.SkipIfNotEligible(AgentKind.Codex);
        var configuredExe = Environment.GetEnvironmentVariable(HeadedCodexGate.ExeOverrideEnv);
        var executable = string.IsNullOrWhiteSpace(configuredExe) ? NpmShimPath() : Path.GetFullPath(configuredExe);
        developer ??= hop2Target is null ? CodexInstructionFixtures.Incident : null;

        string? controlInstructions = null;
        if (controlDeveloper is not null)
            controlInstructions = await LaunchOnceAsync(executable, controlDeveloper, ptyBackend, compareFixture: controlDeveloper);

        var incidentInstructions = await LaunchOnceAsync(
            executable, developer, ptyBackend, compareFixture: developer, hop2Target: hop2Target);
        if (compareBaseInstructions && controlInstructions is not null)
            controlInstructions.ShouldBe(incidentInstructions);
    }

    private static async Task<string?> LaunchOnceAsync(
        string executable,
        string? developer,
        string ptyBackend,
        string? compareFixture,
        int? hop2Target = null)
    {
        var nonce = $"STUBCANARY-{Guid.NewGuid():N}";
        var reply = $"STUBREPLY-{Guid.NewGuid():N}";
        var syntheticKey = $"stub-codex-{Guid.NewGuid():N}";
        var tempRoot = Path.Combine(Path.GetTempPath(), $"c0497-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var cwd = Path.Combine(tempRoot, "cwd");
        Directory.CreateDirectory(cwd);
        var logs = Path.Combine(tempRoot, "logs");
        Directory.CreateDirectory(logs);

        await using var stub = await FakeLlmApiServer.StartAsync(new FakeLlmApiOptions { Codex = true });
        stub.Script.SetDefault(StubEndpointKeys.CodexResponses, new ScriptedTextTurn(reply));
        using var overlay = RealCliStubEnv.ForCodex(stub.BaseUrl, syntheticKey);
        var env = new Dictionary<string, string>(overlay.Env, StringComparer.OrdinalIgnoreCase)
        {
            ["TERM"] = "xterm-256color",
        };

        var args = new List<string>
        {
            "--no-alt-screen",
            "--dangerously-bypass-approvals-and-sandbox",
        };
        args.AddRange(overlay.Args);
        args.AddRange(["-c", "disable_paste_burst=true"]);
        if (hop2Target is int target)
        {
            developer = FitHop2Payload(executable, cwd, env, args, target);
            compareFixture = developer;
        }

        developer ??= CodexInstructionFixtures.Incident;
        var fixture = compareFixture ?? developer;
        args.AddRange(["-c", "developer_instructions=" + developer]);

        var options = Options.Create(new AgentRegistrySettings
        {
            DefaultDefinition = "codex",
            Definitions = { ["codex"] = new AgentDefinition { Kind = "Codex", Exe = executable } },
            CodexReadyQuietPeriodMs = 1_000,
            CodexReadyMaxWaitMs = 60_000,
            CodexDoneQuietPeriodMs = 3_000,
            CodexDoneMaxWaitMs = 180_000,
        });

        await using var client = new DirectSessionRunnerClient(logs, ptyBackend: ptyBackend, codexTranscript: true);
        var adapter = new RunnerCodexAdapter(client, options);
        var sessionId = Guid.NewGuid();
        try
        {
            await adapter.StartAsync(
                new AgentLaunchSpec(
                    "codex",
                    AgentKind.Codex,
                    executable,
                    args,
                    env,
                    cwd,
                    120,
                    30,
                    SessionId: sessionId),
                CancellationToken.None);

            var pid = adapter.Pid ?? throw new InvalidOperationException("runner DTO has no child pid");
            var (image, commandLine) = QueryProcess(pid);
            if (executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                image.ShouldBe(executable, StringCompareShould.IgnoreCase);
            else
            {
                Path.GetFileName(image).ShouldBe("node.exe", StringCompareShould.IgnoreCase);
                commandLine.ShouldContain(CodexScriptPath(executable), Case.Insensitive);
                commandLine.ShouldNotContain("codex.cmd");
            }

            (await adapter.WaitForReadyAsync(CancellationToken.None)).ShouldBeTrue();
            // Near-cap (~30k) argv can leave the TUI quiet after splash while it is still
            // parsing; WaitForReady's 1s quiet clock then latches before the composer exists.
            // Wait for the idle placeholder rather than widening CodexReadyQuietPeriodMs.
            await WaitForIdleComposerAsync(client, sessionId, TimeSpan.FromSeconds(30));
            await adapter.SendPromptAsync($"Reply with exactly this token and nothing else is needed: {nonce}", CancellationToken.None);
            var chatHit = await stub.Requests.WaitForAsync(
                r => r.Method == "POST"
                     && r.Path == "/v1/responses"
                     && r.Body.Contains(nonce, StringComparison.Ordinal),
                TimeSpan.FromSeconds(60));
            chatHit.ShouldNotBeNull("stub never saw the nonce — prompt did not reach Codex");

            var turn = await adapter.WaitForTurnCompleteAsync(CancellationToken.None);
            turn.TurnCompleted.ShouldBeTrue();
            turn.ResponseText.ShouldNotBeNull();
            turn.ResponseText!.ShouldContain(reply);

            var transcript = await client.GetTranscriptAsync(sessionId, CancellationToken.None);
            transcript.Entries.Any(e =>
                e.Kind == TranscriptKinds.UserPrompt
                && e.Text != null
                && e.Text.Contains(nonce, StringComparison.Ordinal)).ShouldBeTrue();
            transcript.Entries.Any(e =>
                e.Text != null && e.Text.Contains(reply, StringComparison.Ordinal)).ShouldBeTrue();

            chatHit!.Headers["Authorization"].ShouldBe([$"Bearer {syntheticKey}"]);
            CodexRealCliStubProxyCanaryTests.RecordModelListReads(stub, syntheticKey);

            var strings = WalkStrings(JsonDocument.Parse(chatHit.Body).RootElement).ToList();
            strings.Count(s => s.Contains(fixture, StringComparison.Ordinal)).ShouldBe(1);
            strings.ShouldContain(s => s.Contains(nonce, StringComparison.Ordinal));
            if (fixture == CodexInstructionFixtures.Incident)
            {
                strings.ShouldContain(s => s.Contains(CodexInstructionFixtures.StartSentinel, StringComparison.Ordinal));
                strings.ShouldContain(s => s.Contains(CodexInstructionFixtures.MidSentinel, StringComparison.Ordinal));
                strings.ShouldContain(s => s.Contains(CodexInstructionFixtures.EndSentinel, StringComparison.Ordinal));
            }

            var killed = await adapter.KillAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            killed.ShouldBeTrue();
            await AssertNoProcessMentionsAsync($"127.0.0.1:{stub.ListenPort}");

            return ExtractInstructions(strings);
        }
        finally
        {
            try { await adapter.KillAsync(TimeSpan.FromSeconds(5), CancellationToken.None); }
            catch { /* teardown */ }
        }
    }

    private static string NpmShimPath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var shim = Path.Combine(appData, "npm", "codex.cmd");
        if (!File.Exists(shim))
            throw new SkipTestException($"npm Codex shim not found at {shim}");
        return shim;
    }

    private static async Task WaitForIdleComposerAsync(
        DirectSessionRunnerClient client, Guid sessionId, TimeSpan budget)
    {
        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline)
        {
            var snap = await client.GetSnapshotAsync(sessionId, CancellationToken.None);
            var screen = snap.RenderedScreen ?? "";
            if (screen.Contains("Ask Codex to do anything", StringComparison.Ordinal))
                return;
            await Task.Delay(100);
        }
    }

    private static string FitHop2Payload(
        string executable,
        string cwd,
        IReadOnlyDictionary<string, string> env,
        IReadOnlyList<string> prefix,
        int hop2Target)
    {
        var direct = executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        var shimDir = Path.GetDirectoryName(executable)!;
        var native = direct ? executable : ResolveNative(shimDir) ?? throw new SkipTestException("vendored codex.exe not found");
        var filler = new string('A', Math.Max(100, hop2Target));
        var payload = CodexInstructionFixtures.StartSentinel + filler;
        IReadOnlyList<string> UserArgs() => [.. prefix, "developer_instructions=" + payload];

        var hop2 = WindowsCommandLine.Measure(native, UserArgs());
        if (hop2 > hop2Target)
            payload = payload[..^Math.Min(payload.Length - 20, hop2 - hop2Target)];
        else
            payload += new string('A', hop2Target - hop2);
        WindowsCommandLine.Measure(native, UserArgs()).ShouldBe(hop2Target);
        if (direct) return payload;

        var js = CodexScriptPath(executable);
        if (!File.Exists(js)) throw new SkipTestException($"codex.js not found at {js}");
        var sibling = Path.Combine(shimDir, "node.exe");
        var node = File.Exists(sibling)
            ? sibling
            : WindowsCommandLine.ResolveExecutable("node.exe", cwd, new Dictionary<string, string>(env, StringComparer.OrdinalIgnoreCase));
        IReadOnlyList<string> Hop1Args() => Prepend(js, UserArgs());

        var hop1 = WindowsCommandLine.Measure(node, Hop1Args());
        if (hop1 > CodexLaunchProblemTypes.TransportCeilingChars)
        {
            var extra = hop1 - CodexLaunchProblemTypes.TransportCeilingChars;
            extra.ShouldBeLessThan(payload.Length - 20);
            payload = payload[..^extra];
            WindowsCommandLine.Measure(node, Hop1Args())
                .ShouldBeLessThanOrEqualTo(CodexLaunchProblemTypes.TransportCeilingChars);
        }

        Console.WriteLine(
            $"CARD-0497 V-3 fit hop1={WindowsCommandLine.Measure(node, Hop1Args())} hop2={WindowsCommandLine.Measure(native, UserArgs())} payload={payload.Length}");
        return payload;
    }

    private static string[] Prepend(string first, IReadOnlyList<string> rest)
    {
        var result = new string[rest.Count + 1];
        result[0] = first;
        for (var i = 0; i < rest.Count; i++)
            result[i + 1] = rest[i];
        return result;
    }

    private static string? ResolveNative(string npmRoot)
    {
        foreach (var probe in new[]
                 {
                     Path.Combine(npmRoot, "node_modules", "@openai", "codex", "node_modules", "@openai"),
                     Path.Combine(npmRoot, "node_modules", "@openai"),
                 })
        {
            if (!Directory.Exists(probe)) continue;
            foreach (var platform in Directory.EnumerateDirectories(probe, "codex-win32-*"))
            {
                var vendor = Path.Combine(platform, "vendor");
                if (!Directory.Exists(vendor)) continue;
                foreach (var triple in Directory.EnumerateDirectories(vendor))
                {
                    var exe = Path.Combine(triple, "bin", "codex.exe");
                    if (File.Exists(exe)) return exe;
                }
            }
        }

        return null;
    }

    private static string CodexScriptPath(string shim) =>
        Path.Combine(Path.GetDirectoryName(shim)!, "node_modules", "@openai", "codex", "bin", "codex.js");

    private static (string Image, string CommandLine) QueryProcess(int pid)
    {
        using var searcher = new ManagementObjectSearcher(
            $"SELECT ExecutablePath, CommandLine FROM Win32_Process WHERE ProcessId={pid}");
        using var processes = searcher.Get();
        foreach (ManagementObject obj in processes)
        {
            using (obj)
            {
                return (
                    obj["ExecutablePath"]?.ToString() ?? "",
                    obj["CommandLine"]?.ToString() ?? "");
            }
        }

        throw new InvalidOperationException($"Win32_Process pid {pid} not found");
    }

    private static async Task AssertNoProcessMentionsAsync(string needle)
    {
        var elapsed = Stopwatch.StartNew();
        var remaining = FindProcessesMentioning(needle);
        while (remaining.Count != 0 && elapsed.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(250);
            remaining = FindProcessesMentioning(needle);
        }
        remaining.ShouldBeEmpty("the Codex process tree still carries the fixture's stub endpoint");
    }

    private static List<uint> FindProcessesMentioning(string needle)
    {
        using var searcher = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process");
        using var processes = searcher.Get();
        var remaining = new List<uint>();
        foreach (ManagementObject obj in processes)
        {
            using (obj)
            {
                var cmd = obj["CommandLine"]?.ToString() ?? "";
                if (cmd.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    remaining.Add((uint)obj["ProcessId"]);
            }
        }
        return remaining;
    }

    private static IEnumerable<string> WalkStrings(JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                yield return el.GetString() ?? "";
                break;
            case JsonValueKind.Object:
                foreach (var p in el.EnumerateObject())
                foreach (var s in WalkStrings(p.Value))
                    yield return s;
                break;
            case JsonValueKind.Array:
                foreach (var i in el.EnumerateArray())
                foreach (var s in WalkStrings(i))
                    yield return s;
                break;
        }
    }

    private static string? ExtractInstructions(IReadOnlyList<string> strings) =>
        strings.FirstOrDefault(s => s.Contains("You are Codex", StringComparison.OrdinalIgnoreCase)
            || s.Contains("developer", StringComparison.OrdinalIgnoreCase) && s.Length > 200);

    private static string Quote(string path) => path.Contains(' ') ? $"\"{path}\"" : path;
}
