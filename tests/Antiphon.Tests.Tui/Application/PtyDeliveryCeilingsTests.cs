using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0037 step 3: the delivery ceilings are COUPLED to the pseudoconsole, and the coupling is
/// the point of the card.
///
/// <para>CARD-0030 measured a paste path worth 86 400 bytes in one write, but only where the
/// shipped <c>conpty.dll</c> + <c>OpenConsole.exe</c> are. A machine without them falls back to the
/// inbox conhost, which strips the bracketed-paste markers and clips at one ~1 KB read chunk — so
/// raising the ceilings unconditionally would re-open the original bug on exactly the machines
/// least able to notice. These tests pin that the raise is conditional, that the conservative set
/// is what you get by default and by omission, and that no ceiling exceeds what was measured.</para>
/// </summary>
[Category("Unit")]
public class PtyDeliveryCeilingsTests
{
    private const string AnyReason = "test";

    /// <summary>Where the real gate writes its spill files when it decides to spill.</summary>
    private static readonly Lazy<string> SpillRoot = new(() =>
    {
        var dir = Path.Combine(Path.GetTempPath(), "antiphon-card37-ceilings");
        Directory.CreateDirectory(dir);
        return dir;
    });

    private static AgentTask NewTask(string goal) => new()
    {
        Id = Guid.NewGuid(),
        Title = "ceiling probe",
        Goal = goal,
        Kind = AgentTaskKind.Worker,
        Role = AgentTaskRole.Docs,
        ModelLevel = AgentModelLevel.Medium,
        Workspace = WorkspaceMode.Shared,
        WorkingDirectory = SpillRoot.Value,
        Status = AgentTaskStatus.Dispatched,
    };

    /// <summary>
    /// The inbox arm must be byte-identical to what shipped before this card. It is the arm every
    /// machine without the redistributable runs, and the four briefs stranded on 2026-08-11 are the
    /// reason each of these numbers is what it is.
    /// </summary>
    [Test]
    public void The_inbox_backend_keeps_exactly_the_ceilings_that_shipped()
    {
        var settings = new DelegationSettings();

        var ceilings = settings.CeilingsFor(PtyBackend.InboxConhost, AnyReason);

        ceilings.BriefInlineMaxBytes.ShouldBe(900);
        ceilings.ReplyInlineMaxChars.ShouldBe(3_000);
        ceilings.SingleWriteMaxBytes.ShouldBe(1_024, "one read chunk — where typed-body loss starts");
        ceilings.IsPastePath.ShouldBeFalse();
    }

    /// <summary>
    /// Nothing may be raised past the measurement. 86 400 bytes is the largest body observed to
    /// arrive whole (2/2, single write, production path, real Claude, 2026-08-12) and there is no
    /// evidence of any kind above it; the brief ceiling keeps a further 2x margin because that
    /// envelope is ONE machine and ONE Claude version.
    /// </summary>
    [Test]
    public void No_modern_ceiling_exceeds_the_measured_envelope()
    {
        const int measuredSingleWrite = 86_400;
        var settings = new DelegationSettings();

        var ceilings = settings.CeilingsFor(PtyBackend.ModernConPty, AnyReason);

        ceilings.SingleWriteMaxBytes.ShouldBe(measuredSingleWrite,
            "the tripwire sits exactly at the edge of the evidence — it is not removed on this "
            + "backend, only moved");
        ceilings.BriefInlineMaxBytes.ShouldBeLessThanOrEqualTo(ceilings.SingleWriteMaxBytes,
            "a brief is delivered as one write, so its ceiling cannot exceed the single-write one");
        ceilings.BriefInlineMaxBytes.ShouldBe(43_200,
            "the size measured whole on BOTH the bench and the production path, and the only one "
            + "that also survived a paced delivery");

        // The report ceiling is counted in UTF-16 chars while the transport envelope is UTF-8
        // bytes, and these reports are em-dash-heavy at 3 bytes each. The char ceiling must survive
        // that expansion — BriefInlineMaxBytes shipped once comparing string.Length and mangled
        // four briefs that passed it.
        (ceilings.ReplyInlineMaxChars * 3).ShouldBeLessThanOrEqualTo(ceilings.BriefInlineMaxBytes,
            "a report at this ceiling must stay inside the byte envelope even at 3 bytes per char");
    }

