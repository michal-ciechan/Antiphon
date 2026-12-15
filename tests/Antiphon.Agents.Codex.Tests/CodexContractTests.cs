using System.Text.RegularExpressions;
using Antiphon.Agents.Pty;
using Antiphon.FakeLlmApi;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Agents.Codex.Tests;

/// <summary>
/// Herdr/Codex extraction slice 18 (owner direction 2026-12-04): the Codex CLI behaviour the production adapter and
/// version probe rely on, as one body run against BOTH the real codex and FakeCodex (<see cref="CodexContractTarget"/>).
/// A green real row proves the fake faithful for that behaviour; a red real row means the fake (and every test written
/// against it) models a Codex that no longer exists: fix the fake. The composer rows are
/// <see cref="CodexComposerContractTests"/>. The shape follows the Herdr suite (HerdrContractTests, slice 17b) and
/// Claude's FakeVsRealClipParityTests.
/// <para>
/// The round-trip row is the stub-provider half of the former CodexAdapterIntegrationTests (Antiphon.Tests): the same
/// production-adapter assertions against both targets. Its real-model half (a real streaming turn against the real
/// service) is <see cref="CodexRealServiceAdapterTests"/>, real only and opt-in. Each row names the production reader it pins.
/// </para>
/// <para>
/// The fake rows need no codex and no login. The real rows skip unless <c>ANTIPHON_REAL_CLI_STUB_TESTS=1</c> and a codex
/// CLI is installed (or <c>ANTIPHON_CODEX_EXE</c> names a candidate); they never spend a model turn and never read the
/// operator's Codex home. Run them on every Codex CLI upgrade (docs/agent-kinds.md "Codex contract tests"):
/// </para>
/// <code>
/// $env:ANTIPHON_REAL_CLI_STUB_TESTS=1
/// dotnet run --project tests/Antiphon.Agents.Codex.Tests -- --treenode-filter "/*/*/Codex*ContractTests/*"
/// </code>
/// </summary>
[NotInParallel("CodexContract")]
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public class CodexContractTests
{
    internal const string CustodyChild = "custody-child";

    /// <summary>
    /// Production reader: CodexStartupScreen.Classify and CodexTrustPromptDetector inside CodexReadyWait
    /// (RunnerCodexAdapter.WaitForReadyAsync), which answers the trust dialog with Enter. A fresh cwd must show the
    /// dialog (Reason Trust) before anything answers it, and the production ready gate must then reach the idle composer
    /// (Reason Ready). The cwd is a fresh git repository, like every production worktree: codex-cli 0.177.4 shows no
    /// trust dialog for an empty folder with nothing to trust (CARD-2500, <see cref="CodexContractTarget.Cwd"/>).
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Timeout(180_000)]
    public async Task Fresh_cwd_shows_the_trust_dialog_and_the_ready_gate_answers_it(
        string target, CancellationToken cancellationToken)
    {
        CodexContractTargets.SkipIfNotEligible(target);
        await using var codex = CodexContractTargets.Create(target);
        await codex.StartSessionAsync(pasteBurst: false, cancellationToken);

        var seen = new List<CodexStartupReason>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            var frame = await codex.Client.GetSnapshotAsync(codex.SessionId, cancellationToken);
            var reason = CodexStartupScreen.Classify(frame.RenderedScreen, frame.RawOutput).Reason;
            if (seen.Count == 0 || seen[^1] != reason)
                seen.Add(reason);
            if (reason is CodexStartupReason.Trust or CodexStartupReason.Ready)
                break;
            await Task.Delay(100, cancellationToken);
        }

        seen.ShouldContain(CodexStartupReason.Trust,
            $"[{target}] a cwd Codex has never seen must show the trust dialog first; classified {string.Join(" > ", seen)}");
        seen.ShouldNotContain(CodexStartupReason.Ready, $"[{target}] the composer must not be ready before trust is answered");

        (await codex.Adapter.WaitForReadyAsync(cancellationToken)).ShouldBeTrue(
            $"[{target}] the production ready gate must answer trust and reach the composer");
        var idle = await codex.Client.GetSnapshotAsync(codex.SessionId, cancellationToken);
        CodexStartupScreen.Classify(idle.RenderedScreen, idle.RawOutput).Reason.ShouldBe(CodexStartupReason.Ready,
            $"[{target}] idle frame:\n{idle.RenderedScreen}");
    }

    /// <summary>
    /// The former CodexAdapterIntegrationTests on the stub provider (CARD-0108 S3; its real-model turn is
    /// <see cref="CodexRealServiceAdapterTests"/>): the production <c>RunnerCodexAdapter</c> launched in the
    /// shape that test used (paste burst on, so the first CR can fold and <c>CodexSubmitConfirmation</c> must press
    /// Enter again, never re-type). Production readers: RunnerCodexAdapter.SendPromptAsync (CodexSubmitConfirmation
    /// against the UserPrompt row), RunnerCodexAdapter.WaitForTurnCompleteAsync (verdict and reply from the
    /// <c>task_complete</c> and <c>AgentMessage</c> rows, not the screen), CodexTranscriptNormalizer (a final_answer
    /// carries task_complete's turn id as ApiCallId, which the report gate needs) and the provider projection
    /// (<c>-c model_providers.*</c>, the env_key Bearer). The reply is the stub's, so the fake row is not pre-scripted
    /// with its answer: FakeCodex has to call the provider and write the rows itself.
    /// <para>
    /// CARD-2500: the final_answer attribution depends on the provider marking its answer
    /// <c>phase:"final_answer"</c>, as the real service does; the real CLI copies that phase onto the AgentMessage
    /// row and writes none when the provider sends none. The stub sends it
    /// (<see cref="OpenAiResponsesSse.FinalAnswerPhase"/>).
    /// </para>
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Timeout(240_000)]
    public async Task Production_adapter_round_trip_takes_its_verdict_and_reply_from_the_rollout(
        string target, CancellationToken cancellationToken)
    {
        CodexContractTargets.SkipIfNotEligible(target);
        await using var codex = CodexContractTargets.Create(target);
        await codex.StartProviderAsync(cancellationToken);
        var nonce = $"C18-{Guid.NewGuid():N}";
        var reply = $"PONG {nonce}";
        codex.Stub.Script.SetDefault(StubEndpointKeys.CodexResponses, new ScriptedTextTurn(reply));
        await codex.StartSessionAsync(pasteBurst: true, cancellationToken);

        (await codex.Adapter.WaitForReadyAsync(cancellationToken)).ShouldBeTrue($"[{target}] ready");
        var prompt = $"Reply with exactly PONG {nonce} and no other text.";
        await codex.Adapter.SendPromptAsync(prompt, cancellationToken);
        var result = await codex.Adapter.WaitForTurnCompleteAsync(cancellationToken);
        Console.WriteLine($"[{target}] TurnCompleted={result.TurnCompleted} ResponseText=<<{result.ResponseText}>>");

        result.TurnCompleted.ShouldBeTrue($"[{target}] no task_complete row. Screen:\n{codex.Adapter.SnapshotRenderedScreen()}");
        result.ResponseText.ShouldNotBeNull();
        result.ResponseText!.ShouldContain(reply, Case.Sensitive,
            $"[{target}] ResponseText must be the provider's answer from the AgentMessage row, not the screen");
        result.IsAskingQuestion.ShouldBeFalse();

        var transcript = await codex.Client.GetTranscriptAsync(codex.SessionId, cancellationToken);
        transcript.Entries.Where(e => e.Kind == TranscriptKinds.UserPrompt).ShouldHaveSingleItem(
            $"[{target}] one submit, never re-typed").Text.ShouldNotBeNull().ShouldContain(prompt);
        var end = transcript.Entries.Last(e => e.Kind == TranscriptKinds.TurnEnd);
        end.ApiCallId.ShouldNotBeNullOrWhiteSpace($"[{target}] task_complete carries its turn id");
        transcript.Entries
            .Where(e => e.Kind == TranscriptKinds.AssistantText && e.ApiCallId == end.ApiCallId)
            .ShouldContain(e => e.Text!.Contains(reply, StringComparison.Ordinal),
                $"[{target}] the final answer must carry task_complete's identity");

        var chat = await codex.Stub.Requests.WaitForAsync(
            r => r.Method == "POST" && r.Path == "/v1/responses" && r.Body.Contains(nonce, StringComparison.Ordinal),
            TimeSpan.FromSeconds(5));
        chat.ShouldNotBeNull($"[{target}] the turn must reach the provider with the prompt");
        chat!.Headers["Authorization"].ShouldBe([$"Bearer {codex.SyntheticKey}"]);
        // CARD-2500: recorded, not required. codex-cli 0.177.4's interactive TUI read no provider model list on this
        // stub (Windows, 2026-12-15, with and without a git cwd: the stub saw only POST /v1/responses on the provider
        // path, plus /ps/plugins/installed and /api/codex/settings/user on chatgpt_base_url). FakeCodex still reads it
        // at startup. Any read there is must carry the same synthetic Bearer as the turn.
        var models = codex.Stub.Requests.All.Where(r => r.Method == "GET" && r.Path == "/v1/models").ToList();
        Console.WriteLine($"[{target}] GET /v1/models seen {models.Count} time(s) (recorded, not asserted)");
        models.ShouldAllBe(r => r.Headers["Authorization"].SequenceEqual(new[] { $"Bearer {codex.SyntheticKey}" }),
            $"[{target}] a model-list read carries the synthetic Bearer");
        codex.Stub.Requests.All.ShouldAllBe(r => r.ListenPort == codex.Stub.ListenPort);

        (await codex.Adapter.KillAsync(TimeSpan.FromSeconds(10), cancellationToken)).ShouldBeTrue();
    }

    /// <summary>
    /// Production reader: CodexCliVersionProbe, which runs <c>codex --version</c> and parses stdout with
    /// <c>CodexCliVersion.ParseBanner</c>. All three printers must emit the one banner shape the probe and its fixtures
    /// rely on, <c>codex-cli &lt;semver&gt;</c>: the real CLI, FakeCodex, and CodexVersionChild (the custody-child the
    /// probe's own tests start, Antiphon.CustodyTestChild), so a real banner change shows up here against both fakes.
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Arguments(CustodyChild)]
    [Timeout(120_000)]
    public async Task Version_banner_is_the_codex_cli_semver_line_the_probe_parses(
        string target, CancellationToken cancellationToken)
    {
        string stdout;
        if (target == CustodyChild)
        {
            var dll = Path.Combine(AppContext.BaseDirectory, "custody-child", "Antiphon.CustodyTestChild.dll");
            File.Exists(dll).ShouldBeTrue($"custody-child is staged at {dll}");
            var receipts = Directory.CreateTempSubdirectory("antiphon-codex-contract-version-").FullName;
            try
            {
                var run = await CodexContractTargets.RunAsync(
                    "dotnet", [dll, "codex-version", "success", receipts], env: null, cancellationToken);
                run.ExitCode.ShouldBe(0, run.Stderr);
                stdout = run.Stdout;
            }
            finally
            {
                Directory.Delete(receipts, recursive: true);
            }
        }
        else
        {
            CodexContractTargets.SkipIfNotEligible(target);
            await using var codex = CodexContractTargets.Create(target);
            await codex.StartProviderAsync(cancellationToken);
            var (app, args, env) = codex.VersionCommand();
            var run = await CodexContractTargets.RunAsync(app, args, env, cancellationToken);
            run.ExitCode.ShouldBe(0, $"[{target}] stderr: {run.Stderr}");
            stdout = run.Stdout;
        }

        Console.WriteLine($"[{target}] --version stdout: {stdout.Trim()}");
        var lines = stdout.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
        lines.ShouldContain(l => Regex.IsMatch(l, @"\Acodex-cli \d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?\z"),
            $"[{target}] stdout must carry a `codex-cli <semver>` line: {stdout}");
        CodexCliVersion.ParseBanner(stdout).ShouldNotBeNull($"[{target}] CodexCliVersion.ParseBanner must read: {stdout}");
    }
}
