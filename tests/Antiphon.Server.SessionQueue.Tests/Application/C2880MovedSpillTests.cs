using Antiphon.Server.Application.Exceptions;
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

    [Test]
    public async Task A_remote_sessions_file_is_still_the_runners_work()
    {
        await using var w = await World.CreateAsync(runnerCwd: "/runner/only/c2880");
        var row = await w.AddPointerAsync(1, QueuedMessageOrigin.Ui);

        await w.H.Queue.FlushSessionAsync(w.H.SessionId, CancellationToken.None);

        w.H.Adapter.SubmittedBodies.Count.ShouldBe(1);
        File.Exists(w.FileOf(row)).ShouldBeFalse();
    }

    private sealed class World(IsolatedTestSchema schema, BridgeQueueHarness h, string folder) : IAsyncDisposable
    {
        public BridgeQueueHarness H => h;
        public string FileOf(SessionQueuedMessage row) => TypedBodySpill.InboxAbsolutePath(folder, row.Id.ToString("D"));
        private AppDbContext Db() => new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));

        public static async Task<World> CreateAsync(string? runnerCwd = null)
        {
            var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
            {
                AlwaysOn = false, ConnectionString = schema.ConnectionString, ConfigureServices = s => s.AddSingleton<RemoteSpillCourier>(),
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
