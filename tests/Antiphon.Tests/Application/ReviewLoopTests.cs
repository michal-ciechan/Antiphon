using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Diagnostics;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;

namespace Antiphon.Tests.Application;

/// <summary>
/// The Files review surface, offline: git ∪ transcript file listing with hash-anchored
/// viewed/reviewed marks, and the inline-thread loop — create → dispatch into the agent session
/// (envelope + correlation) → the turn's reply lands back on the thread, exactly the channel
/// bridge pattern.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[Category("Slow")]
public class ReviewLoopTests
{
    // ---------- files listing (needs the git CLI; skips cleanly without it) ----------

    [Test]
    public async Task Files_listing_merges_git_changes_agent_activity_and_review_marks()
    {
        await using var h = await HarnessAsync(withGitRepo: true);

        // Repo state: one committed-then-modified file, one untracked file; the agent (transcript)
        // wrote a third file that is untracked too.
        await File.WriteAllTextAsync(Path.Combine(h.Workspace, "committed.md"), "changed content");
        await File.WriteAllTextAsync(Path.Combine(h.Workspace, "scratch.txt"), "untracked");
        var agentFile = Path.Combine(h.Workspace, "notes", "report.md");
        Directory.CreateDirectory(Path.GetDirectoryName(agentFile)!);
        await File.WriteAllTextAsync(agentFile, "# Report");
        await h.InsertToolCallAsync("Write", agentFile);

        var listing = await h.Files.GetFilesAsync(h.AgentId, since: null, CancellationToken.None);

        listing.ShouldNotBeNull();
        listing!.IsGitRepository.ShouldBeTrue();
        listing.Baseline.Kind.ShouldBe("head");
        var byPath = listing.Files.ToDictionary(f => f.Path);
        byPath["committed.md"].GitStatus.ShouldBe("Modified");
        byPath["scratch.txt"].GitStatus.ShouldBe("Untracked");
        byPath["notes/report.md"].AgentEdits.ShouldBe(1);
        byPath["notes/report.md"].IsMarkdown.ShouldBeTrue();
        byPath["notes/report.md"].ContentHash.ShouldNotBeNull();
    }

    [Test]
    public async Task Viewed_marks_are_hash_anchored_and_go_stale_on_change()
    {
        await using var h = await HarnessAsync(withGitRepo: true);
        var file = Path.Combine(h.Workspace, "committed.md");
        await File.WriteAllTextAsync(file, "v1");

        (await h.Files.MarkAsync(h.AgentId, ["committed.md"], null, FileReviewLevel.Viewed, null, CancellationToken.None))
            .ShouldBe(1);
        var listing = await h.Files.GetFilesAsync(h.AgentId, since: null, CancellationToken.None);
        var dto = listing!.Files.Single(f => f.Path == "committed.md");
        dto.ReviewLevel.ShouldBe("Viewed");
        dto.ReviewStale.ShouldBeFalse();

        // The file changes → the mark survives but reads STALE (unviewed changes again).
        await File.WriteAllTextAsync(file, "v2 — changed after the mark");
        listing = await h.Files.GetFilesAsync(h.AgentId, since: null, CancellationToken.None);
        dto = listing!.Files.Single(f => f.Path == "committed.md");
        dto.ReviewLevel.ShouldBe("Viewed");
        dto.ReviewStale.ShouldBeTrue();
    }

    [Test]
    public async Task Folder_prefix_marking_covers_every_file_under_it()
    {
        await using var h = await HarnessAsync(withGitRepo: true);
        Directory.CreateDirectory(Path.Combine(h.Workspace, "docs"));
        await File.WriteAllTextAsync(Path.Combine(h.Workspace, "docs", "a.md"), "a");
        await File.WriteAllTextAsync(Path.Combine(h.Workspace, "docs", "b.md"), "b");
        await File.WriteAllTextAsync(Path.Combine(h.Workspace, "top.md"), "top");

        var marked = await h.Files.MarkAsync(h.AgentId, null, "docs", FileReviewLevel.Reviewed, null, CancellationToken.None);

        marked.ShouldBe(2, "only files under docs/ — not top.md");
        var listing = await h.Files.GetFilesAsync(h.AgentId, since: null, CancellationToken.None);
        listing!.Files.Single(f => f.Path == "docs/a.md").ReviewLevel.ShouldBe("Reviewed");
        listing.Files.Single(f => f.Path == "docs/b.md").ReviewLevel.ShouldBe("Reviewed");
        listing.Files.Single(f => f.Path == "top.md").ReviewLevel.ShouldBeNull();
    }

