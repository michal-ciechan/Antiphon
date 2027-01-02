using Antiphon.Server.Application.Interfaces;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Time.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class GrokRulesInitializationTests
{
    [Test]
    [Arguments(QueuedMessageStatus.Canceled)]
    [Arguments(QueuedMessageStatus.Pending)]
    public async Task A_previous_launch_cannot_cover_the_new_read_or_hide_its_deadline(QueuedMessageStatus status)
    {
        await using var f = new MemoryFixture();
        var previous = CreateReceipt(f.Id);
        var id = Guid.NewGuid();
        f.Rows.Insert(new()
        {
            Id = id, AgentSessionId = f.Id, Sequence = 1, Origin = QueuedMessageOrigin.System,
            CreatedAt = f.Now.AddMinutes(-1), Status = status,
            CanceledAt = status == QueuedMessageStatus.Canceled ? f.Now : null,
            Body = GrokRulesRefreshService.Prompt(id, previous),
            RulesRefreshKey = $"launch:{previous.Generation:N}", RulesReceiptJson = JsonSerializer.Serialize(previous),
        });

        await f.Rules.ReconcileAsync(f.Id, CancellationToken.None);

        var launch = f.Rows.Snapshot().Single(m => m.RulesRefreshKey == $"launch:{f.Receipt.Generation:N}");
        launch.Status.ShouldBe(QueuedMessageStatus.Pending);
        launch.RulesCoveredByMessageId.ShouldBeNull();
        f.Clock.SetUtcNow(launch.RulesDeadlineAt.ShouldNotBeNull());
        await f.Rules.ReconcileAsync(f.Id, CancellationToken.None);
        f.Session.GrokRulesFailure.ShouldBe("grok_rules_initialization_failed: timeout");
        f.Rows.Snapshot().Single(m => m.Id == id).Status.ShouldBe(status);
    }

    [Test]
    public async Task A_canceled_read_cannot_cover_a_later_boundary_in_the_same_launch()
    {
        await using var f = new MemoryFixture();
        await f.Rules.ReconcileAsync(f.Id, CancellationToken.None);
        var launch = f.Rows.Snapshot().Single();
        launch.Status = QueuedMessageStatus.Canceled;
        launch.CanceledAt = f.Now;
        f.Rows.Update(launch);
        f.Transcript.Insert(new()
        {
            Id = Guid.NewGuid(), AgentSessionId = f.Id, Sequence = 1, Kind = TranscriptKinds.CompactBoundary,
            CreatedAt = f.Now, Timestamp = f.Now,
        });

        await f.Rules.ReconcileAsync(f.Id, CancellationToken.None);

        var rows = f.Rows.Snapshot();
        rows.Single(m => m.RulesBoundarySequence == 1).RulesCoveredByMessageId.ShouldBeNull();
        rows.Single(m => m.Id == launch.Id).Status.ShouldBe(QueuedMessageStatus.Canceled);
        f.Session.GrokRulesState.ShouldBe(GrokRulesState.Pending);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Native_split_ack_and_late_owning_prompt_release_once_after_successful_turn(bool latePrompt)
    {
        await using var fixture = new MemoryFixture();
        await fixture.Rules.ReconcileAsync(fixture.Id, CancellationToken.None);
        var row = fixture.Rows.Snapshot().Single();
        row.DeliveryAttempts = 1; row.LastDeliveryBaselineSequence = 0;
        fixture.Rows.Update(row);
        var normalizer = new Antiphon.SessionRunner.GrokTranscriptNormalizer();
        var promptId = Guid.NewGuid().ToString("D");
        var ack = $"ANTIPHON_RULES_ACK id={row.Id:N} generation={fixture.Receipt.Generation:N} sha256={fixture.Receipt.Sha256}";
        var user = normalizer.Normalize(Native(new { sessionUpdate = "user_message_chunk", content = new { type = "text", text = row.Body } })).ShouldHaveSingleItem();
        if (!latePrompt) Persist(1, user);
        foreach (var chunk in new[] { ack[..20], ack[20..70], ack[70..] })
            normalizer.Normalize(Native(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = chunk } })).ShouldBeEmpty();
        var final = normalizer.Normalize(Native(new { sessionUpdate = "turn_completed", prompt_id = promptId, stop_reason = "end_turn" }));
        final.Single(p => p.Kind == TranscriptKinds.AssistantText).Text.ShouldBe(ack);
        long sequence = 2;
        foreach (var part in final) Persist(sequence++, part);
        await fixture.Rules.ReconcileAsync(fixture.Id, CancellationToken.None);
        if (latePrompt)
        {
            fixture.Session.GrokRulesState.ShouldBe(GrokRulesState.Pending);
            Persist(1, user);
            await fixture.Rules.ReconcileAsync(fixture.Id, CancellationToken.None);
        }
        await fixture.Rules.ReconcileAsync(fixture.Id, CancellationToken.None);
        row = fixture.Rows.Snapshot().Single();
        row.RulesAcknowledgedAt.ShouldNotBeNull(); row.RulesPromptSequence.ShouldBe(1);
        row.DeliveryAttempts.ShouldBe(1);
        fixture.Rows.Snapshot().Count.ShouldBe(1);
        fixture.Session.GrokRulesState.ShouldBe(GrokRulesState.Ready);

        string Native(object update) => JsonSerializer.Serialize(new { method = "session/update", @params = new
        { sessionId = fixture.Id.ToString("D"), update, _meta = new { eventId = Guid.NewGuid().ToString("D"), promptId } } });
        void Persist(long seq, Antiphon.SessionRunner.TranscriptPart part) => fixture.Transcript.Insert(new()
        {
            Id = Guid.NewGuid(), AgentSessionId = fixture.Id, Sequence = seq, Kind = part.Kind,
            Text = part.Text, Uuid = part.Uuid, StopReason = part.StopReason, CreatedAt = fixture.Now, Timestamp = fixture.Now
        });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Exhausted_delivery_fails_only_after_a_persisted_unconfirmed_verdict(bool inFlight)
    {
        await using var fixture = new MemoryFixture();
        await fixture.Rules.ReconcileAsync(fixture.Id, CancellationToken.None);
        var row = fixture.Rows.Snapshot().Single();
        row.RulesDeadlineAt.ShouldNotBeNull("startup deadline begins at ready eligibility even before typing");
        row.DeliveryAttempts = 3;
        row.Status = inFlight ? QueuedMessageStatus.Sent : QueuedMessageStatus.Pending;
        row.DeliveryVerdict = inFlight ? null : DeliveryVerdict.NoTranscriptRecord;
        fixture.Rows.Update(row);
        await fixture.Rules.ReconcileAsync(fixture.Id, CancellationToken.None);
        var session = fixture.Session;
        session.GrokRulesState.ShouldBe(inFlight ? GrokRulesState.Pending : GrokRulesState.Failed);
        if (!inFlight) session.GrokRulesFailure.ShouldBe("grok_rules_initialization_failed: delivery_failed");
    }

    [Test]
    [Arguments("valid", true)]
    [Arguments("wrong_id", false)]
    [Arguments("wrong_hash", false)]
    [Arguments("wrong_generation", false)]
    [Arguments("no_prompt", false)]
    [Arguments("no_end", false)]
    [Arguments("provider_error", false)]
    [Arguments("quoted", false)]
    [Arguments("fenced", false)]
    [Arguments("tool", false)]
    [Arguments("unrelated_turn", false)]
    [Arguments("fragment", false)]
    [Arguments("user", false)]
    [Arguments("before_prompt", false)]
    [Arguments("sha_one_uppercase_letter", true)]
    [Arguments("sha_uppercase", true)]
    [Arguments("generation_uppercase", true)]
    [Arguments("id_uppercase", true)]
    [Arguments("wrong_hash_uppercase", false)]
    public async Task Only_current_refresh_assistant_ack_with_confirmed_prompt_releases_barrier(string variant, bool released)
    {
        await using var fixture = new MemoryFixture();
        await fixture.Rules.ReconcileAsync(fixture.Id, CancellationToken.None);
        var message = fixture.Rows.Snapshot().Single();
        message.DeliveryAttempts = 1;
        message.LastDeliveryBaselineSequence = 0;
        message.RulesDeadlineAt = fixture.Now.AddMinutes(1);
        var ack = $"ANTIPHON_RULES_ACK id={message.Id:N} generation={fixture.Receipt.Generation:N} sha256={fixture.Receipt.Sha256}";
        if (variant == "wrong_id") ack = ack.Replace(message.Id.ToString("N"), Guid.NewGuid().ToString("N"));
        if (variant == "wrong_hash") ack = ack.Replace(fixture.Receipt.Sha256, new string('0', 64));
        if (variant == "wrong_generation") ack = ack.Replace(fixture.Receipt.Generation.ToString("N"), Guid.NewGuid().ToString("N"));
        if (variant == "quoted") ack = "> " + ack;
        if (variant == "fenced") ack = "```\n" + ack + "\n```";
        if (variant == "fragment") ack = ack[..^1];
        if (variant is "sha_one_uppercase_letter" or "sha_uppercase" or "generation_uppercase" or "id_uppercase")
        {
            var token = variant switch
            {
                "sha_one_uppercase_letter" or "sha_uppercase" => fixture.Receipt.Sha256,
                "generation_uppercase" => fixture.Receipt.Generation.ToString("N"),
                _ => message.Id.ToString("N"),
            };
            string upper;
            if (variant == "sha_one_uppercase_letter")
            {
                var i = token.IndexOfAny("abcdef".ToCharArray());
                i.ShouldBeGreaterThanOrEqualTo(0, variant);
                upper = token[..i] + char.ToUpperInvariant(token[i]) + token[(i + 1)..];
            }
            else
            {
                upper = token.ToUpperInvariant();
            }
            var mutated = ack.Replace(token, upper);
            mutated.ShouldNotBe(ack, variant);
            ack = mutated;
        }
        if (variant == "wrong_hash_uppercase") ack = ack.Replace(fixture.Receipt.Sha256, new string('A', 64));
        if (variant != "no_prompt") Add(1, TranscriptKinds.UserPrompt, message.Body);
        if (variant == "unrelated_turn") Add(2, TranscriptKinds.UserPrompt, "Unrelated user work");
        Add(variant == "before_prompt" ? 0 : 3,
            variant == "tool" ? TranscriptKinds.ToolResult : variant == "user" ? TranscriptKinds.UserPrompt : TranscriptKinds.AssistantText, ack);
        if (variant != "no_end") Add(4, TranscriptKinds.TurnEnd, null, variant == "provider_error");
        fixture.Rows.Update(message);
        await fixture.Rules.ReconcileAsync(fixture.Id, CancellationToken.None);
        message = fixture.Rows.Snapshot().Single();
        var session = fixture.Session;
        (session.GrokRulesState == GrokRulesState.Ready).ShouldBe(released, variant);
        (message.RulesAcknowledgedAt is not null).ShouldBe(released, variant);
        if (released)
        {
            message.RulesPromptSequence.ShouldBe(1);
            message.RulesTurnEndSequence.ShouldBe(4);
            message.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
            await using var scope = fixture.Provider.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IGrokRulesStore>();
            (await GrokRulesRefreshService.IsRefreshPromptAsync(store, fixture.Id, message.Body, CancellationToken.None)).ShouldBeTrue();
            await fixture.Rules.ReconcileAsync(fixture.Id, CancellationToken.None);
            fixture.Rows.Snapshot().Count.ShouldBe(1);
        }
        if (variant == "provider_error") session.GrokRulesFailure.ShouldBe("grok_rules_initialization_failed: provider_error");

        void Add(long seq, string kind, string? text, bool error = false) => fixture.Transcript.Insert(new()
        {
            Id = Guid.NewGuid(), AgentSessionId = fixture.Id, Sequence = seq, Kind = kind,
            Text = text, CreatedAt = fixture.Now, Timestamp = fixture.Now,
            IsApiError = error, StopReason = kind == TranscriptKinds.TurnEnd ? "end_turn" : null,
        });
    }

    [Test]
    public async Task Deadline_is_persisted_and_recreation_does_not_reset_it()
    {
        await using var fixture = new MemoryFixture();
        await fixture.Rules.ReconcileAsync(fixture.Id, CancellationToken.None);
        var row = fixture.Rows.Snapshot().Single();
        row.RulesDeadlineAt = fixture.Now.AddSeconds(-1);
        fixture.Rows.Insert(new() { Id = Guid.NewGuid(), AgentSessionId = fixture.Id,
            Body = "original task goal", Sequence = 2, CreatedAt = fixture.Now });
        fixture.Rows.Update(row);
        var recreated = new GrokRulesRefreshService(fixture.Provider.GetRequiredService<IServiceScopeFactory>(), fixture.Clock,
            Options.Create(new GrokRulesSettings()));
        await recreated.ReconcileAsync(fixture.Id, CancellationToken.None);
        var state = fixture.Session;
        state.GrokRulesState.ShouldBe(GrokRulesState.Failed);
        state.GrokRulesFailure.ShouldBe("grok_rules_initialization_failed: timeout");
        fixture.Rows.Snapshot().Single(m => m.RulesRefreshKey == null)
            .Status.ShouldBe(QueuedMessageStatus.Pending);
    }


    private static GrokRulesReceipt CreateReceipt(Guid id)
    {
        var bytes = Encoding.UTF8.GetBytes("rules\ncontent");
        return new($"C:\\remote runner\\instructions\\grok\\{id:N}\\rules.md",
            GrokRulesTransport.Hash(bytes), bytes.Length, 1, Guid.NewGuid());
    }

    private static AgentSession CreateSession(Guid id, GrokRulesReceipt receipt, DateTime now) => new()
    {
        Id = id, AgentKind = AgentKind.Grok, Status = SessionStatus.Running, Cwd = "C:\\test",
        CreatedAt = now, StartedAt = now, LastSeenAt = now,
        GrokRulesGeneration = receipt.Generation, GrokRulesExpectedSha256 = receipt.Sha256,
        GrokRulesExpectedByteCount = receipt.ByteCount, GrokRulesReceiptJson = JsonSerializer.Serialize(receipt),
        GrokRulesState = GrokRulesState.Pending,
    };

    private sealed class MemoryFixture : IAsyncDisposable
    {
        private readonly InMemoryRows<AgentSession> _sessions;
        public Guid Id { get; } = Guid.NewGuid();
        public FakeTimeProvider Clock { get; } = new();
        public DateTime Now => Clock.GetUtcNow().UtcDateTime;
        public GrokRulesReceipt Receipt { get; }
        public InMemoryRows<SessionQueuedMessage> Rows { get; }
        public InMemoryRows<TranscriptEntry> Transcript { get; }
        public AgentSession Session => _sessions.Snapshot().Single();
        public ServiceProvider Provider { get; }
        public GrokRulesRefreshService Rules { get; }

        public MemoryFixture()
        {
            var database = new InMemoryDatabase();
            _sessions = database.Table(new InMemoryRows<AgentSession>(s => s.Id), s => s.Id);
            Rows = database.Table(new InMemoryRows<SessionQueuedMessage>(m => m.Id), m => m.Id);
            Transcript = database.Table(new InMemoryRows<TranscriptEntry>(e => e.Id), e => e.Id);
            database.Table(new InMemoryRows<AgentIncident>(i => i.Id), i => i.Id);
            Receipt = CreateReceipt(Id);
            _sessions.Insert(CreateSession(Id, Receipt, Now));
            var services = new ServiceCollection();
            services.AddScoped(_ => database.OpenUnitOfWork());
            services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<InMemoryUnitOfWork>());
            services.AddScoped<IRowLocks, InMemoryRowLocks>();
            services.AddScoped<IGrokRulesStore, InMemoryGrokRulesStore>();
            Provider = services.BuildServiceProvider();
            Rules = new(Provider.GetRequiredService<IServiceScopeFactory>(), Clock, Options.Create(new GrokRulesSettings()));
        }

        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

    internal sealed class Fixture : IAsyncDisposable
    {
        public Guid Id { get; } = Guid.NewGuid();
        public GrokRulesReceipt Receipt { get; private set; } = null!;
        public ServiceProvider Provider { get; }
        public GrokRulesRefreshService Rules { get; }
        public AppDbContext Db() => new(TestDbFixture.CreateDbContextOptions());
        private Fixture()
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => Db());
            services.TryAddScoped<IGrokRulesStore, GrokRulesStore>();
            services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
            services.TryAddScoped<IRowLocks, EfRowLocks>();
            services.TryAddScoped<ISetBasedWriter, EfSetBasedWriter>();
            Provider = services.BuildServiceProvider();
            Rules = new(Provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, Options.Create(new GrokRulesSettings()));
        }
        public static async Task<Fixture> CreateAsync()
        {
            var f = new Fixture();
            f.Receipt = CreateReceipt(f.Id);
            await using var db = f.Db();
            db.AgentSessions.Add(CreateSession(f.Id, f.Receipt, DateTime.UtcNow));
            await db.SaveChangesAsync();
            return f;
        }
        public async ValueTask DisposeAsync()
        {
            await using var db = Db();
            await db.TranscriptEntries.Where(e => e.AgentSessionId == Id).ExecuteDeleteAsync();
            await db.AgentIncidents.Where(e => e.SessionId == Id).ExecuteDeleteAsync();
            await db.AgentSessions.Where(s => s.Id == Id).ExecuteDeleteAsync();
            await Provider.DisposeAsync();
        }
    }
}
