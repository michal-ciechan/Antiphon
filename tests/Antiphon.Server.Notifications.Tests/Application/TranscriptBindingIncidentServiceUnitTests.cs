using System.Collections.Concurrent;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-1729 Phase 9: the severity, escalation and unowned-session decisions of
/// <see cref="TranscriptBindingIncidentService"/> (CARD-0006, CARD-0101) over the in-memory incident store, recorder
/// and unit of work. An incident counts only once the scope's unit of work has saved it. The owner lookup over
/// delegate task rows, the supervisor's alert rows and the real database error naming stay on Postgres in
/// <see cref="TranscriptBindingIncidentTests"/>.
/// </summary>
[Category("Unit")]
public sealed class TranscriptBindingIncidentServiceUnitTests
{
    /// <summary>
    /// A channel-bound agent with no transcript cannot answer its channel AT ALL — reply dispatch
    /// runs off ingested turn ends and there are none — and a wrongly-bound transcript there is the
    /// privacy failure this card exists for. That earns Critical, which reaches Telegram.
    /// </summary>
    [Test]
    public async Task Transcript_fault_for_a_channel_bound_agent_is_critical()
    {
        var f = new Fixture();
        var (session, agent) = f.OwnedSession();
        f.Store.ChannelBoundAgents[agent] = true;

        await f.Service.OnTranscriptFaultAsync(
            new SessionRunnerTranscriptFaultEvent(
                session,
                TranscriptFaultKinds.TranscriptMissing,
                "the child exited without producing an identifiable transcript",
                CandidatePath: null),
            CancellationToken.None);

        var incident = f.Store.Incidents.Snapshot().ShouldHaveSingleItem();
        incident.AgentId.ShouldBe(agent);
        incident.Kind.ShouldBe(AgentIncidentKind.TranscriptBindFailed);
        incident.Severity.ShouldBe(AlertSeverity.Critical);
        incident.Message.ShouldContain("channel replies cannot be dispatched");
        f.Calls.ShouldHaveSingleItem().RaiseAlert.ShouldBeTrue("Critical reaches Telegram through the incident's alert");
    }

    /// <summary>
    /// A heuristic bind PASSED every adoption rule, so it is not a problem — but which file an
    /// agent is reading from belongs on the record. Timeline row, no alert (mirrors ContextCompacted).
    /// </summary>
    [Test]
    public async Task Heuristic_bind_event_creates_info_incident_without_alert()
    {
        var f = new Fixture();
        var (session, agent) = f.OwnedSession();

        await f.Service.OnHeuristicBindAsync(
            new SessionRunnerTranscriptBoundEvent(
                session,
                @"C:\Users\lndco\.claude\projects\C--src-Antiphon\a1b2c3.jsonl",
                TranscriptBindMethods.Discovery),
            CancellationToken.None);

        var incident = f.Store.Incidents.Snapshot().ShouldHaveSingleItem();
        incident.AgentId.ShouldBe(agent);
        incident.Kind.ShouldBe(AgentIncidentKind.TranscriptBoundByDiscovery);
        incident.Severity.ShouldBe(AlertSeverity.Info);
        incident.Message.ShouldContain(TranscriptBindMethods.Discovery);
        f.Calls.ShouldHaveSingleItem().RaiseAlert.ShouldBeFalse("a successful bind is a timeline row, not an alert");
        f.Alerts.ShouldBeEmpty();
    }

    /// <summary>
    /// When nothing owns the session the outcome must still be visible: Error, not a silent
    /// return and not a Warning that operators filter out. No incident row — there is nowhere
    /// to hang one — matching ChannelReplyDispatcher.ReportLostAsync.
    ///
    /// <para>CARD-0101 added the second half. A log line is not a surface: this branch was the one
    /// way the INCIDENT stream could fall silent while the runner log kept reporting the same fault
    /// every five minutes, which is exactly the "zero new incidents, therefore solved" misreading
    /// the 2026-08-20 investigation made about a cascade that was still live. There is still no
    /// incident row (AgentIncident.AgentId is required), but there is now a standalone alert
    /// carrying the session id — the same shape as an unclaimed AutoCompactFailed.</para>
    /// </summary>
    [Test]
    public async Task Unowned_session_fault_logs_error_and_raises_a_standalone_alert()
    {
        var f = new Fixture();
        var orphan = Guid.NewGuid();

        await f.Service.OnTranscriptFaultAsync(
            new SessionRunnerTranscriptFaultEvent(
                orphan,
                TranscriptFaultKinds.TranscriptMissing,
                "No cwd-matching transcript candidates after 60s",
                CandidatePath: null),
            CancellationToken.None);

        f.Store.Incidents.Snapshot().ShouldBeEmpty("an unowned session has nowhere to hang an incident");
        f.Calls.ShouldBeEmpty();

        f.Logs.ShouldContain(l => l.Contains("[Error]", StringComparison.Ordinal)
            && l.Contains(orphan.ToString("D"), StringComparison.OrdinalIgnoreCase)
            && l.Contains("No agent owns", StringComparison.OrdinalIgnoreCase));

        var alert = f.Alerts.ShouldHaveSingleItem();
        alert.DedupKey.ShouldBe(TranscriptBindingIncidentService.UnownedFaultDedupKey(orphan));
        alert.Severity.ShouldBe(AlertSeverity.Warning, "a fresh fault is not yet an escalation");
        alert.SessionId.ShouldBe(orphan);
        alert.AgentId.ShouldBeNull();
    }

