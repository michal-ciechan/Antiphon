namespace Antiphon.Server.Application.Core;

/// <summary>
/// One row of the BYOA route table. <see cref="Method"/> is an HTTP method or <c>*</c>. <see cref="Pattern"/> is a path
/// whose <c>{name}</c> segments match one segment and whose trailing <c>/**</c> matches the rest (including nothing).
/// <see cref="Scope"/> is the scope the request needs; null with <see cref="Denied"/> false means any valid key.
/// </summary>
public sealed record ByoaRouteRule(string Method, string Pattern, string? Scope, bool Denied = false, string? Note = null);

/// <summary>What the BYOA route table says about one request.</summary>
/// <param name="Mapped">A rule matched. An unmapped <c>/api</c> request is refused (fail closed).</param>
/// <param name="Denied">The route is kept out of reach of a key whatever its scopes.</param>
/// <param name="Scope">The scope the request needs; null means any valid key.</param>
/// <param name="Reason">Why a refused request was refused, for the 403 body.</param>
public sealed record ByoaRouteDecision(bool Mapped, bool Denied, string? Scope, string? Reason)
{
    public bool Allows(IEnumerable<string> held) =>
        Mapped && !Denied && (Scope is null || ByoaScopes.Grants(held, Scope));
}

/// <summary>
/// GitHub #113: which scope each request made with a BYOA key needs. Rules are checked in order and the first match wins.
/// Anything under <c>/api</c> or <c>/hubs</c> that no rule names is refused, so a new route is unreachable by a key until
/// it is added here. Paths outside <c>/api</c> and <c>/hubs</c> (the UI's files, the <c>/byoa/*.md</c> guides) carry no
/// data and are allowed for any valid key. A handler can ask for a stronger scope than its row
/// (<c>POST /api/review-runs</c> needs <c>reviews.write</c> unless the body asks for a dry run, and
/// <c>publish-dry-run?approve=true</c> also needs <c>reviews.approve</c>).
/// </summary>
public static class ByoaRouteScopes
{
    private const string OutOfReach = "Kept out of reach of a BYOA key: keys, sign-in and identity, secrets and settings.";

