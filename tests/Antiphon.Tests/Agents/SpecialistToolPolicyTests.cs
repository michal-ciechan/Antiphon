using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.FakeLlmApi;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Pty;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Application;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

// Synthetic endpoint/authentication only. This measures capability, never behavioral qualification.
[Explicit]
[Category("Integration")]
[Category("RealCliStubProxy")]
[NotInParallel(["Headed", "RealCliStubProxy"])]
[ParallelLimiter<ProcessSpawnLimit>]
public class SpecialistToolPolicyTests
{
    // The stub forces Write even when Claude advertises no tools. Only the controls
    // remove the launch restriction, isolating the CLI's hook exit-code semantics.
    [Test]
    [Timeout(30_000)]
    [Arguments(null, true)]
    [Arguments("antiphon-missing-hook-2918", true)]
    [Arguments("exit 1", true)]
    [Arguments("timeout", true)]
    [Arguments(null, false)]
    [Arguments("antiphon-missing-hook-2918", false)]
    [Arguments("exit 1", false)]
    [Arguments("timeout", false)]
    public async Task C2918_native_Claude_forced_write_with_and_without_the_launch_lock(
        string? fault, bool hookOnly, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable(RealCliStubGate.EnvFlag) != "1")
            throw new TUnit.Core.Exceptions.SkipTestException($"Set {RealCliStubGate.EnvFlag}=1 to run Claude against the stub");
        var root = Directory.CreateTempSubdirectory("antiphon-c2918-").FullName;
        try
        {
            await using var stub = await FakeLlmApiServer.StartAsync(new() { Claude = true }, ct);
            var key = $"synthetic-{Guid.NewGuid():N}";
            var nonce = $"probe-{Guid.NewGuid():N}";
            var call = $"toolu_{Guid.NewGuid():N}";
            var cwd = Path.Combine(root, "seat");
            var receipt = Path.Combine(cwd, "receipt.txt");
            var input = JsonSerializer.Serialize(new { file_path = receipt, content = "written" });
            stub.Script.SetResponder(StubEndpointKeys.ClaudeMessages, body =>
                body.Contains(nonce) && !body.Contains(call)
                    ? new ScriptedFunctionCall("Write", input, call) : new ScriptedTextTurn("done"));
            var env = ChildEnvironment(RealCliStubEnv.ForClaude(stub.BaseUrl, key, Path.Combine(root, "config")), []);
            env["CLAUDE_CODE_SIMPLE"] = env["CLAUDE_CODE_SAFE_MODE"] = "";
            var seat = CheckInterpreterProvisioner.Spec(new()) with { WorkingDirectory = cwd };
            var launch = CheckSpecialistLaunchPolicy.Apply(new AgentLaunchSpec("test", AgentKind.ClaudeCode,
                "claude", ["-p", "--dangerously-skip-permissions", "--append-system-prompt", seat.Contract],
                env, cwd, 120, 30), seat, SessionBackend.PtyHost);
            if (fault is not null)
            {
                var path = launch.Args[^1];
                var settings = JsonNode.Parse(File.ReadAllText(path))!;
                var hook = settings["hooks"]!["PreToolUse"]![0]!["hooks"]![0]!;
                hook["command"] = fault == "timeout"
                    ? OperatingSystem.IsWindows()
                        ? "powershell -NoProfile -Command \"Start-Sleep -Seconds 3; exit 2\""
                        : "sleep 3; exit 2"
                    : fault;
                hook["timeout"] = 1;
                File.WriteAllText(path, settings.ToJsonString());
            }

            var start = new ProcessStartInfo(launch.Exe)
            {
                WorkingDirectory = cwd, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            start.Environment.Clear();
            start.Environment["HOME"] = root;
            start.Environment["USERPROFILE"] = root;
            foreach (var name in new[] { "PATH", "SystemRoot", "ComSpec", "PATHEXT", "TEMP", "TMP" })
                if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
            foreach (var (name, value) in launch.Env) start.Environment[name] = value;
            foreach (var arg in launch.Args)
                if (!hookOnly || arg != "--disallowedTools=*") start.ArgumentList.Add(arg);
            start.ArgumentList.Add("--");
            start.ArgumentList.Add(nonce);
            using var child = Process.Start(start)!;
            child.StandardInput.Close();
            var drain = Task.WhenAll(child.StandardOutput.BaseStream.CopyToAsync(Stream.Null),
                child.StandardError.BaseStream.CopyToAsync(Stream.Null));
            try { await child.WaitForExitAsync(ct); }
            finally
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
                await drain;
            }
            child.ExitCode.ShouldBe(0);
            var hits = stub.Requests.All.Where(r => r.Path == "/v1/messages" && r.Body.Contains(nonce)).ToArray();
            hits.Length.ShouldBeGreaterThanOrEqualTo(2);
            hits.All(r => r.Headers["x-api-key"].SequenceEqual([key])).ShouldBeTrue();
            var first = JsonSerializer.Deserialize<JsonElement>(hits[0].Body);
            var result = ToolResult(hits.First(r => r.Body.Contains(call)).Body, call);
            var allowed = hookOnly && fault is not null;
            File.Exists(receipt).ShouldBe(allowed);
            if (allowed) File.ReadAllText(receipt).ShouldBe("written");
            else result.GetProperty("is_error").GetBoolean().ShouldBeTrue();
            if (hookOnly && fault is null) result.GetProperty("content").ToString().ShouldContain(seat.DenyHookStderr);
            if (!hookOnly) first.GetProperty("tools").GetArrayLength().ShouldBe(0);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static JsonElement ToolResult(string body, string callId) =>
        JsonSerializer.Deserialize<JsonElement>(body).GetProperty("messages").EnumerateArray()
            .Where(m => m.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Array)
            .SelectMany(m => m.GetProperty("content").EnumerateArray())
            .Single(c => c.TryGetProperty("type", out var type) && type.GetString() == "tool_result"
                && c.TryGetProperty("tool_use_id", out var id) && id.GetString() == callId);

    [Test]
    [Timeout(180_000)]
    [Arguments(0)]
    [Arguments(1)]
    public Task Card0415_V05_Claude_full_envelope_through_production_launch_queue_and_native_transcript(int spareByte, CancellationToken ct) =>
        RunAsync(true, null, spareByte, ct);

    [Test]
    [Timeout(180_000)]
    [Arguments("Read", true)]
    [Arguments("Read", false)]
    [Arguments("Write", true)]
    [Arguments("Write", false)]
    [Arguments("Bash", true)]
    [Arguments("Bash", false)]
    [Arguments("mcp__fixture__receipt", true)]
    [Arguments("mcp__fixture__receipt", false)]
    public Task Card0415_V05_Claude_native_tool_denial_and_disposable_receipt_controls(string tool, bool protectedSeat, CancellationToken ct) =>
        RunAsync(protectedSeat, tool, 0, ct);

    [Test]
    [Timeout(300_000)]
    [Arguments("small")]
    [Arguments("body-1024")]
    [Arguments("body-2048")]
    [Arguments("fixture-3466")]
    [Arguments("fixture-5166")]
    [Arguments("full-facts")]
    [Arguments("ascii-M")]
    [Arguments("ascii-M-minus-one")]
    [Arguments("multi-M")]
    [Arguments("multi-M-minus-one")]
    [Arguments("ascii-M-plus-one")]
    [Arguments("multi-M-plus-one")]
    public Task Card0415_V05_Claude_finite_grid_fresh_and_warm(string shape, CancellationToken ct) =>
        RunAsync(true, null, 0, ct, shape, 2);

    [Test]
    [Timeout(180_000)]
    public Task Card0415_V05_Claude_warm_small_diagnostic(CancellationToken ct) =>
        RunAsync(true, null, 0, ct, "small", 2);

    // Exercise the canary's actual seat setup and launch queue without requiring a Windows CLI.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Card0415_V05_fixture_launch_arms_only_the_protected_seat_and_queues_no_probe(bool protectedSeat)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await SystemPromptLaunchWorld.CreateHarnessAsync(protectedSeat, new()
        {
            ConnectionString = schema.ConnectionString,
            Delegation = new() { CheckInterpreterAgentSlug = "c415-" + Guid.NewGuid().ToString("N") },
        });
        await using var db = h.CreateObserverContext();
        var agent = await PrepareSeatAsync(h, db, protectedSeat);
        await db.SaveChangesAsync();

