using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Git;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Holds <see cref="ControlledLandingGit"/> to real Git. Each case runs one land twice, on a real repository and on the
/// model, and compares every question the landing code asked and every answer it got, in order. A question the model does
/// not know, a wrong answer and a question asked only once all fail here. The landing logic itself is tested on the model;
/// this is the place that needs real Git, so a change to our Git code or to Git itself shows up in these cases.
/// </summary>
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed partial class ControlledLandingGitContractTests
{
    [Test]
    [Arguments("clean")]
    [Arguments("target-moved")]
    [Arguments("dirty")]
    [Arguments("locked")]
    [Arguments("merged")]
    [Arguments("already-present")]
    [Arguments("pin-held-local")]
    [Arguments("pin-held-fetch")]
    [Arguments("pin-held-before-push")]
    [Arguments("pin-held-after-push")]
    [Arguments("push-rejected-contained")]
    [Arguments("push-unreadable")]
    [Arguments("removal-error")]
    [Arguments("removal-timeout")]
    [Arguments("registration-error")]
    [Arguments("branch-moved-at-deletion")]
    [Arguments("proof-lost-4")]
    [Arguments("proof-lost-5")]
    [Arguments("remote-source-ahead")]
    [Arguments("remote-source-ahead-without-files")]
    [Arguments("source-removed")]
    [Arguments("source-and-branch-removed")]
    [Arguments("raced-push")]
    [Arguments("raced-ls-remote")]
    [Arguments("main-dirty")]
    [Arguments("main-detached")]
    [Arguments("main-ahead")]
    [Arguments("main-sequencer")]
    [Arguments("main-at-source")]
    [Arguments("main-at-source-detached")]
    [Arguments("main-branch-elsewhere")]
    [Arguments("linked-head-missing")]
    [Arguments("resumed-Inspected")]
    [Arguments("resumed-RecoveryPinned")]
    [Arguments("resumed-RebaseStarted")]
    [Arguments("resumed-Prepared")]
    [Arguments("resumed-Verified")]
    [Arguments("resumed-PushStarted")]
    [Arguments("resumed-PublicationConfirmed")]
    [Arguments("resumed-CleanupStarted")]
    [Arguments("late-verified-advance")]
    [Arguments("late-verified-switch")]
    [Arguments("late-verified-staged")]
    [Arguments("late-target-reset")]
    [Arguments("late-target-advance")]
    [Arguments("late-staged")]
    [Arguments("late-unstaged")]
    [Arguments("late-untracked")]
    [Arguments("late-.antiphon/report.md")]
    [Arguments("late-obj/cache.txt")]
    [Arguments("late-detach")]
    [Arguments("late-switch")]
    [Arguments("late-advance")]
    [Arguments("late-removed")]
    [Arguments("late-replaced")]
    [Arguments("late-broken-link")]
    [Arguments("late-other-checkout")]
    [Arguments("late-remote-rewritten")]
    [Arguments("late-remote-deleted")]
    [Arguments("late-pin-deleted")]
    public async Task The_model_answers_a_land_as_real_git_does(string shape)
    {
        var id = Guid.NewGuid();
        var real = await RealAsync(shape, id);
        var model = await ModelAsync(shape, id);

        for (var i = 0; i < Math.Max(real.Count, model.Count); i++)
            if (real.ElementAtOrDefault(i) != model.ElementAtOrDefault(i))
                throw new ShouldAssertException($"call {i + 1} of {real.Count} (model: {model.Count}) differs"
                    + $"\nreal : {real.ElementAtOrDefault(i)}\nmodel: {model.ElementAtOrDefault(i)}"
                    + $"\nafter: {real.ElementAtOrDefault(i - 1)}");
        // A main checkout with unpushed commits refuses before there is an operation; every other land goes further.
        real.Count.ShouldBeGreaterThan(shape is "main-ahead" or "source-and-branch-removed" or "pin-held-local" or "pin-held-fetch" ? 5 : 50,
            "the recorder must see the whole land");
        if (shape.StartsWith("pin-held-", StringComparison.Ordinal))
            real.ShouldContain(line => line.Contains("Reason=\"remote_fetch_failed\"", StringComparison.Ordinal)
                && line.Contains("ContainsSource=False", StringComparison.Ordinal), "a target that could not be pinned proves nothing");
    }

    private static async Task<List<string>> RealAsync(string shape, Guid id)
    {
        await using var h = new LandingSafetyHarness(taskId: id);
        List<(string, object?)> calls = [];
        h.GitOverride = LandingGitRecorder.Wrap<ILandingGit>(h.Fixture.Git, h.Fixture.Root, calls);
        await h.InitializeAsync();
        var source = shape == "remote-source-ahead-without-files" ? h.Fixture.SeedSha : await h.AddSourceAsync();
        if (shape is "target-moved" or "late-target-reset" or "pin-held-fetch") await h.Fixture.PushIndependentAsync("stranger");
        if (shape == "dirty") await File.WriteAllTextAsync(Path.Combine(h.Fixture.Source, "loose.txt"), "loose\n");
        if (shape == "locked") await h.Fixture.RequiredAsync(h.Fixture.Repository, "worktree", "lock", h.Fixture.Source);
        if (shape == "already-present") await h.Fixture.RequiredAsync(h.Fixture.Source, "push", h.Fixture.Remote, "HEAD:" + h.Fixture.TargetRef);
        await MainCheckoutAsync(shape, h.Fixture.Repository, h.Fixture.Root, h.Fixture.Remote, source, h.Fixture.TargetRef, h.Fixture.RequiredAsync);
        if (shape == "merged")
        {
            var target = await h.Fixture.PushIndependentAsync("stranger");
            await h.Fixture.RequiredAsync(h.Fixture.Source, "fetch", "--no-tags", "--no-write-fetch-head", h.Fixture.Remote, h.Fixture.TargetRef);
            await h.Fixture.RequiredAsync(h.Fixture.Source, "merge", "--no-edit", target);
        }
        if (shape.StartsWith("raced-", StringComparison.Ordinal))
            h.Fixture.Git.BeforeCommand = Race(shape, h.Fixture.TargetRef, () => h.Fixture.PushIndependentAsync("stranger"));
        string? moved = null;
        if (Failure(shape, new(h.Fixture.Repository, h.Fixture.Remote, h.Fixture.SourceRef, h.Fixture.TargetRef, h.Fixture.SeedSha,
                Publish: () => h.Fixture.RequiredAsync(h.Fixture.Remote, "fetch", h.Fixture.Repository, source + ":" + h.Fixture.TargetRef),
                MoveBranch: async () =>
                {
                    moved = (await h.Fixture.RequiredAsync(h.Fixture.Repository, "commit-tree", source + "^{tree}", "-p", source, "-m", "new owner")).Trim();
                    await h.Fixture.RequiredAsync(h.Fixture.Repository, "update-ref", h.Fixture.SourceRef, moved, source);
                }), h.Fixture.RequiredAsync) is { } fault)
            h.Fixture.Git.BeforeCommand = fault;
        if (shape.StartsWith("source-", StringComparison.Ordinal)) await h.RequestAsync(expectedSourceSha: source);
        if (shape.StartsWith("remote-source-ahead", StringComparison.Ordinal)) await h.RequestAsync(expectedSourceSha: await AheadAsync());
        if (shape.StartsWith("source-", StringComparison.Ordinal)) await h.Fixture.RequiredAsync(h.Fixture.Repository, "worktree", "remove", h.Fixture.Source);
        if (shape == "source-and-branch-removed") await h.Fixture.RequiredAsync(h.Fixture.Repository, "update-ref", "-d", h.Fixture.SourceRef);
        byte[]? index = null;
        if (InterruptedAt(shape) is { } phase)
        {
            (h.Fault.Phase, h.Fault.AfterCommit) = (phase, true);
            await InterruptedAsync(h.RunAsync());
            (h.Fault.Phase, h.Fault.AfterCommit) = (null, false);
            await LateChangeAsync(shape, new(h.Fixture.Source, h.Fixture.Repository, h.Fixture.Remote, h.Fixture.SeedSha,
                h.Fixture.SourceRef, h.Fixture.TargetRef, (await h.OperationAsync())!.RecoveryRefPrefix), h.Fixture.RequiredAsync);
            if (shape == "late-staged") index = await File.ReadAllBytesAsync(Index());
            await h.RestartServicesAsync();
        }
        var lines = await LinesAsync(h.RunAsync(), calls, h.Fixture.Root, h.Fixture.SeedSha, id);
        if (shape == "late-staged") (await File.ReadAllBytesAsync(Index())).ShouldBe(index!, "a refused cleanup leaves the index as it was");
        await KeptBranchAsync(shape, h.Fixture.Repository, h.Fixture.SourceRef, moved, h.Fixture.RequiredAsync);
        return lines;

        string Index() => Path.Combine(h.Fixture.Repository, ".git", "worktrees", "source", "index");

        // Somebody pushes one more commit to the task's branch from another clone.
        async Task<string> AheadAsync()
        {
            await h.Fixture.RequiredAsync(h.Fixture.Source, "push", h.Fixture.Remote, source + ":" + h.Fixture.SourceRef);
            await h.Fixture.RequiredAsync(h.Fixture.Observer, "fetch", h.Fixture.Remote, h.Fixture.SourceRef);
            await h.Fixture.RequiredAsync(h.Fixture.Observer, "checkout", "--detach", "FETCH_HEAD");
            await h.Fixture.RequiredAsync(h.Fixture.Observer, "commit", "--allow-empty", "-m", "one more");
            await h.Fixture.RequiredAsync(h.Fixture.Observer, "push", h.Fixture.Remote, "HEAD:" + h.Fixture.SourceRef);
            return (await h.Fixture.RequiredAsync(h.Fixture.Observer, "rev-parse", "HEAD")).Trim();
        }
    }

    private static async Task<List<string>> ModelAsync(string shape, Guid id)
    {
        await using var h = new LandingProtocolHarness(taskId: id);
        List<(string, object?)> calls = [];
        var git = LandingGitRecorder.Wrap<ILandingGit>(h.Git, h.Git.Root, calls);
        h.ConfigureServices = s => s.AddSingleton(git);
        await h.InitializeAsync();
        RecordRemoval();
        var source = shape == "remote-source-ahead-without-files" ? h.Git.SeedSha : await h.AddSourceAsync();
        if (shape is "target-moved" or "late-target-reset" or "pin-held-fetch") h.Git.AdvanceRemoteTarget("stranger.txt", "stranger\n");
        if (shape == "dirty") await File.WriteAllTextAsync(Path.Combine(h.Git.Source, "loose.txt"), "loose\n");
        if (shape == "locked") h.Git.LockSource();
        if (shape == "already-present") h.Git.SetRemoteContainsSource();
        await MainCheckoutAsync(shape, h.Git.Repository, h.Git.Root, h.Git.Endpoint, source, h.Git.TargetRef, h.Git.RequiredAsync);
        if (shape == "merged")
        {
            var (feature, target) = (h.Git.SourceHead, h.Git.AdvanceRemoteTarget("stranger.txt", "stranger\n"));
            await File.WriteAllTextAsync(Path.Combine(h.Git.Source, "stranger.txt"), "stranger\n");
            await h.Git.RequiredAsync(h.Git.Source, "add", "stranger.txt");
            await h.Git.RequiredAsync(h.Git.Source, "commit", "-m", "both sides");
            h.Git.RewindSource(h.Git.SeedCommit(h.Git.SourceHead, feature, target));
        }
        if (shape.StartsWith("raced-", StringComparison.Ordinal))
            h.Git.BeforeCommand = Race(shape, h.Git.TargetRef, () => { h.Git.AdvanceRemoteTarget("stranger.txt", "stranger\n"); return Task.CompletedTask; });
        string? moved = null;
        if (Failure(shape, new(h.Git.Repository, h.Git.Remote, h.Git.SourceRef, h.Git.TargetRef, h.Git.SeedSha,
                Publish: () => h.Git.RequiredAsync(h.Git.Remote, "update-ref", h.Git.TargetRef, source),
                MoveBranch: () =>
                {
                    h.Git.SetPin(h.Git.SourceRef, moved = h.Git.SeedCommit(source, source));
                    return Task.CompletedTask;
                }), h.Git.RequiredAsync) is { } fault)
            h.Git.BeforeCommand = fault;
        if (shape.StartsWith("source-", StringComparison.Ordinal)) await h.RequestAsync(expectedSourceSha: source);
        if (shape.StartsWith("remote-source-ahead", StringComparison.Ordinal))
        {
            h.Git.SetRemoteSource(source);
            await h.RequestAsync(expectedSourceSha: h.Git.AdvanceRemoteSource());
        }
        if (shape.StartsWith("source-", StringComparison.Ordinal)) await h.Git.RequiredAsync(h.Git.Repository, "worktree", "remove", h.Git.Source);
        if (shape == "source-and-branch-removed") await h.Git.RequiredAsync(h.Git.Repository, "update-ref", "-d", h.Git.SourceRef);
        if (InterruptedAt(shape) is { } phase)
        {
            (h.Fault.Phase, h.Fault.AfterCommit) = (phase, true);
            await InterruptedAsync(h.RunAsync());
            (h.Fault.Phase, h.Fault.AfterCommit) = (null, false);
            await LateChangeAsync(shape, new(h.Git.Source, h.Git.Repository, h.Git.Remote, h.Git.SeedSha,
                h.Git.SourceRef, h.Git.TargetRef, (await h.OperationAsync())!.RecoveryRefPrefix), h.Git.RequiredAsync);
            await h.RestartServicesAsync();
            RecordRemoval();
        }
        var lines = await LinesAsync(h.RunAsync(), calls, h.Git.Root, h.Git.SeedSha, id);
        await KeptBranchAsync(shape, h.Git.Repository, h.Git.SourceRef, moved, h.Git.RequiredAsync);
        return lines;

        // The harness gives the removal its Git directly, past the recorder.
        void RecordRemoval() => h.Worktrees.Removal = new GuardedWorktreeRemoval(git, h.Services.GetRequiredService<IRepositoryMutationLease>(),
            h.Services.GetRequiredService<IWorktreeRemovalEvidence>(), h.Services.GetRequiredService<WorktreeGuardedCleanup>(),
            h.Services.GetRequiredService<WorktreeIgnoredContentGate>());
    }

    private sealed record World(string Repository, string Remote, string SourceRef, string TargetRef, string Seed, Func<Task> Publish, Func<Task> MoveBranch);

    /// <summary>One step of the land goes wrong, at the same step on both sides. What Git itself would do (a held lock, a moved
    /// branch) is done to the repository; only an answer no healthy Git gives is put in its place.</summary>
    private static Func<string, IReadOnlyList<string>, Task<LandingGitResult?>>? Failure(string shape, World at, RunGit git)
    {
        static Task<LandingGitResult?> Answer(LandingGitResult? answer = null) => Task.FromResult(answer);
        static bool Removal(IReadOnlyList<string> args) => args.Contains("worktree") && args.Contains("remove");
        var (pins, looks, pushed, dropped, done) = (0, 0, false, false, false);
        if (shape.StartsWith("pin-held-", StringComparison.Ordinal))
        {
            var held = shape switch { "pin-held-before-push" => 2, "pin-held-after-push" => 3, _ => 1 };
            return (_, args) =>
            {
                if (!LandObservation.IsPinStep(args, at.TargetRef) || ++pins != held) return Answer();
                if (shape is "pin-held-local" or "pin-held-fetch" && args[0] == "update-ref") shape.ShouldBe("pin-held-local");
                var path = Path.Combine(at.Repository, ".git", LandObservation.Pin(args)! + ".lock");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "");
                return Answer();
            };
        }
        if (shape.StartsWith("proof-lost-", StringComparison.Ordinal))
            return async (_, args) =>
            {
                if (args[0] == "ls-remote" && args[^1] == at.TargetRef && ++looks == int.Parse(shape[^1..]))
                    await git(at.Remote, "update-ref", at.TargetRef, at.Seed);
                return null;
            };
        return shape switch
        {
            "push-rejected-contained" => async (_, args) =>
            {
                if (args[0] != "push") return null;
                await at.Publish();
                return new(1, "", "git_exit_1");
            },
            "push-unreadable" => (_, args) =>
            {
                pushed |= args[0] == "push";
                return Answer(pushed && args[0] == "ls-remote" ? new(128, "", "git_exit_128") : null);
            },
            "removal-error" => (_, args) => Answer(Removal(args) ? new(128, "", "git_exit_128") : null),
            "removal-timeout" => (_, args) => Removal(args) ? throw new TimeoutException("removal") : Answer(),
            "registration-error" => (_, args) =>
            {
                var list = args.Contains("worktree") && args.Contains("list");
                var answer = dropped && list ? new LandingGitResult(128, "", "git_exit_128") : null;
                dropped |= Removal(args);
                return Answer(answer);
            },
            "branch-moved-at-deletion" => async (_, args) =>
            {
                if (done || args[0] != "update-ref" || !args.Contains("-d") || !args.Contains(at.SourceRef)) return null;
                done = true;
                await at.MoveBranch();
                return null;
            },
            _ => null,
        };
    }

    private static async Task KeptBranchAsync(string shape, string repository, string branch, string? moved, RunGit git)
    {
        if (shape != "branch-moved-at-deletion") return;
        moved.ShouldNotBeNull("the deletion of the branch must be reached");
        (await git(repository, "rev-parse", branch)).Trim().ShouldBe(moved, "a branch that moved on is not deleted");
    }

    /// <summary>What a person did in the main checkout before the land.</summary>
    private static async Task MainCheckoutAsync(string shape, string repository, string root, string remote, string source, string target, RunGit git)
    {
        if (shape == "main-dirty") await File.WriteAllTextAsync(Path.Combine(repository, "scratch.txt"), "scratch\n");
        if (shape == "main-sequencer") await File.WriteAllTextAsync(Path.Combine(repository, ".git", "MERGE_HEAD"), source + "\n");
        if (shape == "main-ahead") await git(repository, "commit", "--allow-empty", "-m", "unpushed local");
        if (shape == "main-branch-elsewhere") await git(repository, "worktree", "add", "--force", Path.Combine(root, "alias"), target[11..]);
        if (shape.StartsWith("main-at-source", StringComparison.Ordinal))
        {
            await git(repository, "merge", "--ff-only", source);
            await git(repository, "push", remote, source + ":" + target);
        }
        if (shape.EndsWith("detached", StringComparison.Ordinal)) await git(repository, "checkout", "--detach");
        if (shape != "linked-head-missing") return;
        var alias = Path.Combine(root, "alias");
        await git(repository, "worktree", "add", "--detach", alias, source);
        File.Delete(Path.Combine(repository, ".git", "worktrees", "alias", "HEAD"));
    }

    /// <summary>Somebody else pushes once, right before the land's push or right before its last look at the target.</summary>
    private static Func<string, IReadOnlyList<string>, Task<LandingGitResult?>> Race(string shape, string target, Func<Task> push)
    {
        var (looks, done) = (0, false);
        return async (_, args) =>
        {
            var now = shape == "raced-push" ? args[0] == "push" : args[0] == "ls-remote" && args[^1] == target && ++looks == 2;
            if (!now || done) return null;
            done = true;
            await push();
            return null;
        };
    }

    private static LandPhase? InterruptedAt(string shape) =>
        shape.StartsWith("resumed-", StringComparison.Ordinal) ? Enum.Parse<LandPhase>(shape["resumed-".Length..])
        : shape.StartsWith("late-", StringComparison.Ordinal) ? shape.StartsWith("late-target", StringComparison.Ordinal) ? LandPhase.PushStarted
        : shape.StartsWith("late-verified-", StringComparison.Ordinal) ? LandPhase.Verified : LandPhase.CleanupStarted : null;

    private delegate Task<string> RunGit(string directory, params string[] arguments);
    private sealed record Place(string Source, string Repository, string Remote, string Seed, string SourceRef, string TargetRef, string Pins);

    /// <summary>Somebody uses the worktree again after the land was published and before it is removed.</summary>
    private static async Task LateChangeAsync(string shape, Place at, RunGit git)
    {
        if (!shape.StartsWith("late-", StringComparison.Ordinal)) return;
        var (change, source) = (shape["late-".Length..].Replace("verified-", ""), at.Source);
        if (change is "removed" or "replaced" or "other-checkout") await git(at.Repository, "worktree", "remove", source);
        if (change == "removed") return;
        if (change == "replaced")
        {
            Directory.CreateDirectory(source);
            await File.WriteAllTextAsync(Path.Combine(source, "new.txt"), "new work\n");
        }
        else if (change == "broken-link") File.Delete(Path.Combine(source, ".git"));
        else if (change == "other-checkout") await git(at.Repository, "worktree", "add", source + "-other", at.SourceRef[11..]);
        else if (change == "remote-rewritten")
        {
            await git(at.Remote, "update-ref", at.TargetRef, at.Seed);
            (await git(at.Remote, "rev-parse", at.TargetRef)).Trim().ShouldBe(at.Seed);
        }
        else if (change == "remote-deleted")
        {
            await git(at.Remote, "update-ref", "-d", at.TargetRef);
            // Many logic tests prove a publication by asking the remote; the local branch must not answer.
            await Should.ThrowAsync<Exception>(() => git(at.Remote, "rev-parse", at.TargetRef));
            (await git(at.Repository, "rev-parse", at.TargetRef)).ShouldNotBeEmpty();
        }
        else if (change == "pin-deleted") await git(at.Repository, "update-ref", "-d", at.Pins + "/source");
        else if (change == "target-reset") await git(at.Repository, "reset", "--hard", at.Seed);
        else if (change == "target-advance") await git(at.Repository, "commit", "--allow-empty", "-m", "local only");
        else if (change == "detach") await git(source, "checkout", "--detach");
        else if (change == "switch") await git(source, "checkout", "-b", "new-owner");
        else if (change == "advance") await git(source, "commit", "--allow-empty", "-m", "new owner");
        else
        {
            var file = Path.Combine(source, change switch { "staged" or "unstaged" => "keep.txt", "untracked" => "new.txt", _ => change });
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, "new owner bytes\n");
            if (change == "staged") await git(source, "add", "keep.txt");
        }
    }

    /// <summary>The land stops right after it saved the phase, as when the server dies there.</summary>
    private static async Task InterruptedAsync(Task land)
    {
        var error = await Should.ThrowAsync<Exception>(() => land);
        error.GetType().Name.ShouldBe("InjectedSaveFailure");
    }

    private static async Task<List<string>> LinesAsync<T>(Task<T> land, List<(string Question, object? Answer)> calls,
        string root, string seed, Guid id)
    {
        string result;
        try { result = $"{await land}"; }
        catch (Exception error) { result = $"throws {error.GetType().Name}: {error.Message}"; }
        var names = new LandingGitRecorder.Names(root, new Dictionary<string, string>
            { [seed] = "<seed>", [id.ToString("N")] = "<task>", [id.ToString()] = "<task>" });
        List<string> lines = [];
        foreach (var (question, answer) in calls.ToArray())
        {
            // Counters of the real implementation, not an answer of Git.
            if (question.StartsWith(nameof(ILandingGit.BeginOperationScope), StringComparison.Ordinal)) continue;
            // Asked of each worktree until the wanted one is found, so how often depends on the order of the list (see Comparable).
            if (LandPathWalk().IsMatch(names.Apply(question))) continue;
            lines.Add(Comparable(question, question + " => " + await LandingGitRecorder.AnswerAsync(answer), names));
        }
        lines.Add(names.Apply("RESULT " + result));
        return lines;
    }

    /// <summary>What may differ, each with its reason. Everything else must be equal.</summary>
    private static string Comparable(string question, string line, LandingGitRecorder.Names names)
    {
        // Lists of refs are sorted by random names, so they are compared as sets with one name for all observation pins.
        var refs = question.Contains("\"for-each-ref\"", StringComparison.Ordinal) || question.StartsWith("UpdateRefsAsync", StringComparison.Ordinal);
        if (refs) line = ObservationPin().Replace(line, "-observed/<pin>");
        line = names.Apply(line);
        if (refs) line = Sorted(line, RefEntry());
        // Git lists the main worktree first and the linked ones in the order the disk gives.
        if (question.Contains("RegistrationsAsync", StringComparison.Ordinal) || question.Contains("\"worktree\" \"list\"", StringComparison.Ordinal))
            line = Sorted(line, LinkedWorktree());
        // Git's words for people ("HEAD is now at ..."). The product reads them, and whether Git wrote to standard error, only
        // for commands that read; the commands that change something run owned.
        if (question.StartsWith("RunOwnedAsync", StringComparison.Ordinal) || question.StartsWith("PushOwnedAsync", StringComparison.Ordinal))
            line = WordsForPeople().Replace(line, "");
        // Git picks the name of a worktree's administrative directory itself and adds digits when it is taken.
        line = AdministrativeDirectory().Replace(line, m => m.Value.EndsWith("/source", StringComparison.Ordinal) ? m.Value : "/.git/worktrees/<name>");
        return line;
    }

    /// <summary>The entries of a list in a fixed order, each on the place of another one.</summary>
    private static string Sorted(string line, Regex entry)
    {
        var sorted = new Queue<string>(entry.Matches(line).Select(m => m.Value).Order(StringComparer.Ordinal));
        return entry.Replace(line, _ => sorted.Dequeue());
    }

    [GeneratedRegex("^CanonicalDirectoryAsync\\(\"<root>/trees/land/")]
    private static partial Regex LandPathWalk();
    [GeneratedRegex("-observed/[0-9a-f]{32}")]
    private static partial Regex ObservationPin();
    [GeneratedRegex("refs/antiphon/[^ ,]+,? [^␊)]+")]
    private static partial Regex RefEntry();
    [GeneratedRegex("LandingRegistration\\{Path=\"<root>/(?:trees/|alias)[^}]*\\}|worktree <root>/(?:trees/|alias).*?␀␀")]
    private static partial Regex LinkedWorktree();
    [GeneratedRegex(" (Output=\"[^\"]*\"|WroteStandardError=(True|False))")]
    private static partial Regex WordsForPeople();
    [GeneratedRegex("/\\.git/worktrees/[^/\"]+")]
    private static partial Regex AdministrativeDirectory();
}