    public static IReadOnlyList<ByoaRouteRule> Rules { get; } =
    [
        // Never: making or widening keys, sign-in and identity, secrets, settings, operator credentials, live hubs.
        new("*", "/api/byoa/keys/**", null, Denied: true, Note: OutOfReach),
        // GitHub #208: a key never mints a gateway credential (it would outlive and outrank the key).
        new("*", "/api/byoa/gateway-token", null, Denied: true, Note: OutOfReach),
        new("*", "/api/api-keys/**", null, Denied: true, Note: OutOfReach),
        new("*", "/api/delegation-capabilities/**", null, Denied: true, Note: OutOfReach),
        new("*", "/api/review-auth/**", null, Denied: true, Note: OutOfReach),
        // GitHub #97: a key never stores a login for the person who made it. The same refusal as sign-in.
        new("GET", "/api/me/identities", null, Denied: true, Note: OutOfReach),
        new("PUT", "/api/me/identities", null, Denied: true, Note: OutOfReach),
        new("*", "/api/settings/**", null, Denied: true, Note: OutOfReach),
        new("*", "/api/agent-tui/**", null, Denied: true, Note: OutOfReach),
        new("*", "/api/operator/**", null, Denied: true, Note: OutOfReach),
        new("GET", "/api/agent-tasks/current-assignment", null, Denied: true, Note: "Current assignment requires a task or session delegation token."),
        new("*", "/hubs/**", null, Denied: true, Note: "Live hubs take a browser session, not a BYOA key."),

        // Any valid key: the server version and the BYOA guides, scopes, auth mode and the key's own description.
        new("GET", "/api/version", null),
        new("GET", "/api/byoa", null),
        new("GET", "/api/byoa/guides/**", null),
        new("GET", "/api/byoa/scopes", null),
        new("GET", "/api/byoa/auth", null),
        new("GET", "/api/byoa/me", null),
        new("GET", "/api/byoa/activity", ByoaScopes.ReviewsRead),
        // GitHub #242: checking a configuration file reads only the posted text (no repo, no commit, nothing stored), so any key may.
        new("POST", "/api/config/check", null, Note: "Reads only the posted text: no repo, no commit, nothing stored."),

        // Experiments: the review-evals routes (before the review GETs).
        // GitHub #207: checking a suite reads its case files only (no run, no model call).
        new("GET", "/api/review-evals/suites/{suite}/validate", ByoaScopes.ExperimentsRead),
        new("GET", "/api/review-evals/**", ByoaScopes.ExperimentsRead),
        new("POST", "/api/review-evals/runs", ByoaScopes.ExperimentsRun),
        new("POST", "/api/review-evals/suites/{suite}/import", ByoaScopes.ExperimentsWrite),
        // GitHub #165: named variants and runs imported from elsewhere.
        new("POST", "/api/review-evals/variants", ByoaScopes.ExperimentsWrite),
        new("PUT", "/api/review-evals/variants/{name}", ByoaScopes.ExperimentsWrite),
        new("DELETE", "/api/review-evals/variants/{name}", ByoaScopes.ExperimentsWrite),
        new("POST", "/api/review-evals/imports", ByoaScopes.ExperimentsWrite),
        // GitHub #165 follow-up: a layer bundle at a ref against the current pin: stores its variant and starts both evals.
        new("POST", "/api/review-evals/layer-candidates", ByoaScopes.ExperimentsRun),
        // GitHub #167: replay and compare-packs grade posted artifact bundles against the suite: no model call, no dry run,
        // nothing stored, so they are reads.
        new("POST", "/api/review-evals/replay", ByoaScopes.ExperimentsRead),
        new("POST", "/api/review-evals/compare-packs", ByoaScopes.ExperimentsRead),

        // Reviews.
        new("POST", "/api/review-gates/{id}/decision", ByoaScopes.ReviewsApprove),
        new("POST", "/api/review-gates/{id}/undo", ByoaScopes.ReviewsApprove),
        new("POST", "/api/review-gates/{id}/assign", ByoaScopes.ReviewsWrite),
        new("POST", "/api/review-gates/{id}/pass", ByoaScopes.ReviewsWrite),
        new("POST", "/api/review-runs", ByoaScopes.ReviewsDryRun, Note: "The handler needs reviews.write unless dryRun is true."),
        new("POST", "/api/review-runs/resolve", ByoaScopes.ReviewsDryRun),
        // GitHub #145: a preview only reads; the handler needs reviews.write to post, and reviews.approve with approve=true.
        new("POST", "/api/review-runs/publish-dry-runs", ByoaScopes.ReviewsRead,
            Note: "preview=true needs reviews.read; posting needs reviews.write, and reviews.approve with approve=true."),
        new("POST", "/api/review-workflows/validate", ByoaScopes.ReviewsDryRun),
        // GitHub #178: a configuration preview and a diff only read (nothing runs, nothing is stored).
        new("POST", "/api/review-config/preview", ByoaScopes.ReviewsRead),
        new("POST", "/api/review-config/diff", ByoaScopes.ReviewsRead),
        // GitHub #202: a check by id (definition, source layer, full text, recent runs, rates, and a run's context) only reads.
        new("GET", "/api/review-checks/{id}", ByoaScopes.ReviewsRead),
        // GitHub #181: a final prompt preview and diff only read; a prompt change request runs the change agent and records a proposal, and
        // confirming it opens a pull request, so both are writes.
        new("POST", "/api/review-config/prompts", ByoaScopes.ReviewsRead),
        new("POST", "/api/review-config/prompts/diff", ByoaScopes.ReviewsRead),
        new("GET", "/api/review-prompt-changes/**", ByoaScopes.ReviewsRead),
        new("POST", "/api/review-prompt-changes", ByoaScopes.ReviewsWrite),
        new("POST", "/api/review-prompt-changes/{id}/confirm", ByoaScopes.ReviewsWrite),
        // GitHub #191: a learn pass runs the learn agent, records proposals and opens pull requests, so it is a write; the list only reads.
        new("POST", "/api/review-learn/runs", ByoaScopes.ReviewsWrite),
        new("POST", "/api/review-learn/suggestions", ByoaScopes.ReviewsWrite),
        new("GET", "/api/review-learn/proposals", ByoaScopes.ReviewsRead),
        // GitHub #204: one proposal with its A/B table only reads; the backfill classifies replies (a decision call) and records learn signals,
        // so it is a write (and the handler needs a review policy administrator).
        new("GET", "/api/review-learn/proposals/{id}", ByoaScopes.ReviewsRead),
        // The rule changes page only reads. Its actions (decision, pull-request, text) need a review policy administrator, which a key never is,
        // so they are not listed: a key is refused.
        new("GET", "/api/review-learn/changes", ByoaScopes.ReviewsRead),
        new("POST", "/api/review-learn/backfill", ByoaScopes.ReviewsWrite,
            Note: "Classifies replies without a learn signal and records signals; needs a review policy administrator."),
        // GitHub #192: the A/B eval gate starts eval runs and may merge the proposal's pull request or open a gate, so it is a write.
        new("POST", "/api/review-learn/proposals/{id}/eval", ByoaScopes.ReviewsWrite,
            Note: "Starts two eval runs of the A/B suite and may merge the proposal's pull request; needs instance-wide review access."),
        // GitHub #144: publishing a dry run posts to the code host, so it is a write; approving is also a gate-like decision.
        new("POST", "/api/review-runs/{id}/publish-dry-run", ByoaScopes.ReviewsWrite, Note: "The handler also needs reviews.approve when approve=true."),
        new("POST", "/api/review-runs/{id}/refresh", ByoaScopes.ReviewsWrite),
        // GitHub #217: generating a PR explainer deck makes a model call and stores the deck, so it is a write; reading decks is covered by
        // GET /api/review-runs/**, and the published story schema only reads.
        new("POST", "/api/review-runs/{id}/decks", ByoaScopes.ReviewsWrite, Note: "Makes one deck model call and stores the deck."),
        new("GET", "/api/review-decks/schema", ByoaScopes.ReviewsRead),
        // GitHub #218: opening a deck may make its one generation call, and regenerating a slide makes one, so both are writes.
        new("POST", "/api/review-runs/{id}/decks/open", ByoaScopes.ReviewsWrite, Note: "Serves the cached deck, else makes one deck model call."),
        new("POST", "/api/review-runs/{id}/decks/{deckId}/slides/{slide}/regenerate", ByoaScopes.ReviewsWrite, Note: "Makes one slide model call."),
        new("POST", "/api/review-runs/{id}/decks/{deckId}/slides/{slide}/open", ByoaScopes.ReviewsWrite,
            Note: "Writes a pending slide with one slide model call; a written slide makes none."),
        // GitHub #219: a deck over several pull requests serves the cached deck or makes one deck model call, so it is a write.
        new("POST", "/api/review-runs/{id}/decks/multi", ByoaScopes.ReviewsWrite, Note: "Serves the cached multi-PR deck, else makes one deck model call."),
        new("GET", "/api/review-preferences", ByoaScopes.ReviewsRead),
        new("PUT", "/api/review-preferences", ByoaScopes.ReviewsWrite),
        // GitHub #145: promotion posts the recorded review and makes the run live.
        new("POST", "/api/review-runs/{id}/promote-dry-run", ByoaScopes.ReviewsWrite, Note: "The handler also needs reviews.approve when approve=true."),
        new("POST", "/api/review-runs/{id}/reconcile", ByoaScopes.ReviewsWrite),
        new("POST", "/api/review-runs/{id}/close", ByoaScopes.ReviewsWrite),
        new("POST", "/api/review-runs/{id}/stop-round", ByoaScopes.ReviewsWrite),
        new("POST", "/api/review-runs/{id}/rounds", ByoaScopes.ReviewsWrite),
        // CARD-2540 (GitHub #297): pausing or resuming automatic rounds changes the PR's trigger override and comments on the PR.
        new("POST", "/api/review-runs/{id}/pause", ByoaScopes.ReviewsWrite),
        new("POST", "/api/review-runs/{id}/resume", ByoaScopes.ReviewsWrite),
        new("POST", "/api/review-runs/{id}/responses", ByoaScopes.ReviewsWrite),
        new("POST", "/api/review-findings/{id}/responses", ByoaScopes.ReviewsWrite),
        // GitHub #363: a retry posts the failed replies and resolves on the code host.
        new("POST", "/api/review-findings/{id}/sync/retry", ByoaScopes.ReviewsWrite),
        new("POST", "/api/review-runs/{id}/sync/retry", ByoaScopes.ReviewsWrite),
        // GitHub #190: correcting a reply's classification records a learn signal.
        new("POST", "/api/review-findings/{id}/events/{eventId}/intent", ByoaScopes.ReviewsWrite),
        new("POST", "/api/review-workflows/revisions", ByoaScopes.ReviewsWrite),
        new("GET", "/api/review-runs/**", ByoaScopes.ReviewsRead),
        new("GET", "/api/review-queue", ByoaScopes.ReviewsRead),
        new("GET", "/api/review-me", ByoaScopes.ReviewsRead),
        new("GET", "/api/review-workflows/**", ByoaScopes.ReviewsRead),
        new("GET", "/api/review-triggers", ByoaScopes.ReviewsRead),
        new("GET", "/api/review-triggers/coverage", ByoaScopes.ReviewsRead),
        new("GET", "/api/review-triggers/repos", ByoaScopes.ReviewsRead),
        new("PUT", "/api/review-triggers/repos/{repositoryId}/enrollment", ByoaScopes.ReviewsWrite),
        new("GET", "/api/review-triggers/rules/{scope}/{key}", ByoaScopes.ReviewsRead),
        new("GET", "/api/review-triggers/rules/{scope}/{key}/revisions", ByoaScopes.ReviewsRead),
        new("PUT", "/api/review-triggers/rules/{scope}/{key}", ByoaScopes.ReviewsWrite),
        new("DELETE", "/api/review-triggers/rules/{scope}/{key}", ByoaScopes.ReviewsWrite),
        new("POST", "/api/review-triggers/explain", ByoaScopes.ReviewsRead),
        new("GET", "/api/review-context/map", ByoaScopes.ReviewsRead),
        new("PUT", "/api/review-context/map/pins", ByoaScopes.ReviewsWrite),
        new("DELETE", "/api/review-context/map/pins", ByoaScopes.ReviewsWrite),
        new("GET", "/api/review-sources/**", ByoaScopes.ReviewsRead),
        new("GET", "/api/review-layers/**", ByoaScopes.ReviewsRead),
        new("GET", "/api/review-polling", ByoaScopes.ReviewsRead),
        // GitHub #242: the configuration guides' "Check it" reads: a repo's flows at a commit, its environments, a PR's screens run and the
        // scenario book.
        new("GET", "/api/flows", ByoaScopes.ReviewsRead),
        new("GET", "/api/environments", ByoaScopes.ReviewsRead),
        new("GET", "/api/screens", ByoaScopes.ReviewsRead),
        new("GET", "/api/scenarios", ByoaScopes.ReviewsRead),

        // Cards: projects, boards and cards. Spawning work from a card is an agents write.
        new("POST", "/api/cards/{id}/spawn", ByoaScopes.AgentsWrite),
        new("POST", "/api/cards/{id}/pr", ByoaScopes.AgentsWrite),
        new("POST", "/api/cards/{id}/diagnose", ByoaScopes.AgentsWrite),
        new("GET", "/api/cards/**", ByoaScopes.CardsRead),
        new("GET", "/api/boards/**", ByoaScopes.CardsRead),
        new("GET", "/api/projects/**", ByoaScopes.CardsRead),
        new("PATCH", "/api/cards/{id}", ByoaScopes.CardsWrite),
        new("PATCH", "/api/cards/{id}/content", ByoaScopes.CardsWrite),
        new("PATCH", "/api/cards/{id}/position", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/archive", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/unarchive", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/reopen", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/comments", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/discussion", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/relationships", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/relationships/{relationshipId}/remove", ByoaScopes.CardsWrite),
        new("POST", "/api/boards/{id}/cards", ByoaScopes.CardsWrite),
        new("POST", "/api/boards/{id}/card-order", ByoaScopes.CardsWrite),
        // GitHub #182: grills on cards (start, the agent's patch, answers, threads, settling, follow-ups, the hosted page's sends),
        // proposed card changes and agent pages are card writes; the skill, its upstream and the inbox are reads.
        new("POST", "/api/cards/{id}/grill", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/grill/{sessionId}/patch", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/grill/{sessionId}/resume", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/grill/{sessionId}/answers", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/grill/{sessionId}/questions", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/grill/{sessionId}/questions/{questionId}/thread", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/grill/{sessionId}/questions/{questionId}/settle", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/grill/{sessionId}/questions/{questionId}/options", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/grill/{sessionId}/questions/{questionId}/reopen", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/grill/{sessionId}/propose", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/grill/{sessionId}/page/send", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/grill/{sessionId}/page/theme", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/proposals", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/proposals/{proposalId}/accept", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/proposals/{proposalId}/reject", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/agent-pages", ByoaScopes.CardsWrite),
        new("POST", "/api/cards/{id}/agent-pages/{name}/bridge", ByoaScopes.CardsWrite),
        new("GET", "/api/card-grill/**", ByoaScopes.CardsRead),
        new("GET", "/api/inbox", ByoaScopes.CardsRead),
        new("POST", "/api/inbox/{itemId}/read", ByoaScopes.CardsWrite),
        // GitHub #183: the asks inbox sits with the inbox. Acting on a review gate's ask also needs reviews.approve (the handler asks).
        new("GET", "/api/asks/**", ByoaScopes.CardsRead),
        new("POST", "/api/asks", ByoaScopes.CardsWrite),
        new("POST", "/api/asks/{id}/act", ByoaScopes.CardsWrite),
        new("POST", "/api/asks/{id}/reply", ByoaScopes.CardsWrite),
        // GitHub #183 phase 2: a key may list (GET /api/asks/** above), toggle and revoke chat links, but never make a link code:
        // linking binds a chat account to the person, which takes the signed-in person.
        new("POST", "/api/asks/links/code", null, Denied: true, Note: "Linking a chat account takes a signed-in person, not a BYOA key."),
        new("POST", "/api/asks/links", null, Denied: true, Note: "An instance administrator links a chat account; never a BYOA key."),
        new("PUT", "/api/asks/links/{id}", ByoaScopes.CardsWrite),
        new("DELETE", "/api/asks/links/{id}", ByoaScopes.CardsWrite),
        // GitHub #183 phase 3: the ask preferences (read under GET /api/asks/** above).
        new("PUT", "/api/asks/preferences", ByoaScopes.CardsWrite),
        // GitHub #183 grill Q8: the chat smoke test sends to the person's own linked accounts, so it takes the signed-in person.
        new("POST", "/api/asks/smoke-test", null, Denied: true, Note: "The chat smoke test takes a signed-in person (or the operator token), not a BYOA key."),

        // Agents: agents, agent tasks and sessions.
        new("GET", "/api/agents/**", ByoaScopes.AgentsRead),
        new("GET", "/api/agent-tasks/**", ByoaScopes.AgentsRead),
        new("GET", "/api/sessions/**", ByoaScopes.AgentsRead),
        new("POST", "/api/agents/{id}/start", ByoaScopes.AgentsWrite),
        new("POST", "/api/agents/{id}/stop", ByoaScopes.AgentsWrite),
        new("POST", "/api/agents/{id}/queue", ByoaScopes.AgentsWrite),
        new("PATCH", "/api/agents/{id}/queue", ByoaScopes.AgentsWrite),
        new("DELETE", "/api/agents/{id}/queue/{cardId}", ByoaScopes.AgentsWrite),
        new("POST", "/api/agent-tasks", ByoaScopes.AgentsWrite),
        new("POST", "/api/agent-tasks/{id}/reply", ByoaScopes.AgentsWrite),
        new("POST", "/api/agent-tasks/{id}/continue", ByoaScopes.AgentsWrite),
        new("POST", "/api/agent-tasks/{id}/cancel", ByoaScopes.AgentsWrite),
        new("POST", "/api/agent-tasks/{id}/retry", ByoaScopes.AgentsWrite),
        new("POST", "/api/agent-tasks/{id}/read", ByoaScopes.AgentsWrite),
        new("POST", "/api/sessions/{id}/messages", ByoaScopes.AgentsWrite),
        new("POST", "/api/sessions/{id}/input", ByoaScopes.AgentsWrite),

        // GitHub #185: schedules. A key reaches only its owner's own agents and cards (403 schedule_target_forbidden
        // otherwise); the handler also needs schedules.spend (or experiments.run) for a schedule that spends on each fire, and
        // cards.write for a card schedule.
        new("GET", "/api/schedules/**", ByoaScopes.SchedulesRead),
        new("POST", "/api/schedules/preview", ByoaScopes.SchedulesRead),
        new("POST", "/api/schedules", ByoaScopes.SchedulesWrite,
            Note: "Delegate and ReviewRun schedules and card starts also need schedules.spend (or experiments.run) and acceptSpend; a Command schedule needs a key acting for an admin."),
        new("PATCH", "/api/schedules/{id}", ByoaScopes.SchedulesWrite),
        new("DELETE", "/api/schedules/{id}", ByoaScopes.SchedulesWrite),
        new("POST", "/api/schedules/{id}/fire-now", ByoaScopes.SchedulesWrite),
        // GitHub #257: "Got it" on a changed or failed Command run (the schedule's creator or an admin).
        new("POST", "/api/schedules/{id}/fires/{n}/seen", ByoaScopes.SchedulesWrite),
    ];

    /// <summary>The rule for one request, or a refusal when no rule names it.</summary>
    public static ByoaRouteDecision Resolve(string method, string path)
    {
        var segments = Split(path);
        foreach (var rule in Rules)
        {
            if (rule.Method != "*" && !string.Equals(rule.Method, method, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!Matches(Split(rule.Pattern), segments))
                continue;
            if (rule.Denied)
                return new ByoaRouteDecision(true, true, null, rule.Note ?? OutOfReach);
            return new ByoaRouteDecision(true, false, rule.Scope, null);
        }

        var first = segments.Length > 0 ? segments[0] : string.Empty;
        if (!string.Equals(first, "api", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(first, "hubs", StringComparison.OrdinalIgnoreCase))
            return new ByoaRouteDecision(true, false, null, null);

        return new ByoaRouteDecision(false, false, null,
            $"{method.ToUpperInvariant()} {path} is not open to BYOA keys. GET /api/byoa/scopes lists the routes a key may call.");
    }

    /// <summary>The rows that need <paramref name="scope"/>, for the scopes listing.</summary>
    public static IReadOnlyList<string> RoutesFor(string scope) =>
        Rules.Where(r => !r.Denied && r.Scope == scope).Select(r => $"{r.Method} {r.Pattern}").ToList();

    private static string[] Split(string path) =>
        path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static bool Matches(string[] pattern, string[] path)
    {
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == "**")
                return i == pattern.Length - 1;
            if (i >= path.Length)
                return false;
            if (pattern[i].StartsWith('{') && pattern[i].EndsWith('}'))
                continue;
            if (!string.Equals(pattern[i], path[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return pattern.Length == path.Length;
    }
}