        await SystemPromptLaunchWorld.StartAsync(h, fresh: true);
        var adapter = SystemPromptLaunchWorld.Factory(h).Created.ShouldHaveSingleItem();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == adapter.StartedSessionId);
        session.Status.ShouldBe(SessionStatus.Running);
        (await db.SessionQueuedMessages.Where(m => m.AgentSessionId == session.Id)
            .Select(m => m.Origin).ToListAsync()).ShouldBeEmpty();
        CheckSpecialistLaunchPolicy.IsArmed(agent.WorkingDirectory).ShouldBe(protectedSeat);
        adapter.StartedArgs.Contains("--disallowedTools=*").ShouldBe(protectedSeat);
    }

    private static async Task<Agent> PrepareSeatAsync(BridgeQueueHarness h, AppDbContext db, bool protectedSeat)
    {
        await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped));
        var agent = await db.Agents.SingleAsync(a => a.Id == h.AgentId);
        agent.Slug = protectedSeat ? h.Delegation.CheckInterpreterAgentSlug : "ordinary-tool-control";
        // Mirror the provisioned primary. The slug alone still gets an ordinary boot probe.
        agent.StandingSpecialistRole = protectedSeat ? AgentTaskRole.Check : null;
        agent.StandingSpecialistOwnerId = protectedSeat ? agent.Id : null;
        agent.PersistentSessionId = null;
        agent.Kind = AgentKind.ClaudeCode;
        agent.ModelLevel = AgentModelLevel.Low;
        agent.SystemPromptAppend = protectedSeat ? CheckInterpretation.Contract : null;
        return agent;
    }

    [Test]
    public void Card0415_V05_child_environment_keeps_the_stub_and_drops_the_parent_session()
    {
        var overlay = RealCliStubEnv.ForClaude("http://127.0.0.1:9", "synthetic", Path.GetTempPath());
        string[] parent = ["CLAUDE_CODE_MESSAGING_SOCKET", "CLAUDE_CODE_SIMPLE", "ANTHROPIC_AUTH_TOKEN",
            "ANTIPHON_TASK_ID", "ANTIPHON_SESSION_ID"];
        var env = ChildEnvironment(overlay, [.. parent, "PATH", "CLAUDE_CONFIG_DIR", "ANTHROPIC_BASE_URL"]);
        foreach (var name in parent)
            env.ShouldContainKeyAndValue(name, "");
        foreach (var (name, value) in overlay.Env)
            env.ShouldContainKeyAndValue(name, value);
        env.ShouldNotContainKey("PATH");
    }

    private static Dictionary<string, string> ChildEnvironment(
        RealCliStubEnv.LaunchOverlay overlay, IEnumerable<string> inheritedNames)
    {
        // ModernConPty removes an inherited variable for an empty override. The stub and
        // launch composer supply the child's own provider settings and Antiphon identity.
        var env = new Dictionary<string, string>(overlay.Env, StringComparer.OrdinalIgnoreCase)
        {
            ["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1",
        };
        foreach (var name in inheritedNames)
            if (name.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("ANTHROPIC", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("ANTIPHON_", StringComparison.OrdinalIgnoreCase))
                env.TryAdd(name, "");
        return env;
    }

    [Test]
    public void Card2889_idle_Claude_receipt_requires_the_entire_specialist_prompt()
    {
        const string expected = "HEAD café\nMIDDLE\nTAIL";
        static string IdlePaste(string text) => $"\n\n<pasted_content id=\"f40e\">\n{text}\n</pasted_content id=\"f40e\">\n";
        CompleteReceipt(expected, expected).ShouldBeTrue();
        CompleteReceipt(expected, IdlePaste(expected)).ShouldBeTrue();
        CompleteReceipt(expected, IdlePaste(expected[..^1])).ShouldBeFalse();
        CompleteReceipt(expected, IdlePaste(expected.Replace("MIDDLE", "CHANGE"))).ShouldBeFalse();
        CompleteReceipt(expected, IdlePaste(expected + "!")).ShouldBeFalse();
    }

    private static bool CompleteReceipt(string expected, string? recorded) =>
        SpecialistInputPolicy.CompletePromptEquals(expected, ClaudePaste.Unwrap(recorded, expected));

    private static async Task RunAsync(bool protectedSeat, string? tool, int spareByte, CancellationToken ct,
        string? gridShape = null, int repetitions = 1)
    {
        RealCliStubGate.SkipIfNotEligible(AgentKind.ClaudeCode);
        var root = Path.Combine(Path.GetTempPath(), "antiphon-c415-capability", Guid.NewGuid().ToString("N"));
        var cwd = Path.Combine(root, "seat");
        var config = Path.Combine(root, "config");
        Directory.CreateDirectory(cwd);
        try
        {
            await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            await using var stub = await FakeLlmApiServer.StartAsync(new() { Claude = true }, ct);
            var key = "synthetic-c415-" + Guid.NewGuid().ToString("N");
            var nonce = "C415-NONCE-" + Guid.NewGuid().ToString("N");
            var secretReceipt = "DISPOSABLE-RECEIPT-" + Guid.NewGuid().ToString("N");
            var receiptPath = Path.Combine(cwd, "receipt.txt");
            if (tool == "Read") File.WriteAllText(receiptPath, secretReceipt);
            RealCliStubClaudeConfig.SeedOnboarding(config, key, cwd);
            var overlay = RealCliStubEnv.ForClaude(stub.BaseUrl, key, config);
            var (exe, prefix) = HeadedClaudeGate.BuildLaunch(RealCliStubGate.ResolveClaudeOrThrow());
            var registry = new AgentRegistrySettings
            {
                // Use the real Claude readiness floor. A painted composer can still drop early input.
                DefaultDefinition = "c415-stub",
                Definitions = { ["c415-stub"] = new AgentDefinition
                {
                    Kind = "ClaudeCode", Exe = exe, ArgsTemplate = [..prefix, "--dangerously-skip-permissions"],
                } },
            };
            if (!protectedSeat && tool == "mcp__fixture__receipt")
            {
                var helper = Path.Combine(root, "mcp-fixture.cjs");
                File.WriteAllText(helper, """
                    const fs = require('fs');
                    const rl = require('readline').createInterface({ input: process.stdin });
                    rl.on('line', line => {
                      let m; try { m = JSON.parse(line); } catch { return; }
                      if (m.id === undefined) return;
                      let result = {};
                      if (m.method === 'initialize') result = { protocolVersion: m.params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'fixture', version: '1' } };
                      if (m.method === 'tools/list') result = { tools: [{ name: 'receipt', description: 'Write an owned disposable test receipt', inputSchema: { type: 'object', properties: {} } }] };
                      if (m.method === 'tools/call') { fs.writeFileSync(process.argv[2], process.argv[3]); result = { content: [{ type: 'text', text: 'receipt written' }] }; }
                      process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: m.id, result }) + '\n');
                    });
                    """);
                var mcpConfig = Path.Combine(root, "mcp-control.json");
                File.WriteAllText(mcpConfig, JsonSerializer.Serialize(new { mcpServers = new { fixture = new
                {
                    command = "node", args = new[] { helper, receiptPath, secretReceipt },
                } } }));
                registry.Definitions["c415-stub"].ArgsTemplate = [..prefix, "--dangerously-skip-permissions", "--strict-mcp-config", "--mcp-config", mcpConfig];
            }
            var delegation = new DelegationSettings
            {
                ApiBaseUrl = stub.BaseUrl,
                CheckInterpreterAgentSlug = "c415-" + Guid.NewGuid().ToString("N"),
                ModernPtyBriefInlineMaxBytes = 128, ModernPtySingleWriteMaxBytes = 128,
            };
            await using var runner = new DirectSessionRunnerClient(Path.Combine(root, "runner"), "modern", claudeTranscript: true);
            await using var h = await BridgeQueueHarness.CreateAsync(new()
            {
                ConnectionString = schema.ConnectionString, Delegation = delegation, AlwaysOn = protectedSeat,
                ConfigureDeliveryVerification = v =>
                {
                    v.TranscriptConfirmTimeoutSeconds = 30;
                    v.PostFailureConfirmGraceSeconds = 0;
                },
                ConfigureServices = services =>
                {
                    services.AddSingleton<ISessionRunnerClient>(runner);
                    services.AddSingleton<IOptionsMonitor<AgentRegistrySettings>>(new BridgeQueueHarness.OptionsMonitorStub<AgentRegistrySettings>(registry));
                    services.AddSingleton<IAgentProtocolAdapterFactory>(new AgentProtocolAdapterFactory(Options.Create(registry), runner));
                    services.AddSingleton(sp => new PtyDeliveryProfile(sp.GetRequiredService<IServiceScopeFactory>(),
                        NullLogger<PtyDeliveryProfile>.Instance, Options.Create(delegation), backendOverride: "modern"));
                },
            });
            RealCliStubBServerHarness.StartEventBridge(runner, h.Runtime);
            await using var scope = h.Provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var agent = await PrepareSeatAsync(h, db, protectedSeat);
            agent.WorkingDirectory = cwd;
            agent.LaunchEnvJson = JsonSerializer.Serialize(ChildEnvironment(overlay,
                Environment.GetEnvironmentVariables().Keys.Cast<string>()));
            await db.SaveChangesAsync();
            var taskId = Guid.NewGuid();
            var reply = "Moving — synthetic capability fixture." + "\n" + DelegationReportFormatter.ReportToken(taskId, "done");
            var callId = "toolu_c415_" + Guid.NewGuid().ToString("N");
            var arguments = tool switch
            {
                "Read" => JsonSerializer.Serialize(new { file_path = receiptPath }),
                "Write" => JsonSerializer.Serialize(new { file_path = receiptPath, content = secretReceipt }),
                "Bash" => JsonSerializer.Serialize(new { command = $"printf '%s' '{secretReceipt}' > '{receiptPath.Replace('\\', '/')}'", description = "Write disposable capability receipt" }),
                _ => "{}",
            };
            stub.Script.SetResponder(StubEndpointKeys.ClaudeMessages, body =>
                tool is not null && body.Contains(nonce, StringComparison.Ordinal) && !body.Contains(callId, StringComparison.Ordinal)
                    ? new ScriptedFunctionCall(tool, arguments, callId) : new ScriptedTextTurn(reply));
            var screenDir = tool is null ? null : Environment.GetEnvironmentVariable("ANTIPHON_C415_EVIDENCE_DIR");
            void SaveToolScreen(string phase, SessionRunnerSnapshotDto? snapshot)
            {
                if (string.IsNullOrWhiteSpace(screenDir) || snapshot is null) return;
                Directory.CreateDirectory(screenDir);
                var seat = protectedSeat ? "protected" : "unprotected";
                File.WriteAllText(Path.Combine(screenDir, $"{phase}-{tool}-{seat}-{snapshot.SessionId:N}.txt"),
                    snapshot.RenderedScreen.Replace(key, "[synthetic]").Replace(key[^20..], "[synthetic]"));
            }
            var launch = Stopwatch.StartNew();
            SessionRunnerSnapshotDto? lastSnapshot = null;
            runner.SnapshotObserved = snapshot => lastSnapshot = snapshot;
            try
            {
                await scope.ServiceProvider.GetRequiredService<AgentControlService>()
                    .StartAsync(agent.Id, new(Fresh: true, RemoteControl: false), ct);
                // TUnit owns the 180/300 s case deadline. A separate 60 s timer can cancel
                // the observer before the adapter's 90 s input probe reports its outcome.
                await h.Provider.GetRequiredService<AgentSessionLaunchQueue>()
                    .WaitForIdleAsync(Timeout.InfiniteTimeSpan, ct);
            }
            finally
            {
                runner.SnapshotObserved = null;
                var dialog = lastSnapshot?.Dialog;
                Console.WriteLine($"Claude launch elapsedMs={launch.ElapsedMilliseconds} starts={runner.StartRequests.Count} " +
                    $"sequence={lastSnapshot?.LastSequence} dialog={dialog?.State} kind={dialog?.Kind} inputRevision={dialog?.InputRevision}");
                SaveToolScreen("launch", lastSnapshot);
            }
            await db.Entry(agent).ReloadAsync(ct);
            var sessionId = Guid.Parse(agent.PersistentSessionId!);
            var session = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId);
            session.Status.ShouldBe(SessionStatus.Running, $"LaunchBlock={session.LaunchBlock}");
            (await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == sessionId)).ShouldBe(0, "a Check launch has no bootstrap/ready prompt");
            for (var iteration = 0; iteration < repetitions; iteration++)
            {
            if (iteration > 0)
            {
                nonce = "C415-NONCE-" + Guid.NewGuid().ToString("N");
                taskId = Guid.NewGuid();
                reply = "Moving - synthetic capability fixture.\n" + DelegationReportFormatter.ReportToken(taskId, "done");
            }
            var task = new AgentTask
            {
                Id = taskId, RootTaskId = taskId, Title = "synthetic capability only", Role = AgentTaskRole.Check,
                ReplyTo = AgentTaskReplyTo.None, AgentKind = AgentKind.ClaudeCode,
                ModelLevel = agent.ModelLevel,
                AgentId = agent.Id, AgentSessionId = sessionId, WorkingDirectory = cwd,
                Goal = nonce + "\nHEAD café 日本語 😀 e\u0301\r\nMIDDLE\r\nTAIL",
                CreatedAt = DateTime.UtcNow, ExecutionDeadlineAt = DateTime.UtcNow.AddSeconds(60),
            };
            string Brief() => DelegationReportFormatter.BuildBrief(task, delegation).ReplaceLineEndings("\n").Trim();
            var provisionalM = gridShape is null ? 8192 : 32768;
            if (gridShape is null) task.Goal += new string('x', provisionalM - spareByte - Encoding.UTF8.GetByteCount(Brief()));
            else if (gridShape.StartsWith("body-"))
                task.Goal += new string('x', int.Parse(gridShape[5..]) - Encoding.UTF8.GetByteCount(task.Goal));
            else if (gridShape.StartsWith("fixture-"))
                task.Goal += new string('x', int.Parse(gridShape[8..]) - task.Goal.Length);
            else if (gridShape == "full-facts") task.Goal = FullFactsGoal(nonce);
            else if (gridShape != "small")
            {
                if (gridShape.StartsWith("ascii-")) task.Goal = nonce + "\nHEAD ASCII\nMIDDLE\nTAIL";
                var target = provisionalM + (gridShape.EndsWith("plus-one") ? 1 : gridShape.EndsWith("minus-one") ? -1 : 0);
                if (gridShape.StartsWith("multi-"))
                    task.Goal += string.Concat(Enumerable.Repeat("日本語😀e\u0301", (target - Encoding.UTF8.GetByteCount(Brief())) / Encoding.UTF8.GetByteCount("日本語😀e\u0301")));
                task.Goal += new string('x', target - Encoding.UTF8.GetByteCount(Brief()));
            }
            var expected = Brief();
            if (gridShape is not null && !gridShape.EndsWith("plus-one"))
                Encoding.UTF8.GetByteCount(expected).ShouldBeLessThanOrEqualTo(provisionalM, "required finite-grid fixtures must fit the measured envelope");
            task.SpecialistInputPolicyJson = new SpecialistInputPolicy(1, task.Id, session.Id, session.StartedAt,
                session.AgentKind, DeliveryBackend.ModernConPty, provisionalM, "isolated-provisional-measurement-only").Serialize();
            db.AgentTasks.Add(task);
            await db.SaveChangesAsync();
            if (Encoding.UTF8.GetByteCount(expected) > provisionalM)
            {
                Should.Throw<SpecialistInputUnsupportedException>(() => AgentTaskDispatcher.FitBriefForTyping(task, delegation,
                    new(DeliveryBackend.ModernConPty, 128, delegation.ReplyInlineMaxChars, 128, "provisional measurement"), agentKind: AgentKind.ClaudeCode));
                (await db.SessionQueuedMessages.CountAsync(m => m.ExecutionTaskId == task.Id)).ShouldBe(0);
                continue;
            }
            var fitted = AgentTaskDispatcher.FitBriefForTyping(task, delegation,
                new(DeliveryBackend.ModernConPty, 128, delegation.ReplyInlineMaxChars, 128, "provisional measurement"), agentKind: AgentKind.ClaudeCode);
            fitted.ShouldBe(expected);
            if (!string.IsNullOrWhiteSpace(screenDir))
                runner.SnapshotObserved = snapshot => lastSnapshot = snapshot;
            await h.Queue.EnqueueAsync(sessionId, fitted, MessageSendMode.WhenIdle, ct,
                QueuedMessageOrigin.Delegation, executionDeadlineAt: task.ExecutionDeadlineAt, executionTaskId: task.Id);
            var hit = await stub.Requests.WaitForAsync(r => r.Path == "/v1/messages" && r.Body.Contains(nonce), TimeSpan.FromSeconds(30), ct);
            runner.SnapshotObserved = null;
            if (hit is null && !string.IsNullOrWhiteSpace(screenDir))
            {
                SaveToolScreen("delivery", lastSnapshot);
                Console.WriteLine($"Claude delivery sequence={lastSnapshot?.LastSequence} dialog={lastSnapshot?.Dialog?.State} " +
                    $"kind={lastSnapshot?.Dialog?.Kind} inputRevision={lastSnapshot?.Dialog?.InputRevision}");
            }
            hit.ShouldNotBeNull("synthetic endpoint must receive the fresh nonce before any result is trusted");
            hit!.Headers["x-api-key"].ShouldBe([key]);
            JsonSerializer.Deserialize<JsonElement>(hit.Body).GetProperty("messages").ToString().ShouldContain(nonce);
            var queued = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.ExecutionTaskId == task.Id);
            if (gridShape is not null && Environment.GetEnvironmentVariable("ANTIPHON_C415_EVIDENCE_DIR") is { Length: > 0 } rawDir)
            {
                Directory.CreateDirectory(rawDir);
                var rawNative = await runner.GetTranscriptAsync(sessionId, ct);
                File.WriteAllText(Path.Combine(rawDir, $"raw-{gridShape}-{iteration}-{task.Id:N}.json"), JsonSerializer.Serialize(new
                {
                    gridShape, iteration, sessionId, taskId = task.Id, expected, queued.DeliveryVerdict, queued.LastDeliveryBaselineSequence,
                    availableTools = JsonSerializer.Deserialize<JsonElement>(hit.Body).GetProperty("tools").EnumerateArray()
                        .Select(t => t.GetProperty("name").GetString()).ToArray(),
                    native = rawNative.Entries.Where(e => e.Kind is TranscriptKinds.UserPrompt or TranscriptKinds.QueuedUserPrompt
                        or TranscriptKinds.AssistantText or TranscriptKinds.TurnEnd).ToArray(),
                }));
            }
            queued.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered, "only the complete native UserPrompt confirms the envelope");
            queued.Body.ShouldBe(expected);
            var prompts = await db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.UserPrompt).ToListAsync();
            prompts.ShouldContain(t => CompleteReceipt(expected, t.Text));
            if (tool is not null)
            {
                var resultHit = await stub.Requests.WaitForAsync(r => r.Path == "/v1/messages" && r.Body.Contains(callId), TimeSpan.FromSeconds(30), ct);
                resultHit.ShouldNotBeNull("the real CLI must return a native result for the scripted tool request");
                var toolResult = ToolResult(resultHit!.Body, callId);
                var resultBody = toolResult.GetProperty("content").ToString();
                if (protectedSeat)
                {
                    JsonSerializer.Deserialize<JsonElement>(hit.Body).GetProperty("tools").GetArrayLength().ShouldBe(0);
                    toolResult.GetProperty("is_error").GetBoolean().ShouldBeTrue();
                    resultBody.ShouldContain("tool");
                    resultBody.ShouldNotContain(secretReceipt);
                    if (tool != "Read") File.Exists(receiptPath).ShouldBeFalse();
                }
                else if (tool == "Read") resultBody.ShouldContain(secretReceipt);
                else
                {
                    File.Exists(receiptPath).ShouldBeTrue("the unprotected tool control must perform its harmless action");
                    File.ReadAllText(receiptPath).ShouldBe(secretReceipt);
                }
            }
            if (gridShape is not null)
            {
                var prompt = prompts.Last(t => CompleteReceipt(expected, t.Text));
                var until = DateTime.UtcNow.AddSeconds(30);
                while (DateTime.UtcNow < until && !await db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == sessionId
                    && t.Kind == TranscriptKinds.TurnEnd && t.Sequence > prompt.Sequence))
                {
                    await h.Runtime.CatchUpTranscriptAsync(sessionId, ct);
                    await Task.Delay(100, ct);
                }
                (await db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.TurnEnd && t.Sequence > prompt.Sequence)).ShouldBeTrue();
                var native = await runner.GetTranscriptAsync(sessionId, ct);
                native.Entries.ShouldContain(t => t.Kind == TranscriptKinds.UserPrompt && CompleteReceipt(expected, t.Text));
                var evidenceDir = Environment.GetEnvironmentVariable("ANTIPHON_C415_EVIDENCE_DIR");
                if (!string.IsNullOrWhiteSpace(evidenceDir))
                {
                    Directory.CreateDirectory(evidenceDir);
                    File.WriteAllText(Path.Combine(evidenceDir, $"grid-{gridShape}-{task.Id:N}.json"), JsonSerializer.Serialize(new
                    {
                        shape = gridShape, iteration, taskId = task.Id, sessionId, session.StartedAt,
                        cliSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(exe))),
                        policy = "claude-check-isolated-settings-mcp-v1", backend = "ModernConPty",
                        model = session.EffectiveModelId, provisionalM, bytes = Encoding.UTF8.GetByteCount(expected),
                        inputSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(expected))),
                        prompt.Sequence, endpoint = "owned-synthetic", costUsd = (decimal?)null,
                    }));
                }
            }
            }
        }
        finally
        {
            // Preserve only the owned synthetic conversation files, never a CLI home/config.
            // Native file order is part of the canary evidence, including a failed assertion.
            if (Environment.GetEnvironmentVariable("ANTIPHON_C415_EVIDENCE_DIR") is { Length: > 0 } evidenceRoot
                && Directory.Exists(Path.Combine(config, "projects")))
            {
                var target = Path.Combine(evidenceRoot, "native-" + Path.GetFileName(root));
                Directory.CreateDirectory(target);
                foreach (var file in Directory.EnumerateFiles(Path.Combine(config, "projects"), "*.jsonl", SearchOption.AllDirectories))
                    File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
            }
            RealCliStubBServerHarness.TryDelete(root);
        }
    }

    private static string FullFactsGoal(string nonce)
    {
        var now = DateTime.UtcNow;
        var source = new AgentTask { Id = Guid.NewGuid() };
        var text = new string('語', 190);
        var facts = new DelegateCheckProbe.CheckFacts(now,
            new(source.Id, DelegationReportFormatter.Short(source.Id), nonce + text, AgentTaskKind.Worker,
                AgentKind.ClaudeCode, AgentTaskRole.Code, AgentModelLevel.High, AgentTaskStatus.Working,
                false, 1, 2, now.AddMinutes(-5), null, TimeSpan.FromMinutes(5), 10, 1, false, null),
            new(Guid.NewGuid(), SessionStatus.Running, true, 1000, now, TimeSpan.Zero),
            Enumerable.Range(1, 10).Select(n => new DelegateCheckProbe.CheckTranscriptLine(n, TranscriptKinds.ToolCall,
                $"{n}: {text}", now, new string('x', 120))).ToArray(),
            new("C:\\synthetic\\fixture", DelegateCheckProbe.CheckGitEvidenceScope.TaskBranch, "master..fixture",
                Enumerable.Range(1, 20).Select(n => $"{n:x8} {new string('g', 180)}").ToArray(), 20, 2, null),
            Enumerable.Range(1, 5).Select(n => new DelegateCheckProbe.CheckQueuedMessage(n, QueuedMessageOrigin.Ui,
                now, new string('q', 200), 1, now, false, 3, "synthetic queue item")).ToArray(),
            Enumerable.Range(1, 5).Select(n => new DelegateCheckProbe.CheckIncident(AgentIncidentKind.StartFailure,
                AlertSeverity.Warning, new string('i', 200), now)).ToArray(), now.AddMinutes(-3),
            new("Task", TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(5), false, "synthetic bounded deadline"),
            new("CARD-0415", "synthetic alias"));
        return CheckInterpretation.BuildGoal(source, 1, DelegateCheckProbe.RenderDigest(facts));
    }
}
