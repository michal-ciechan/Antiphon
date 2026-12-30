using Antiphon.Agents.Pty;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

/// <summary>
/// Launch into a directory Claude has never seen (CARD-0047's standing check interpreter got its own
/// <c>C:\logs\antiphon\check-interpreter</c>, which is the whole point of it — a private transcript
/// root). Claude opens on the trust dialog and waits.
///
/// <para>Everything downstream is blind to that. The dialog makes NO output, so the quiet-period
/// ready detector said READY; the composer then swallowed every write, delivery verification
/// correctly reported <c>NoComposerEvidence</c>, and the always-on kill restarted the session — into
/// the same directory, onto the same dialog. Seven launches, seven kills, zero checks interpreted
/// (2026-08-16). The kill was right; the "ready" was the lie.</para>
///
/// <para>These pin the gates <c>WaitForReadyAsync</c> runs, in order: a trust dialog is cleared
/// before the launch is called ready, a modal we will NOT auto-answer is never keyed into, and —
/// CARD-0103 — the launch finishes with a round trip through the composer that proves the TUI is
/// actually READING, which is the one thing a quiet screen cannot tell you. The scripted client
/// below models a composer: it echoes what is typed and honours Ctrl+U.</para>
/// </summary>
[Category("Unit")]
public class RunnerClaudeAdapterTrustPromptTests
{
    /// <summary>Live 2.1.258 unnumbered confirm. Highlight default is No; marker is ASCII <c>&gt;</c>.</summary>
    private const string TrustScreen = """
        ────────────────────────────────────────────────────────────────────────────────────────────────────
         Accessing workspace:

         C:\logs\antiphon\diagnose

         Quick safety check: Is this a project you created or one you trust? (Like your own code, a well-known open source
         project, or work from your team). If not, take a moment to review what's in this folder first.

         Claude Code'll be able to read, edit, and execute files here.

         Security guide

         > No, exit
           Yes, I trust this folder

         Enter to confirm · Esc to cancel
        """;

    private const string UnrecognisedTrustScreen = """
         Accessing workspace:

         C:\logs\antiphon\diagnose

         Quick safety check: Is this a project you created or one you trust?

         Esc to cancel
        """;

    private static string ReadyScreen => ScriptedClaudeInputGuard.Composer();

    private const string PermissionScreen = """
         Bash command
           git push --force

         Do you want to proceed?
         ❯ 1. Yes
           2. No, and tell Claude what to do differently
        """;

    [Test]
    public async Task A_launch_into_an_untrusted_directory_answers_the_dialog_before_reporting_ready()
    {
        var client = ScreenScriptedRunnerClient.HighlightedList(thenShowing: ReadyScreen);
        await using var adapter = NewAdapter(client);
        var spec = NewSpec();
        await adapter.StartAsync(spec, CancellationToken.None);

        var ready = await adapter.WaitForReadyAsync(CancellationToken.None);

        ready.ShouldBeTrue("the trust dialog is answerable, so the launch must recover, not fail");
        client.Inputs[0].ShouldBe("j");
        client.Inputs[1].ShouldBe("\r");
        client.Inputs.ShouldBe(
            ["j", "\r", ComposerInputProbe.TokenFor(spec.SessionId!.Value), ComposerInputProbe.KillLine]);
        ClaudeBlockingPromptDetector.IsBlocked(adapter.SnapshotRenderedScreen())
            .ShouldBeFalse("ready must mean the composer can actually receive the boot prompt");
    }

    [Test]
    public async Task A_trust_dialog_that_will_not_clear_fails_the_launch_with_a_named_block()
    {
        var client = ScreenScriptedRunnerClient.HighlightedList(thenShowing: ReadyScreen, movesOn: null);
        await using var adapter = NewAdapter(client);
        var spec = NewSpec();
        await adapter.StartAsync(spec, CancellationToken.None);

        var ready = await adapter.WaitForReadyAsync(CancellationToken.None);

        ready.ShouldBeFalse();
        adapter.LaunchBlock.ShouldNotBeNull();
        adapter.LaunchBlock!.Kind.ShouldBe(AgentLaunchBlockKind.TrustDialogNotCleared);
        adapter.LaunchBlock.Reason.ShouldContain(spec.Cwd);
        adapter.LaunchBlock.Reason.ShouldContain("hasTrustDialogAccepted");
        client.Exited.ShouldBeFalse("Enter is withheld while the highlight stays on No");
        client.Inputs.ShouldNotContain("\r");
        client.Inputs.ShouldNotContain(ComposerInputProbe.TokenFor(spec.SessionId!.Value));
    }

