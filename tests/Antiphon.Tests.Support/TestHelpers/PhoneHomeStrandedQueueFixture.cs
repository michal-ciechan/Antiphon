using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.Agents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

internal static class PhoneHomeStrandedQueueFixture
{
    /// <summary>
    /// The harness session owns a card mid-turn, the shape card reconciliation probes: a Running
    /// session, its streaming attempt, and the card's claim on it.
    /// </summary>
    internal static async Task<(Guid CardId, Guid AttemptId)> ClaimCardAsync(BridgeQueueHarness h, string connectionString)
    {
        var projectId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var columnId = Guid.NewGuid();
        var cardId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connectionString));
        db.Projects.Add(new Project
        {
            Id = projectId,
            Name = $"c679-{cardId:N}",
            GitRepositoryUrl = "https://example.invalid/repo.git",
            BaseBranch = "master",
            // The harness's orchestrator reconciles internal boards under its temp root only.
            LocalRepositoryPath = h.TempRoot,
            CreatedAt = now,
            UpdatedAt = now,
        });
        db.Boards.Add(new Board { Id = boardId, ProjectId = projectId, Name = $"board-{cardId:N}", CreatedAt = now, UpdatedAt = now });
        db.BoardColumns.Add(new BoardColumn
        {
            Id = columnId,
            BoardId = boardId,
            StateKey = "in-progress",
            Name = "In Progress",
            ColumnOrder = 1,
            CardStatus = CardStatus.InProgress,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        });
        db.Cards.Add(new Card
        {
            Id = cardId,
            BoardId = boardId,
            BoardColumnId = columnId,
            Identifier = $"C679-{cardId.ToString("N")[..8]}",
            Title = "phone-home owned card",
            Description = "seeded",
            Status = CardStatus.InProgress,
            CreatedAt = now,
            UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        await db.AgentSessions.Where(s => s.Id == h.SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.CardId, cardId));
        db.RunAttempts.Add(new RunAttempt
        {
            Id = attemptId,
            CardId = cardId,
            AgentSessionId = h.SessionId,
            AttemptNumber = 1,
            Phase = RunPhase.StreamingTurn,
            CreatedAt = now,
            StartedAt = now,
            LastEventAt = now,
            PhaseStartedAt = now,
            Prompt = "phone-home turn in flight",
        });
        await db.SaveChangesAsync();
        await db.Cards.Where(c => c.Id == cardId).ExecuteUpdateAsync(u => u
            .SetProperty(c => c.OwnerSessionId, h.SessionId)
            .SetProperty(c => c.ConcurrencyToken, Guid.NewGuid()));
        return (cardId, attemptId);
    }

    internal static PhoneHomeRecoveryPump Pump(
        PhoneHomeTestHost host, BridgeQueueHarness h, ILogger<PhoneHomeRecoveryPump>? logger = null) => new(
        host.Directory,
        Options.Create(new PhoneHomeRunnerSettings
        {
            Enabled = true,
            AllowedRunnerId = host.AllowedRunnerId,
            StandingAgentId = Guid.NewGuid(),
            HostWorkspaceRoot = @"C:\work",
            SharedSecret = host.Secret,
        }),
        h.Provider.GetRequiredService<IServiceScopeFactory>(),
        logger ?? host.App.Services.GetRequiredService<ILogger<PhoneHomeRecoveryPump>>());

    internal static RunnerSessionDto RunningOnRunner(Guid sessionId) =>
        new(sessionId, 1, DateTime.UtcNow, "Running", null, "", 0, AcceptedStartedAt: DateTime.UtcNow);

    /// <summary>
    /// The runner side of a real session's terminal: typed text shows in the composer on the
    /// snapshot, every input advances the output sequence, and text typed before an Enter becomes
    /// that turn's UserPrompt (and an immediate TurnEnd): the evidence the queue's delivery
    /// verification reads, all of it over the phone-home connection.
    /// </summary>
    internal static void EchoSubmittedPromptsToTranscript(
        PhoneHomeScriptedPeer peer, BridgeQueueHarness h, Guid? sessionId = null)
    {
        var id = sessionId ?? h.SessionId;
        var adapter = new FakeAgentProtocolAdapter();
        adapter.EnableClaudeDialogObservation(h.ConnectionString, id);
        var generation = adapter.AcceptedStartedAt!.Value;
        adapter.OnSubmitted = prompt => StoreAwareTranscript.WriteAsync(h.Provider, id, async () =>
        {
            await h.InsertTranscriptEntryAsync(
                TranscriptKinds.UserPrompt, prompt, sessionId: id, timestamp: DateTime.UtcNow);
            await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn", sessionId: id);
        });
        peer.Reply = frame =>
        {
            switch (frame.Operation)
            {
                case PhoneHomeOperation.Capabilities:
                    return Result(frame, new RunnerCapabilitiesDto("InboxConhost", "inbox", "test", false,
                        Features: [ProviderDialogObservation.Capability]));
                case PhoneHomeOperation.Input:
                    adapter.SendInputAsync(ReadInput(frame), CancellationToken.None).GetAwaiter().GetResult();
                    adapter.SnapshotSequence++;
                    return null;
                case PhoneHomeOperation.ConditionalInput:
                    var request = frame.Payload!.Value.Deserialize<RunnerConditionalInputRequest>(PhoneHomeFraming.Json)!;
                    var written = adapter.SendConditionalInputAsync(request, CancellationToken.None).GetAwaiter().GetResult();
                    peer.Inputs.Add(frame);
                    return Result(frame, written with { SessionId = id });
                case PhoneHomeOperation.Snapshot:
                    var screen = adapter.SnapshotRenderedScreen();
                    var dialog = adapter.ObserveDialogAsync(id, CancellationToken.None).GetAwaiter().GetResult();
                    return Result(frame, new RunnerSnapshotDto(
                        id, adapter.SnapshotRawOutput(), screen, adapter.SnapshotSequence, generation, generation, dialog));
                case PhoneHomeOperation.Buffer:
                    return Result(frame, new RunnerBufferDto(id, adapter.SnapshotRawOutput(), adapter.SnapshotSequence));
                case PhoneHomeOperation.Get:
                    return Result(frame, new RunnerSessionDto(
                        id, 1, generation, "Running", null, "", adapter.SnapshotSequence, AcceptedStartedAt: generation));
                default:
                    return null;
            }
        };

        static PhoneHomeFrame Result(PhoneHomeFrame request, object payload) => new(
            PhoneHomeFrameKind.Result, request.Epoch, request.RequestId, request.Operation,
            JsonSerializer.SerializeToElement(payload, PhoneHomeFraming.Json));
    }

    internal static string ReadInput(PhoneHomeFrame frame) =>
        frame.Payload is { } payload && payload.TryGetProperty("input", out var input)
            ? input.GetString() ?? ""
            : "";

    /// <summary>A local session on the target's card: the source of an @mention.</summary>
    internal static async Task<Guid> InsertMentionSourceAsync(string connectionString, Guid cardId)
    {
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connectionString));
        db.AgentSessions.Add(new AgentSession
        {
            Id = id,
            CardId = cardId,
            DefinitionName = "c679-source",
            AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Running,
            Cwd = "/work",
            Cols = 120,
            Rows = 30,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
        });
        await db.SaveChangesAsync();
        return id;
    }

    internal sealed class UnusedScheduledCardActions : IScheduledCardActions
    {
        public Task<bool> ApplyAutomatedMoveAsync(
            Guid cardId, CardStatus target, string reason, string movedBy, CancellationToken ct) =>
            throw new InvalidOperationException("A prompt schedule fired a card action.");

        public Task<bool> ReleaseAutoDispatchHoldAsync(Guid cardId, string reason, string actor, CancellationToken ct) =>
            throw new InvalidOperationException("A prompt schedule fired a card action.");

        public Task<SpawnCardResult> SpawnAsync(Guid cardId, SpawnCardRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("A prompt schedule fired a card action.");
    }
}
