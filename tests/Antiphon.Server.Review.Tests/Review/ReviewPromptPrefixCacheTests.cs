using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #162: the one-shot CLI reviewers of one iteration share a byte-identical prompt prefix (the CLI's system prompt with its
/// working directory, the brief, the pack's shared prefix); the prefix warm-up starts the others after the first one's first output,
/// and each call records its cache read, write and uncached input. GitHub #162 follow-up: the provider's prompt cache matches at
/// cache breakpoints (block ends) only, and the CLI sends its stdin prompt as one user block, so Claude Code gets the shared prefix as
/// appended system text (its own cached block) and only the group's part on stdin; every call carries the cache affinity key, and its
/// usage records the first turn's cache read and write and the prefix hit. The CLI is a fake whose provider caches by block: no
/// process starts and no model is called.
/// </summary>
[Category("Unit")]
public class ReviewPromptPrefixCacheTests
{
    private const string Findings = "@abf 1 review-findings/1.0\n=== checks\nSEED-0001 pass\n=== end\n";
    private static readonly Guid RunId = Guid.Parse("0b8c4b8e-4c38-4d0e-9a51-6f1f7c2e9d10");

    /// <summary>The pack's shared prefix (ReviewSelectionSteps): the same bytes for every reviewer group of the iteration.</summary>
    private static readonly string SharedPack = "## Pull request\nLease fix\n\n## Diff\n"
        + string.Join("\n", Enumerable.Range(0, 300).Select(i => $"+ shared diff line {i}")) + "\n\n";

    [Test]
    public async Task C2602_default_wait()
    {
        var clock = new FakeTimeProvider();
        var log = new WarmupLog();
        var warmups = new ReviewPrefixWarmups(null, clock, log);
        var lead = warmups.Join("default").Lead!;
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var one = warmups.FollowAsync(Group("style", "SEED-0002"), warmups.Join("default").Follow!, first.Token);
        var two = warmups.FollowAsync(Group("design", "SEED-0003"), warmups.Join("default").Follow!, second.Token);

        clock.Advance(TimeSpan.FromSeconds(20));
        clock.Advance(TimeSpan.FromMilliseconds(11_900));
        clock.Advance(TimeSpan.FromMilliseconds(88_099));
        first.Cancel();
        var outcome = "timed out";
        try { await one; }
        catch (OperationCanceledException) when (one.IsCanceled) { outcome = "cancelled"; }
        var beforeDeadline = (log.Entries.Length, lead.Opened.IsCompleted);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        second.Cancel(); // At exactly 120 s the timer must already have won.
        await two;

        (new ReviewReviewerSettings().PrefixWarmupMaxWaitSeconds, outcome).ShouldBe((120, "cancelled"));
        beforeDeadline.ShouldBe((0, false));
        var timeout = log.Entries.ShouldHaveSingleItem();
        timeout.CheckWait("timeout", 120, 120);
        timeout.Fields["PrefixChars"].ShouldBeNull();
        timeout.Fields["EstimatedPrefixTokens"].ShouldBeNull();
        lead.Opened.IsCompleted.ShouldBeFalse();
    }

    [Test]
    public async Task C2602_cli_first_output()
    {
        var clock = new FakeTimeProvider();
        var log = new WarmupLog();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cli = new PromptCachingCli { HoldFirst = release.Task, AfterFirstOutput = () => clock.Advance(TimeSpan.FromSeconds(1)) };
        var root = NewRoot();
        var runner = Runner(cli, root, new ReviewReviewerSettings { PrefixWarmupMaxWaitSeconds = 0 }, clock, log);
        try
        {
            var security = WarmupLog.Mark(Group("security", "SEED-0001"));
            var style = WarmupLog.Mark(Group("style", "SEED-0002")) with { PackSpans = null };
            var first = await runner.RunAsync(security, CancellationToken.None);
            await cli.Initialized.Task.WaitAsync(TimeSpan.FromSeconds(10));
            log.Leads.Length.ShouldBe(0, "CLI init is not output");

            clock.Advance(TimeSpan.FromSeconds(7));
            await RunToEndAsync(runner, style);
            var whileHeld = log.Entries;
            clock.Advance(TimeSpan.FromMilliseconds(24_900));
            release.SetResult();
            await UsageAsync(runner, security, first.Handle!);

            log.Leads.Length.ShouldBe(1, "one lead sample even after the follower timed out");
            var lead = log.Leads.Single();
            var call = cli.Calls[0];
            var key = $"{RunId:N}/2/{call.Request.Profile ?? "claude-code"}/{call.Request.Model}";
            var chars = call.Appended!.Length;
            call.Appended.Contains(WarmupLog.Marker).ShouldBeTrue();
            cli.Calls[1].Appended!.Length.ShouldBeLessThan(chars);
            lead.CheckPrefix(RunId, "security", "lead", key, chars);
            lead.Fields["LeadFirstOutputSeconds"].ShouldBe(31.9);
            var timeout = whileHeld.ShouldHaveSingleItem();
            timeout.CheckPrefix(RunId, "style", "follower", key, chars);
            timeout.CheckWait("timeout", 0, 0);
            timeout.Text.Contains("Review:Reviewers:PrefixWarmupMaxWaitSeconds").ShouldBeTrue();
            log.Entries.Length.ShouldBe(2);
            const string header = ReviewReviewerSettings.DefaultCacheAffinityHeader;
            foreach (var entry in log.Entries)
                entry.CheckMetadataOnly(header, call.Request.CustomHeaders![header], cli.Calls[1].Request.CustomHeaders![header]);
        }
        finally
        {
            release.TrySetResult();
            await runner.DisposeAsync();
            Delete(root);
        }
    }