    [Test]
    public async Task An_unrecognised_trust_layout_fails_the_launch_without_typing()
    {
        var client = new ScreenScriptedRunnerClient(
            UnrecognisedTrustScreen, clearedBy: "1", thenShowing: ReadyScreen);
        await using var adapter = NewAdapter(client);
        var spec = NewSpec();
        await adapter.StartAsync(spec, CancellationToken.None);

        var ready = await adapter.WaitForReadyAsync(CancellationToken.None);

        ready.ShouldBeFalse();
        adapter.LaunchBlock.ShouldNotBeNull();
        adapter.LaunchBlock!.Kind.ShouldBe(AgentLaunchBlockKind.TrustDialogNotCleared);
        adapter.LaunchBlock.Reason.ShouldContain(spec.Cwd);
        adapter.LaunchBlock.Reason.ShouldContain("hasTrustDialogAccepted");
        client.Inputs.ShouldBeEmpty();
        client.Exited.ShouldBeFalse();
    }

    [Test]
    public async Task A_healthy_launch_types_nothing_but_the_input_probe()
    {
        var client = new ScreenScriptedRunnerClient(ReadyScreen, clearedBy: "1", thenShowing: ReadyScreen);
        await using var adapter = NewAdapter(client);
        var spec = NewSpec();
        await adapter.StartAsync(spec, CancellationToken.None);

        (await adapter.WaitForReadyAsync(CancellationToken.None)).ShouldBeTrue();

        // A session that was never blocked is never keyed into — but it IS probed, because that is
        // the only way to learn the difference between a painted composer and a reading one. The
        // probe writes a token and takes it straight back out; nothing is submitted, ever.
        client.Inputs.ShouldBe(
            [ComposerInputProbe.TokenFor(spec.SessionId!.Value), ComposerInputProbe.KillLine]);
        client.Inputs.ShouldNotContain(i => i.Contains('\r'));
        client.Screen.Contains(ComposerInputProbe.TokenFor(spec.SessionId!.Value), StringComparison.Ordinal)
            .ShouldBeFalse("the probe leaves the composer as it found it");
    }

    [Test]
    public async Task A_permission_modal_at_launch_is_not_auto_confirmed_and_is_not_probed_either()
    {
        var client = new ScreenScriptedRunnerClient(PermissionScreen, clearedBy: "1", thenShowing: ReadyScreen);
        await using var adapter = NewAdapter(client);
        await adapter.StartAsync(NewSpec(), CancellationToken.None);

        var ready = await adapter.WaitForReadyAsync(CancellationToken.None);

        ready.ShouldBeTrue("the lenient pass-through for an un-auto-answerable modal is unchanged");
        client.Inputs.ShouldBeEmpty(
            "keying '1' into a permission modal would approve a tool call nobody asked for — and the "
            + "input probe must not type into it either: a modal is exactly where a stray keystroke "
            + "means something (CARD-0047), so the probe is SKIPPED rather than sent into it");
    }

    // CARD-0103's live shape: the TUI is painted, quiet, unblocked and past the 9s floor, and it is
    // reading nothing. Every output-side signal says ready. The probe is the only one that says no.
    [Test]
    public async Task A_painted_but_deaf_tui_is_not_ready()
    {
        var client = new ScreenScriptedRunnerClient(ReadyScreen, clearedBy: "1", thenShowing: ReadyScreen)
        {
            EchoTypedInput = false,
        };
        await using var adapter = NewAdapter(client);
        await adapter.StartAsync(NewSpec(), CancellationToken.None);

        var ready = await adapter.WaitForReadyAsync(CancellationToken.None);

        ready.ShouldBeFalse(
            "a composer that never renders what was typed is not ready — reporting it ready is how a "
            + "5 829-char brief was typed into a deaf pty three times and parked");
        client.Inputs.ShouldNotBeEmpty("the probe must actually have tried");
    }