    /// <summary>
    /// CARD-0101 item 4, server half. The existing Critical path is reserved for channel-bound
    /// agents; a delegate task agent is never channel-bound, so on 2026-08-20 every one of ~250
    /// incidents across six sessions was Warning while eleven agent-hours ran unreadable. A refusal
    /// that has been CONTINUOUS past the stuck threshold now raises a distinct Critical incident
    /// regardless of channel binding — the row that says "still broken, for hours" rather than
    /// the thirty-eighth row that says "broken".
    /// </summary>
    [Test]
    public async Task A_prolonged_refusal_escalates_to_critical_without_a_channel_binding()
    {
        var f = new Fixture(new TranscriptBindingSettings { StuckAfterMinutes = 30, StuckRepeatMinutes = 60 });
        var (session, agent) = f.OwnedSession();

        // The 5409c537 shape: 37 reports, 3h6m unbound, no channel binding anywhere.
        await f.Service.OnTranscriptFaultAsync(
            new SessionRunnerTranscriptFaultEvent(
                session,
                TranscriptFaultKinds.AdoptionRefused,
                "no prompt in it matches input delivered to this session",
                CandidatePath: null,
                UnboundSeconds: 11165,
                Repeat: 37),
            CancellationToken.None);

        var incidents = f.Store.Incidents.Snapshot();

        // The base incident is unchanged: the repeats are the evidence the fault is still live.
        incidents.Single(i => i.Kind == AgentIncidentKind.TranscriptBindFailed)
            .Severity.ShouldBe(AlertSeverity.Warning);

        var stuck = incidents.Single(i => i.Kind == AgentIncidentKind.TranscriptBindStuck);
        stuck.AgentId.ShouldBe(agent);
        stuck.Severity.ShouldBe(AlertSeverity.Critical, "no channel binding must not mean no escalation");
        stuck.SessionId.ShouldBe(session);
        stuck.Message.ShouldContain("3.1h", customMessage: "the operator needs the duration, not just the fact");
        stuck.Message.ShouldContain("37 report(s)");

        f.Calls.Single(c => c.Kind == AgentIncidentKind.TranscriptBindStuck)
            .RaiseAlert.ShouldBeTrue("Critical is what reaches Telegram");
    }

    /// <summary>
    /// A first-minute refusal is normal operation on a session whose first turn is slow. Escalating
    /// on it would make the new Critical exactly as ignorable as the Warning it exists to escape.
    /// </summary>
    [Test]
    public async Task A_fresh_refusal_records_the_incident_but_does_not_escalate()
    {
        var f = new Fixture(new TranscriptBindingSettings { StuckAfterMinutes = 30 });
        var (session, _) = f.OwnedSession();

        await f.Service.OnTranscriptFaultAsync(
            new SessionRunnerTranscriptFaultEvent(
                session,
                TranscriptFaultKinds.AdoptionRefused,
                "no prompt in it matches input delivered to this session",
                CandidatePath: null,
                UnboundSeconds: 65,
                Repeat: 1),
            CancellationToken.None);

        var incidents = f.Store.Incidents.Snapshot();
        incidents.Any(i => i.Kind == AgentIncidentKind.TranscriptBindFailed)
            .ShouldBeTrue("the base incident is unconditional");
        incidents.Any(i => i.Kind == AgentIncidentKind.TranscriptBindStuck)
            .ShouldBeFalse("65 seconds unbound is a slow first turn, not a stuck session");
    }

    /// <summary>
    /// The underlying fault repeats every five minutes for as long as it lasts. If the escalation
    /// repeated with it, 37 Warnings would become 37 Criticals and the signal would be right back
    /// where it started. Gated on the committed incident rows, not in-memory service state, so a
    /// server restart or an event-stream reconnect cannot reset it.
    /// </summary>
    [Test]
    public async Task The_escalation_does_not_re_fire_within_its_repeat_window()
    {
        var f = new Fixture(new TranscriptBindingSettings { StuckAfterMinutes = 30, StuckRepeatMinutes = 60 });
        var (session, _) = f.OwnedSession();

        for (var repeat = 37; repeat <= 39; repeat++)
        {
            await f.Service.OnTranscriptFaultAsync(
                new SessionRunnerTranscriptFaultEvent(
                    session,
                    TranscriptFaultKinds.AdoptionRefused,
                    "no prompt in it matches input delivered to this session",
                    CandidatePath: null,
                    UnboundSeconds: 11165 + (repeat - 37) * 300,
                    Repeat: repeat),
                CancellationToken.None);
        }

        var incidents = f.Store.Incidents.Snapshot();
        incidents.Count(i => i.Kind == AgentIncidentKind.TranscriptBindFailed)
            .ShouldBe(3, "the five-minute repeat is deliberately untouched");
        incidents.Count(i => i.Kind == AgentIncidentKind.TranscriptBindStuck)
            .ShouldBe(1, "one escalation per repeat window, or the escalation is just more noise");
    }