    [Test]
    public async Task C2602_silent_end()
    {
        var clock = new FakeTimeProvider();
        var log = new WarmupLog();
        var settings = new ReviewReviewerSettings { PrefixWarmupMaxWaitSeconds = 20 };
        var warmups = new ReviewPrefixWarmups(Options.Create(settings), clock, log);
        var style = Group("style", "SEED-0002");
        var silent = warmups.Join("silent").Lead!;
        clock.Advance(TimeSpan.FromSeconds(2));
        var waiting = warmups.FollowAsync(style, warmups.Join("silent").Follow!, CancellationToken.None);
        settings.PrefixWarmupMaxWaitSeconds = 0;
        clock.Advance(TimeSpan.FromSeconds(5));
        silent.End();
        silent.Opened.IsCompleted.ShouldBeTrue();
        await waiting;
        var ended = log.Entries.ShouldHaveSingleItem();
        ended.Text.Contains("first output").ShouldBeFalse("a silent end is not first output");
        ended.CheckWait("end without output", 5, 20);
        await warmups.FollowAsync(style, warmups.Join("silent").Follow!, CancellationToken.None);
        log.Entries.Length.ShouldBe(1);
        log.Leads.Length.ShouldBe(0);

        settings.PrefixWarmupMaxWaitSeconds = 20;
        var active = warmups.Join("active").Lead!;
        clock.Advance(TimeSpan.FromSeconds(2));
        waiting = warmups.FollowAsync(style, warmups.Join("active").Follow!, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(5));
        active.FirstOutput(Group("security", "SEED-0001"));
        active.Opened.IsCompleted.ShouldBeTrue();
        await waiting;
        var followed = log.Entries.Single(e => e.Fields["WarmupKey"] is "active" && e.Fields["WarmupRole"] is "follower");
        followed.CheckWait("first output", 5, 20);
        followed.Fields["LeadFirstOutputSeconds"].ShouldBe(7d);
    }