    /// <summary>
    /// The raise is real and it is what re-opens the inline path: at the inbox ceiling of 900 bytes
    /// EVERY brief spills (the reporting contract alone is 838 bytes, so BuildBrief's floor is
    /// ~915), which is safe but means a delegate always pays a file read before it knows its task.
    /// Driven through the REAL gate, not a copy of its arithmetic.
    /// </summary>
    [Test]
    public void The_same_brief_spills_on_the_inbox_backend_and_is_typed_inline_on_the_modern_one()
    {
        var settings = new DelegationSettings();
        var task = NewTask(string.Join("\n", Enumerable.Range(0, 120).Select(i => $"goal line {i:D4}")));

        var onInbox = AgentTaskDispatcher.FitBriefForTyping(
            task, settings, settings.CeilingsFor(PtyBackend.InboxConhost, AnyReason));
        var onModern = AgentTaskDispatcher.FitBriefForTyping(
            task, settings, settings.CeilingsFor(PtyBackend.ModernConPty, AnyReason));

        onInbox.ShouldContain("YOUR BRIEF IS NOT IN THIS MESSAGE",
            customMessage: "on the stripping binary a brief this size must still become a pointer");
        onModern.ShouldNotContain("YOUR BRIEF IS NOT IN THIS MESSAGE",
            customMessage: "and on the paste path it must reach the delegate whole — that is the payoff");
        onModern.ShouldContain("goal line 0000");
        onModern.ShouldContain("goal line 0119");
    }

    /// <summary>
    /// CARD-0649. The desktop process is on the modern pty, so this brief fits inline there.
    /// A runner-bound session is delivered under the inbox single-write ceiling. Fitting the
    /// brief against the desktop ceiling queued it whole, and the queue then replaced it with
    /// a YOUR MESSAGE pointer. The runner cwd must select the inbox ceiling, and that pointer
    /// must carry the marker on the YOUR BRIEF line.
    /// </summary>
    [Test]
    public void A_runner_bound_brief_is_fitted_to_the_inbox_ceiling_not_the_desktop_pty()
    {
        var settings = new DelegationSettings();
        var modern = settings.CeilingsFor(PtyBackend.ModernConPty, AnyReason);
        var task = NewTask(string.Join("\n", Enumerable.Range(0, 120).Select(i => $"goal line {i:D4}")));
        var runner = AgentTaskDispatcher.CeilingsForBrief(modern, "/work/worktrees/task-903bf8a7", settings);

        var typed = AgentTaskDispatcher.FitBriefForTyping(
            task, settings, runner, agentKind: AgentKind.ClaudeCode);
        var inline = AgentTaskDispatcher.FitBriefForTyping(
            task, settings, modern, agentKind: AgentKind.ClaudeCode);

        typed.ShouldContain(DelegationReportFormatter.TaskMarker(task.Id) + " YOUR BRIEF IS NOT IN THIS MESSAGE");
        typed.ShouldNotContain("goal line 0119");
        inline.ShouldContain("goal line 0000");
        inline.ShouldNotContain("YOUR BRIEF IS NOT IN THIS MESSAGE");
    }

    [Test]
    public void A_runner_brief_pointer_fits_one_write_even_with_a_long_title_and_cwd()
    {
        var settings = new DelegationSettings();
        var inbox = settings.CeilingsFor(PtyBackend.InboxConhost, AnyReason);
        var task = NewTask(new string('g', 2_000));
        task.Title = new string('t', 300);
        task.Scope = new string('s', 600);
        var runnerCwd = "/work/" + new string('w', 650);
        PhoneHomeInputSpill? staged = null;

        var pointer = AgentTaskDispatcher.FitBriefForTyping(
            task, settings, inbox, agentKind: AgentKind.ClaudeCode,
            runnerCwd: runnerCwd, stageRemoteSpill: spill => staged = spill);

        staged.ShouldNotBeNull();
        pointer.ShouldStartWith(DelegationReportFormatter.TaskMarker(task.Id));
        pointer.ShouldContain(staged!.RelativePath);
        pointer.ShouldNotContain(task.Scope);
        System.Text.Encoding.UTF8.GetByteCount(pointer).ShouldBeLessThanOrEqualTo(inbox.SingleWriteMaxBytes);
    }

