using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Grok compacts in the middle of a turn. The rules read that follows waits for the end of that turn, and until then the
/// session is closed to everybody. Observed on 2026-12-28 for more than 50 minutes.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
public sealed class GrokRulesMidTurnReachTests
{
    [Test]
    public async Task An_answer_to_an_open_question_arrives_although_a_rules_read_is_due()
    {
        await using var h = await CreateGrokAsync();
        await CompactInTurnAsync(h);
        // The turn cannot end before the answer, and the rules read cannot start before the end of the turn.
        var question = await h.InsertTranscriptEntryAsync(TranscriptKinds.ToolCall,
            toolName: GrokQuestionTool.AskUserQuestionName, toolUseId: "q-1");

        await h.Queue.EnqueueDeliveringNowAsync(h.SessionId, "Use the second branch", CancellationToken.None,
            QueuedMessageOrigin.Delegation, new ExpectedOpenQuestion(h.SessionId, question, "q-1"));

        h.Adapter.SubmittedBodies.ShouldBe(["Use the second branch"]);
    }

    [Test]
    public async Task Without_the_rules_barrier_a_queued_message_still_waits_for_the_end_of_the_turn()
    {
        await using var h = await CreateGrokAsync();
        await h.MarkWorkingAsync();
        var queued = await h.SeedPendingMessageAsync("stop, the branch is wrong");

        (await Should.ThrowAsync<ConflictException>(() => h.Queue.SendNowAsync(h.SessionId, queued, CancellationToken.None)))
            .Message.ShouldContain("Grok cannot safely take input while working");
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
    }

    private static GrokRulesRefreshService Rules(BridgeQueueHarness h) => h.Provider.GetRequiredService<GrokRulesRefreshService>();

    /// <summary>A running Grok session that has read its rules at the start.</summary>
    private static async Task<BridgeQueueHarness> CreateGrokAsync()
    {
        var h = await BridgeQueueHarness.CreateAsync(new()
        {
            ConfigureServices = services =>
            {
                services.AddOptions<GrokRulesSettings>();
                services.AddSingleton<GrokRulesRefreshService>();
            },
        });
        var bytes = Encoding.UTF8.GetBytes("rules");
        var receipt = new GrokRulesReceipt($"/runner/instructions/grok/{h.SessionId:N}/rules.md",
            GrokRulesTransport.Hash(bytes), bytes.Length, 1, Guid.NewGuid());
        await using var db = BridgeQueueHarness.CreateContext();
        await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.AgentKind, AgentKind.Grok)
            .SetProperty(x => x.GrokRulesGeneration, receipt.Generation)
            .SetProperty(x => x.GrokRulesExpectedSha256, receipt.Sha256)
            .SetProperty(x => x.GrokRulesExpectedByteCount, receipt.ByteCount)
            .SetProperty(x => x.GrokRulesReceiptJson, JsonSerializer.Serialize(receipt, (JsonSerializerOptions?)null))
            .SetProperty(x => x.GrokRulesState, GrokRulesState.Pending));
        await Rules(h).ReconcileAsync(h.SessionId, CancellationToken.None);
        await db.SessionQueuedMessages.Where(m => m.AgentSessionId == h.SessionId).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.RulesAcknowledgedAt, DateTime.UtcNow)
            .SetProperty(m => m.Status, QueuedMessageStatus.Sent)
            .SetProperty(m => m.DeliveryVerdict, DeliveryVerdict.Delivered));
        await Rules(h).ReconcileAsync(h.SessionId, CancellationToken.None);
        (await StateAsync(h)).ShouldBe(GrokRulesState.Ready);
        return h;
    }

    private static async Task CompactInTurnAsync(BridgeQueueHarness h)
    {
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, "a long task");
        await h.InsertTranscriptEntryAsync(TranscriptKinds.CompactBoundary, "Context compacted (auto)");
        await h.MarkWorkingAsync();
        await Rules(h).ReconcileAsync(h.SessionId, CancellationToken.None);
        (await StateAsync(h)).ShouldBe(GrokRulesState.Pending);
    }

    private static async Task<GrokRulesState> StateAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.AgentSessions.Where(s => s.Id == h.SessionId).Select(s => s.GrokRulesState).SingleAsync();
    }
}