    [Test]
    public async Task C2603_cli_shard_cache()
    {
        static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        static string Patch(string path, string addition) =>
            $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1 +1 @@\n-Old();\n+{addition}();\n";

        var sections = ReviewDiffAnchors.Sections(Patch("src/A.cs", "Alpha") + Patch("src/B.cs", "Bravo"));
        var diff = ReviewPackDiff.Build(["src/A.cs", "src/B.cs"], sections, budget: 32);
        diff.Files.Select(f => f.State).ShouldBe([ReviewPackDiffState.Headers, ReviewPackDiffState.Headers]);
        ReviewGroup[] groups =
        [
            new("security", ["SEED-0001"], false, "deep", 100),
            new("style", ["SEED-0002"], false, "deep", 100),
            new("design", ["SEED-0003"], false, "deep", 100),
        ];
        var shards = ReviewPackShards.Assign(diff, [(groups[0].Key, null), (groups[1].Key, null), (groups[2].Key, null)], 1_000);
        shards.Count.ShouldBe(2);
        shards.Values.Select(s => s.Paths.Single()).Order().ShouldBe(["src/A.cs", "src/B.cs"]);

        var prefix = "## Diff\r\n";
        var sharedSpans = new List<ReviewPromptSpan>();
        foreach (var part in diff.Parts)
        {
            sharedSpans.Add(new("diff", prefix.Length, part.Text.Length));
            prefix += part.Text;
        }
        sharedSpans.Count.ShouldBe(2);

        var checks = new Dictionary<string, ReviewCheck>();
        var references = new List<PackRef>();
        var requests = new List<ReviewAgentRequest>();
        // The group without a shard primes the cache for both owners.
        foreach (var group in groups.OrderBy(g => shards.ContainsKey(g.Key)))
        {
            var (content, reference) = await ReviewSelectionSteps.ComposePackAsync(null!, group, checks, prefix, sharedSpans,
                "policy", null, 4_000, CancellationToken.None, diff, shards: shards);
            var section = shards.TryGetValue(group.Key, out var shard) ? ReviewPackShards.Section(shard, diff) : "";
            var expected = prefix + section + ReviewSelectionSteps.Suffix(group, checks, diff, shards: shards) + "policy";
            content.ShouldBe(expected);
            reference.Hash.ShouldBe(Hash(expected));
            reference.Tokens.ShouldBe(expected.Length / 4);
            references.Add(reference);
            requests.Add(Group(group.Key, group.CheckIds.Single()) with { Pack = content, PackHash = reference.Hash, PackSpans = null });
        }

        var node = new ReviewNodeExecution { OutputJson = ReviewWalk.ToJson(new PacksOutput(Hash(prefix), references, 0, 0)) };
        var stored = ReviewWalk.Output<PacksOutput>(node).ShouldNotBeNull().Packs;
        var root = NewRoot();
        var cli = new PromptCachingCli();
        var runner = Runner(cli, root, new ReviewReviewerSettings { PrefixWarmup = "off" });
        try
        {
            var usage = new List<ReviewAgentUsage>();
            for (var i = 0; i < requests.Count; i++)
            {
                var request = requests[i];
                var pack = stored.Single(p => p.Group == request.GroupKey && p.Hash == request.PackHash);
                requests[i] = request with { PackSpans = pack.Spans };
                usage.Add(await RunToEndAsync(runner, requests[i]));
            }

            var calls = cli.Calls;
            calls.Count.ShouldBe(3);
            calls.ShouldAllBe(c => c.SystemTokens > 0);
            (usage[1].PrefixCache!.FirstTurnCacheRead, usage[2].PrefixCache!.FirstTurnCacheRead)
                .ShouldBe((calls[1].SystemTokens, calls[2].SystemTokens), "both shard owners read the shared system block");

            var briefs = requests.Select(r => DelegationReviewAgentRunner.FormatBrief(r, new ReviewAgentSettings(),
                inlineLimit: int.MaxValue, hasCheckout: false)).ToArray();
            var common = briefs[0].Text[..briefs[0].PackStart!.Value] + prefix.ReplaceLineEndings("\n");
            var key = "pack-" + Hash(common)[..16];
            var tokens = (common.Length + 3L) / 4;
            for (var i = 0; i < requests.Count; i++)
            {
                var request = requests[i];
                var call = calls[i];
                call.Appended.ShouldBe(common);
                var stdin = call.Request.Prompt;
                (call.Appended + stdin).ShouldBe(briefs[i].Text);
                call.Request.CustomHeaders.ShouldNotBeNull()["x-session-affinity"].ShouldBe(key);
                foreach (var owner in shards.Values)
                {
                    var whole = sections[owner.Paths.Single()].ReplaceLineEndings("\n");
                    common.ShouldNotContain(whole);
                    (stdin.Split(whole, StringSplitOptions.None).Length - 1).ShouldBe(owner.GroupKey == request.GroupKey ? 1 : 0);
                }
                stdin.ShouldContain($"# Reviewer group: {request.GroupKey}");
                stdin.ShouldContain($"You are reviewer group {request.GroupKey}");
                stdin.ShouldContain($"\n{request.AssignedChecks.Single()}\n");

                var read = i == 0 ? 0 : call.SystemTokens;
                var write = i == 0 ? call.SystemTokens + call.UserTokens : call.UserTokens;
                var turn = usage[i].PrefixCache.ShouldNotBeNull();
                (turn.FirstTurnCacheRead, turn.FirstTurnCacheWrite, turn.FirstTurnUncached).ShouldBe((read, write, 0L));
                usage[i].CacheReadTokens.ShouldBe(read);
                usage[i].CacheWriteTokens.ShouldBe(write);
                usage[i].UncachedInputTokens.ShouldBe(0);
                if (i > 0)
                    turn.PrefixTokens.ShouldBe(tokens);
                turn.PrefixHitTokens.ShouldBe(i == 0 ? 0 : tokens);
            }

            foreach (var pack in stored)
            {
                var spans = pack.Spans.ShouldNotBeNull();
                spans.Count(s => s.Source == "group-start").ShouldBe(1, pack.Group);
                spans.Take(2).ShouldBe(sharedSpans);
                spans[2].ShouldBe(new ReviewPromptSpan("group-start", prefix.Length, 0));
            }
        }
        finally
        {
            await runner.DisposeAsync();
            Delete(root);
        }
    }

