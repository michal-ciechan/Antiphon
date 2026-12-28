using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// The server ended after it had stored an attempt and before it typed the brief, while Codex was still starting. The
/// queue cannot know that nothing was typed, so it waits for a box that it can read (CARD-2822). An empty box then proves it.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[Category("Slow")]
public class C2822InterruptedBriefTests
{
    private const string Body = "the brief that the server was about to type";
    private const string McpStart = "  Starting MCP servers (0/2): node_repl (1s \u2022 esc to interrupt)\n\n";
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <param name="serverBack">Minutes after the attempt at which the server runs again.</param>
    /// <param name="box">Minutes after the attempt at which the box appears.</param>
    [Test]
    [Arguments("", 2, 5)]
    [Arguments(McpStart, 2, 5)]
    [Arguments("", 12, 14)]
    [Arguments(McpStart, 12, 14)]
    public async Task C2822_A_brief_that_was_never_typed_arrives_once_the_box_appears(
        string starting, int serverBack, int box)
    {
        await using var h = await CreateAsync();
        var attempt = h.Now.AddMinutes(-serverBack);
        await SeedAsync(h, attempt);
        h.Adapter.BeforeRenderedSnapshot = () => h.Adapter.RenderedScreenOverride = h.Now < attempt.AddMinutes(box)
            ? starting : Box(h.Adapter.ComposerText);

        for (var minute = serverBack; minute <= box + 1; minute++)
            await SweepAtAsync(h, attempt.AddMinutes(minute));

        h.Adapter.Inputs.ShouldBe([Body, "\r"]);
        (await RowAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        (await PagesAsync(h)).ShouldBe(0);
    }

    /// <summary>Control. Without a box for ten minutes of looking the operator hears of it.</summary>
    [Test]
    public async Task C2822_A_box_that_never_appears_pages()
    {
        await using var h = await CreateAsync();
        var attempt = h.Now.AddMinutes(-12);
        await SeedAsync(h, attempt);
        h.Adapter.RenderedScreenOverride = "";

        for (var minute = 12; minute <= 21; minute++)
            await SweepAtAsync(h, attempt.AddMinutes(minute));
        (await PagesAsync(h)).ShouldBe(0);
        await SweepAtAsync(h, attempt.AddMinutes(23));

        h.Adapter.Inputs.ShouldBeEmpty();
        (await PagesAsync(h)).ShouldBe(1);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
    }

    private static string Box(string text) => $"\n\u203a {text}\n\n  GPT-6.1-Sol medium \u00b7 /test/cwd";

    private static Task SeedAsync(BridgeQueueHarness h, DateTime attempt) => h.SeedPendingMessageAsync(Body, deliveryAttempts: 1,
        baselineSequence: 2, status: QueuedMessageStatus.Sent, origin: QueuedMessageOrigin.Delegation,
        createdAtUtc: attempt, lastDeliveryStartedAt: attempt);

    private static async Task<BridgeQueueHarness> CreateAsync()
    {
        var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            TimeProvider = QueueTestClock.SkippingDelays(),
            ConfigureDeliveryVerification = v =>
            {
                v.PollIntervalMs = 500;
                v.TranscriptConfirmTimeoutSeconds = 30;
                v.ReEnterIntervalSeconds = 7;
                v.PostFailureConfirmGraceSeconds = 20;
            },
        });
        h.Adapter.DialogGuardEnabled = h.Adapter.ClaudeComposerChrome = false;
        h.Adapter.RenderedScreenIncludesComposer = true;
        await using var db = BridgeQueueHarness.CreateContext();
        await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u
            .SetProperty(s => s.AgentKind, AgentKind.Codex));
        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        return h;
    }

    private static async Task SweepAtAsync(BridgeQueueHarness h, DateTime at)
    {
        if (at > h.Now)
            ((ScaledTimeProvider)h.Clock).Advance(at - h.Now);
        await h.Queue.FlushStrandedQueuesAsync(Ct);
    }

    private static async Task<SessionQueuedMessage> RowAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == h.SessionId);
    }

    private static async Task<int> PagesAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.Alerts.AsNoTracking().CountAsync(a => a.SessionId == h.SessionId);
    }
}
