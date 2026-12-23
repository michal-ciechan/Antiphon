using Antiphon.Server.Application.Core;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class TaskTimingProjectionTests
{
    private readonly DateTimeOffset _zero = DateTimeOffset.UnixEpoch;
    private readonly Guid _id = Guid.NewGuid();
    private readonly Guid _session = Guid.NewGuid();

    private TaskPhase Span(string phase, int from, int length) => new(_id, _session, 1, "grouped",
        "20261222-000000-1234", 1, Guid.NewGuid(), phase, _zero.AddSeconds(from),
        _zero.AddSeconds(from + length), length, "ok", RowId: "CP-1");

    [Test]
    public void AlignedWall()
    {
        TaskPhase[] spans = [Span("slot-wait", 0, 8), Span("slot-wait", 2, 5), Span("build", 5, 7),
            Span("test-host", 10, 4), Span("cleanup", 16, 2), Span("hold", 5, 11), Span("producer", 0, 16)];
        var end = _zero.AddSeconds(20);
        var aligned = TaskTimingProjection.Reduce(spans, _zero, end, end, true);
        aligned.Phases["slot-wait"].ShouldBe(13);
        aligned.Wall.ShouldBe(new TaskWall(20, 5, 11, 16, 4));
        TaskTimingProjection.Reduce(spans, _zero, end, end, true, 2).Wall.ShouldBe(new TaskWall(20, 2, 11, 13, 7));
        var remote = TaskTimingProjection.Reduce(spans, _zero, end, end, false);
        remote.Phases["slot-wait"].ShouldBe(13);
        remote.Wall.ShouldBe(new TaskWall(20, null, null, null, null));
    }

    [Test]
    public void AttemptsStaySeparate()
    {
        var refused = Span("build", 0, 7) with { Outcome = "refused" };
        var retry = Span("build", 7, 3) with { AttemptId = Guid.NewGuid(), Attempt = 2,
            Outcome = "failed", EndedAt = _zero.AddHours(-1) };
        var open = retry with { EventId = Guid.NewGuid(), StartedAt = _zero.AddSeconds(10), EndedAt = null, DurationSeconds = null };
        var view = TaskTimingProjection.Reduce([refused, refused, retry, open], _zero, null, _zero.AddSeconds(15), true);
        view.Events.ShouldBe([refused, retry, open]);
        view.Phases["build"].ShouldBe(10);
        view.AgeSeconds.ShouldBe(5);
        view.Wall.ElapsedSeconds.ShouldBeNull();
        view.Events.Last().DurationSeconds.ShouldBeNull();
        view.Events.Last().EndedAt.ShouldBeNull();
        TaskTimingProjection.Reduce([retry], _zero, _zero.AddSeconds(15), _zero.AddSeconds(20), true)
            .Wall.AttributedSeconds.ShouldBeNull();
    }
}