    [Test]
    public async Task Two_reviewers_of_one_iteration_run_one_after_the_other_read_the_shared_prefix_from_the_provider_cache()
    {
        var root = NewRoot();
        var cli = new PromptCachingCli();
        // CacheAffinity is left at its default (pack since 2026-12-08).
        using var runner = Runner(cli, root, new ReviewReviewerSettings { PrefixWarmup = "off" });
        try
        {
            var security = await RunToEndAsync(runner, Group("security", "SEED-0001"));
            var style = await RunToEndAsync(runner, Group("style", "SEED-0002"));

            var (first, second) = (cli.Calls[0], cli.Calls[1]);
            second.Request.WorkingDirectory.ShouldBe(first.Request.WorkingDirectory, "one working folder per run iteration");
            // The shared prefix is appended system text, byte-identical for both; stdin holds only the group's part.
            first.Request.AppendSystemPromptFile.ShouldNotBeNull();
            second.Appended.ShouldBe(first.Appended);
            second.Appended.ShouldEndWith(SharedPack);
            second.Request.Prompt.ShouldStartWith("## Checks\n### SEED-0002");
            second.Request.Prompt.ShouldNotContain("shared diff line");
            File.Exists(first.Request.AppendSystemPromptFile!).ShouldBeFalse("the system prompt file is removed after the call");
            // The cache affinity key, sent by default: the same for both (a hash of the shared prefix).
            var packKey = "pack-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(first.Appended!)))[..16];
            first.Request.CustomHeaders.ShouldNotBeNull()[ReviewReviewerSettings.DefaultCacheAffinityHeader].ShouldBe(packKey);
            second.Request.CustomHeaders![ReviewReviewerSettings.DefaultCacheAffinityHeader]
                .ShouldBe(first.Request.CustomHeaders[ReviewReviewerSettings.DefaultCacheAffinityHeader]);
            // ... and Claude Code receives it as an ANTHROPIC_CUSTOM_HEADERS line.
            ClaudeCliProcess.LaunchEnvironment(CliProfileAdapters.ClaudeCode, first.Request, null, _ => null)[ClaudeCliProcess.CustomHeadersVariable]
                .ShouldBe($"x-session-affinity: {packKey}");
            ClaudeCliProcess.CustomHeadersVariable.ShouldBe("ANTHROPIC_CUSTOM_HEADERS");

            security.CacheReadTokens.ShouldBe(0, "nothing was cached before the first call");
            security.CacheWriteTokens.ShouldBe(first.SystemTokens + first.UserTokens);
            style.CacheReadTokens.ShouldBe(second.SystemTokens,
                "the second reviewer reads the CLI's system prompt, the brief and the shared pack prefix from the cache");
            style.CacheReadTokens!.Value.ShouldBeGreaterThan(ReviewPrefixCacheUse.Tokens(SharedPack.Length));
            style.CacheWriteTokens.ShouldBe(second.UserTokens);
            style.UncachedInputTokens.ShouldBe(0);

            // The first turn's prefix hit: none on the first reviewer, the whole shared prefix on the second.
            security.PrefixCache.ShouldNotBeNull().PrefixHitTokens.ShouldBe(0);
            var hit = style.PrefixCache.ShouldNotBeNull();
            hit.PrefixTokens.ShouldBe(ReviewPrefixCacheUse.Tokens(second.Appended!.Length));
            hit.PrefixHitTokens.ShouldBe(hit.PrefixTokens);
            (hit.FirstTurnCacheRead, hit.FirstTurnCacheWrite).ShouldBe((second.SystemTokens, second.UserTokens));
        }
        finally
        {
            await runner.DisposeAsync();
            Delete(root);
        }
    }

    [Test]
    public async Task With_the_whole_brief_in_one_user_block_the_second_reviewer_reads_only_the_cli_header_and_the_prefix_hit_is_zero()
    {
        // The layout the issue found: the shared prefix inside the user block is never matched, only the CLI's own system prompt.
        var root = NewRoot();
        var cli = new PromptCachingCli();
        using var runner = Runner(cli, root, new ReviewReviewerSettings { PrefixWarmup = "off", PrefixAsSystemPrompt = "OFF", CacheAffinity = "off" });
        try
        {
            await RunToEndAsync(runner, Group("security", "SEED-0001"));
            var style = await RunToEndAsync(runner, Group("style", "SEED-0002"));

            var second = cli.Calls[1];
            second.Request.AppendSystemPromptFile.ShouldBeNull();
            second.Request.Prompt.ShouldContain(SharedPack.TrimEnd());
            second.Request.CustomHeaders.ShouldBeNull("CacheAffinity off sends no header");
            style.CacheReadTokens.ShouldBe(second.SystemTokens, "only the CLI's system prompt and tools");
            style.PrefixCache.ShouldNotBeNull().PrefixHitTokens.ShouldBeLessThanOrEqualTo(1, "none of it, up to a token of rounding");
            style.PrefixCache.PrefixTokens.ShouldBeGreaterThan(ReviewPrefixCacheUse.Tokens(SharedPack.Length));
        }
        finally
        {
            await runner.DisposeAsync();
            Delete(root);
        }
    }

    [Test]
    public async Task Started_together_the_others_wait_for_the_first_output_and_then_read_the_prefix_unless_the_warmup_is_off()
    {
        // auto: both start at once; the second follows the first one's first output event, by when the prefix is cached.
        var root = NewRoot();
        var cli = new PromptCachingCli();
        using (var runner = Runner(cli, root, new ReviewReviewerSettings { PrefixWarmupMaxWaitSeconds = 60 }))
        {
            var started = new[] { await runner.RunAsync(Group("security", "SEED-0001"), CancellationToken.None),
                await runner.RunAsync(Group("style", "SEED-0002"), CancellationToken.None) };
            var usage = await Task.WhenAll(started.Select((s, i) => UsageAsync(runner, i == 0 ? Group("security", "SEED-0001") : Group("style", "SEED-0002"), s.Handle!)));

            cli.Events.ShouldBe(["start security", "output security", "start style", "output style"], "the second starts after the first's output");
            usage[1].CacheReadTokens.ShouldBe(cli.Calls[1].SystemTokens);
            usage[1].PrefixCache.ShouldNotBeNull().PrefixHitTokens.ShouldBe(usage[1].PrefixCache!.PrefixTokens);
            await runner.DisposeAsync();
        }

        // off: both start at once and both reach the provider before either is processed, so both write the whole prefix.
        var parallel = new PromptCachingCli { Arrivals = 2 };
        using (var runner = Runner(parallel, root, new ReviewReviewerSettings { PrefixWarmup = "OFF" }))
        {
            var started = new[] { await runner.RunAsync(Group("security", "SEED-0001"), CancellationToken.None),
                await runner.RunAsync(Group("style", "SEED-0002"), CancellationToken.None) };
            var usage = await Task.WhenAll(started.Select((s, i) => UsageAsync(runner, i == 0 ? Group("security", "SEED-0001") : Group("style", "SEED-0002"), s.Handle!)));

            parallel.Events.Take(2).Order().ShouldBe(["start security", "start style"]);
            usage.Select(u => u.CacheReadTokens).ShouldBe(new long?[] { 0, 0 }, "concurrent calls all write");
            usage.Select(u => u.PrefixCache!.PrefixHitTokens).ShouldBe([0L, 0L]);
            await runner.DisposeAsync();
        }

        Delete(root);
    }

