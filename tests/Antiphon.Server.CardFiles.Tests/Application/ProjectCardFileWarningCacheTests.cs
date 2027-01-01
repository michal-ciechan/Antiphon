using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-2928: the project list's remembered card-file warnings, without Git or a database.</summary>
[Category("Unit")]
public class ProjectCardFileWarningCacheTests
{
    private static readonly Guid Project = Guid.Parse("7f4c2d38-0b6e-4f3a-9d61-2a5e8c1b9f04");

    private sealed class MutableOptions(ProjectsSettings value) : IOptions<ProjectsSettings>
    {
        public ProjectsSettings Value { get; set; } = value;
    }

    private static (ProjectCardFileWarningCache Cache, FakeTimeProvider Time, MutableOptions Options) Make(
        Func<Guid, CancellationToken, Task<string[]>>? refresh, int fresh = 30, int maxAge = 600)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var options = new MutableOptions(new ProjectsSettings { CardFileWarningFreshSeconds = fresh, CardFileWarningMaxAgeSeconds = maxAge });
        return (new ProjectCardFileWarningCache(options, time, refresh), time, options);
    }

    private static Func<CancellationToken, Task<string[]>> Answer(string[] warnings, Action? counted = null) => _ =>
    {
        counted?.Invoke();
        return Task.FromResult(warnings);
    };

    private static async Task SettleAsync(ProjectCardFileWarningCache cache)
    {
        foreach (var refresh in cache.Refreshes) await refresh;
    }

    [Test]
    public async Task A_fresh_answer_is_served_without_working_it_out_again()
    {
        var (cache, time, _) = Make(refresh: (_, _) => throw new InvalidOperationException("no refresh while fresh"));
        var calls = 0;
        (await cache.GetAsync(Project, Answer(["card_files_ignore_missing"], () => calls++), default)).ShouldBe(["card_files_ignore_missing"]);
        time.Advance(TimeSpan.FromSeconds(30));
        (await cache.GetAsync(Project, Answer([], () => calls++), default)).ShouldBe(["card_files_ignore_missing"]);
        calls.ShouldBe(1);
        cache.Refreshes.ShouldBeEmpty();
    }

    [Test]
    public async Task An_old_answer_is_served_while_one_background_check_replaces_it()
    {
        var release = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshes = 0;
        var (cache, time, _) = Make(refresh: (_, _) => { Interlocked.Increment(ref refreshes); started.TrySetResult(); return release.Task; });
        await cache.GetAsync(Project, Answer(["old"]), default);
        time.Advance(TimeSpan.FromSeconds(31));

        var waited = 0;
        var served = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => cache.GetAsync(Project, Answer(["waited"], () => Interlocked.Increment(ref waited)), default)));
        served.ShouldAllBe(w => w.SequenceEqual(new[] { "old" }));
        waited.ShouldBe(0);
        await started.Task;
        (await cache.GetAsync(Project, Answer(["waited"]), default)).ShouldBe(["old"]);
        refreshes.ShouldBe(1);

        release.SetResult(["new"]);
        await SettleAsync(cache);
        (await cache.GetAsync(Project, Answer(["waited"]), default)).ShouldBe(["new"]);
    }

    [Test]
    public async Task Past_the_maximum_age_the_list_works_it_out_while_it_waits()
    {
        var (cache, time, _) = Make(refresh: (_, _) => throw new InvalidOperationException("not past the maximum age"));
        await cache.GetAsync(Project, Answer(["old"]), default);
        time.Advance(TimeSpan.FromSeconds(601));
        (await cache.GetAsync(Project, Answer(["now"]), default)).ShouldBe(["now"]);
        cache.Refreshes.ShouldBeEmpty();
    }

    [Test]
    public async Task Without_a_background_check_an_old_answer_is_worked_out_while_waiting()
    {
        var (cache, time, _) = Make(refresh: null);
        await cache.GetAsync(Project, Answer(["old"]), default);
        time.Advance(TimeSpan.FromSeconds(31));
        (await cache.GetAsync(Project, Answer(["now"]), default)).ShouldBe(["now"]);
    }

    [Test]
    public async Task A_project_write_drops_the_answer_and_an_answer_worked_out_across_the_drop_is_not_kept()
    {
        var (cache, _, _) = Make(refresh: null);
        await cache.GetAsync(Project, Answer(["old"]), default);
        cache.Remove(Project);
        (await cache.GetAsync(Project, Answer(["after-write"]), default)).ShouldBe(["after-write"]);

        // A check that started before a write finishes after it: its answer is returned to that caller but not remembered.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        cache.Clear();
        var slow = cache.GetAsync(Project, _ => { started.SetResult(); return release.Task; }, default);
        await started.Task;
        cache.Clear();
        release.SetResult(["before-write"]);
        (await slow).ShouldBe(["before-write"]);
        (await cache.GetAsync(Project, Answer(["fresh-after-write"]), default)).ShouldBe(["fresh-after-write"]);
    }

    [Test]
    public async Task A_background_check_across_a_write_is_not_kept()
    {
        var release = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (cache, time, _) = Make(refresh: (_, _) => release.Task);
        await cache.GetAsync(Project, Answer(["old"]), default);
        time.Advance(TimeSpan.FromSeconds(31));
        await cache.GetAsync(Project, Answer(["unused"]), default);
        cache.Remove(Project);
        release.SetResult(["stale-refresh"]);
        await SettleAsync(cache);
        (await cache.GetAsync(Project, Answer(["after-write"]), default)).ShouldBe(["after-write"]);
    }

    [Test]
    public async Task A_failed_background_check_keeps_the_old_answer_until_the_maximum_age()
    {
        var (cache, time, _) = Make(refresh: (_, _) => Task.FromException<string[]>(new IOException("git failed")));
        await cache.GetAsync(Project, Answer(["old"]), default);
        time.Advance(TimeSpan.FromSeconds(31));
        (await cache.GetAsync(Project, Answer(["unused"]), default)).ShouldBe(["old"]);
        await SettleAsync(cache);
        (await cache.GetAsync(Project, Answer(["unused"]), default)).ShouldBe(["old"]);
        time.Advance(TimeSpan.FromSeconds(570));
        (await cache.GetAsync(Project, Answer(["now"]), default)).ShouldBe(["now"]);
    }

    [Test]
    public async Task Disposing_twice_is_harmless_and_stops_background_checks()
    {
        var (cache, time, _) = Make(refresh: (_, _) => throw new InvalidOperationException("no check after dispose"));
        await cache.GetAsync(Project, Answer(["old"]), default);
        cache.Dispose();
        cache.Dispose();
        time.Advance(TimeSpan.FromSeconds(31));
        (await cache.GetAsync(Project, Answer(["unused"]), default)).ShouldBe(["old"]);
        cache.Refreshes.ShouldBeEmpty();
    }

    [Test]
    public async Task The_windows_are_read_per_call()
    {
        var (cache, time, options) = Make(refresh: null);
        await cache.GetAsync(Project, Answer(["old"]), default);
        time.Advance(TimeSpan.FromSeconds(10));
        options.Value = new ProjectsSettings { CardFileWarningFreshSeconds = 5, CardFileWarningMaxAgeSeconds = 600 };
        (await cache.GetAsync(Project, Answer(["now"]), default)).ShouldBe(["now"]);
    }

    [Test]
    public async Task The_age_counts_from_when_the_check_started()
    {
        var (cache, time, _) = Make(refresh: null);
        await cache.GetAsync(Project, async _ => { time.Advance(TimeSpan.FromSeconds(20)); await Task.Yield(); return ["slow"]; }, default);
        time.Advance(TimeSpan.FromSeconds(11));
        (await cache.GetAsync(Project, Answer(["now"]), default)).ShouldBe(["now"]);
    }
}