    [Test]
    public void A_runner_pointer_is_measured_after_the_queue_expands_its_spill_path()
    {
        var settings = new DelegationSettings();
        var inbox = settings.CeilingsFor(PtyBackend.InboxConhost, AnyReason);
        var task = NewTask(new string('g', 2000));
        var relative = ".antiphon/task-" + DelegationReportFormatter.Short(task.Id) + "-brief.md";
        var bound = TypedBodySpill.InboxRelativePath(Guid.Empty.ToString("D"));
        var found = false;
        for (var length = 1; length < 1200; length++)
        {
            task.Title = new string('t', length);
            var before = DelegationReportFormatter.BuildBriefPointer(task, settings, relative, 2000);
            var bytes = System.Text.Encoding.UTF8.GetByteCount(before);
            if (bytes > inbox.SingleWriteMaxBytes ||
                System.Text.Encoding.UTF8.GetByteCount(before.Replace(relative, bound, StringComparison.Ordinal))
                    <= inbox.SingleWriteMaxBytes)
                continue;

            found = true;
            PhoneHomeInputSpill? staged = null;
            var pointer = AgentTaskDispatcher.FitBriefForTyping(task, settings, inbox,
                runnerCwd: "/runner/worktrees/task-bound", stageRemoteSpill: spill => staged = spill);
            staged.ShouldNotBeNull();
            var typed = pointer.Replace(staged.RelativePath, bound, StringComparison.Ordinal);
            System.Text.Encoding.UTF8.GetByteCount(typed).ShouldBeLessThanOrEqualTo(inbox.SingleWriteMaxBytes);
            pointer.ShouldNotContain(task.Title);
            break;
        }
        found.ShouldBeTrue("the fixture must exercise a pointer that fits before binding but grows past the limit");
    }

    /// <summary>
    /// The gate is never widened by omission. Every caller that predates the profile — which is
    /// every test, and any future one that forgets — gets the conservative set.
    /// </summary>
    [Test]
    public void A_caller_with_no_profile_gets_the_conservative_ceilings()
    {
        var settings = new DelegationSettings();
        var task = NewTask(string.Join("\n", Enumerable.Range(0, 120).Select(i => $"goal line {i:D4}")));

        AgentTaskDispatcher.FitBriefForTyping(task, settings)
            .ShouldContain("YOUR BRIEF IS NOT IN THIS MESSAGE");
    }

    /// <summary>
    /// The delegate is told what its report ceiling is, and it has to be the one the report will
    /// actually be measured against — a brief quoting 3 000 while the server excerpts at 14 400
    /// makes every delegate spill a report that would have been forwarded whole.
    /// </summary>
    [Test]
    public void The_brief_quotes_the_report_ceiling_that_is_actually_in_force()
    {
        var settings = new DelegationSettings();
        var task = NewTask("do the thing");

        DelegationReportFormatter.BuildBrief(task, settings)
            .ShouldContain("3,000", customMessage: "the default is the inbox number");
        DelegationReportFormatter.BuildBrief(task, settings, settings.ModernPtyReplyInlineMaxChars)
            .ShouldContain("14,400");
    }

    /// <summary>
    /// The dangerous asymmetry, and the reason the server asks instead of assuming: the runner is a
    /// separate process with its own config, and its pty-hosts inherit ITS environment. A server
    /// resolved "modern" in front of an inbox runner would type 43 KB briefs into a pty that clips
    /// at 1 KB — the original failure, restored, while the logs claim the paste path.
    /// </summary>
    [Test]
    public async Task A_runner_on_the_inbox_conhost_downgrades_a_modern_server()
    {
        RequireRedistributable();
        await using var profile = BuildProfile("modern", PtyBackend.InboxConhost);

        var ceilings = await profile.Value.RefreshAsync(CancellationToken.None);

        ceilings.Backend.ShouldBe(DeliveryBackend.InboxConhost);
        ceilings.BriefInlineMaxBytes.ShouldBe(900);
        ceilings.Reason.ShouldContain("session runner",
            customMessage: "and it must say WHY, or the next person re-raises them");
    }