    [Test]
    public async Task A_first_reviewer_with_no_output_holds_the_others_back_only_for_the_warmup_wait()
    {
        var root = NewRoot();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cli = new PromptCachingCli { HoldFirst = release.Task, Silent = true };
        using var runner = Runner(cli, root, new ReviewReviewerSettings { PrefixWarmupMaxWaitSeconds = 1 });
        try
        {
            var first = await runner.RunAsync(Group("security", "SEED-0001"), CancellationToken.None);
            var second = await runner.RunAsync(Group("style", "SEED-0002"), CancellationToken.None);

            await UsageAsync(runner, Group("style", "SEED-0002"), second.Handle!);
            cli.Events.ShouldBe(["start security", "start style", "output style"],
                "the second started after the 1 s wait while the first still had no output");
            release.SetResult();
            await UsageAsync(runner, Group("security", "SEED-0001"), first.Handle!);
        }
        finally
        {
            release.TrySetResult();
            await runner.DisposeAsync();
            Delete(root);
        }
    }

    [Test]
    public void The_affinity_key_is_a_hash_of_the_shared_prefix_the_run_id_or_none()
    {
        var request = Group("security", "SEED-0001");
        var packed = new ReviewReviewerSettings { CacheAffinity = "pack" };
        var pack = ReviewPromptPrefix.AffinityKey(packed, request, "shared prefix");
        pack.ShouldNotBeNull().ShouldMatch("^pack-[0-9a-f]{16}$");
        ReviewPromptPrefix.AffinityKey(packed, request, "shared prefix").ShouldBe(pack, "the same prefix, the same key");
        ReviewPromptPrefix.AffinityKey(packed, request, "another prefix").ShouldNotBe(pack);
        ReviewPromptPrefix.AffinityKey(new ReviewReviewerSettings { CacheAffinity = "Run" }, request, "x").ShouldBe($"run-{RunId:N}");
        // pack is the default (2026-12-08): no settings, default settings and a blank value all send the prefix hash.
        foreach (var settings in new[] { null, new ReviewReviewerSettings() })
        {
            var byDefault = ReviewPromptPrefix.AffinityHeader(settings, request, "shared prefix");
            byDefault.ShouldNotBeNull("pack is the default: the prefix hash is sent");
            byDefault.Value.Key.ShouldBe("x-session-affinity");
            byDefault.Value.Value.ShouldBe(pack);
        }
        ReviewPromptPrefix.AffinityKey(new ReviewReviewerSettings { CacheAffinity = " " }, request, "shared prefix").ShouldBe(pack);
        ReviewPromptPrefix.AffinityHeader(new ReviewReviewerSettings { CacheAffinity = "Off" }, request, "x").ShouldBeNull("off sends no header");
        var header = ReviewPromptPrefix.AffinityHeader(new ReviewReviewerSettings { CacheAffinity = "pack", CacheAffinityHeader = "x-sticky" }, request, "x");
        header.ShouldNotBeNull().Key.ShouldBe("x-sticky");
    }