    // ---------- section marks (feature 009): hash-anchored, client-derived keys ----------

    [Test]
    public async Task Section_marks_round_trip_and_upsert_on_remark()
    {
        await using var h = await HarnessAsync(withGitRepo: false);

        var marked = await h.Files.MarkSectionsAsync(
            h.AgentId,
            new MarkSectionReviewsRequest("docs/plan.md", [
                new SectionMarkRequest("__intro", "hash-intro-1"),
                new SectionMarkRequest("setup", "hash-setup-1"),
            ]),
            CancellationToken.None);
        marked.ShouldBe(2);

        var stored = await h.Files.GetSectionReviewsAsync(h.AgentId, "docs/plan.md", CancellationToken.None);
        stored.ShouldNotBeNull();
        stored!.Count.ShouldBe(2);
        stored.Single(s => s.Key == "setup").ContentHash.ShouldBe("hash-setup-1");

        // Re-marking the same section replaces the hash — one row per section, not a history.
        await h.Files.MarkSectionsAsync(
            h.AgentId,
            new MarkSectionReviewsRequest("docs/plan.md", [new SectionMarkRequest("setup", "hash-setup-2")]),
            CancellationToken.None);
        stored = await h.Files.GetSectionReviewsAsync(h.AgentId, "docs/plan.md", CancellationToken.None);
        stored!.Count.ShouldBe(2);
        stored.Single(s => s.Key == "setup").ContentHash.ShouldBe("hash-setup-2");
    }

    [Test]
    public async Task Section_marks_clear_with_a_null_hash()
    {
        await using var h = await HarnessAsync(withGitRepo: false);
        await h.Files.MarkSectionsAsync(
            h.AgentId,
            new MarkSectionReviewsRequest("docs/plan.md", [
                new SectionMarkRequest("setup", "h1"),
                new SectionMarkRequest("deploy", "h2"),
            ]),
            CancellationToken.None);

        var cleared = await h.Files.MarkSectionsAsync(
            h.AgentId,
            new MarkSectionReviewsRequest("docs/plan.md", [new SectionMarkRequest("setup", null)]),
            CancellationToken.None);
        cleared.ShouldBe(1);

        var stored = await h.Files.GetSectionReviewsAsync(h.AgentId, "docs/plan.md", CancellationToken.None);
        stored!.Select(s => s.Key).ShouldBe(["deploy"]);
    }

    [Test]
    public async Task Section_marks_are_scoped_per_path_and_normalize_backslashes()
    {
        await using var h = await HarnessAsync(withGitRepo: false);
        // Backslash path in, forward-slash identity stored — the same normal form the files API serves.
        await h.Files.MarkSectionsAsync(
            h.AgentId,
            new MarkSectionReviewsRequest(@"docs\plan.md", [new SectionMarkRequest("setup", "h1")]),
            CancellationToken.None);
        await h.Files.MarkSectionsAsync(
            h.AgentId,
            new MarkSectionReviewsRequest("docs/other.md", [new SectionMarkRequest("setup", "h9")]),
            CancellationToken.None);

        var plan = await h.Files.GetSectionReviewsAsync(h.AgentId, "docs/plan.md", CancellationToken.None);
        plan!.Single().ContentHash.ShouldBe("h1");
        var other = await h.Files.GetSectionReviewsAsync(h.AgentId, "docs/other.md", CancellationToken.None);
        other!.Single().ContentHash.ShouldBe("h9");
    }

    [Test]
    public async Task Section_marks_for_an_unknown_agent_return_not_found_shape()
    {
        await using var h = await HarnessAsync(withGitRepo: false);
        (await h.Files.GetSectionReviewsAsync(Guid.NewGuid(), "docs/plan.md", CancellationToken.None))
            .ShouldBeNull();
        (await h.Files.MarkSectionsAsync(
                Guid.NewGuid(),
                new MarkSectionReviewsRequest("docs/plan.md", [new SectionMarkRequest("setup", "h1")]),
                CancellationToken.None))
            .ShouldBe(0);
    }

    // ---------- baselines: "changes since the last completed work" ----------

