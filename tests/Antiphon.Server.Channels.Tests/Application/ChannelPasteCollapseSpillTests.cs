using Antiphon.Server.Application.Dtos;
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
/// CARD-2133. Claude channel paste collapse: a marked body over 800 UTF-16 units or over two
/// newlines is typed as one inbox reference. The file, or the phone-home stage, keeps the
/// composed batch. A blocked write, a missing cwd, and a remote session without a courier
/// type nothing.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
public class ChannelPasteCollapseSpillTests
{
    private const string ConvKey = "telegram:-100777";
    private const int MarkerUnits = 52;

    private static string Reference(Guid head) =>
        $"[antiphon-channel:{head:N}] {TypedBodySpill.PointerHeadline} Read {TypedBodySpill.InboxRelativePath(head.ToString("D"))} in full before you do anything else.";

    private static async Task<BridgeQueueHarness> CreateHarnessAsync(
        Action<IServiceCollection>? configure = null, string externalId = "-100777")
    {
        var harness = await ClaudeDialogFixture.CreateBridgeAsync(new BridgeQueueHarness.HarnessOptions
        {
            Outbound = new ChannelOutboundSettings { UnifiedRecoveryEnabled = true },
            AlwaysOn = true,
            Bridge = new ChannelBridgeSettings { Enabled = true, BatchingEnabled = true, DebounceWindowMs = 0 },
            ConfigureServices = configure,
        });
        await harness.BindChannelAsync(externalId);
        return harness;
    }

    private static async Task<Guid> EnqueueChannelAsync(
        BridgeQueueHarness h, string body, string conversationKey = ConvKey)
    {
        var id = Guid.Empty;
        await h.Queue.EnqueueAsync(
            h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None,
            origin: QueuedMessageOrigin.Channel, conversationKey: conversationKey, onCreated: created => id = created);
        id.ShouldNotBe(Guid.Empty);
        return id;
    }