    /// <summary>
    /// A runner that agrees is corroboration, and only then are the raised ceilings used.
    /// </summary>
    [Test]
    public async Task A_runner_on_the_modern_backend_confirms_the_raised_ceilings()
    {
        RequireRedistributable();
        await using var profile = BuildProfile("modern", PtyBackend.ModernConPty);

        var ceilings = await profile.Value.RefreshAsync(CancellationToken.None);

        ceilings.Backend.ShouldBe(DeliveryBackend.ModernConPty);
        ceilings.BriefInlineMaxBytes.ShouldBe(43_200);
    }

    /// <summary>
    /// "I cannot say" is not evidence — it must not downgrade a correctly configured deployment
    /// (an old runner, a restart, the in-proc adapters), and it must not raise anything either. It
    /// leaves this process's own resolution standing, which for the inbox case is the conservative
    /// set regardless of what any runner reports.
    /// </summary>
    [Test]
    public async Task A_silent_runner_leaves_this_processes_own_decision_standing()
    {
        RequireWindowsInboxProfile();
        await using var silentInbox = BuildProfile("inbox", reported: null);
        (await silentInbox.Value.RefreshAsync(CancellationToken.None))
            .Backend.ShouldBe(DeliveryBackend.InboxConhost);

        RequireRedistributable();
        await using var silentModern = BuildProfile("modern", reported: null);
        (await silentModern.Value.RefreshAsync(CancellationToken.None))
            .Backend.ShouldBe(DeliveryBackend.ModernConPty);
    }

    /// <summary>
    /// A server on the inbox conhost is never raised by a runner that has the redistributable: the
    /// server types into its own in-proc ptys too, and the ceilings are one set for the deployment.
    /// </summary>
    [Test]
    public async Task An_inbox_server_is_not_raised_by_a_modern_runner()
    {
        RequireWindowsInboxProfile();
        await using var profile = BuildProfile("inbox", PtyBackend.ModernConPty);

        (await profile.Value.RefreshAsync(CancellationToken.None))
            .Backend.ShouldBe(DeliveryBackend.InboxConhost);
    }

    [Test]
    public async Task Unknown_runner_backend_downgrades_modern_server()
    {
        RequireRedistributable();
        await using var profile = BuildProfile("modern", (PtyBackend)8675309);
        var ceilings = await profile.Value.RefreshAsync(CancellationToken.None);
        ceilings.Backend.ShouldBe(DeliveryBackend.InboxConhost, "unknown runner yields conservative profile");
        ceilings.SingleWriteMaxBytes.ShouldBe(1024);
        ceilings.BriefInlineMaxBytes.ShouldBe(900);
    }

    /// <summary>
    /// Windows 26300+: the inbox conhost forwards the paste markers to a VT-input TUI, and real
    /// Claude kept 86 400 bytes in one write through it (2026-11-30). The inbox profile there carries
    /// the paste-path numbers, still labelled inbox; an older build keeps the shipped set.
    /// </summary>
    [Test]
    public async Task The_inbox_conhost_on_a_marker_forwarding_build_carries_the_paste_path_ceilings()
    {
        RequireWindowsInboxProfile();
        await using var current = BuildProfile("inbox", reported: null, windowsBuild: PtyBackendPolicy.InboxForwardsPasteMarkersBuild);
        var raised = await current.Value.RefreshAsync(CancellationToken.None);
        raised.Backend.ShouldBe(DeliveryBackend.InboxConhost);
        raised.IsPastePath.ShouldBeTrue();
        raised.BriefInlineMaxBytes.ShouldBe(43_200);
        raised.SingleWriteMaxBytes.ShouldBe(86_400);
        raised.Reason.ShouldContain("forwards the paste markers");

        await using var older = BuildProfile("inbox", reported: null, windowsBuild: PtyBackendPolicy.InboxForwardsPasteMarkersBuild - 1);
        var shipped = await older.Value.RefreshAsync(CancellationToken.None);
        shipped.IsPastePath.ShouldBeFalse();
        shipped.BriefInlineMaxBytes.ShouldBe(900);
    }