    [Test]
    public void Claude_code_gets_the_system_prompt_file_flag_and_the_affinity_header_in_ANTHROPIC_CUSTOM_HEADERS()
    {
        var plain = new ClaudeCliRequest("p", "opus", ["Read"], "C:/w", TimeSpan.FromMinutes(1));
        ClaudeCliProcess.Arguments(plain).ShouldNotContain("--append-system-prompt-file");
        var split = plain with
        {
            AppendSystemPromptFile = "C:/root/system-prompts/a.md",
            CustomHeaders = new Dictionary<string, string> { ["x-session-affinity"] = "pack-0123456789abcdef" },
        };
        var arguments = ClaudeCliProcess.Arguments(split);
        arguments[arguments.ToList().IndexOf("--append-system-prompt-file") + 1].ShouldBe("C:/root/system-prompts/a.md");

        // Added after a value the server already has (the child inherits it), never replacing it.
        var env = ClaudeCliProcess.LaunchEnvironment(CliProfileAdapters.ClaudeCode, split, null, _ => "x-gateway-team: review");
        env[ClaudeCliProcess.CustomHeadersVariable].ShouldBe("x-gateway-team: review\nx-session-affinity: pack-0123456789abcdef");
        env["CLAUDECODE"].ShouldBeNull("the nesting markers are still removed");
        // A credential profile's own value is the base; a header it already names is kept as it is.
        var credential = new Dictionary<string, string> { [ClaudeCliProcess.CustomHeadersVariable] = "X-Session-Affinity: mine" };
        ClaudeCliProcess.LaunchEnvironment(CliProfileAdapters.ClaudeCode, split, credential, _ => null)[ClaudeCliProcess.CustomHeadersVariable]
            .ShouldBe("X-Session-Affinity: mine");
        ClaudeCliProcess.LaunchEnvironment(CliProfileAdapters.ClaudeCode, split, null, _ => null)[ClaudeCliProcess.CustomHeadersVariable]
            .ShouldBe("x-session-affinity: pack-0123456789abcdef");
        // Codex reads no such variable: its launch is unchanged.
        ClaudeCliProcess.LaunchEnvironment(CliProfileAdapters.Codex, split, null, _ => null).ShouldBeSameAs(CliProfileAdapters.Codex.Environment);
    }

    [Test]
    public void The_prefix_hit_is_the_shared_prefix_less_what_the_first_turn_sent_again()
    {
        // 58,000 shared characters (14,500 tokens), 20,000 of the group's own (5,000 tokens).
        var miss = ReviewPrefixCacheUse.Measure(read: 4_459, write: 32_213, uncached: 4, prefixChars: 58_000, restChars: 20_000);
        (miss.PrefixTokens, miss.PrefixHitTokens).ShouldBe((14_500L, 0L), "the CLI header was read; the whole prefix was written again");
        var hit = ReviewPrefixCacheUse.Measure(read: 18_959, write: 5_000, uncached: 4, prefixChars: 58_000, restChars: 20_000);
        hit.PrefixHitTokens.ShouldBe(14_500 - 4);
        ReviewPrefixCacheUse.Measure(0, 0, 0, 58_000, 20_000).PrefixHitTokens.ShouldBe(0, "never more than the turn read");
    }

    [Test]
    public void The_footer_shows_the_prompt_cache_once_a_call_recorded_it()
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var iteration = new ReviewIteration { Iteration = 1, Round = 1, StartedAt = now.AddSeconds(-30) };
        ReviewNodeExecution Reviewer(string group, long? read, long? write, long? uncached) => new()
        {
            Id = Guid.NewGuid(), NodeId = "reviewer", ItemKey = group, Iteration = 1, Status = ReviewNodeStatus.Succeeded,
            Model = "claude-opus-5-5", InputTokens = 90_000, OutputTokens = 2_000, CostUsd = 0.3m, CostBasis = "actual",
            PromptCacheReadTokens = read, PromptCacheWriteTokens = write, UncachedInputTokens = uncached,
        };
        var run = new ReviewRun { Id = Guid.NewGuid(), Round = 1, StartedAt = now.AddSeconds(-60), Iterations = [iteration] };
        run.Nodes.Add(Reviewer("security", 0, 89_000, 1_000));
        run.Nodes.Add(Reviewer("style", 84_000, 5_000, 1_000));
        run.Nodes.Add(Reviewer("older", null, null, null));
        var display = ReviewCostDisplay.For(new ReviewPolicySettings { ShowCost = "footer" });

        var footer = ReviewRunUsage.From(run, iteration, now).Footer(display, "publish", 1, null);