    private static async Task FlushAsync(BridgeQueueHarness h)
    {
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);
    }

    private static string Workspace(BridgeQueueHarness h) => Path.Combine(h.TempRoot, "workspace");

    private static void BlockInbox(BridgeQueueHarness h) =>
        File.WriteAllText(Path.Combine(Workspace(h), ".antiphon"), "blocker");

    private static async Task<SessionQueuedMessage> RowAsync(BridgeQueueHarness h, Guid id)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(h.ConnectionString));
        return await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == id);
    }

    private static async Task<List<SessionQueuedMessage>> RowsAsync(BridgeQueueHarness h)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(h.ConnectionString));
        return await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == h.SessionId)
            .OrderBy(m => m.Sequence)
            .ToListAsync();
    }

    [Test]
    public async Task Two_short_lines_spill_to_one_inbox_reference_and_keep_order()
    {
        await using var h = await CreateHarnessAsync();
        await h.MarkWorkingAsync();
        var first = await EnqueueChannelAsync(h, "alpha");
        var second = await EnqueueChannelAsync(h, "beta");
        var firstBody = (await RowAsync(h, first)).Body;
        var secondBody = (await RowAsync(h, second)).Body;
        var composed = ChannelPromptFormat.FormatBatch([firstBody], secondBody);
        var reference = Reference(first);
        reference.Length.ShouldBe(186);
        reference.Contains('\n').ShouldBeFalse();

        await FlushAsync(h);

        var submitted = h.Adapter.SubmittedBodies.ShouldHaveSingleItem();
        submitted.ShouldBe(reference);
        var inbox = TypedBodySpill.InboxAbsolutePath(Workspace(h), first.ToString("D"));
        File.Exists(inbox).ShouldBeTrue();
        File.ReadAllText(inbox).ShouldBe(composed);
        var rows = await RowsAsync(h);
        rows.Count.ShouldBe(2);
        rows[0].RemoteSpillBody.ShouldBe(composed);
        rows.ShouldAllBe(m => m.Body == reference && m.Status == QueuedMessageStatus.Sent);

        await h.InsertTurnAsync(reference, "both lines answered");
        await h.Dispatcher.OnTurnEndAsync(h.SessionId, CancellationToken.None);
        await h.DrainOutboundAsync();
        var settled = await RowsAsync(h);
        settled.ShouldAllBe(m => m.ChannelReplySettledAt != null);
    }

    [Test]
    public async Task An_801_unit_single_line_spills_to_the_same_reference()
    {
        await using var h = await CreateHarnessAsync();
        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        var payload = new string('a', 801 - MarkerUnits);
        var id = await EnqueueChannelAsync(h, payload);
        var marked = ChannelPromptCorrelation.Mark(id, payload);
        marked.Length.ShouldBe(801);
        marked.Contains('\n').ShouldBeFalse();

        var submitted = h.Adapter.SubmittedBodies.ShouldHaveSingleItem();
        submitted.ShouldBe(Reference(id));
        File.ReadAllText(TypedBodySpill.InboxAbsolutePath(Workspace(h), id.ToString("D"))).ShouldBe(marked);
    }

    [Test]
    public async Task A_three_newline_body_spills_to_the_same_reference()
    {
        await using var h = await CreateHarnessAsync();
        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        const string payload = "one\ntwo\nthree\nfour";
        payload.Count(c => c == '\n').ShouldBe(3);
        var id = await EnqueueChannelAsync(h, payload);
        var marked = ChannelPromptCorrelation.Mark(id, payload);
        marked.Length.ShouldBeLessThanOrEqualTo(800);
        marked.Count(c => c == '\n').ShouldBe(3);

        h.Adapter.SubmittedBodies.ShouldHaveSingleItem().ShouldBe(Reference(id));
    }

    [Test]
    public async Task Remote_cwd_stages_phone_home_bytes_and_writes_nothing_locally()
    {
        var courier = new RemoteSpillCourier();
        await using var h = await CreateHarnessAsync(services => services.AddSingleton(courier));
        await h.MarkWorkingAsync();
        var first = await EnqueueChannelAsync(h, "near");
        var second = await EnqueueChannelAsync(h, "far");
        var composed = ChannelPromptFormat.FormatBatch(
            [(await RowAsync(h, first)).Body], (await RowAsync(h, second)).Body);
        var runnerCwd = Path.Combine(h.TempRoot, "runner-workspace");
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(h.ConnectionString)))
        {
            await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.RunnerId, "fixture-runner")
                .SetProperty(s => s.RunnerStoreId, Guid.NewGuid())
                .SetProperty(s => s.RunnerCwd, runnerCwd));
        }

        await FlushAsync(h);

        h.Adapter.SubmittedBodies.ShouldHaveSingleItem().ShouldBe(Reference(first));
        File.Exists(TypedBodySpill.InboxAbsolutePath(Workspace(h), first.ToString("D"))).ShouldBeFalse();
        File.Exists(TypedBodySpill.InboxAbsolutePath(runnerCwd, first.ToString("D"))).ShouldBeFalse();
        courier.TryPeek(h.SessionId, out var staged).ShouldBeTrue();
        staged.Spill.Body.ShouldBe(composed);
    }

    [Test]
    public async Task A_blocked_inbox_write_does_not_type_the_paste()
    {
        await using var h = await CreateHarnessAsync();
        await h.MarkWorkingAsync();
        var first = await EnqueueChannelAsync(h, "one");
        var second = await EnqueueChannelAsync(h, "two");
        BlockInbox(h);

        await FlushAsync(h);

        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        var rows = await RowsAsync(h);
        rows.Select(m => m.Id).Order().ShouldBe(new[] { first, second }.Order());
        rows.ShouldAllBe(m => m.Status == QueuedMessageStatus.Pending);
    }

    [Test]
    public async Task A_missing_cwd_does_not_type_the_paste()
    {
        await using var h = await CreateHarnessAsync();
        await h.MarkWorkingAsync();
        await EnqueueChannelAsync(h, "one");
        await EnqueueChannelAsync(h, "two");
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(h.ConnectionString)))
        {
            await db.AgentSessions.Where(s => s.Id == h.SessionId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Cwd, string.Empty));
        }

        await FlushAsync(h);

        h.Adapter.SubmittedBodies.ShouldBeEmpty();
    }

    [Test]
    public async Task A_remote_session_without_a_courier_does_not_type_the_paste()
    {
        await using var h = await CreateHarnessAsync();
        await h.MarkWorkingAsync();
        await EnqueueChannelAsync(h, "one");
        await EnqueueChannelAsync(h, "two");
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(h.ConnectionString)))
        {
            await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.RunnerId, "fixture-runner")
                .SetProperty(s => s.RunnerStoreId, Guid.NewGuid())
                .SetProperty(s => s.RunnerCwd, Path.Combine(h.TempRoot, "runner-workspace")));
        }

        await FlushAsync(h);

        h.Adapter.SubmittedBodies.ShouldBeEmpty();
    }

    [Test]
    public async Task An_idle_blocked_write_does_not_fall_through_to_deliver()
    {
        await using var h = await CreateHarnessAsync();
        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        BlockInbox(h);
        var payload = new string('q', 801 - MarkerUnits);
        Guid id = Guid.Empty;
        try
        {
            id = await EnqueueChannelAsync(h, payload);
        }
        catch (Exception ex) when (ex.GetType().Name == "ClaudeChannelSpillRefusedException")
        {
        }

        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        id.ShouldNotBe(Guid.Empty);
        (await RowAsync(h, id)).Status.ShouldBe(QueuedMessageStatus.Pending);
    }

    [Test]
    public async Task A_short_single_line_stays_inline()
    {
        await using (var h = await CreateHarnessAsync())
        {
            await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
            var shortId = await EnqueueChannelAsync(h, "hi");
            var shortMarked = ChannelPromptCorrelation.Mark(shortId, "hi");
            h.Adapter.SubmittedBodies.ShouldHaveSingleItem().ShouldBe(shortMarked);
            File.Exists(TypedBodySpill.InboxAbsolutePath(Workspace(h), shortId.ToString("D"))).ShouldBeFalse();
        }

        // A second session, so the 800-unit line is not batched onto the short row.
        // ChatChannels.ExternalId is unique in the shared fixture database.
        const string boundaryChat = "-100778";
        await using var boundary = await CreateHarnessAsync(externalId: boundaryChat);
        await boundary.InsertTurnAsync("an earlier prompt", "an earlier answer");
        var payload = new string('b', 800 - MarkerUnits);
        var id = await EnqueueChannelAsync(boundary, payload, "telegram:" + boundaryChat);
        var marked = ChannelPromptCorrelation.Mark(id, payload);
        marked.Length.ShouldBe(800);
        marked.Contains('\n').ShouldBeFalse();
        boundary.Adapter.SubmittedBodies.ShouldHaveSingleItem().ShouldBe(marked);
        File.Exists(TypedBodySpill.InboxAbsolutePath(Workspace(boundary), id.ToString("D"))).ShouldBeFalse();
    }

    [Test]
    public async Task A_body_with_exactly_two_newlines_stays_inline()
    {
        await using var h = await CreateHarnessAsync();
        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        const string payload = "a\nb\nc";
        payload.Count(c => c == '\n').ShouldBe(2);
        var id = await EnqueueChannelAsync(h, payload);
        var marked = ChannelPromptCorrelation.Mark(id, payload);
        marked.Length.ShouldBeLessThanOrEqualTo(800);
        marked.Count(c => c == '\n').ShouldBe(2);

        h.Adapter.SubmittedBodies.ShouldHaveSingleItem().ShouldBe(marked);
    }
}