    [Test]
    public async Task ClaimRevoked_fault_records_TranscriptClaimRevoked_warning()
    {
        var f = new Fixture();
        var (session, agent) = f.OwnedSession();

        var namesake = Guid.NewGuid();
        await f.Service.OnTranscriptFaultAsync(
            new SessionRunnerTranscriptFaultEvent(
                session,
                TranscriptFaultKinds.ClaimRevoked,
                $"Reclaimed by namesake session {namesake:D}",
                CandidatePath: $@"C:\Users\someone\.claude\projects\C--src-Antiphon\{namesake:D}.jsonl",
                UnboundSeconds: 0,
                Repeat: 1),
            CancellationToken.None);

        var incidents = f.Store.Incidents.Snapshot();
        var incident = incidents.Single(i => i.Kind == AgentIncidentKind.TranscriptClaimRevoked);
        incident.AgentId.ShouldBe(agent);
        incident.Severity.ShouldBe(AlertSeverity.Warning);
        incident.FailureReason.ShouldBe(TranscriptFaultKinds.ClaimRevoked);
        incident.Message.ShouldContain("handed back", Case.Insensitive);
        incidents.Any(i => i.Kind == AgentIncidentKind.TranscriptBindStuck).ShouldBeFalse();
    }

    [Test]
    public async Task ClaimRevoked_fault_is_critical_when_the_displaced_agent_is_channel_bound()
    {
        var f = new Fixture();
        var (session, agent) = f.OwnedSession();
        f.Store.ChannelBoundAgents[agent] = true;

        await f.Service.OnTranscriptFaultAsync(
            new SessionRunnerTranscriptFaultEvent(
                session,
                TranscriptFaultKinds.ClaimRevoked,
                "Reclaimed by namesake session",
                CandidatePath: null),
            CancellationToken.None);

        f.Store.Incidents.Snapshot().Single(i => i.Kind == AgentIncidentKind.TranscriptClaimRevoked)
            .Severity.ShouldBe(AlertSeverity.Critical);
    }

    [Test]
    public async Task ClaimRevoked_fault_never_escalates_to_TranscriptBindStuck()
    {
        var f = new Fixture(new TranscriptBindingSettings { StuckAfterMinutes = 1, StuckRepeatMinutes = 1 });
        var (session, _) = f.OwnedSession();

        await f.Service.OnTranscriptFaultAsync(
            new SessionRunnerTranscriptFaultEvent(
                session,
                TranscriptFaultKinds.ClaimRevoked,
                "Reclaimed by namesake session",
                CandidatePath: null,
                UnboundSeconds: 11165,
                Repeat: 37),
            CancellationToken.None);

        var incidents = f.Store.Incidents.Snapshot();
        incidents.Any(i => i.Kind == AgentIncidentKind.TranscriptBindStuck).ShouldBeFalse();
        incidents.Count(i => i.Kind == AgentIncidentKind.TranscriptClaimRevoked).ShouldBe(1);
    }

    private sealed class Fixture
    {
        public InMemoryTranscriptBindingIncidentStore Store { get; } = new();
        public ConcurrentQueue<RecordedIncident> Calls { get; } = new();
        public List<AlertRaise> Alerts { get; } = [];
        public List<string> Logs { get; } = [];
        public TranscriptBindingIncidentService Service { get; }

        public Fixture(TranscriptBindingSettings? settings = null)
        {
            var database = new InMemoryDatabase();
            var services = new ServiceCollection();
            services.AddScoped(_ => database.OpenUnitOfWork());
            services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<InMemoryUnitOfWork>());
            services.AddSingleton<ITranscriptBindingIncidentStore>(Store);
            services.AddScoped<IAgentIncidentRecorder>(sp =>
                new InMemoryAgentIncidentRecorder(Store, sp.GetRequiredService<InMemoryUnitOfWork>(), Calls));
            services.AddSingleton<IAlertService>(new RecordingAlerts(Alerts));
            var provider = services.BuildServiceProvider();
            Service = new TranscriptBindingIncidentService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                new ListLogger<TranscriptBindingIncidentService>(Logs),
                Options.Create(settings ?? new TranscriptBindingSettings()));
        }

        /// <summary>A session owned by a fresh agent, as the owner lookup would resolve it.</summary>
        public (Guid Session, Guid Agent) OwnedSession()
        {
            var session = Guid.NewGuid();
            var agent = Guid.NewGuid();
            Store.Owners[session] = agent;
            return (session, agent);
        }
    }

    private sealed class RecordingAlerts(List<AlertRaise> sink) : IAlertService
    {
        public Task RaiseAsync(AlertRaise alert, CancellationToken ct)
        {
            lock (sink)
                sink.Add(alert);
            return Task.CompletedTask;
        }
    }

    private sealed class ListLogger<T>(List<string> sink) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (sink)
                sink.Add($"[{logLevel}] {formatter(state, exception)}");
        }
    }
}