    /// <summary>
    /// The raise needs the runner to carry the same paste: a runner that says its inbox ptys forward
    /// the markers confirms it, an inbox runner that cannot say (an older binary) downgrades it.
    /// </summary>
    [Test]
    public async Task A_raised_inbox_profile_needs_a_runner_that_forwards_the_markers()
    {
        RequireWindowsInboxProfile();
        const int build = PtyBackendPolicy.InboxForwardsPasteMarkersBuild;
        await using var confirmed = BuildProfile("inbox", PtyBackend.InboxConhost, build, runnerForwards: true);
        (await confirmed.Value.RefreshAsync(CancellationToken.None)).BriefInlineMaxBytes.ShouldBe(43_200);

        await using var modernRunner = BuildProfile("inbox", PtyBackend.ModernConPty, build);
        (await modernRunner.Value.RefreshAsync(CancellationToken.None)).BriefInlineMaxBytes.ShouldBe(43_200);

        await using var oldRunner = BuildProfile("inbox", PtyBackend.InboxConhost, build);
        var downgraded = await oldRunner.Value.RefreshAsync(CancellationToken.None);
        downgraded.BriefInlineMaxBytes.ShouldBe(900);
        downgraded.IsPastePath.ShouldBeFalse();
        downgraded.Reason.ShouldContain("session runner");
    }

    /// <summary>
    /// CARD-2495 slice 2 (Review 3924a055 D-1): Delegation is served live, so an operator override of a ceiling key applies to
    /// the next read of <see cref="PtyDeliveryProfile.Ceilings"/> with no restart and no re-probe. The profile caches only the
    /// backend verdict (backend, markers, reason); the numbers come from the options in force at each read. Off Windows the
    /// profile resolves UnixPty (the production server on server2, which never probes); on Windows it is the inbox conhost of
    /// a build that does not forward the markers (no probe either), and the modern pair when the redistributable is present.
    /// </summary>
    [Test]
    public async Task C2495_the_ceilings_follow_a_delegation_override_made_after_construction()
    {
        var windows = OperatingSystem.IsWindows();
        var options = new SwappableOptions(new DelegationSettings());
        await using var local = BuildProfile(windows ? "inbox" : null, PtyBackend.ModernConPty, options: options);
        var before = local.Value.Ceilings;
        before.Backend.ShouldBe(windows ? DeliveryBackend.InboxConhost : DeliveryBackend.UnixPty);
        before.ReplyInlineMaxChars.ShouldBe(windows ? 3_000 : 14_400, "the shipped default before the override");

        options.Value = new DelegationSettings
        {
            UnixPtyBriefInlineMaxBytes = 1_111, UnixPtyReplyInlineMaxChars = 1_234, UnixPtySingleWriteMaxBytes = 2_222,
            BriefInlineMaxBytes = 811, ReplyInlineMaxChars = 2_345, PtySingleChunkBytes = 999,
            ModernPtyBriefInlineMaxBytes = 3_333, ModernPtyReplyInlineMaxChars = 4_444, ModernPtySingleWriteMaxBytes = 5_555,
        };

        var after = local.Value.Ceilings;
        after.Backend.ShouldBe(before.Backend, "an override changes the numbers, never the backend verdict");
        (after.BriefInlineMaxBytes, after.ReplyInlineMaxChars, after.SingleWriteMaxBytes)
            .ShouldBe(windows ? (811, 2_345, 999) : (1_111, 1_234, 2_222), "the ceilings in force are the overridden keys");
        (await local.Value.RefreshAsync(CancellationToken.None)).ShouldBe(after, "a refresh reads the same live options");

        if (!windows || !ConPtyRedistributable.TryLocate(out _, out _))
            return;
        var modernOptions = new SwappableOptions(new DelegationSettings());
        await using var modern = BuildProfile("modern", PtyBackend.ModernConPty, options: modernOptions);
        (await modern.Value.RefreshAsync(CancellationToken.None)).ReplyInlineMaxChars.ShouldBe(14_400);
        modernOptions.Value = options.Value;
        var modernAfter = modern.Value.Ceilings;
        modernAfter.Backend.ShouldBe(DeliveryBackend.ModernConPty);
        (modernAfter.BriefInlineMaxBytes, modernAfter.ReplyInlineMaxChars, modernAfter.SingleWriteMaxBytes)
            .ShouldBe((3_333, 4_444, 5_555), "the modern keys apply at the next read, not at the next re-probe");
    }