        footer.ShouldContain(" · prompt cache: 84,000 read, 94,000 written, 2,000 uncached · ");
        footer.ShouldNotContain("prefix hit", Case.Sensitive, "no reviewer output recorded its first turn");
        run.Nodes.RemoveAll(n => n.ItemKey != "older");
        ReviewRunUsage.From(run, iteration, now).Footer(display, "publish", 1, null).ShouldNotContain("prompt cache",
            Case.Sensitive, "no recorded prompt cache use keeps the footer as it was");
    }

    [Test]
    public void The_footer_reports_each_reviewers_prefix_hit_and_first_turn_cache_read_and_write()
    {
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var iteration = new ReviewIteration { Iteration = 1, Round = 1, StartedAt = now.AddSeconds(-30) };
        var sequence = 0;
        ReviewNodeExecution Reviewer(string group, ReviewPrefixCacheUse? use) => new()
        {
            Id = Guid.NewGuid(), NodeId = "reviewer", ItemKey = group, Iteration = 1, Sequence = ++sequence, Status = ReviewNodeStatus.Succeeded,
            Model = "claude-opus-5-5", InputTokens = 40_000, OutputTokens = 2_000, CostUsd = 0.3m, CostBasis = "actual",
            OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], null, []) { PrefixCache = use }),
        };
        var run = new ReviewRun { Id = Guid.NewGuid(), Round = 1, StartedAt = now.AddSeconds(-60), Iterations = [iteration] };
        run.Nodes.Add(Reviewer("security", new ReviewPrefixCacheUse(0, 36_763, 4, 14_500, 0)));
        run.Nodes.Add(Reviewer("data-loss", new ReviewPrefixCacheUse(4_459, 32_213, 4, 14_500, 0)));
        run.Nodes.Add(Reviewer("style", new ReviewPrefixCacheUse(18_959, 17_713, 4, 14_500, 14_500)));
        run.Nodes.Add(Reviewer("delegated", null));
        var display = ReviewCostDisplay.For(new ReviewPolicySettings { ShowCost = "footer" });

        var usage = ReviewRunUsage.From(run, iteration, now);
        var footer = usage.Footer(display, "publish", 1, null);

        // GitHub #233: a compact list under the round bullet; the first-turn read and write stay in the reviewers.prefixHits slot.
        footer.ShouldContain($"- Round 1 · &#36;1.20 · 4 model calls · prefix hit: security 0/14.5k, {ReviewSummaryRenderer.Literal("data-loss")} 0/14.5k, "
            + "style 14.5k/14.5k · work 0s\n");
        usage.PrefixHitText().ShouldBe("security 0 of 14.5k tokens (first turn 0 read, 36.8k written); "
            + $"{ReviewSummaryRenderer.Literal("data-loss")} 0 of 14.5k tokens (first turn 4.5k read, 32.2k written); "
            + "style 14.5k of 14.5k tokens (first turn 19k read, 17.7k written)");
        usage.Slot("reviewers.prefixHits", display).ShouldBe(usage.PrefixHitText());
        run.Nodes.RemoveAll(n => n.ItemKey != "delegated");
        ReviewRunUsage.From(run, iteration, now).Footer(display, "publish", 1, null).ShouldNotContain("prefix hit");
    }

    [Test]
    public void Unknown_prefix_settings_or_a_negative_wait_stop_startup()
    {
        ReviewReviewerSettingsValidator.Problems(new ReviewReviewerSettings(), new ReviewAgentSettings()).ShouldBeEmpty();
        new ReviewReviewerSettings().WarmsPrefix.ShouldBeTrue("auto is the default");
        new ReviewReviewerSettings { PrefixWarmup = " Off " }.WarmsPrefix.ShouldBeFalse();
        new ReviewReviewerSettings().SharedPrefixAsSystem.ShouldBeTrue("auto is the default");
        new ReviewReviewerSettings { PrefixAsSystemPrompt = "off" }.SharedPrefixAsSystem.ShouldBeFalse();

        var problems = ReviewReviewerSettingsValidator.Problems(new ReviewReviewerSettings
        {
            PrefixWarmup = "eager", PrefixWarmupMaxWaitSeconds = -1, PrefixAsSystemPrompt = "always", CacheAffinity = "group",
        }, new ReviewAgentSettings());

        problems.ShouldBe([
            "Review:Reviewers:PrefixWarmup 'eager' is not known; use 'auto' (the default) or 'off'.",
            "Review:Reviewers:PrefixWarmupMaxWaitSeconds must not be negative.",
            "Review:Reviewers:PrefixAsSystemPrompt 'always' is not known; use 'auto' (the default) or 'off'.",
            "Review:Reviewers:CacheAffinity 'group' is not known; use 'pack' (the default), 'off' or 'run'.",
        ]);
        ReviewReviewerSettingsValidator.Problems(new ReviewReviewerSettings { CacheAffinity = "pack", CacheAffinityHeader = "x affinity" },
                new ReviewAgentSettings())
            .ShouldBe(["Review:Reviewers:CacheAffinityHeader 'x affinity' is not a valid header name (for example 'x-session-affinity')."]);
        ReviewReviewerSettingsValidator.Problems(new ReviewReviewerSettings { CacheAffinityHeader = "" }, new ReviewAgentSettings())
            .ShouldBe(["Review:Reviewers:CacheAffinityHeader '' is not a valid header name (for example 'x-session-affinity')."],
                "pack is the default, so the header name is checked");
        ReviewReviewerSettingsValidator.Problems(new ReviewReviewerSettings { CacheAffinity = "off", CacheAffinityHeader = "" }, new ReviewAgentSettings())
            .ShouldBeEmpty("no header is sent with the key off");
    }

    private static CliReviewAgentRunner Runner(IClaudeCli cli, string root, ReviewReviewerSettings reviewers,
        TimeProvider? clock = null, ILogger<CliReviewAgentRunner>? logger = null) =>
        new(cli, new NoCheckout(), Options.Create(new ReviewAgentSettings { Cli = { CostBasis = "actual" } }), clock ?? TimeProvider.System,
            logger ?? NullLogger<CliReviewAgentRunner>.Instance, root, reviewers: Options.Create(reviewers));

    private static async Task<ReviewAgentUsage> RunToEndAsync(CliReviewAgentRunner runner, ReviewAgentRequest request)
    {
        var started = await runner.RunAsync(request, CancellationToken.None);
        return await UsageAsync(runner, request, started.Handle!);
    }

    private static async Task<ReviewAgentUsage> UsageAsync(CliReviewAgentRunner runner, ReviewAgentRequest request, string handle)
    {
        await runner.Completion(handle)!.WaitAsync(TimeSpan.FromSeconds(30));
        var done = await runner.RunAsync(request with { Handle = handle }, CancellationToken.None);
        done.Status.ShouldBe(ReviewAgentStatus.Completed);
        return done.Usage.ShouldNotBeNull();
    }

    /// <summary>One reviewer group of iteration 2: the shared pack prefix, then the group's own checks (the pack spans say where they start).</summary>
    private static ReviewAgentRequest Group(string group, string check)
    {
        var checks = $"## Checks\n### {check}\nLook for {group} problems in the diff.\n";
        return new ReviewAgentRequest(RunId, 2, 1, group, SharedPack + checks, $"{group}-pack-hash-0123", [check], "acme/widgets", 7, new string('b', 40), 1,
            Tier: "deep", PackSpans: [new("diff", 0, SharedPack.Length), new("checks", SharedPack.Length, checks.Length)]);
    }

    private static string NewRoot() => Path.Combine(Path.GetTempPath(), "antiphon-review-cli-tests", Guid.NewGuid().ToString("N"));

    private static void Delete(string root)
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    /// <summary>
    /// A CLI whose provider keeps a prompt cache that matches at cache breakpoints only, as Anthropic's does: the request is two blocks,
    /// the system block (the CLI's system prompt, which names the working directory and model, then any appended system text) and the
    /// user block (stdin), each ending in a breakpoint. A call reads the longest of its breakpoint prefixes that a processed request
    /// wrote, and writes the rest. Tokens are four bytes each, per block. A request is processed when its first output event is emitted.
    /// </summary>
    private sealed class PromptCachingCli : IClaudeCli
    {
        private readonly HashSet<string> _cached = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource _allArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<Call> Calls { get; } = [];
        public List<string> Events { get; } = [];

        /// <summary>When set, each call waits (up to 10 s) until this many calls have reached the provider before it is processed.</summary>
        public int Arrivals { get; init; }

        public TaskCompletionSource Initialized { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? AfterFirstOutput { get; init; }

        /// <summary>When set, the first call waits after init until this task completes.</summary>
        public Task? HoldFirst { get; init; }

        public bool Silent { get; init; }

        public sealed record Call(ClaudeCliRequest Request, string? Appended, long SystemTokens, long UserTokens);

        private static string SystemPrompt(ClaudeCliRequest request) =>
            $"You are a coding agent.\n<env>\nWorking directory: {request.WorkingDirectory}\nModel: {request.Model}\n" +
            $"Tools: {string.Join(",", request.Tools)}\n</env>\n";

        private static long Tokens(string text) => (Encoding.UTF8.GetByteCount(text) + 3) / 4;

        public async Task<ClaudeCliResult> RunAsync(ClaudeCliRequest request, CancellationToken ct)
        {
            var appended = request.AppendSystemPromptFile is { } file ? await File.ReadAllTextAsync(file, ct) : null;
            var system = SystemPrompt(request) + (appended ?? "");
            var whole = system + "\u0000" + request.Prompt;
            var group = request.Prompt.Contains("reviewer group security", StringComparison.Ordinal) ? "security" : "style";
            var (systemTokens, userTokens) = (Tokens(system), Tokens(request.Prompt));
            long read;
            int index;
            lock (Events)
            {
                read = _cached.Contains(whole) ? systemTokens + userTokens : _cached.Contains(system) ? systemTokens : 0;
                index = Calls.Count;
                Calls.Add(new Call(request, appended, systemTokens, userTokens));
                Events.Add($"start {group}");
                if (Arrivals > 0 && Calls.Count >= Arrivals)
                    _allArrived.TrySetResult();
            }

            var write = systemTokens + userTokens - read;
            await request.CaptureEventLineAsync!("""{"type":"system","subtype":"init"}""");
            if (index == 0)
                Initialized.TrySetResult();
            if (Arrivals > 0)
                await _allArrived.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            if (index == 0 && HoldFirst is not null)
                await HoldFirst.WaitAsync(ct);
            if (!Silent || index > 0)
            {
                lock (Events)
                {
                    _cached.Add(system);
                    _cached.Add(whole);
                    Events.Add($"output {group}");
                }

                await request.CaptureEventLineAsync(
                    """{"type":"assistant","message":{"id":"m1","model":"claude-opus-5-5","usage":{"input_tokens":0,"cache_read_input_tokens":"""
                    + read + ""","cache_creation_input_tokens":""" + write + ""","output_tokens":1}}}""");
                if (index == 0)
                    AfterFirstOutput?.Invoke();
            }

            return new ClaudeCliResult(Findings, "claude-opus-5-5", systemTokens + userTokens, 10, 0.1m)
            {
                Models = [new ClaudeCliModelUsage("claude-opus-5-5", 0, 10, read, write)],
            };
        }
    }

    private sealed class NoCheckout : IReviewCheckout
    {
        public Task AddAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, string directory, CancellationToken ct) =>
            throw new InvalidOperationException("no repo row, no checkout");

        public Task RemoveAsync(string repoPath, string directory, CancellationToken ct) => Task.CompletedTask;
    }
}