    // A composer we cannot empty is not a session to append a boot prompt to: the body would arrive
    // spliced onto whatever is standing there.
    [Test]
    public async Task A_composer_that_will_not_clear_is_not_ready()
    {
        var client = new ScreenScriptedRunnerClient(ReadyScreen, clearedBy: "1", thenShowing: ReadyScreen)
        {
            HonourKillLine = false,
        };
        await using var adapter = NewAdapter(client);
        await adapter.StartAsync(NewSpec(), CancellationToken.None);

        (await adapter.WaitForReadyAsync(CancellationToken.None)).ShouldBeFalse();
        client.Inputs.ShouldContain(ComposerInputProbe.KillLine, "Ctrl+U was tried before giving up");
    }

    // The kill switch, so the probe can be turned off without editing code if it ever misbehaves in
    // production. Off means readiness means exactly what it meant before CARD-0103.
    [Test]
    public async Task A_zero_probe_budget_disables_the_probe_entirely()
    {
        var client = new ScreenScriptedRunnerClient(ReadyScreen, clearedBy: "1", thenShowing: ReadyScreen)
        {
            EchoTypedInput = false,
        };
        await using var adapter = NewAdapter(client, probeTimeoutMs: 0);
        await adapter.StartAsync(NewSpec(), CancellationToken.None);

        (await adapter.WaitForReadyAsync(CancellationToken.None)).ShouldBeTrue();
        client.Inputs.ShouldBeEmpty("a disabled probe writes nothing at all");
    }

    // CARD-2402 S2/S4: the Bypass Permissions warning is answered only for a launch that asked for
    // bypass: StartAsync's own args, or the runner sidecar's projection on attach.
    private const string BypassFlag = "--dangerously-skip-permissions";

    [Test]
    public async Task C2402_Start_with_bypass_flag_accepts()
    {
        var client = new BypassRunnerClient();
        await using (var adapter = NewAdapter(client, trustSettleMs: 200))
        {
            var spec = NewSpec() with { Args = [BypassFlag] };
            await adapter.StartAsync(spec, CancellationToken.None);

            var ready = await adapter.WaitForReadyAsync(CancellationToken.None);

            ready.ShouldBeTrue(client.Evidence);
            adapter.LaunchBlock.ShouldBeNull();
            ClaudeBlockingPromptDetector.IsBlocked(adapter.SnapshotRenderedScreen())
                .ShouldBeFalse("ready must mean the warning was accepted, not skipped\n" + client.Evidence);
            client.Inputs.Take(2).ShouldBe(["j", "\r"], client.Evidence);
            client.Enters.ShouldBe(1, client.Evidence);
            client.Intents.Take(2).ShouldBe([ClaudeDialogInputIntent.StartupBypassAccept, ClaudeDialogInputIntent.StartupBypassAccept]);
            client.Exited.ShouldBeFalse();
        }

        var stuck = new BypassRunnerClient { OnYes = true, ClearsOnEnter = false };
        await using (var adapter = NewAdapter(stuck, trustSettleMs: 200))
        {
            await adapter.StartAsync(NewSpec() with { Args = [BypassFlag] }, CancellationToken.None);

            (await adapter.WaitForReadyAsync(CancellationToken.None)).ShouldBeFalse(stuck.Evidence);
            adapter.LaunchBlock.ShouldNotBeNull();
            adapter.LaunchBlock!.Kind.ShouldBe(AgentLaunchBlockKind.BypassDialogNotCleared);
            stuck.Enters.ShouldBe(2, stuck.Evidence);
            stuck.Intents.ShouldAllBe(i => i == ClaudeDialogInputIntent.StartupBypassAccept);
        }
    }

    [Test]
    public async Task C2402_Attach_with_sidecar_flag_accepts()
    {
        var client = new BypassRunnerClient { PermissionBypassLaunch = true };
        await using var adapter = NewAdapter(client, trustSettleMs: 200);
        await adapter.AttachAsync(Guid.NewGuid(), CancellationToken.None);

        (await adapter.WaitForReadyAsync(CancellationToken.None)).ShouldBeTrue(client.Evidence);
        ClaudeBlockingPromptDetector.IsBlocked(adapter.SnapshotRenderedScreen())
            .ShouldBeFalse("the sidecar says this launch asked for bypass\n" + client.Evidence);
        client.Inputs.Take(2).ShouldBe(["j", "\r"], client.Evidence);
        client.Intents.Take(2).ShouldBe([ClaudeDialogInputIntent.StartupBypassAccept, ClaudeDialogInputIntent.StartupBypassAccept]);
    }

