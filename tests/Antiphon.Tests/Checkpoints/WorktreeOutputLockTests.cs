using Antiphon.Tests.TestHelpers;
using Antiphon.Checkpoints;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// One worktree has one output per project: a building row or run holds the lock alone, rows that build nothing share it,
// and a row that a holder's own child starts runs under that hold.
[Category("Unit")]
public sealed class WorktreeOutputLockTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("output-lock-").FullName;
    private readonly List<string> _log = [];
    private string Git => Directory.CreateDirectory(Path.Combine(_root, ".git")).FullName;

    public void Dispose() => ReadOnlyDirectory.Delete(_root);

    [Test]
    public async Task A_build_waits_for_a_running_row_and_says_so()
    {
        _ = Git;
        using (var first = await Acquire(exclusive: false))
        using (var second = await Acquire(exclusive: false))
        {
            first.ShouldNotBeNull();
            second.ShouldNotBeNull("rows that build nothing share the output");
            (await Acquire(exclusive: true)).ShouldBeNull("no build over a loaded output");
            _log.ShouldContain(line => line.StartsWith("BUILD OUTPUT waiting: ", StringComparison.Ordinal));
            _log[^1].ShouldStartWith("BUILD OUTPUT timeout: ");
        }

        using var build = await Acquire(exclusive: true);
        build.ShouldNotBeNull("released with its holder");
        (await Acquire(exclusive: false)).ShouldBeNull("no row starts while a build writes");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_row_below_a_holder_runs_under_its_hold_and_an_unrelated_row_waits(bool holderBuilds)
    {
        _ = Git;
        using var holder = await Acquire(exclusive: holderBuilds);
        using var nested = await Acquire(exclusive: true, holder.ShouldNotBeNull().Handover);
        nested.ShouldNotBeNull("the holder waits for this row, so this row cannot wait for the holder");
        using (var deeper = await Acquire(exclusive: true, nested.Handover))
            deeper.ShouldNotBeNull("each holder hands over its own hold");
        (await Acquire(exclusive: true)).ShouldBeNull("a row that no holder started still waits");
    }

    [Test]
    public async Task Rows_below_one_holder_take_turns()
    {
        _ = Git;
        using var holder = await Acquire(exclusive: true);
        var handover = holder.ShouldNotBeNull().Handover;
        using (var first = await Acquire(exclusive: true, handover))
        {
            first.ShouldNotBeNull();
            (await Acquire(exclusive: true, handover)).ShouldBeNull("two builds below one holder write the same output");
            (await Acquire(exclusive: false, handover)).ShouldBeNull("no row starts while its sibling builds");
        }

        using var second = await Acquire(exclusive: true, handover);
        second.ShouldNotBeNull("released with the first");
    }

    [Test]
    public async Task A_value_for_another_worktree_or_a_wrong_token_does_not_count()
    {
        _ = Git;
        var otherWorktree = Path.Combine(_root, "other");
        Directory.CreateDirectory(Path.Combine(otherWorktree, ".git"));
        using var holder = await Acquire(exclusive: true);
        using var other = await Acquire(exclusive: true, worktree: otherWorktree);
        var own = holder.ShouldNotBeNull().Handover.ShouldNotBeNull();
        var path = holder.FilePath.ShouldNotBeNull();

        (await Acquire(exclusive: true, other.ShouldNotBeNull().Handover)).ShouldBeNull("another worktree's live holder");
        // The right token under the wrong path, so only the path can refuse it.
        (await Acquire(exclusive: true, other.FilePath + "|" + own[^32..])).ShouldBeNull("another worktree's path");
        foreach (var value in new[] { path + "|" + Guid.NewGuid().ToString("N"), path, path + "|", path + "|*", "" })
            (await Acquire(exclusive: true, value)).ShouldBeNull("'" + value + "' names no live holder");
    }

    [Test]
    public async Task A_holder_that_ended_or_was_killed_leaves_no_hold_and_no_files()
    {
        var git = Git;
        string stale;
        using (var ended = await Acquire(exclusive: true))
            stale = ended.ShouldNotBeNull().Handover.ShouldNotBeNull();

        // What a killed holder leaves on Linux: its files, held by nobody.
        var killed = Guid.NewGuid().ToString("N");
        void LeaveFiles()
        {
            foreach (var suffix in new[] { ".holder", ".nested.lock" })
                File.WriteAllText(Path.Combine(git, "antiphon-build-output." + killed + suffix), "");
        }

        LeaveFiles();

        using (var next = await Acquire(exclusive: true))
        {
            next.ShouldNotBeNull("the lock ends with its process");
            Directory.GetFiles(git, "antiphon-build-output." + killed + "*").ShouldBeEmpty("the next holder clears them");
            LeaveFiles();
            foreach (var value in new[] { stale, next.FilePath + "|" + killed })
                (await Acquire(exclusive: true, value)).ShouldBeNull("a value from a holder that is gone waits for the present one");
        }

        (await Acquire(exclusive: true)).ShouldNotBeNull().Dispose();

        Directory.GetFiles(git).Select(Path.GetFileName).ShouldBe([WorktreeOutputLock.FileName], "a holder deletes its own files");
    }

    [Test]
    public async Task Each_linked_worktree_has_its_own_lock_and_a_plain_folder_has_none()
    {
        using (var plain = await Acquire(exclusive: true))
        {
            plain.ShouldNotBeNull().FilePath.ShouldBeNull();
            plain.Handover.ShouldBeNull();
        }

        var own = Directory.CreateDirectory(Path.Combine(_root, "main", ".git", "worktrees", "one")).FullName;
        await File.WriteAllTextAsync(Path.Combine(_root, ".git"), "gitdir: " + own + "\n");
        using var linked = await Acquire(exclusive: true);
        linked.ShouldNotBeNull().FilePath.ShouldBe(Path.Combine(own, WorktreeOutputLock.FileName));
    }

    // The whole path: the row verb hands its hold to the test host it starts, and a row in that host uses it.
    [Test]
    [Timeout(60_000)]
    public async Task A_row_that_a_rows_test_host_starts_completes_and_an_unrelated_one_is_refused(CancellationToken cancellationToken)
    {
        var template = CheckpointRepeatFixture.WriteTemplate(_root, 1);
        var repo = CheckpointRepeatFixture.WriteRepository(_root);
        FixtureGitInProcess.TryRun(repo, ["init", "-b", "main"]).ShouldNotBeNull("a row reads its repository's index");
        (int Exit, string Text) nested = (-1, "not started"), unrelated = nested;
        var outer = await RowAsync(repo, template, "CP-OUTER", null, async host =>
        {
            nested = await RowAsync(repo, template, "CP-NESTED", host.GetValueOrDefault(WorktreeOutputLock.Variable), null, cancellationToken);
            unrelated = await RowAsync(repo, template, "CP-OTHER", null, null, cancellationToken);
        }, cancellationToken);

        outer.Exit.ShouldBe(0, outer.Text);
        nested.Exit.ShouldBe(0, nested.Text);
        unrelated.Exit.ShouldBe(ExitCodes.SlotTimeout, unrelated.Text);
        unrelated.Text.ShouldContain("output_busy");
    }

    private async Task<(int Exit, string Text)> RowAsync(string repo, string template, string name, string? handed,
        Func<IReadOnlyDictionary<string, string>, Task>? inHost, CancellationToken cancellationToken)
    {
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(0, "", "")));
        driver.When(CheckpointFixtures.IsRun, async (request, _) =>
        {
            if (inHost is not null)
                await inHost(request.Environment ?? new Dictionary<string, string>());
            Directory.CreateDirectory(CheckpointFixtures.ResultsDirectory(request));
            File.Copy(template, CheckpointFixtures.TrxFile(request));
            return new DriverResult(0, "", "");
        });
        var output = new StringWriter();
        var exit = await Antiphon.Checkpoints.Program.RunAsync(
            ["row", "--repo-root", repo, "--name", name, "--project", CheckpointRepeatFixture.Project, "--filter", "/*/*/SampleTests*/*",
                "--min-executed", "3", "--results-root", Path.Combine(_root, "results"), "--slot-wait-minutes", "0.02", "--no-slot"],
            new CheckpointApp.Runtime
            {
                Output = output, Driver = driver, Platform = new FakePlatform { IsWindows = true },
                SourceCapture = _ => CheckpointFixtures.CleanSource(),
                EnvironmentLookup = key => key == WorktreeOutputLock.Variable ? handed : null, CancellationToken = cancellationToken,
            });
        return (exit, output.ToString());
    }

    private Task<WorktreeOutputLock?> Acquire(bool exclusive, string? handed = null, string? worktree = null) =>
        WorktreeOutputLock.AcquireAsync(worktree ?? _root, exclusive, TimeSpan.FromMilliseconds(50),
            name => name == WorktreeOutputLock.Variable ? handed : null, _log.Add, CancellationToken.None);
}
