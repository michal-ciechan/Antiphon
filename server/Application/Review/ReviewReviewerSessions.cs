using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #270: the shared reviewer session (<c>Review:Reviewers:Session</c> <c>shared</c>, or an eval variant's <c>reviewerSession</c>). The
/// groups that run on the same <c>claude-code</c> CLI profile and model form one chain: they run one after the other in one Claude Code
/// session, bin-packed groups first, then <c>own</c> groups, then bypass groups. The first group starts the session with the whole pack;
/// each later group resumes it with only its own part. Groups on a completion chain, another transport or CLI profile, a shadow replica,
/// an <c>own</c> group with <c>FreshSessionForOwn</c>, and a chain of one group keep their own one-shot call.
/// </summary>
public static class ReviewReviewerSessions
{
    /// <summary>
    /// A group's place in a chain: the chain's key (CLI profile and model) and the group it follows (null for the first). GitHub #342: with
    /// <see cref="Fork"/>, the group follows no other: it forks the chain's base session.
    /// </summary>
    public sealed record Link(string Chain, string? After, bool Fork = false);

    /// <summary>
    /// The plan: each chained group's <see cref="Link"/> (a group not in it runs on its own), and the order the fan-out visits the groups
    /// in: the groups on their own first, then each chain in its order, so a group whose predecessor just finished starts in the same pass.
    /// </summary>
    public sealed record Plan(IReadOnlyDictionary<string, Link> Links, IReadOnlyList<ReviewGroup> Order)
    {
        public static Plan PerGroup(IReadOnlyList<ReviewGroup> groups) => new(new Dictionary<string, Link>(), groups);
    }

    /// <summary>The plan for <paramref name="groups"/> under <paramref name="mode"/>; <paramref name="chainKey"/> is null for a group that cannot share.</summary>
    public static Plan For(IReadOnlyList<ReviewGroup> groups, string? mode, bool freshOwn, Func<ReviewGroup, string?> chainKey)
    {
        var parsed = ReviewReviewerSettings.ParseSession(mode);
        if (!ReviewReviewerSettings.SharesSession(parsed))
            return Plan.PerGroup(groups);
        var fork = parsed == ReviewReviewerSettings.SessionFork;
        var keyed = groups.Where(g => !g.Shadow && !(freshOwn && g.Own)).Select(g => (Group: g, Chain: chainKey(g)))
            .Where(x => x.Chain is not null).ToList();
        var links = new Dictionary<string, Link>(StringComparer.Ordinal);
        var chained = new List<ReviewGroup>();
        foreach (var chain in keyed.GroupBy(x => x.Chain!, StringComparer.Ordinal))
        {
            // OrderBy is stable: within each kind the groups keep the grouping's order.
            var members = chain.Select(x => x.Group).OrderBy(g => g.Bypass ? 2 : g.Own ? 1 : 0).ToList();
            if (members.Count < 2)
                continue;
            for (var i = 0; i < members.Count; i++)
                links[members[i].Key] = fork ? new Link(chain.Key, null, Fork: true) : new Link(chain.Key, i == 0 ? null : members[i - 1].Key);
            chained.AddRange(members);
        }

        return new Plan(links, [.. groups.Where(g => !links.ContainsKey(g.Key)), .. chained]);
    }

    /// <summary>
    /// The chain a group can share: its <c>claude-code</c> CLI profile and model on the <c>cli</c> transport (as the fan-out resolves them for
    /// <see cref="Execution.ReviewerModel"/>); null for a completion chain, another transport or another CLI profile, which keep no session.
    /// </summary>
    public static string? ChainKey(ReviewGroup group, ReviewAgentSettings settings, string? runProfile, string repo, string? runTransport)
    {
        if (group.Chain is not null
            || settings.TransportFor(runTransport, group.SettingsGroupKey, repo, group.Tier).Transport != ReviewAgentTransports.Cli)
            return null;
        var (name, _) = settings.CliProfileFor(runProfile, group.SettingsGroupKey, repo, group.Profile);
        var profile = ReviewCliProfiles.Find(name) ?? ReviewCliProfiles.Default;
        return profile.Name == ReviewCliProfiles.ClaudeCodeName ? $"{profile.Name} {settings.CliModelFor(profile, group.Tier).Value}" : null;
    }

    /// <summary>
    /// CARD-2522 (GitHub #292): the public reason a <c>claude -p --resume</c> failure carries when Claude Code found no conversation with the
    /// session id (<c>No conversation found with session ID</c>): it kept no session store, so no later group can resume either.
    /// </summary>
    public const string NoConversationDiagnostic = ReviewAgentDiagnostics.NoConversation;