    [Test]
    public async Task C2402_Attach_without_flag_does_not_write()
    {
        foreach (var value in new bool?[] { null, false })
        {
            var client = new BypassRunnerClient { PermissionBypassLaunch = value };
            await using var adapter = NewAdapter(client, trustSettleMs: 200);
            await adapter.AttachAsync(Guid.NewGuid(), CancellationToken.None);

            (await adapter.WaitForReadyAsync(CancellationToken.None))
                .ShouldBeTrue($"PermissionBypassLaunch={value?.ToString() ?? "null"} keeps today's NotAnswerable pass-through");
            client.Inputs.Count.ShouldBe(0, $"PermissionBypassLaunch={value?.ToString() ?? "null"}\n" + client.Evidence);
            adapter.LaunchBlock.ShouldBeNull();
        }
    }

    [Test]
    public async Task C2402_LookAlike_on_bypass_launch_does_not_write()
    {
        var client = new BypassRunnerClient { Title = "WARNING: Claude Code running in restricted mode" };
        await using var adapter = NewAdapter(client, trustSettleMs: 200);
        await adapter.StartAsync(NewSpec() with { Args = [BypassFlag] }, CancellationToken.None);

        (await adapter.WaitForReadyAsync(CancellationToken.None)).ShouldBeTrue(client.Evidence);
        client.Inputs.Count.ShouldBe(0, client.Evidence);
    }

    private static RunnerClaudeAdapter NewAdapter(ISessionRunnerClient client, int probeTimeoutMs = 3000,
        int? trustSettleMs = null) => new(
        client,
        Options.Create(new AgentRegistrySettings
        {
            // The real values are 5s quiet / 9s floor; the logic under test is identical at 100ms.
            ClaudeReadyQuietPeriodMs = 100,
            ClaudeReadyMaxWaitMs = 5000,
            ClaudeReadyMinTotalWaitMs = 0,
            // Production is 90s/250ms/30s/10s; compressed here for the same reason as the floor.
            ClaudeInputProbeTimeoutMs = probeTimeoutMs,
            ClaudeInputProbePollIntervalMs = 25,
            ClaudeInputProbeRetypeIntervalMs = 1000,
            ClaudeInputProbeClearTimeoutMs = 500,
            ClaudeTrustPromptSettleMs = trustSettleMs ?? new AgentRegistrySettings().ClaudeTrustPromptSettleMs,
        }),
        Options.Create(new SupervisionSettings()));

    private static AgentLaunchSpec NewSpec() => new(
        DefinitionName: "claude",
        Kind: AgentKind.ClaudeCode,
        Exe: "claude.exe",
        Args: [],
        Env: new Dictionary<string, string>(),
        Cwd: @"C:\logs\antiphon\check-interpreter",
        Cols: 120,
        Rows: 30,
        SessionId: Guid.NewGuid(), AcceptedStartedAt: DateTime.UnixEpoch);

    /// <summary>
    /// A runner client that renders a fixed screen and makes no output of its own — exactly like a
    /// TUI parked on a modal, which is what made this invisible.
    ///
    /// <para>It also models the two composer behaviours the CARD-0103 probe depends on: typed text is
    /// echoed onto the rendered screen, and Ctrl+U takes it back off. Both are switchable, because
    /// "the composer does not echo" and "the composer will not clear" are the two ways readiness can
    /// now legitimately fail.</para>
    ///
    /// <para>The highlighted-list factory matches S1's <c>ScriptedScreen</c>: it moves on a
    /// configurable key (default <c>j</c>), clears on Enter only when Yes is highlighted, and
    /// records <see cref="Exited"/> if Enter arrives while No is highlighted.</para>
    /// </summary>
    private sealed class ScreenScriptedRunnerClient : ISessionRunnerClient
    {
        private string _screen;
        private readonly ScriptedClaudeInputGuard _guard = new();
        private readonly DateTime _startedAt = DateTime.UtcNow;
        private readonly string? _clearedBy;
        private readonly string _thenShowing;
        private string _composer = string.Empty;
        private long _sequence;
        private readonly bool _isList;
        private bool _listActive;
        private ClaudeTrustDialogHighlight _highlight;
        private readonly string? _movesOn;
        private readonly char _marker = '>';