    // A self-committing agent leaves the tree clean, so diff-vs-HEAD is empty moments after every
    // commit (live miss 2026-08-03: Torquay Leander's committed raw.md invisible in the files
    // view). The checkpoint baseline diffs against the commit recorded when work was last marked
    // complete, surfacing everything committed since.
    [Test]
    public async Task Checkpoint_baseline_lists_files_committed_after_the_checkpoint()
    {
        await using var h = await HarnessAsync(withGitRepo: true);

        var checkpoint = await h.Checkpoints.CaptureAsync(h.AgentId, "Card CARD-0001 completed", CancellationToken.None);
        checkpoint.ShouldNotBeNull();
        checkpoint!.CommitSha.ShouldNotBeNull("repo workspace must capture HEAD");

        // Work after the sign-off, all committed — tree ends clean.
        await File.WriteAllTextAsync(Path.Combine(h.Workspace, "committed.md"), "changed after checkpoint");
        await File.WriteAllTextAsync(Path.Combine(h.Workspace, "raw.md"), "new doc");
        await TryGitAsync(h.Workspace, "add", ".");
        await TryGitAsync(h.Workspace, "commit", "-m", "post-checkpoint work");

        // Default HEAD baseline: clean tree, nothing to show.
        var headListing = await h.Files.GetFilesAsync(h.AgentId, since: null, CancellationToken.None);
        headListing!.Files.ShouldBeEmpty();

        // Checkpoint baseline: both files surface, and the baseline metadata says why.
        var listing = await h.Files.GetFilesAsync(h.AgentId, since: "checkpoint", CancellationToken.None);
        listing!.Baseline.Kind.ShouldBe("checkpoint");
        listing.Baseline.CommitSha.ShouldBe(checkpoint.CommitSha);
        listing.Baseline.TimestampFallback.ShouldBeFalse();
        var byPath = listing.Files.ToDictionary(f => f.Path);
        byPath["committed.md"].GitStatus.ShouldBe("Modified");
        byPath["raw.md"].GitStatus.ShouldBe("Added");

        // The diff's base side serves the checkpoint-time content, not literal HEAD.
        var baseSide = await h.Files.GetContentAsync(h.AgentId, "committed.md", "head", "checkpoint", CancellationToken.None);
        baseSide!.Text!.TrimEnd().ShouldBe("original content");
        (await h.Files.GetContentAsync(h.AgentId, "raw.md", "head", "checkpoint", CancellationToken.None))!
            .Missing.ShouldBeTrue("raw.md did not exist at the checkpoint");
    }

    /// <summary>
    /// The listing is a UNION of git changes and files the agent touched, and only the git half was
    /// ever scoped to the baseline. So "Complete work" on a clean tree left every file the agent had
    /// EVER edited on screen — the new baseline looked like it had done nothing (live report
    /// 2026-08-09: "files in file view still showing same as before").
    /// </summary>
    [Test]
    public async Task Checkpoint_baseline_drops_agent_edits_made_before_the_sign_off()
    {
        await using var h = await HarnessAsync(withGitRepo: true);

        var checkpoint = await h.Checkpoints.CaptureAsync(h.AgentId, "Manual baseline", CancellationToken.None);
        checkpoint.ShouldNotBeNull();

        // The tree stays clean throughout, so git contributes nothing: whatever the listing shows
        // is the agent-activity half on its own.
        await h.InsertToolCallAsync("Edit", Path.Combine(h.Workspace, "before.md"),
            checkpoint!.CreatedAt.AddMinutes(-5));

        var listing = await h.Files.GetFilesAsync(h.AgentId, since: "checkpoint", CancellationToken.None);
        listing!.Files.ShouldBeEmpty("nothing has changed since the sign-off");

        // ...but work done after it must still surface, or a baseline would hide live edits.
        await h.InsertToolCallAsync("Edit", Path.Combine(h.Workspace, "after.md"),
            checkpoint.CreatedAt.AddMinutes(5));

        var reworked = await h.Files.GetFilesAsync(h.AgentId, since: "checkpoint", CancellationToken.None);
        reworked!.Files.Select(f => f.Path).ShouldBe(["after.md"]);

        // A HEAD baseline has no sign-off instant, so it keeps showing the agent's whole history.
        var headListing = await h.Files.GetFilesAsync(h.AgentId, since: "head", CancellationToken.None);
        headListing!.Files.Select(f => f.Path).OrderBy(p => p).ShouldBe(["after.md", "before.md"]);
    }