    /// <summary>CARD-2522: whether a reviewer failure says the CLI found no conversation to resume (<see cref="NoConversationDiagnostic"/>).</summary>
    public static bool IsNoConversation(string? failure) =>
        failure?.Contains(NoConversationDiagnostic, StringComparison.Ordinal) == true;

    /// <summary>The variable that moves Claude Code's config directory (its session store under <c>projects/</c>).</summary>
    public const string ConfigDirectoryVariable = "CLAUDE_CONFIG_DIR";

    private const string PrivateConfigFolder = "claude-config";

    /// <summary>
    /// CARD-2522: the Claude Code config directory for shared or forked reviewer sessions, or null to leave the CLI's own.
    /// <paramref name="configured"/> (<c>Review:Reviewers:SessionConfigDirectory</c>) wins when set. Otherwise the private
    /// <c>claude-config</c> folder under <paramref name="root"/> (the reviewers' work root), but only when the server sets no
    /// <c>CLAUDE_CONFIG_DIR</c> of its own, the default directory (<c>~/.claude</c>, else the home folder it would be made in) cannot be
    /// written, and it holds no <c>.credentials.json</c> sign-in a moved directory would lose. Credentials from the environment are unaffected.
    /// </summary>
    public static string? ConfigDirectory(string? configured, string root, string home, Func<string, string?> environment,
        Func<string, bool> writable, Func<string, bool> fileExists)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return configured.Trim();
        if (!string.IsNullOrWhiteSpace(environment(ConfigDirectoryVariable)) || string.IsNullOrWhiteSpace(home))
            return null;
        var own = Path.Combine(home, ".claude");
        var probe = Directory.Exists(own) ? own : home;
        if (writable(probe) || fileExists(Path.Combine(own, ".credentials.json")))
            return null;
        return Path.Combine(root, PrivateConfigFolder);
    }

    /// <summary>
    /// For shared or forked reviewer sessions, warn at startup if an unwritable directory prevents resume.
    /// When <see cref="ConfigDirectory"/> selects a private folder instead, warn that the default settings stay behind.
    /// Returns null when neither warning applies.
    /// </summary>
    public static string? StartupWarning(string? session, string? configured, string home, Func<string, string?> environment,
        Func<string, bool> writable, Func<string, bool> fileExists)
    {
        if (!ReviewReviewerSettings.SharesSession(session))
            return null;
        const string Shared = $"{ReviewReviewerSettings.SectionName}:Session is shared, but";
        const string Effect = "so follow-up reviewer groups cannot resume the shared session and each runs on its own";
        if (!string.IsNullOrWhiteSpace(configured))
            return writable(configured.Trim()) ? null : $"{Shared} SessionConfigDirectory '{configured.Trim()}' cannot be written, {Effect}.";
        if (environment(ConfigDirectoryVariable) is { } variable && !string.IsNullOrWhiteSpace(variable))
            return writable(variable.Trim()) ? null
                : $"{Shared} {ConfigDirectoryVariable} '{variable.Trim()}' cannot be written, {Effect}; set {ReviewReviewerSettings.SectionName}:SessionConfigDirectory to a writable folder.";
        if (string.IsNullOrWhiteSpace(home))
            return null;
        var own = Path.Combine(home, ".claude");
        if (writable(Directory.Exists(own) ? own : home))
            return null;
        if (!fileExists(Path.Combine(own, ".credentials.json")))
            return $"{own} cannot be written. Claude Code reviewer sessions will use a private {PrivateConfigFolder} folder "
                + "under the reviewers' work root. The default settings.json is not copied. "
                + $"Set {ReviewReviewerSettings.SectionName}:SessionConfigDirectory or {ConfigDirectoryVariable} to a writable folder to override this choice.";
        return $"{Shared} {own} cannot be written and holds a Claude Code sign-in (.credentials.json) a moved config directory would lose, "
            + $"{Effect}; set {ReviewReviewerSettings.SectionName}:SessionConfigDirectory or {ConfigDirectoryVariable} to a writable folder.";
    }

    /// <summary>
    /// CARD-2522: how many groups resumed a shared session and how many were meant to share one but ran without it (a session started
    /// again, or the group ran on its own); null when no group ran in a shared session.
    /// </summary>
    public static (int Resumed, int Fallbacks)? Counts(IEnumerable<Execution.ReviewerSessionUse?>? sessions)
    {
        var used = (sessions ?? []).OfType<Execution.ReviewerSessionUse>().ToList();
        return used.Count == 0 ? null : (used.Count(s => s.Resumed), used.Count(s => s.Note is not null));
    }

    /// <summary>
    /// GitHub #342: the base session id of a chain in a run iteration (a UUID, as <c>--session-id</c> needs), the same on every pass and
    /// for every group of the chain, so the forks find one base.
    /// </summary>
    public static string BaseId(Guid runId, int iteration, string chain)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"review-fork-base {runId:N} {iteration} {chain}"));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50); // RFC 4122 name-based shape (version 5, variant 10).
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true).ToString();
    }

    /// <summary>
    /// GitHub #342: what a fork's base call asks for: nothing but an acknowledgement, so it costs the pack's cache write and little else.
    /// </summary>
    public const string ForkBasePrompt =
        "This review session holds the shared review brief and context pack above, for several reviewer groups that each continue from "
        + "here with their own checks. Do not read any files and do not review yet. Reply with the single word: ready";

    /// <summary>GitHub #342: how the note of a group that meant to fork a base session, but ran on its own, starts.</summary>
    public const string ForkNotePrefix = "forking the chain's base session";

    /// <summary>
    /// GitHub #342: the collate summary's line for fork sessions: per chain, the base's cache write and cost, then each fork's cache read,
    /// write and uncached input, a fork that wrote the pack again flagged; and how many groups ran on their own. Null without either.
    /// </summary>
    public static string? DescribeForks(IReadOnlyList<Execution.ReviewForkChain>? chains, int fallbacks)
    {
        var parts = (chains ?? []).Select(chain => FormattableString.Invariant(
                $"base {chain.BaseSession[..Math.Min(8, chain.BaseSession.Length)]} wrote {chain.BaseCacheWriteTokens:N0} cache tokens (${chain.BaseCostUsd:0.####}); ")
            + string.Join(", ", chain.Forks.Select(f => FormattableString.Invariant(
                $"{f.Group} read {f.CacheReadTokens ?? 0:N0}, wrote {f.CacheWriteTokens ?? 0:N0}, {f.UncachedInputTokens ?? 0:N0} uncached")
                + (f.RewrotePack ? " (wrote the pack again: a cache miss)" : ""))))
            .ToList();
        if (fallbacks > 0)
            parts.Add(fallbacks == 1 ? "1 group ran on its own instead (one-shot)" : $"{fallbacks} groups ran on their own instead (one-shot)");
        return parts.Count == 0 ? null : "Fork sessions: " + string.Join("; ", parts);
    }

    /// <summary>GitHub #342: the one cheap turn that keeps an older base session in the prompt cache.</summary>
    public const string ForkBaseRefreshPrompt = "Still there? Reply with the single word: ready";

    /// <summary>GitHub #342: what a fork's prompt says before the group's own part of the pack.</summary>
    public const string ForkPreface =
        "The brief and the context pack above apply to you. Review only the checks below, and answer with a review-findings/1 document "
        + "for these checks.\n\n";

    /// <summary>What a follow-up prompt says before the group's own part of the pack.</summary>
    public const string FollowUpPreface =
        "This is a follow-up prompt in the same review session. The brief and the context pack you were given at the start still apply, " +
        "and the files you read are still in context: read a file again only for lines you have not seen. Review only the checks below, " +
        "and answer with a new review-findings/1 document for these checks alone; your findings for the earlier checks are already " +
        "recorded.\n\n";

    /// <summary>
    /// A resumed call can report session totals throughout, or just in modelUsage and cost. The stream identifies the first case.
    /// In the second, subtract the previous raw report when the resulting model input accounts for this call's usage exactly.
    /// GitHub #339: otherwise (no earlier report, or one that is not where this call resumed, as when calls overlap) a main model
    /// whose modelUsage holds more than the call's own usage is counting the session's history: it takes the call's usage, and the
    /// CLI's cost for it shrinks in the same proportion; a helper model takes off the earlier report where it can.
    /// </summary>
    public static ClaudeCliResult ThisCall(ClaudeCliResult answer, ClaudeCliResult? before, long streamedInput) =>
        (before is null ? null : SinceEarlier(answer, before, streamedInput)) ?? OwnUsage(answer, before) ?? answer;

    private static ClaudeCliResult? OwnUsage(ClaudeCliResult answer, ClaudeCliResult? before)
    {
        if (answer.CallUsage is not { } own || answer.Models is not { Count: > 0 } models
            || models.FirstOrDefault(m => m.Model == answer.Model) is not { } main || Input(main) <= Input(own))
            return null;

        var share = Weight(main) > 0 ? Weight(own) / Weight(main) : 0m;
        var earlier = (before?.Models ?? []).ToDictionary(m => m.Model, StringComparer.Ordinal);
        var mine = models.Select(m => ReferenceEquals(m, main)
            ? own with { Model = main.Model, CostUsd = main.CostUsd is { } mainCost ? Round(mainCost * share) : null }
            : earlier.TryGetValue(m.Model, out var e) && m.InputTokens >= e.InputTokens && m.OutputTokens >= e.OutputTokens
                && m.CacheReadTokens >= e.CacheReadTokens && m.CacheWriteTokens >= e.CacheWriteTokens
                ? m with
                {
                    InputTokens = m.InputTokens - e.InputTokens, OutputTokens = m.OutputTokens - e.OutputTokens,
                    CacheReadTokens = m.CacheReadTokens - e.CacheReadTokens, CacheWriteTokens = m.CacheWriteTokens - e.CacheWriteTokens,
                    CostUsd = m.CostUsd is { } helperCost && e.CostUsd is { } prior ? Math.Max(0m, helperCost - prior) : m.CostUsd,
                }
                : m).ToList();
        return answer with
        {
            CostUsd = mine.All(m => m.CostUsd is not null) ? mine.Sum(m => m.CostUsd!.Value) : Round(answer.CostUsd * share),
            Models = mine,
        };

        // Claude's price ratios (uncached input 1, output 5, cache read 0.1, cache write 1.25) for every model the CLI serves.
        static decimal Weight(ClaudeCliModelUsage usage) =>
            usage.InputTokens + 5m * usage.OutputTokens + 0.1m * usage.CacheReadTokens + 1.25m * usage.CacheWriteTokens;
        static decimal Round(decimal cost) => Math.Round(cost, 6, MidpointRounding.AwayFromZero);
    }

    private static long Input(ClaudeCliModelUsage model) => model.InputTokens + model.CacheReadTokens + model.CacheWriteTokens;

    private static ClaudeCliResult? SinceEarlier(ClaudeCliResult answer, ClaudeCliResult before, long streamedInput)
    {
        var fullyCumulative = streamedInput > 0 && answer.InputTokens > streamedInput + streamedInput / 10
            && answer.InputTokens >= before.InputTokens && answer.OutputTokens >= before.OutputTokens && answer.CostUsd >= before.CostUsd;
        var earlier = (before.Models ?? []).ToDictionary(m => m.Model, StringComparer.Ordinal);
        if (!fullyCumulative && !ModelsIncludeHistory())
            return null;

        return answer with
        {
            InputTokens = fullyCumulative ? answer.InputTokens - before.InputTokens : answer.InputTokens,
            OutputTokens = fullyCumulative ? answer.OutputTokens - before.OutputTokens : answer.OutputTokens,
            CostUsd = answer.CostUsd >= before.CostUsd ? answer.CostUsd - before.CostUsd : answer.CostUsd,
            Turns = fullyCumulative && answer.Turns is { } turns && before.Turns is { } had && turns >= had ? turns - had : answer.Turns,
            Models = answer.Models?.Select(m => earlier.TryGetValue(m.Model, out var e)
                ? m with
                {
                    InputTokens = Math.Max(0, m.InputTokens - e.InputTokens), OutputTokens = Math.Max(0, m.OutputTokens - e.OutputTokens),
                    CacheReadTokens = Math.Max(0, m.CacheReadTokens - e.CacheReadTokens),
                    CacheWriteTokens = Math.Max(0, m.CacheWriteTokens - e.CacheWriteTokens),
                    CostUsd = m.CostUsd is { } cost && e.CostUsd is { } prior && (fullyCumulative || cost >= prior)
                        ? Math.Max(0m, cost - prior) : m.CostUsd,
                }
                : m).ToList(),
        };

        bool ModelsIncludeHistory()
        {
            if (answer.InputTokens <= 0 || earlier.Count == 0 || answer.Models is not { Count: > 0 } models)
                return false;

            // Background models can fall outside usage. An exact raw match takes precedence over either possible delta.
            long total = 0, previous = 0;
            var mainDeltaMatches = false;
            foreach (var model in models)
            {
                var input = Input(model);
                var prior = earlier.TryGetValue(model.Model, out var old) ? Input(old) : 0;
                total += input;
                previous += prior;
                if (model.Model == answer.Model)
                {
                    if (input == answer.InputTokens)
                        return false;
                    mainDeltaMatches = prior > 0 && input - prior == answer.InputTokens;
                }
            }

            return total != answer.InputTokens && (mainDeltaMatches || previous > 0 && total - previous == answer.InputTokens);
        }
    }
}