        public ScreenScriptedRunnerClient(string initial, string clearedBy, string thenShowing)
        {
            _screen = initial;
            _clearedBy = clearedBy;
            _thenShowing = thenShowing;
        }

        private ScreenScriptedRunnerClient(string thenShowing, string? movesOn)
        {
            _isList = true;
            _listActive = true;
            _thenShowing = thenShowing;
            _movesOn = movesOn;
            _highlight = ClaudeTrustDialogHighlight.No;
            _screen = RenderList();
        }

        public static ScreenScriptedRunnerClient HighlightedList(
            string thenShowing, string? movesOn = "j")
            => new(thenShowing, movesOn);

        public List<string> Inputs { get; } = [];

        /// <summary>True when Enter arrived while the highlight was still on No.</summary>
        public bool Exited { get; private set; }

        /// <summary>False models the CARD-0103 shape: painted, quiet, and reading nothing.</summary>
        public bool EchoTypedInput { get; init; } = true;

        public bool HonourKillLine { get; init; } = true;

        public string Screen => _screen == ReadyScreen ? ScriptedClaudeInputGuard.Composer(_composer) : _screen + _composer;

        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct)
        { _guard.Bind(spec.AcceptedStartedAt); return GetAsync(sessionId, ct); }

        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);

        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerSessionDto(
                sessionId, 4321, _startedAt, "Running", null, AgentExitReason.Unknown, _sequence,
                AcceptedStartedAt: _guard.AcceptedStartedAt));

        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerBufferDto(sessionId, "", _sequence));

        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerSnapshotDto(sessionId, Screen, Screen, _sequence, _startedAt,
                _guard.AcceptedStartedAt, _guard.Observe(sessionId, _sequence, Screen)));

        public Task<RunnerConditionalInputResult> SendConditionalInputAsync(Guid sessionId,
            RunnerConditionalInputRequest request, CancellationToken ct) =>
            _guard.WriteAsync(sessionId, request, _sequence, Screen,
                (input, token) => SendInputAsync(sessionId, input, token), ct);

        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct)
        {
            Inputs.Add(input);
            _sequence++;
            if (_isList && _listActive)
            {
                if (_movesOn is not null
                    && input == _movesOn
                    && _highlight == ClaudeTrustDialogHighlight.No)
                {
                    _highlight = ClaudeTrustDialogHighlight.Yes;
                    _screen = RenderList();
                }
                else if (input == "\r")
                {
                    if (_highlight == ClaudeTrustDialogHighlight.Yes)
                    {
                        _screen = _thenShowing;
                        _listActive = false;
                    }
                    else
                    {
                        Exited = true;
                    }
                }
                return Task.CompletedTask;
            }

            if (_clearedBy is not null && input == _clearedBy)
                _screen = _thenShowing;
            else if (input == ComposerInputProbe.KillLine)
            {
                if (HonourKillLine)
                    _composer = string.Empty;
            }
            else if (EchoTypedInput)
                _composer += input;
            return Task.CompletedTask;
        }

        private string RenderList()
        {
            var noRow = _highlight == ClaudeTrustDialogHighlight.No
                ? $" {_marker} No, exit"
                : "   No, exit";
            var yesRow = _highlight == ClaudeTrustDialogHighlight.Yes
                ? $" {_marker} Yes, I trust this folder"
                : "   Yes, I trust this folder";
            return $"""
                ────────────────────────────────────────────────────────────────────────────────────────────────────
                 Accessing workspace:

                 C:\logs\antiphon\diagnose

                 Quick safety check: Is this a project you created or one you trust? (Like your own code, a well-known open source
                 project, or work from your team). If not, take a moment to review what's in this folder first.

                 Claude Code'll be able to read, edit, and execute files here.

                 Security guide

                {noRow}
                {yesRow}

                 Enter to confirm · Esc to cancel
                """;
        }

        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerTranscriptDto(sessionId, [], 0));

        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;

        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => Task.CompletedTask;

        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerSessionDto(
                sessionId, null, DateTime.UtcNow, "Exited", 0, AgentExitReason.KilledByRequest, _sequence));

        public async IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    
        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
}

    /// <summary>
    /// CARD-2402: Claude 2.1.341's Bypass Permissions warning behind a scripted runner. The highlight
    /// starts on No (marker ❯, as M-1 rendered it); <see cref="MovesOn"/> moves it to Yes; Enter on
    /// Yes clears to a composer that echoes and honours Ctrl+U; Enter on No records <see cref="Exited"/>.
    /// Every conditional write records its intent.
    /// </summary>
    private sealed class BypassRunnerClient : ISessionRunnerClient
    {
        private readonly ScriptedClaudeInputGuard _guard = new();
        private readonly DateTime _startedAt = DateTime.UtcNow;
        private bool _dialog = true;
        private string _composer = string.Empty;
        private long _sequence;

        public string Title { get; init; } = "WARNING: Claude Code running in Bypass Permissions mode";
        public bool OnYes { get; set; }
        public string? MovesOn { get; init; } = "j";
        public bool ClearsOnEnter { get; init; } = true;
        public bool? PermissionBypassLaunch { get; init; }
        public bool Exited { get; private set; }
        public List<string> Inputs { get; } = [];
        public List<ClaudeDialogInputIntent> Intents { get; } = [];
        public int Enters => Inputs.Count(i => i == "\r");
        public string Evidence => "inputs=[" + string.Join(",", Inputs.Select(i => ClaudeTrustDialogKeys.Name(i) == "key" ? i : ClaudeTrustDialogKeys.Name(i)))
            + "] intents=[" + string.Join(",", Intents) + "]\n" + Screen;

        public string Screen => _dialog ? Dialog() : ScriptedClaudeInputGuard.Composer(_composer);

        private string Dialog() =>
            new string('─', 120) + "\n"
            + $"  {Title}\n\n"
            + "  In Bypass Permissions mode, Claude Code will not ask for your approval before running potentially dangerous\n"
            + "  commands.\n\n"
            + "  By proceeding, you accept all responsibility for actions taken while running in Bypass Permissions mode.\n\n"
            + "  https://code.claude.com/docs/en/security\n\n"
            + (OnYes ? "    No, exit\n  ❯ Yes, I accept\n" : "  ❯ No, exit\n    Yes, I accept\n")
            + "\n  enter to confirm · esc to cancel";

        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct)
        { _guard.Bind(spec.AcceptedStartedAt); return GetAsync(sessionId, ct); }

        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);

        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerSessionDto(
                sessionId, 4321, _startedAt, "Running", null, AgentExitReason.Unknown, _sequence,
                AcceptedStartedAt: _guard.AcceptedStartedAt, PermissionBypassLaunch: PermissionBypassLaunch));

        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerBufferDto(sessionId, "", _sequence));

        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerSnapshotDto(sessionId, Screen, Screen, _sequence, _startedAt,
                _guard.AcceptedStartedAt, _guard.Observe(sessionId, _sequence, Screen)));

        public Task<RunnerConditionalInputResult> SendConditionalInputAsync(Guid sessionId,
            RunnerConditionalInputRequest request, CancellationToken ct)
        {
            Intents.Add(request.DialogIntent);
            return _guard.WriteAsync(sessionId, request, _sequence, Screen,
                (input, token) => SendInputAsync(sessionId, input, token), ct);
        }

        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct)
        {
            Inputs.Add(input);
            _sequence++;
            if (_dialog)
            {
                if (input == MovesOn && !OnYes) OnYes = true;
                else if (input == "\r" && !OnYes) Exited = true;
                else if (input == "\r" && ClearsOnEnter) _dialog = false;
                return Task.CompletedTask;
            }
            if (input == ComposerInputProbe.KillLine) _composer = string.Empty;
            else _composer += input;
            return Task.CompletedTask;
        }

        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerTranscriptDto(sessionId, [], 0));

        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;

        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => Task.CompletedTask;

        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerSessionDto(
                sessionId, null, DateTime.UtcNow, "Exited", 0, AgentExitReason.KilledByRequest, _sequence));

        public async IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    
        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
}
}