    /// <summary>
    /// Same defect as above, reached through the baseline picker instead of the sign-off button:
    /// selecting a historic commit had no instant attached, so the agent half of the union went
    /// unfiltered and the listing still showed the whole session.
    /// </summary>
    [Test]
    public async Task Commit_baseline_drops_agent_edits_from_before_that_commit()
    {
        await using var h = await HarnessAsync(withGitRepo: true);

        var commits = await h.Files.GetCommitsAsync(h.AgentId, 10, CancellationToken.None);
        var seed = commits!.Commits[^1];

        // The seed commit is backdated 2h, so these straddle it without racing the clock.
        await h.InsertToolCallAsync("Edit", Path.Combine(h.Workspace, "before.md"),
            h.SeedCommitAt.AddMinutes(-30));
        await h.InsertToolCallAsync("Edit", Path.Combine(h.Workspace, "after.md"),
            h.SeedCommitAt.AddMinutes(30));

        var listing = await h.Files.GetFilesAsync(h.AgentId, since: seed.Sha, CancellationToken.None);
        listing!.Baseline.Kind.ShouldBe("commit");
        listing.Files.Select(f => f.Path).ShouldBe(["after.md"]);

        // The cut is the commit's own date, so it must not leak out as a checkpoint timestamp —
        // the caption renders that field only for checkpoints and would be lying here.
        listing.Baseline.CheckpointAt.ShouldBeNull();
    }

