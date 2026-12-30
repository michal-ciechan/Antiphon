using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2880: a row that already is a pointer, with the text still held, is typed in a session that never got the
/// file: a refunded attempt left it in the folder of the conversation before, or on a runner. The file must be in this
/// session's folder before the pointer is typed.
/// </summary>
[Category("Integration")]
public sealed class C2880MovedSpillTests
{
    private static readonly string Text = "the whole message, \u00e4\u20ac\n" + new string('x', 2_000);

    [Test]
    [Arguments(QueuedMessageOrigin.Ui, "no file", "flush")]
    [Arguments(QueuedMessageOrigin.Ui, "no file", "send now")]
    [Arguments(QueuedMessageOrigin.Ui, "another text", "flush")]
    [Arguments(QueuedMessageOrigin.Ui, "same text", "flush")]
    [Arguments(QueuedMessageOrigin.Channel, "no file", "flush")]
    [Arguments(QueuedMessageOrigin.Delegation, "no file", "flush")]
    [Arguments(QueuedMessageOrigin.Check, "no file", "flush")]
    public async Task The_file_is_in_the_sessions_folder_before_the_pointer_is_typed(QueuedMessageOrigin origin, string before, string entry)
    {
        await using var w = await World.CreateAsync();
        var row = await w.AddPointerAsync(1, origin);
        var file = w.FileOf(row);
        if (before != "no file")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, before == "same text" ? Text : "another text");
        }
        var written = DateTime.UtcNow.AddHours(-1);
        if (before == "same text") File.SetLastWriteTimeUtc(file, written);
        string? atTyping = null;
        w.H.Adapter.BeforeConditionalAdmission = async (_, ct) => atTyping ??= await File.ReadAllTextAsync(file, ct);

        if (entry == "flush") await w.H.Queue.FlushSessionAsync(w.H.SessionId, CancellationToken.None);
        else await w.H.Queue.SendNowAsync(w.H.SessionId, row.Id, CancellationToken.None);

        w.H.Adapter.SubmittedBodies.ShouldHaveSingleItem().ShouldContain(TypedBodySpill.InboxRelativePath(row.Id.ToString("D")));
        atTyping.ShouldBe(Text);
        (await File.ReadAllTextAsync(file)).ShouldBe(Text);
        if (before == "same text") File.GetLastWriteTimeUtc(file).ShouldBe(written, "a file that is right is left alone");
        (await w.RowAsync(row)).Status.ShouldBe(QueuedMessageStatus.Sent);
    }

    [Test]
    public async Task A_pointer_that_is_not_the_first_of_its_batch_gets_its_file_too()
    {
        await using var w = await World.CreateAsync();
        var first = await w.AddAsync(1, QueuedMessageOrigin.Delegation, "a short message before it", null);
        var row = await w.AddPointerAsync(2, QueuedMessageOrigin.Delegation);

        await w.H.Queue.FlushSessionAsync(w.H.SessionId, CancellationToken.None);

        var typed = w.H.Adapter.SubmittedBodies.ShouldHaveSingleItem();
        typed.ShouldContain(first.Body);
        typed.ShouldContain(TypedBodySpill.InboxRelativePath(row.Id.ToString("D")));
        (await File.ReadAllTextAsync(w.FileOf(row))).ShouldBe(Text);
    }

    [Test]
    [Arguments("flush")]
    [Arguments("send now")]
    public async Task Without_a_file_nothing_is_typed_and_the_message_waits(string entry)
    {
        await using var w = await World.CreateAsync();
        var row = await w.AddPointerAsync(1, QueuedMessageOrigin.Ui);
        var file = w.FileOf(row);
        Directory.CreateDirectory(file); // a folder stands in the place of the file

        if (entry == "flush") await w.H.Queue.FlushSessionAsync(w.H.SessionId, CancellationToken.None);
        else await Should.ThrowAsync<ConflictException>(() => w.H.Queue.SendNowAsync(w.H.SessionId, row.Id, CancellationToken.None));

        w.H.Adapter.SubmittedBodies.ShouldBeEmpty();
        var waiting = await w.RowAsync(row);
        (waiting.Status, waiting.DeliveryAttempts, waiting.RemoteSpillBody, waiting.Body).ShouldBe((QueuedMessageStatus.Pending, 0, Text, row.Body));

        Directory.Delete(file);
        await w.H.Queue.FlushSessionAsync(w.H.SessionId, CancellationToken.None);
        w.H.Adapter.SubmittedBodies.Count.ShouldBe(1);
        (await File.ReadAllTextAsync(file)).ShouldBe(Text);
    }

    /// <summary>The queue says why it stands still. The mark is on the message that cannot be typed, not on those behind it.</summary>
    [Test]
    [Arguments(QueuedMessageOrigin.Ui, "folder in its place")]
    [Arguments(QueuedMessageOrigin.Channel, "folder in its place")]
    [Arguments(QueuedMessageOrigin.Check, "no working folder")]
    public async Task A_message_without_its_file_says_why_it_waits(QueuedMessageOrigin origin, string how)
    {
        await using var w = await World.CreateAsync();
        var row = await w.AddPointerAsync(1, origin);
        var behind = await w.AddAsync(2, QueuedMessageOrigin.System, "a short note behind it", null);
        if (how == "no working folder") await w.SetCwdAsync("");
        else Directory.CreateDirectory(w.FileOf(row));

        for (var i = 0; i < 6; i++) await w.H.Queue.FlushSessionAsync(w.H.SessionId, CancellationToken.None);

        w.H.Adapter.SubmittedBodies.ShouldBeEmpty();
        var waiting = await w.RowAsync(row);
        (waiting.Status, waiting.DeliveryAttempts, waiting.DeliveryVerdict, waiting.CanceledAt).ShouldBe((QueuedMessageStatus.Pending, 0, null, null));
        (waiting.WithholdCount, waiting.LastWithholdReason).ShouldBe((1, ISessionMessageQueueStore.InboxFileUnwritable), "written once, not with every flush");
        waiting.FirstWithheldAt.ShouldNotBeNull();
        (await w.RowAsync(behind)).WithholdCount.ShouldBe(0);
        var shown = (await w.H.Queue.GetQueueAsync(w.H.SessionId, CancellationToken.None)).Messages;
        shown.Select(m => (m.Id, m.WithholdReason, m.Parked, m.ModalBlocked)).ShouldBe(
            [(row.Id, ISessionMessageQueueStore.InboxFileUnwritable, false, false), (behind.Id, null, false, false)]);

        if (how == "no working folder") await w.SetCwdAsync(w.Folder);
        else Directory.Delete(w.FileOf(row));
        await w.H.Queue.FlushSessionAsync(w.H.SessionId, CancellationToken.None);

        w.H.Adapter.SubmittedBodies.ShouldContain(b => b.Contains(TypedBodySpill.InboxRelativePath(row.Id.ToString("D"))));
        (await w.RowAsync(row)).Status.ShouldBe(QueuedMessageStatus.Sent);
        (await w.H.Queue.GetQueueAsync(w.H.SessionId, CancellationToken.None)).Messages.ShouldAllBe(m => m.WithholdReason == null);
    }

    /// <summary>CARD-2878 after a restart: a person's message stays, however old; Antiphon's own old note goes into the one line.</summary>
    [Test]
    [Arguments(QueuedMessageOrigin.Ui, true)]
    [Arguments(QueuedMessageOrigin.Channel, true)]
    [Arguments(QueuedMessageOrigin.Check, false)]
    public async Task The_mark_lets_a_restart_fold_only_Antiphons_own_notes(QueuedMessageOrigin origin, bool stays)
    {
        await using var w = await World.CreateAsync();
        var row = await w.AddPointerAsync(1, origin);
        Directory.CreateDirectory(w.FileOf(row));
        await w.H.Queue.FlushSessionAsync(w.H.SessionId, CancellationToken.None);
        await w.StartedAgainAfterDaysAsync(row);

        await w.H.Queue.FlushSessionAsync(w.H.SessionId, CancellationToken.None);

        var after = await w.RowAsync(row);
        after.Status.ShouldBe(stays ? QueuedMessageStatus.Pending : QueuedMessageStatus.Canceled);
        after.RemoteSpillBody.ShouldBe(Text, "the text can still be read");
    }

    [Test]
    public async Task A_remote_sessions_file_is_still_the_runners_work()
    {
        await using var w = await World.CreateAsync(runnerCwd: "/runner/only/c2880");
        var row = await w.AddPointerAsync(1, QueuedMessageOrigin.Ui);

        await w.H.Queue.FlushSessionAsync(w.H.SessionId, CancellationToken.None);

        w.H.Adapter.SubmittedBodies.Count.ShouldBe(1);
        File.Exists(w.FileOf(row)).ShouldBeFalse();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task C2886_Refunded_pointer_keeps_its_text_and_the_batch_gets_the_originals(bool remote, bool tail)
    {
        await using var w = await World.CreateAsync(remote ? "/runner/only/c2886" : null);
        var pointer = await w.AddPointerAsync(tail ? 2 : 1, QueuedMessageOrigin.Delegation);
        var other = await w.AddAsync(tail ? 1 : 2, QueuedMessageOrigin.Delegation, new string('y', 950), null);
        var original = w.FileOf(pointer);
        if (!remote)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(original)!);
            await File.WriteAllTextAsync(original, Text);
        }
        var batch = tail ? ChannelPromptFormat.FormatBatch([other.Body], Text) : ChannelPromptFormat.FormatBatch([Text], other.Body);
        // The attempt and bytes must already be durable at the first input boundary.
        SessionQueuedMessage? owner = null;
        w.H.Adapter.BeforeConditionalAdmission = async (_, _) => owner = await w.RowAsync(other);
        await w.H.Queue.FlushSessionAsync(w.H.SessionId, CancellationToken.None);

        var wire = w.H.Adapter.SubmittedBodies.ShouldHaveSingleItem();
        wire.ShouldNotContain(pointer.RemoteSpillRelativePath!);
        owner.ShouldNotBeNull();
        owner.Status.ShouldBe(QueuedMessageStatus.Sent);
        owner.Body.ShouldBe(wire);
        owner.RemoteSpillBody.ShouldBe(batch);
        wire.ShouldContain(owner.RemoteSpillRelativePath!);
        if (!remote)
        {
            (await File.ReadAllTextAsync(original)).ShouldBe(Text);
            (await File.ReadAllTextAsync(w.FileOf(other))).ShouldBe(batch);
        }
        else File.Exists(w.FileOf(other)).ShouldBeFalse();
        (await w.RowAsync(pointer)).Body.ShouldBe(wire);
        await w.H.Queue.FlushSessionAsync(w.H.SessionId, CancellationToken.None);
        w.H.Adapter.SubmittedBodies.Count.ShouldBe(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2886_Self_reference_is_visible_and_never_submitted(bool sendNow)
    {
        await using var w = await World.CreateAsync();
        var row = await w.AddPointerAsync(1, QueuedMessageOrigin.Delegation);
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(w.H.ConnectionString));
        var damaged = ChannelPromptFormat.FormatBatch([row.Body], "next report");
        await db.SessionQueuedMessages.Where(m => m.Id == row.Id).ExecuteUpdateAsync(u => u.SetProperty(m => m.RemoteSpillBody, damaged));
        if (sendNow)
            await Should.ThrowAsync<ConflictException>(() => w.H.Queue.SendNowAsync(w.H.SessionId, row.Id, CancellationToken.None));
        else await w.H.Queue.FlushSessionAsync(w.H.SessionId, CancellationToken.None);

        w.H.Adapter.SubmittedBodies.ShouldBeEmpty();
        var waiting = await w.RowAsync(row);
        (waiting.DeliveryAttempts, waiting.RemoteSpillBody).ShouldBe((0, damaged));
        waiting.LastWithholdReason.ShouldNotBeNull().ShouldContain("itself");
        waiting.LastWithholdReason.ShouldContain(row.Id.ToString("D"));
        waiting.LastWithholdReason.ShouldContain(w.H.SessionId.ToString("D"));
    }

    private sealed class BlockWrite(string point) : LandDeliveryBoundary
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Left { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }
        public override async Task ReachedAsync(string boundary, Guid taskId, Guid identity, CancellationToken ct)
        {
            if (boundary == "inbox-write-ended") Left.TrySetResult();
            if (boundary != point) return;
            Calls++;
            Reached.TrySetResult();
            await Release.Task;
        }
    }

    [Test]
    [Arguments(false, "inbox-before-write")]
    [Arguments(false, "inbox-after-write")]
    [Arguments(true, "inbox-before-write")]
    [Arguments(true, "inbox-after-write")]
    public async Task C2886_A_stalled_disk_releases_the_queue_and_keeps_the_source(bool pointer, string point)
    {
        var block = new BlockWrite(point);
        await using var w = await World.CreateAsync(boundary: block);
        var row = pointer ? await w.AddPointerAsync(1, QueuedMessageOrigin.Ui)
            : await w.AddAsync(1, QueuedMessageOrigin.Ui, Text, null);
        w.H.Queue.InboxWriteWait = TimeSpan.FromSeconds(1);
        try
        {
            await w.H.Queue.FlushSessionAsync(w.H.SessionId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(8));
            w.H.Adapter.SubmittedBodies.ShouldBeEmpty();
            var waiting = await w.RowAsync(row);
            (waiting.Status, waiting.Body, waiting.RemoteSpillBody, waiting.DeliveryAttempts)
                .ShouldBe((QueuedMessageStatus.Pending, row.Body, row.RemoteSpillBody, 0));
            waiting.LastWithholdReason.ShouldBe(ISessionMessageQueueStore.InboxFileUnwritable);
            File.Exists(w.FileOf(row)).ShouldBe(point == "inbox-after-write");
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(w.H.ConnectionString));
            var page = await new AttentionStore(db).ListParkedMessagesAsync(3, 0, 10, CancellationToken.None);
            page.Rows.ShouldContain(r => r.Id == row.Id && r.InboxFailure == ISessionMessageQueueStore.InboxFileUnwritable);
            await w.H.Queue.FlushSessionAsync(w.H.SessionId, CancellationToken.None);
            block.Calls.ShouldBe(1, "a slow disk does not collect a thread on each pass");
        }
        finally
        {
            block.Release.TrySetResult();
            if (block.Calls > 0) await block.Left.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        w.H.Queue.InboxWriteWait = TimeSpan.FromSeconds(30);
        await w.H.Queue.FlushSessionAsync(w.H.SessionId, CancellationToken.None);
        w.H.Adapter.SubmittedBodies.ShouldHaveSingleItem();
        (await File.ReadAllTextAsync(w.FileOf(row))).ShouldBe(Text);
    }

    /// <summary>A disk that needs longer than the deadline is not a disk that is gone: the file gets finished, and the queue is woken for it.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2886_A_slow_disk_only_delays_a_message(bool pointer)
    {
        var block = new BlockWrite("inbox-before-write");
        var wakes = new CompletionNoteFlushQueue();
        await using var w = await World.CreateAsync(boundary: block, wakes: wakes);
        var row = pointer ? await w.AddPointerAsync(1, QueuedMessageOrigin.Ui) : await w.AddAsync(1, QueuedMessageOrigin.Ui, Text, null);
        w.H.Queue.InboxWriteWait = TimeSpan.FromSeconds(1);
        await w.H.Queue.FlushSessionAsync(w.H.SessionId, CancellationToken.None);
        w.H.Adapter.SubmittedBodies.ShouldBeEmpty();
        wakes.Recovery.Take(DateTime.MaxValue).Sessions.ShouldBeEmpty("nothing to do while the disk does not answer");

        block.Release.TrySetResult();
        await block.Left.Task.WaitAsync(TimeSpan.FromSeconds(30));

        File.Exists(w.FileOf(row)).ShouldBeTrue("the late write is not thrown away, or a slow disk stops the message for ever");
        (await File.ReadAllTextAsync(w.FileOf(row))).ShouldBe(Text);
        await wakes.Recovery.WaitAsync(DateTime.UtcNow.AddSeconds(30), TimeProvider.System, CancellationToken.None);
        wakes.Recovery.Take(DateTime.MaxValue).Sessions.ShouldBe([w.H.SessionId]);
        w.H.Queue.InboxWriteWait = TimeSpan.FromSeconds(30);
        await w.H.Queue.FlushSessionAsync(w.H.SessionId, CancellationToken.None);
        w.H.Adapter.SubmittedBodies.ShouldHaveSingleItem().ShouldContain(TypedBodySpill.InboxRelativePath(row.Id.ToString("D")));
        block.Calls.ShouldBe(1);
    }

    /// <summary>Two sessions often have one folder. A write of the other one is not a disk that hangs.</summary>
    [Test]
    public async Task C2886_Messages_for_one_folder_wait_for_each_other()
    {
        var block = new BlockWrite("inbox-before-write");
        await using var w = await World.CreateAsync(boundary: block);
        Task<string> Spill(Guid id) => w.H.Queue.SpillQueueBodyAsync(
            w.H.SessionId, Text, id.ToString("D"), null, store: null, CancellationToken.None);
        var (one, two) = (Guid.NewGuid(), Guid.NewGuid());
        var first = Spill(one);
        await block.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var second = Spill(two);

        (await Task.WhenAny(second, Task.Delay(300))).ShouldNotBe(second);
        block.Release.TrySetResult();

        (await second).ShouldContain(TypedBodySpill.InboxRelativePath(two.ToString("D")));
        (await first).ShouldContain(TypedBodySpill.InboxRelativePath(one.ToString("D")));
    }

    /// <summary>A runner gets one file with one input, so a typed text may name only one.</summary>
    [Test]
    public async Task C2886_A_typed_batch_names_at_most_one_file()
    {
        await using var w = await World.CreateAsync("/runner/only/c2886");
        var plain = await w.AddAsync(1, QueuedMessageOrigin.Delegation, "a short report before them", null);
        var one = await w.AddPointerAsync(2, QueuedMessageOrigin.Delegation);
        var two = await w.AddPointerAsync(3, QueuedMessageOrigin.Delegation);

        for (var i = 0; i < 3; i++) await w.H.Queue.FlushSessionAsync(w.H.SessionId, CancellationToken.None);

        var typed = w.H.Adapter.SubmittedBodies;
        typed.Count(b => b.Contains(plain.Body)).ShouldBe(1);
        foreach (var row in new[] { one, two }) typed.Count(b => b.Contains(row.RemoteSpillRelativePath!)).ShouldBe(1);
        typed.ShouldAllBe(b => !(b.Contains(one.RemoteSpillRelativePath!) && b.Contains(two.RemoteSpillRelativePath!)));
    }

    private sealed class World(IsolatedTestSchema schema, BridgeQueueHarness h, string folder) : IAsyncDisposable
    {
        public BridgeQueueHarness H => h;
        public string Folder => folder;
        public string FileOf(SessionQueuedMessage row) => TypedBodySpill.InboxAbsolutePath(folder, row.Id.ToString("D"));
        private AppDbContext Db() => new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));

        public static async Task<World> CreateAsync(string? runnerCwd = null, LandDeliveryBoundary? boundary = null,
            CompletionNoteFlushQueue? wakes = null)
        {
            var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
            {
                AlwaysOn = false, ConnectionString = schema.ConnectionString, ConfigureServices = s =>
                {
                    s.AddSingleton<RemoteSpillCourier>();
                    if (boundary is not null) s.AddSingleton(boundary);
                    if (wakes is not null) s.AddSingleton(wakes);
                },
            });
            var w = new World(schema, h, Directory.CreateDirectory(Path.Combine(h.TempRoot, "new-folder")).FullName);
            await using var db = w.Db();
            var session = await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId);
            (session.Cwd, session.RunnerCwd) = (Path.Combine(h.TempRoot, "new-folder"), runnerCwd);
            if (runnerCwd is not null) (session.RunnerId, session.RunnerStoreId) = ("c2880-runner", Guid.NewGuid());
            await db.SaveChangesAsync();
            await h.MarkIdleAsync();
            return w;
        }

        public Task<SessionQueuedMessage> AddPointerAsync(int sequence, QueuedMessageOrigin origin) => AddAsync(sequence, origin, null, Text);

        public async Task<SessionQueuedMessage> AddAsync(int sequence, QueuedMessageOrigin origin, string? body, string? held)
        {
            var id = Guid.NewGuid();
            var relative = TypedBodySpill.InboxRelativePath(id.ToString("D"));
            var row = new SessionQueuedMessage
            {
                Id = id, AgentSessionId = h.SessionId, Origin = origin, Sequence = sequence, Status = QueuedMessageStatus.Pending, CreatedAt = h.Now,
                ConversationKey = "c2880",
                Body = body ?? (origin == QueuedMessageOrigin.Channel ? TypedBodySpill.ClaudeChannelReference(id)
                    : $"{TypedBodySpill.PointerHeadline} Read it in full before you do anything else:\n\n    {relative}\n\nEverything you need is there."),
                RemoteSpillBody = held, RemoteSpillRelativePath = held is null ? null : relative,
            };
            await using var db = Db();
            db.SessionQueuedMessages.Add(row);
            await db.SaveChangesAsync();
            return row;
        }

        public async Task SetCwdAsync(string cwd)
        {
            await using var db = Db();
            await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u.SetProperty(s => s.Cwd, cwd));
        }

        /// <summary>The message and its mark are from days before the session's present start.</summary>
        public async Task StartedAgainAfterDaysAsync(SessionQueuedMessage row)
        {
            await using var db = Db();
            var start = await db.AgentSessions.Where(s => s.Id == h.SessionId).Select(s => s.StartedAt).SingleAsync();
            await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u.SetProperty(s => s.CreatedAt, start.AddDays(-30)));
            (await db.SessionQueuedMessages.Where(m => m.Id == row.Id && m.FirstWithheldAt != null).ExecuteUpdateAsync(u => u
                .SetProperty(m => m.CreatedAt, start.AddDays(-3)).SetProperty(m => m.FirstWithheldAt, start.AddDays(-2)))).ShouldBe(1);
        }

        public async Task<SessionQueuedMessage> RowAsync(SessionQueuedMessage row)
        {
            await using var db = Db();
            return await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == row.Id);
        }

        public async ValueTask DisposeAsync()
        {
            await h.DisposeAsync();
            await schema.DisposeAsync();
        }
    }
}