    [Test]
    [Arguments(PtyBackend.ModernConPty, 19041, true)]
    [Arguments(PtyBackend.ModernConPty, null, true)]
    [Arguments(PtyBackend.InboxConhost, 26299, false)]
    [Arguments(PtyBackend.InboxConhost, 26300, true)]
    [Arguments(PtyBackend.InboxConhost, null, false)]
    [Arguments(PtyBackend.UnixPty, 26300, false)]
    public void Paste_markers_are_forwarded_by_the_modern_pair_and_by_inbox_from_26300(PtyBackend backend, int? build, bool expected) =>
        PtyBackendPolicy.ForwardsPasteMarkers(backend, build).ShouldBe(expected);

    /// <summary>
    /// CARD-1938. Inbox conhost is a Windows backend. Off Windows,
    /// <see cref="PtyBackendPolicy"/> returns <see cref="PtyBackend.UnixPty"/> before any
    /// Windows selector, so these InboxConhost assertions are the Windows profile.
    /// The Linux rc row excludes exactly these two methods; the rest of the class stays required.
    /// </summary>
    private static void RequireWindowsInboxProfile()
    {
        if (!OperatingSystem.IsWindows())
            Skip.Test(
                "CARD-1938: Windows inbox conhost delivery profile. PtyBackendPolicy resolves UnixPty off Windows and Windows backend selectors do not apply. Required on Windows.");
    }

    private static void RequireRedistributable()
    {
        if (!OperatingSystem.IsWindows()) throw new SkipTestException("Windows delivery profile proof");
        ConPtyRedistributable.TryLocate(out _, out var why).ShouldBeTrue("required shipped pair: " + why);
    }

    /// <summary>A profile whose runner answers <paramref name="reported"/> (null = cannot say).</summary>
    private static Owned BuildProfile(string? backendOverride, PtyBackend? reported, int windowsBuild = 19041,
        bool? runnerForwards = null, IOptions<DelegationSettings>? options = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ISessionRunnerClient>(new StubRunnerClient(reported, runnerForwards));
        var provider = services.BuildServiceProvider();

        return new Owned(provider, new PtyDeliveryProfile(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<PtyDeliveryProfile>.Instance,
            options ?? Options.Create(new DelegationSettings()),
            TimeProvider.System,
            backendOverride,
            windowsBuild: windowsBuild));
    }

    /// <summary>An options instance whose value an operator override replaces after the profile is built.</summary>
    private sealed class SwappableOptions(DelegationSettings value) : IOptions<DelegationSettings>
    {
        public DelegationSettings Value { get; set; } = value;
    }

    private sealed record Owned(ServiceProvider Provider, PtyDeliveryProfile Value) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

    /// <summary>Answers the capability probe and nothing else — the profile calls nothing else.</summary>
    private sealed class StubRunnerClient(PtyBackend? reported, bool? forwards = null) : ISessionRunnerClient
    {
        public Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct) =>
            Task.FromResult(reported is { } b
                ? new RunnerCapabilitiesDto(b.ToString(), "stub", "stub", false, PtyForwardsPasteMarkers: forwards)
                : null);

        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct) =>
            throw new NotSupportedException();
    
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