    // History rewritten (or no sha captured) → the checkpoint resolves by TIMESTAMP: the newest
    // commit at or before the checkpoint time becomes the diff base.
    [Test]
    public async Task Checkpoint_without_a_commit_in_history_falls_back_to_its_timestamp()
    {
        await using var h = await HarnessAsync(withGitRepo: true);

        // Second commit dated well after the (backdated) checkpoint we insert below.
        await File.WriteAllTextAsync(Path.Combine(h.Workspace, "later.md"), "second commit");
        await TryGitAsync(h.Workspace, "add", ".");
        await TryGitAsync(h.Workspace, "commit", "-m", "second");

        // A checkpoint with NO sha, timestamped before the second commit: only the seed commit
        // qualifies as "at or before", so the listing must show the second commit's changes.
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions()))
        {
            db.AgentReviewCheckpoints.Add(new AgentReviewCheckpoint
            {
                Id = Guid.NewGuid(), AgentId = h.AgentId, CommitSha = null,
                Reason = "Fallback test", CreatedAt = h.SeedCommitAt.AddSeconds(30),
            });
            await db.SaveChangesAsync();
        }

        var listing = await h.Files.GetFilesAsync(h.AgentId, since: "checkpoint", CancellationToken.None);
        listing!.Baseline.Kind.ShouldBe("checkpoint");
        listing.Baseline.TimestampFallback.ShouldBeTrue();
        listing.Files.Single(f => f.Path == "later.md").GitStatus.ShouldBe("Added");
    }

    // "That historic commit is where I last signed off" — a manual checkpoint at an explicit
    // commit (short sha accepted) baselines there, not at HEAD; garbage refs are rejected.
    [Test]
    public async Task Manual_checkpoint_at_a_historic_commit_baselines_there()
    {
        await using var h = await HarnessAsync(withGitRepo: true);

        await File.WriteAllTextAsync(Path.Combine(h.Workspace, "after.md"), "post-baseline work");
        await TryGitAsync(h.Workspace, "add", ".");
        await TryGitAsync(h.Workspace, "commit", "-m", "after");

        var commits = await h.Files.GetCommitsAsync(h.AgentId, 10, CancellationToken.None);
        var seed = commits!.Commits[^1];

        (await h.Checkpoints.CaptureAsync(h.AgentId, "bogus", "not-a-commit", CancellationToken.None))
            .ShouldBeNull("an unresolvable commit must be rejected, not silently baselined at HEAD");

        var checkpoint = await h.Checkpoints.CaptureAsync(
            h.AgentId, "Signed off at seed", seed.ShortSha, CancellationToken.None);
        checkpoint!.CommitSha.ShouldBe(seed.Sha, "short shas resolve to the full commit");

        var listing = await h.Files.GetFilesAsync(h.AgentId, since: "checkpoint", CancellationToken.None);
        listing!.Baseline.Kind.ShouldBe("checkpoint");
        listing.Baseline.CommitSha.ShouldBe(seed.Sha);
        listing.Files.Single(f => f.Path == "after.md").GitStatus.ShouldBe("Added");
    }

    [Test]
    public async Task Explicit_commit_baseline_and_full_tree_listing_work()
    {
        await using var h = await HarnessAsync(withGitRepo: true);

        await File.WriteAllTextAsync(Path.Combine(h.Workspace, "extra.md"), "x");
        await TryGitAsync(h.Workspace, "add", ".");
        await TryGitAsync(h.Workspace, "commit", "-m", "extra");

        var commits = await h.Files.GetCommitsAsync(h.AgentId, 10, CancellationToken.None);
        commits!.Commits.Count.ShouldBe(2);
        var seed = commits.Commits[^1];

        // Diff against the explicitly selected seed commit.
        var listing = await h.Files.GetFilesAsync(h.AgentId, since: seed.Sha, CancellationToken.None);
        listing!.Baseline.Kind.ShouldBe("commit");
        listing.Files.Single(f => f.Path == "extra.md").GitStatus.ShouldBe("Added");

        // The all-files tree lists clean committed files the change listing never would.
        var tree = await h.Files.GetTreeAsync(h.AgentId, CancellationToken.None);
        tree!.Paths.ShouldContain("committed.md");
        tree.Paths.ShouldContain("extra.md");
        tree.Truncated.ShouldBeFalse();
    }

    // Live miss 2026-07-29 (Family agent, workspace agents/family INSIDE the ClaudeBot repo):
    // git reports paths relative to the REPO ROOT, so "sites/x.md" resolved against the workspace
    // to a nonexistent file and every viewer rendered empty. Workspace-subdir repos must
    // re-relativize paths and serve content correctly.
    [Test]
    public async Task A_workspace_that_is_a_subdirectory_of_the_repo_lists_and_serves_files_correctly()
    {
        await using var h = await HarnessAsync(withGitRepo: false);

        // Build a repo ABOVE the workspace: repoRoot/{shared.md, ws/inside.md}; workspace = repoRoot/ws.
        var repoRoot = Path.Combine(Path.GetTempPath(), $"antiphon-subdir-{Guid.NewGuid():N}");
        var wsDir = Path.Combine(repoRoot, "ws");
        Directory.CreateDirectory(wsDir);
        try
        {
            if (!await TryGitAsync(repoRoot, "init"))
                throw new SkipTestException("git CLI not available");
            await TryGitAsync(repoRoot, "config", "user.email", "t@antiphon.local");
            await TryGitAsync(repoRoot, "config", "user.name", "T");
            await File.WriteAllTextAsync(Path.Combine(wsDir, "inside.md"), "committed inside");
            await File.WriteAllTextAsync(Path.Combine(repoRoot, "shared.md"), "committed shared");
            await TryGitAsync(repoRoot, "add", ".");
            await TryGitAsync(repoRoot, "commit", "-m", "seed");
            await File.WriteAllTextAsync(Path.Combine(wsDir, "inside.md"), "changed inside");
            await File.WriteAllTextAsync(Path.Combine(repoRoot, "shared.md"), "changed shared");

            await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions()))
            {
                var agent = await db.Agents.FirstAsync(a => a.Id == h.AgentId);
                agent.WorkingDirectory = wsDir;
                await db.SaveChangesAsync();
            }

            var listing = await h.Files.GetFilesAsync(h.AgentId, since: null, CancellationToken.None);
            listing.ShouldNotBeNull();

            // The workspace file: WORKSPACE-relative path, real content served, HEAD readable.
            var inside = listing!.Files.Single(f => f.Path == "inside.md");
            inside.GitStatus.ShouldBe("Modified");
            inside.External.ShouldBeFalse();
            var work = await h.Files.GetContentAsync(h.AgentId, "inside.md", "work", null, CancellationToken.None);
            work!.Text.ShouldBe("changed inside", "the viewer rendered empty before the fix");
            var head = await h.Files.GetContentAsync(h.AgentId, "inside.md", "head", null, CancellationToken.None);
            head!.Text.ShouldNotBeNull();
            head.Text!.TrimEnd().ShouldBe("committed inside");

            // The repo change OUTSIDE the workspace: listed as external with an absolute path,
            // and its content is servable.
            var shared = listing.Files.Single(f => f.Path.EndsWith("/shared.md", StringComparison.Ordinal));
            shared.External.ShouldBeTrue();
            var sharedContent = await h.Files.GetContentAsync(h.AgentId, shared.Path, "work", null, CancellationToken.None);
            sharedContent!.Text.ShouldBe("changed shared");
        }
        finally
        {
            try { ReadOnlyDirectory.Delete(repoRoot); } catch { /* best effort */ }
        }
    }

    // ---------- the thread loop ----------

    [Test]
    public async Task Dispatched_thread_delivers_an_enveloped_prompt_and_captures_the_agents_reply()
    {
        await using var h = await HarnessAsync(withGitRepo: false);

        var thread = await h.CreateThreadAsync(new CreateReviewThreadRequest(
            "notes/report.md", 12, "the questionable line", "Is this number right?", Dispatch: true),
            CancellationToken.None);
        thread.ShouldNotBeNull();
        thread!.Status.ShouldBe("AwaitingAgent");

        // Idle session → the queue types the Claude channel pointer. The envelope stays in the inbox file.
        var prompt = h.Adapter.SubmittedBodies.ShouldHaveSingleItem();
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions()))
        {
            var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.ReviewThreadId == thread.Id);
            prompt.ShouldBe(TypedBodySpill.ClaudeChannelReference(row.Id));
            var held = File.ReadAllText(TypedBodySpill.InboxAbsolutePath(h.Workspace, row.Id.ToString("D")));
            held.ShouldContain($"[Review #{thread.Id:N}"[..17]);
            held.ShouldContain("notes/report.md:12");
            held.ShouldContain("> the questionable line");
            held.ShouldContain("Is this number right?");
        }

        // The agent's turn completes; its reply must land on THIS thread.
        await h.InsertTurnAsync(prompt, "Checked — the number is correct, source linked in the doc.");
        await h.Replies.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        var after = (await h.Threads.GetThreadsAsync(h.AgentId, null, CancellationToken.None)).Single();
        after.Status.ShouldBe("AwaitingHuman");
        after.Comments.Count.ShouldBe(2);
        after.Comments[^1].Author.ShouldBe("Agent");
        after.Comments[^1].Body.ShouldContain("the number is correct");
    }

    [Test]
    public async Task Two_dispatched_threads_route_their_replies_independently()
    {
        await using var h = await HarnessAsync(withGitRepo: false);

        var a = await h.CreateThreadAsync(new CreateReviewThreadRequest(
            "a.md", 1, null, "Question A", Dispatch: true), CancellationToken.None);
        // First dispatch is delivered immediately (idle); the second queues behind the now-working
        // session — deliver its turn first, then flush.
        var promptA = h.Adapter.SubmittedBodies.ShouldHaveSingleItem();
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions()))
        {
            var rowA = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.ReviewThreadId == a!.Id);
            promptA.ShouldBe(TypedBodySpill.ClaudeChannelReference(rowA.Id));
            File.ReadAllText(TypedBodySpill.InboxAbsolutePath(h.Workspace, rowA.Id.ToString("D")))
                .ShouldContain("Question A");
        }

        await h.InsertTurnAsync(promptA, "Answer A");
        await h.Replies.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        var b = await h.CreateThreadAsync(new CreateReviewThreadRequest(
            "b.md", 2, null, "Question B", Dispatch: true), CancellationToken.None);
        var promptB = h.Adapter.SubmittedBodies.Skip(1).Single();
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions()))
        {
            var rowB = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.ReviewThreadId == b!.Id);
            promptB.ShouldBe(TypedBodySpill.ClaudeChannelReference(rowB.Id));
            File.ReadAllText(TypedBodySpill.InboxAbsolutePath(h.Workspace, rowB.Id.ToString("D")))
                .ShouldContain("Question B");
        }

        await h.InsertTurnAsync(promptB, "Answer B");
        await h.Replies.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        var threads = await h.Threads.GetThreadsAsync(h.AgentId, null, CancellationToken.None);
        var threadA = threads.Single(t => t.Id == a!.Id);
        var threadB = threads.Single(t => t.Id == b!.Id);
        threadA.Comments[^1].Body.ShouldBe("Answer A");
        threadB.Comments[^1].Body.ShouldBe("Answer B");
        threadB.Comments[^1].Body.ShouldNotContain("Answer A");
    }

    [Test]
    public async Task A_turn_the_review_loop_did_not_start_matches_no_thread()
    {
        await using var h = await HarnessAsync(withGitRepo: false);

        var thread = await h.CreateThreadAsync(new CreateReviewThreadRequest(
            "a.md", 1, null, "Pending question", Dispatch: true), CancellationToken.None);
        h.Adapter.SubmittedBodies.ShouldHaveSingleItem();

        // A human types an unrelated prompt into the terminal; its turn must not consume the thread.
        await h.InsertTurnAsync("run the tests please", "All green.");
        await h.Replies.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        var after = (await h.Threads.GetThreadsAsync(h.AgentId, null, CancellationToken.None)).Single();
        after.Status.ShouldBe("AwaitingAgent", "the unrelated turn must leave the correlation pending");
        after.Comments.Count.ShouldBe(1);
        h.Replies.PendingCount(h.SessionId).ShouldBe(1);
    }

    [Test]
    public async Task NO_REPLY_acknowledges_without_adding_a_comment()
    {
        await using var h = await HarnessAsync(withGitRepo: false);

        await h.CreateThreadAsync(new CreateReviewThreadRequest(
            "a.md", 1, null, "FYI only", Dispatch: true), CancellationToken.None);
        var prompt = h.Adapter.SubmittedBodies.ShouldHaveSingleItem();

        await h.InsertTurnAsync(prompt, "NO_REPLY");
        await h.Replies.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        var after = (await h.Threads.GetThreadsAsync(h.AgentId, null, CancellationToken.None)).Single();
        after.Status.ShouldBe("AwaitingHuman");
        after.Comments.Count.ShouldBe(1, "NO_REPLY consumes the correlation without commenting");
    }

    // ---------- harness ----------

    private sealed class Harness : IAsyncDisposable
    {
        public required ServiceProvider Provider { get; init; }
        public required AgentFilesService Files { get; init; }
        public required AgentReviewCheckpointService Checkpoints { get; init; }
        /// <summary>Committer timestamp of the seed commit (backdated 2h so tests can straddle it).</summary>
        public required DateTime SeedCommitAt { get; init; }
        public required ReviewThreadService Threads { get; init; }
        public required ReviewReplyDispatcher Replies { get; init; }
        public required FakeAgentProtocolAdapter Adapter { get; init; }
        public required Guid AgentId { get; init; }
        public required Guid SessionId { get; init; }
        public required string Workspace { get; init; }

        public async Task<ReviewThreadDto?> CreateThreadAsync(CreateReviewThreadRequest request, CancellationToken ct)
        {
            var thread = await Threads.CreateAsync(AgentId, request, ct);
            // Dispatch commits a durable queue action; this offline harness has no hosted worker.
            await Provider.GetRequiredService<SessionRuntimeActionCoordinator>().DrainPageAsync(SessionId, ct);
            return thread;
        }

        /// <param name="at">Explicit call time — baseline tests need to straddle a checkpoint.</param>
        public async Task InsertToolCallAsync(string toolName, string filePath, DateTime? at = null)
        {
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            var baseSeq = (await db.TranscriptEntries
                .Where(t => t.AgentSessionId == SessionId)
                .MaxAsync(t => (long?)t.Sequence)) ?? 0;
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = SessionId, Sequence = baseSeq + 1,
                Kind = TranscriptKinds.ToolCall, ToolName = toolName,
                ToolInput = System.Text.Json.JsonSerializer.Serialize(new { file_path = filePath }),
                CreatedAt = at ?? DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        public async Task InsertTurnAsync(string prompt, string response)
        {
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            var baseSeq = (await db.TranscriptEntries
                .Where(t => t.AgentSessionId == SessionId)
                .MaxAsync(t => (long?)t.Sequence)) ?? 0;
            var now = DateTime.UtcNow;
            db.TranscriptEntries.AddRange(
                new TranscriptEntry
                {
                    Id = Guid.NewGuid(), AgentSessionId = SessionId, Sequence = baseSeq + 1,
                    Kind = TranscriptKinds.UserPrompt, Text = prompt, CreatedAt = now,
                },
                new TranscriptEntry
                {
                    Id = Guid.NewGuid(), AgentSessionId = SessionId, Sequence = baseSeq + 2,
                    Kind = TranscriptKinds.AssistantText, Text = response, CreatedAt = now,
                },
                new TranscriptEntry
                {
                    Id = Guid.NewGuid(), AgentSessionId = SessionId, Sequence = baseSeq + 3,
                    Kind = TranscriptKinds.TurnEnd, StopReason = "end_turn", CreatedAt = now,
                });
            await db.SaveChangesAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions()))
            {
                await db.ReviewThreads.Where(t => t.AgentId == AgentId).ExecuteDeleteAsync();
                await db.FileReviewStates.Where(f => f.AgentId == AgentId).ExecuteDeleteAsync();
                await db.FileSectionReviews.Where(s => s.AgentId == AgentId).ExecuteDeleteAsync();
                await db.AgentReviewCheckpoints.Where(c => c.AgentId == AgentId).ExecuteDeleteAsync();
                await db.SessionQueuedMessages.Where(m => m.AgentSessionId == SessionId).ExecuteDeleteAsync();
                await db.SessionRuntimeActions.Where(a => a.AgentSessionId == SessionId).ExecuteDeleteAsync();
                await db.TranscriptEntries.Where(t => t.AgentSessionId == SessionId).ExecuteDeleteAsync();
                await db.AgentSessions.Where(s => s.Id == SessionId).ExecuteDeleteAsync();
                await db.Agents.Where(a => a.Id == AgentId).ExecuteDeleteAsync();
            }
            await Provider.DisposeAsync();
            try { ReadOnlyDirectory.Delete(Workspace); } catch { /* best effort */ }
        }
    }

    private static async Task<Harness> HarnessAsync(bool withGitRepo)
    {
        var workspace = Path.Combine(Path.GetTempPath(), $"antiphon-review-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        // Backdated so later commits/checkpoints are unambiguously AFTER it (git timestamps are
        // second-granular — same-second commits would make the timestamp-fallback tests flaky).
        var seedCommitAt = DateTime.UtcNow.AddHours(-2);
        if (withGitRepo)
        {
            if (!await TryGitAsync(workspace, "init"))
                throw new SkipTestException("git CLI not available");
            await TryGitAsync(workspace, "config", "user.email", "test@antiphon.local");
            await TryGitAsync(workspace, "config", "user.name", "Antiphon Tests");
            await File.WriteAllTextAsync(Path.Combine(workspace, "committed.md"), "original content");
            await TryGitAsync(workspace, "add", ".");
            var seedDate = seedCommitAt.ToString("yyyy-MM-ddTHH:mm:ssZ");
            await TryGitAsync(workspace, ["commit", "-m", "seed"], seedDate);
        }

        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options =>
            options.UseNpgsql(TestDbFixture.ConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                npgsql.SetPostgresVersion(16, 0);
            }));
        var eventBus = new MockEventBus();
        services.AddSingleton(eventBus);
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IOptions<AgentSessionSettings>>(Options.Create(new AgentSessionSettings()));
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionRuntimeActionStore, SessionRuntimeActionStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddSingleton<SessionRuntimeActionCoordinator>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.AddGitWorkspaceService();
        services.AddScoped<AgentReviewCheckpointService>();
        services.TryAddScoped<IAgentReviewCheckpointStore, AgentReviewCheckpointStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<AgentFilesService>();
        services.TryAddScoped<IAgentFilesStore, AgentFilesStore>();
        services.AddScoped<IReviewReplyStore, ReviewReplyStore>();
        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<ISetBasedWriter, EfSetBasedWriter>();
        services.AddSingleton<ReviewReplyDispatcher>();
        services.AddScoped<IReviewThreadStore, ReviewThreadStore>();
        services.AddScoped<ReviewThreadService>();
        services.AddLogging();
        var provider = services.BuildServiceProvider();

        var agentId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Agents.Add(new Agent
            {
                Id = agentId,
                Name = $"ReviewTestAgent-{agentId:N}"[..30],
                Slug = $"review-test-{agentId:N}"[..20],
                WorkingDirectory = workspace,
                Status = AgentStatus.Running,
                PersistentSessionId = sessionId.ToString("D"),
                CreatedAt = now,
                UpdatedAt = now,
            });
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId, CardId = null, DefinitionName = "fake", AgentKind = AgentKind.ClaudeCode,
                Status = SessionStatus.Running, Cwd = workspace, Cols = 120, Rows = 30,
                CreatedAt = now, StartedAt = now, LastSeenAt = now,
            });
            await db.SaveChangesAsync();
        }

        var runtime = provider.GetRequiredService<AgentSessionRuntime>();
        var adapter = new FakeAgentProtocolAdapter();
        await adapter.EnableClaudeDialogObservationAsync(TestDbFixture.ConnectionString, sessionId);
        runtime.Register(sessionId, adapter);

        var scope2 = provider.CreateScope();
        return new Harness
        {
            Provider = provider,
            Files = scope2.ServiceProvider.GetRequiredService<AgentFilesService>(),
            Checkpoints = scope2.ServiceProvider.GetRequiredService<AgentReviewCheckpointService>(),
            SeedCommitAt = seedCommitAt,
            Threads = scope2.ServiceProvider.GetRequiredService<ReviewThreadService>(),
            Replies = provider.GetRequiredService<ReviewReplyDispatcher>(),
            Adapter = adapter,
            AgentId = agentId,
            SessionId = sessionId,
            Workspace = workspace,
        };
    }

    private static async Task<bool> TryGitAsync(string dir, params string[] args)
        => await TryGitAsync(dir, args, commitDateUtc: null);

    private static async Task<bool> TryGitAsync(string dir, string[] args, string? commitDateUtc)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git", WorkingDirectory = dir,
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            };
            if (commitDateUtc is not null)
            {
                // Committer date drives rev-list --before; author date kept in step for sanity.
                psi.Environment["GIT_COMMITTER_DATE"] = commitDateUtc;
                psi.Environment["GIT_AUTHOR_DATE"] = commitDateUtc;
            }
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return false;
            await p.WaitForExitAsync();
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}