using System.Globalization;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #183 phase 1 (docs/features/015-actionable-asks/design.md): asks, the actionable updates out of Antiphon. Producers open
/// them through <see cref="IAskService"/>; people list them in the inbox and act with the kind's actions (parsed here, the same for
/// every channel) or a free-text prompt. An action is applied only by a recipient, through the subject's own service with the same
/// checks as the API (a gate decision is <see cref="ReviewService.DecideAsync"/> as the viewer), and an ask is answered once: a
/// second answer gets "already answered by X at T". Prompts and <c>/explain</c> go to the subject's agent (<see cref="IAskAgent"/>)
/// at once (the sweep retries one no agent could take yet), and the reply comes back into the ask's thread. The sweep also opens asks for open review gates, closes the
/// ones settled elsewhere, and applies expiry and escalation.
/// </summary>
public sealed class AskService(
    IAskStore store,
    IServiceProvider services,
    IOptions<AskSettings> settings,
    IOptions<ReviewSettings> reviewSettings,
    TimeProvider time,
    ILogger<AskService> logger,
    ReviewIdentityMapper? identities = null) : IAskService
{
    internal const string GateIdentityKey = "loginIdentities";
    internal const string GateIdentityParagraph =
        "\n\nGitHub logins and the identities that map to them (this does not add a recipient):\n";

    public const string System = "antiphon";
    public const int MaxText = 20_000;
    private const int MaxReason = 4000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // ---- the producer port ----

    public async Task<Ask> OpenAsync(OpenAskRequest request, CancellationToken ct)
    {
        if (await store.FindByDedupeKeyAsync(request.DedupeKey, ct) is { } existing)
            return existing;
        var now = Now();
        var recipients = request.Recipients
            .Where(r => !string.IsNullOrWhiteSpace(r.Login))
            .GroupBy(r => r.Login.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => new AskRecipient { Id = Guid.NewGuid(), Login = g.Key, Reason = Cap(g.First().Reason, 500), AddedAt = now })
            .ToList();
        var window = request.ExpiresIn ?? Window(request.Kind);
        var kindSettings = settings.Value.For(request.Kind);
        var ask = new Ask
        {
            Id = Guid.NewGuid(),
            Version = 1,
            Kind = request.Kind,
            SubjectKind = request.SubjectKind,
            SubjectId = request.SubjectId,
            SubjectLink = request.SubjectLink,
            Title = Cap(request.Title, 500),
            Body = request.Body,
            ActionsJson = JsonSerializer.Serialize(request.Actions, Json),
            AllowsPrompt = request.AllowsPrompt,
            State = AskState.Open,
            ExpiresAt = window is { } w && w > TimeSpan.Zero ? now + w : null,
            Escalation = kindSettings.Escalation ?? AskKindSettings.Expire,
            DedupeKey = request.DedupeKey,
            DataJson = JsonSerializer.Serialize(request.Data ?? new Dictionary<string, string?>(), Json),
            CreatedBy = request.CreatedBy,
            CreatedAt = now,
            UpdatedAt = now,
            Recipients = recipients,
        };
        ask.NextDueAt = NextDue(ask, kindSettings);
        ask.Thread.Add(Entry(ask, 1, now, request.CreatedBy, System, "note",
            recipients.Count == 0
                ? "Opened; nobody could be found to ask."
                : "Opened; asked " + string.Join(", ", recipients.Select(r => $"{r.Login} ({r.Reason})")) + "."));
        if (await store.TryAddAsync(ask, ct))
            return ask;
        return await store.FindByDedupeKeyAsync(request.DedupeKey, ct) ?? throw new ConflictException("The ask could not be opened.", "ask_open_conflict");
    }

    public async Task CloseAsync(Guid askId, string? answeredBy, string? answerActionId, string reason, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var ask = await store.FindAsync(askId, tracked: true, ct);
            if (ask is null || ask.State != AskState.Open)
                return;
            var now = Now();
            if (answeredBy is not null)
            {
                ask.State = AskState.Answered;
                ask.AnsweredBy = answeredBy;
                ask.AnsweredAt = now;
                ask.AnswerActionId = answerActionId;
            }
            else
            {
                ask.State = AskState.Cancelled;
            }

            ask.ClosedReason = Cap(reason, 1000);
            Touch(ask, now, System, System, "note", reason);
            if (await store.TrySaveAsync(ct))
                return;
        }
    }

    // ---- the inbox ----

    public async Task<IReadOnlyList<AskDto>> ListAsync(string viewer, string? state, int? limit, CancellationToken ct)
    {
        IReadOnlyCollection<AskState>? states = (state ?? "open").Trim().ToLowerInvariant() switch
        {
            "open" => [AskState.Open],
            "history" => [AskState.Answered, AskState.Expired, AskState.Cancelled],
            "all" => null,
            var named when Enum.TryParse<AskState>(named, ignoreCase: true, out var one) => [one],
            var other => throw new ValidationException("state", $"state is open, history, all, answered, expired or cancelled, not '{other}'."),
        };
        var asks = await store.ListForRecipientAsync(viewer, states, Math.Clamp(limit ?? 50, 1, 200), ct);
        return asks.Select(a => ToDto(a, viewer, includeThread: false)).ToList();
    }

    public async Task<AskDto> GetAsync(Guid id, string viewer, CancellationToken ct)
    {
        var ask = await store.FindAsync(id, tracked: false, ct);
        if (ask is null || !CanSee(ask, viewer))
            throw new NotFoundException("Ask", id);
        return ToDto(ask, viewer, includeThread: true);
    }

    /// <summary>
    /// A person acts on an ask: a command as typed or a button. Refusals (not asked here, the subject's own permission check, already
    /// answered) are recorded in the thread and nothing else changes. <paramref name="requireScope"/> lets a BYOA key's request also
    /// need the subject's scope (deciding a gate needs <c>reviews.approve</c>).
    /// </summary>
    public async Task<AskActResultDto> ActAsync(Guid id, string viewer, AskActRequest request, Action<string>? requireScope, CancellationToken ct)
    {
        var channel = Channel(request.Channel);
        var ask = await store.FindAsync(id, tracked: false, ct) ?? throw new NotFoundException("Ask", id);
        var actions = Actions(ask);
        var command = AskActions.Parse(request.Text, request.ActionId, request.Reason, actions);
        if (command is AskCommand.Unknown unknown)
            throw new BadRequestException(unknown.Message, "ask_command_unknown");
        if (!IsRecipient(ask, viewer))
        {
            var who = ask.Recipients.Count == 0 ? "nobody is asked" : "who can act: " + string.Join(", ", ask.Recipients.Select(r => r.Login));
            var link = ask.SubjectLink is null ? "" : $" Act on the subject itself at {ask.SubjectLink} if you may.";
            var refusal = $"{viewer} is not asked here ({who}).{link}";
            await AuditAsync(ask, viewer, channel, refusal, command is AskCommand.Act a ? a.Action.Id : null, ct);
            throw new ForbiddenException(refusal, "ask_not_recipient");
        }

        switch (command)
        {
            case AskCommand.Help:
                return new AskActResultDto(false, AskActions.HelpText(actions, ask.AllowsPrompt), ToDto(ask, viewer, includeThread: true));
            case AskCommand.Explain explain:
                return await PromptAsync(ask.Id, viewer, channel, explain.Text is null ? "/explain" : $"/explain {explain.Text}", ct);
            case AskCommand.Prompt prompt:
                if (!ask.AllowsPrompt)
                    throw new BadRequestException("This ask takes no free text. " + AskActions.HelpText(actions, false), "ask_prompt_not_allowed");
                return await PromptAsync(ask.Id, viewer, channel, Cap(prompt.Text, MaxText), ct);
            case AskCommand.Defer defer:
                return await DeferAsync(ask.Id, viewer, channel, defer.For, ct);
        }

        var act = (AskCommand.Act)command;
        if (ask.State != AskState.Open)
        {
            var refusal = Closed(ask);
            await AuditAsync(ask, viewer, channel, refusal, act.Action.Id, ct);
            throw new ConflictException(refusal, "ask_already_answered");
        }

        if (request.Version is { } seen && seen != ask.Version && !actions.Any(a => a.Id == act.Action.Id))
            throw new ConflictException($"The ask changed (version {seen} is now {ask.Version}) and no longer offers {act.Action.Id}; reload it.", "ask_version_stale");

        var data = Data(ask);
        string reply;
        try
        {
            reply = await ApplyAsync(ask, data, act.Action, act.Reason, viewer, requireScope, ct);
        }
        catch (HttpException e) when (e.StatusCode is 403 or 409 or 400)
        {
            await AuditAsync(ask, viewer, channel, $"Refused: {e.Message}", act.Action.Id, ct);
            throw;
        }

        var after = await RecordAnswerAsync(ask.Id, viewer, channel, act.Action, act.Reason, reply, ct);
        return new AskActResultDto(true, reply, ToDto(after, viewer, includeThread: true));
    }

    /// <summary>An agent's reply to a prompt: it goes into the thread, and the oldest prompt it answers stops waiting.</summary>
    public async Task<AskDto> ReplyAsync(Guid id, string author, AskReplyRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Text))
            throw new ValidationException(nameof(request.Text), "A reply needs its text.");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var ask = await store.FindAsync(id, tracked: true, ct) ?? throw new NotFoundException("Ask", id);
            if (!ask.Thread.Any(t => t.Kind == "prompt"))
                throw new ConflictException("Nobody asked anything on this ask; there is nothing to reply to.", "ask_no_prompt");
            if (ask.Thread.Where(t => t.Kind == "prompt" && t.Pending).OrderBy(t => t.Seq).FirstOrDefault() is { } waiting)
                waiting.Pending = false;
            Touch(ask, Now(), author, "agent", "reply", Cap(request.Text.Trim(), MaxText));
            if (await store.TrySaveAsync(ct))
                return ToDto((await store.FindAsync(id, tracked: false, ct))!, author, includeThread: true);
        }

        throw new ConflictException("The ask kept changing; try again.", "ask_busy");
    }

    /// <summary><c>POST /api/asks</c>: an agent (or anyone) asks people a question; the answer goes back to its session.</summary>
    public async Task<AskDto> CreateAsync(CreateAskRequest request, string viewer, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Title))
            throw new ValidationException(nameof(request.Title), "An ask needs a title.");
        var recipients = (request.Recipients ?? []).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).ToList();
        if (recipients.Count == 0)
            throw new ValidationException(nameof(request.Recipients), "Name at least one person to ask.");
        var id = Guid.NewGuid();
        var opened = await OpenAsync(new OpenAskRequest(
            AskKinds.AgentQuestion, "agent-session", request.ReplySessionId?.ToString("D") ?? viewer, request.Link,
            request.Title.Trim(), request.Body?.Trim() ?? "", AskActions.AgentQuestion(request.Options),
            recipients.Select(r => new AskRecipientDto(r, $"asked by {viewer}")).ToList(),
            $"agent-question:{id:D}", viewer, request.AllowsPrompt,
            new Dictionary<string, string?> { ["replySessionId"] = request.ReplySessionId?.ToString("D") },
            request.ExpiresInMinutes is { } minutes ? TimeSpan.FromMinutes(Math.Clamp(minutes, 0, 60 * 24 * 30)) : null), ct);
        return ToDto(opened, viewer, includeThread: true);
    }

    // ---- the sweep ----

    /// <summary>One pass: open asks for open gates, close the ones settled elsewhere, expire and escalate, hand prompts to agents.</summary>
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        if (!settings.Value.Enabled)
            return 0;
        var changes = 0;
        IReadOnlyDictionary<string, IReadOnlySet<string>>? members = null;
        foreach (var gate in await store.ListOpenGatesWithoutAskAsync(50, ct))
        {
            members ??= await TeamMembersAsync(ct);
            await OpenAsync(GateAsk(gate, members), ct);
            changes++;
        }

        foreach (var settled in await store.ListSettledGateAsksAsync(50, ct))
        {
            await CloseAsync(settled.AskId, settled.Decision is null ? null : settled.DecidedBy ?? System, DecisionAction(settled.Decision),
                settled.Decision is null ? "The gate was superseded (a newer round or a closed run); nothing to decide here."
                    : $"Decided on the gate itself: {settled.Decision} by {settled.DecidedBy}.", ct);
            changes++;
        }

        // Phase 3: posted findings to their PR authors, and the finding asks settled another way.
        changes += await OpenFindingAsksAsync(ct);
        foreach (var settled in await store.ListSettledFindingAsksAsync(50, ct))
        {
            var person = settled.LastActor is { } actor && !string.Equals(actor, System, StringComparison.OrdinalIgnoreCase)
                         && !ReviewThreadSync.IsPostingIdentity(actor, null)
                ? actor
                : null;
            if (settled.Status == ReviewFindingStatus.Open)
                await CloseAsync(settled.AskId, null, null, $"The review was {settled.RunStatus.ToString().ToLowerInvariant()}; nothing to answer here.", ct);
            else
                await CloseAsync(settled.AskId, person, person is null ? null : FindingAction(settled.Status),
                    $"Settled on the finding itself: {settled.Status}{(settled.LastActor is null ? "" : $" ({settled.LastActor})")}.", ct);
            changes++;
        }

        foreach (var id in await store.ListDueAsync(Now(), 50, ct))
            changes += await EscalateAsync(id, ct) ? 1 : 0;
        foreach (var id in await store.ListWithPendingPromptsAsync(20, ct))
            changes += await HandPromptsAsync(id, ct);
        // Phase 2: the chat router (in process, so it needs no Kafka events): deliver to linked accounts, edit changed copies.
        if (services.GetService<AskChatService>() is { } chat)
            changes += await chat.RouteAsync(ct);
        return changes;
    }

    // ---- review gate asks ----

    /// <summary>
    /// GitHub #360: each team's effective members (synced, with manual includes and excludes applied), as <c>author:@org/team</c> reads
    /// them; empty when no store is registered or the read fails.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, IReadOnlySet<string>>> TeamMembersAsync(CancellationToken ct)
    {
        var members = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);
        if (services.GetService<IReviewCostReportStore>() is not { } teams)
            return members;
        try
        {
            foreach (var team in (await teams.TeamMembersAsync(ct)).GroupBy(m => ReviewRunQuery.TeamKey(m.TeamKey)))
                members[team.Key] = team.Select(m => m.Login).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Gate asks: team memberships could not be read; asking Review:Viewers team members only");
        }

        return members;
    }

    internal OpenAskRequest GateAsk(AskGateCandidate gate, IReadOnlyDictionary<string, IReadOnlySet<string>>? members = null)
    {
        var review = reviewSettings.Value;
        var recipients = new List<AskRecipientDto>();
        bool NotAuthor(string login) => !string.Equals(login, gate.AuthorLogin, StringComparison.OrdinalIgnoreCase);
        // GitHub #360: a service account (Review:RunsList:ServiceAccounts) is never asked, as a code owner or a team member.
        var serviceAccounts = review.RunsList.EffectiveServiceAccounts;
        bool Askable(string login) => !string.IsNullOrWhiteSpace(login) && NotAuthor(login) && !ReviewAuthorResolution.Matches(login, serviceAccounts);
        var teams = new[] { gate.TeamKey }.Concat(gate.OwnerTeams).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // GitHub #360: a team's members are its synced members (with overrides) and the Review:Viewers logins that list it.
        IEnumerable<string> MembersOf(string team) =>
            review.Viewers.Where(v => v.Value.Teams.Contains(team, StringComparer.OrdinalIgnoreCase)).Select(v => v.Key)
                .Concat(members?.GetValueOrDefault(ReviewRunQuery.TeamKey(team)) ?? (IEnumerable<string>)[])
                .Where(Askable).Distinct(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(gate.AssigneeLogin) && NotAuthor(gate.AssigneeLogin))
            recipients.Add(new(gate.AssigneeLogin, ReviewGateAskReasons.Assigned));
        if (recipients.Count == 0)
        {
            recipients.AddRange(gate.OwnerUsers.Where(Askable).Select(u => new AskRecipientDto(u, ReviewGateAskReasons.CodeOwner)));
            foreach (var team in teams)
                recipients.AddRange(MembersOf(team).Where(l => !recipients.Any(r => string.Equals(r.Login, l, StringComparison.OrdinalIgnoreCase)))
                    .Select(l => new AskRecipientDto(l, $"on team {team}")));
        }

        if (recipients.Count == 0 && !string.IsNullOrWhiteSpace(gate.StartedBy) && NotAuthor(gate.StartedBy))
            recipients.Add(new(gate.StartedBy, "started the review"));

        // The grill's Q7: after 24h unanswered, the ask widens to the gate's code owners and team (whoever is not asked yet).
        var widen = gate.OwnerUsers.Where(Askable).ToList();
        foreach (var team in teams)
            widen.AddRange(MembersOf(team));
        var widenTo = widen.Where(l => !string.IsNullOrWhiteSpace(l)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var kind = GateLabel(gate.Kind);
        var pr = gate.PrNumber is { } n ? $"{gate.Repo}#{n}" : gate.Repo;
        var link = RunLink(gate.RunId);
        var body = new StringBuilder();
        body.Append("**").Append(gate.Title).Append("** (").Append(pr).Append(") by ").Append(gate.AuthorLogin).Append("\n\n");
        body.Append("The ").Append(kind).Append(" is waiting for a person");
        if (gate.Reasons.Count > 0)
        {
            body.Append(" because:\n");
            foreach (var reason in gate.Reasons)
                body.Append("- ").Append(reason).Append('\n');
        }
        else
        {
            body.Append(".\n");
        }

        body.Append("\n[Open the review in Antiphon](").Append(link).Append(')');
        var data = new Dictionary<string, string?>
        {
            ["runId"] = gate.RunId.ToString("D"), ["gateId"] = gate.GateId.ToString("D"), ["gateKind"] = gate.Kind.ToString(),
            ["repo"] = gate.Repo, ["pr"] = gate.PrNumber?.ToString(), ["author"] = gate.AuthorLogin,
            ["widenTo"] = widenTo.Count == 0 ? null : string.Join(",", widenTo),
        };
        RecordGateIdentities(gate, body, data);
        return new OpenAskRequest(
            AskKinds.ReviewGate, AskSubjectKinds.ReviewGate, gate.GateId.ToString("D"), link,
            $"{pr}: {kind} - {gate.Title}", body.ToString(), AskActions.ReviewGate(gate.Kind), recipients,
            $"review-gate:{gate.GateId:D}", System, AllowsPrompt: true, Data: data);
    }

    private void RecordGateIdentities(AskGateCandidate gate, StringBuilder body, Dictionary<string, string?> data)
    {
        if (identities is null)
            return;

        var logins = new[] { gate.AssigneeLogin }.Concat(gate.OwnerUsers)
            .Where(login => !string.IsNullOrWhiteSpace(login))
            .Select(login => login!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var entries = new List<string>();
        foreach (var login in logins)
        {
            var matches = identities.Lookup(login).Identities;
            if (matches.Count == 0)
                continue;

            body.Append(entries.Count == 0 ? GateIdentityParagraph : "\n");
            body.Append(IdentityText(login)).Append(": ")
                .AppendJoin(", ", matches.Select(match => $"{IdentityText(match.Identity)} ({match.Source})"));
            entries.Add($"{login}={string.Join(",", matches.Select(match => $"{match.Identity}:{match.Source}"))}");
        }
        if (entries.Count > 0)
            data[GateIdentityKey] = string.Join(";", entries);
    }

    private static string IdentityText(string value)
    {
        if (value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-') &&
            !value.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            return value;

        // Keep the code span for Slack and Telegram. Teams reads Markdown delimiters inside it.
        var text = new StringBuilder(value.Length + 2).Append('`');
        foreach (var c in value)
        {
            if (c is '`' or '[' or ']' or '(' or ')' or '*' or '_' || char.IsControl(c) ||
                char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                text.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            else
                text.Append(c);
        }
        return text.Append('`').ToString();
    }

    private string RunLink(Guid runId)
    {
        var baseUrl = reviewSettings.Value.PublicBaseUrl?.TrimEnd('/');
        return $"{baseUrl}/reviews/{runId:D}";
    }

    private static string GateLabel(ReviewGateKind kind) => kind switch
    {
        ReviewGateKind.ApprovalGate => "approval gate",
        ReviewGateKind.MergeGate => "merge gate",
        ReviewGateKind.DisputedFindings => "disputed findings gate",
        ReviewGateKind.LearnProposal => "learn proposal gate",
        _ => "review gate",
    };

    private static string? DecisionAction(ReviewGateDecision? decision) => decision switch
    {
        ReviewGateDecision.Approve => "accept",
        ReviewGateDecision.Close => "reject",
        ReviewGateDecision.AnotherRound => "another-round",
        _ => null,
    };

    // ---- review finding asks (phase 3) ----

    /// <summary>
    /// Opens a <c>review-finding</c> ask for each posted finding at or above the author's minimum severity (their own, else the
    /// repository's; Minor by default, the grill's Q5), to the PR author, when the author has a linked chat account and has not opted
    /// out. Per run and round at most the author's own cap, else <c>MaxPerPullRequestRound</c>, asks (the most severe first); the last
    /// one carries a digest line naming the rest, which are not sent. An author on digest-only delivery gets them listed in a digest.
    /// </summary>
    internal async Task<int> OpenFindingAsksAsync(CancellationToken ct)
    {
        var findings = settings.Value.Findings;
        if (!findings.Enabled && !findings.Repos.Values.Any(r => r?.Enabled == true))
            return 0;
        var since = Now().AddHours(-Math.Max(1, findings.LookbackHours));
        // Every severity is read: an author's own minimum may be below the repository's.
        var candidates = (await store.ListFindingsWithoutAskAsync(ReviewSeverity.Nit, since, 500, ct))
            .Where(c => !c.RoundHasAsk && findings.EnabledFor(c.Repo) && !string.IsNullOrWhiteSpace(c.AuthorLogin))
            .ToList();
        if (candidates.Count == 0)
            return 0;
        var authors = candidates.Select(c => c.AuthorLogin).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var preferences = (await store.ListPreferencesAsync(authors, ct)).ToDictionary(p => p.Login, StringComparer.OrdinalIgnoreCase);
        // An author with no Antiphon login or no linked chat account gets nothing: the PR thread stays their channel.
        var linked = services.GetService<IAskChatStore>() is { } chat
            ? (await chat.ListActiveLinksAsync(authors, ct)).Select(l => l.Login).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : [];
        var opened = 0;
        foreach (var round in candidates.Where(c => linked.Contains(c.AuthorLogin)).GroupBy(c => (c.RunId, c.Round)))
        {
            var author = round.First().AuthorLogin;
            var preference = preferences.GetValueOrDefault(author);
            if (preference is { FindingAsks: false })
                continue;
            var min = preference?.FindingMinSeverity ?? findings.MinSeverityFor(round.First().Repo);
            var max = Math.Max(1, preference?.FindingMaxPerRound ?? findings.MaxPerPullRequestRound);
            var delivery = preference?.FindingDelivery ?? AskFindingSettings.DeliveryEach;
            var ordered = round.Where(c => c.Severity >= min)
                .OrderByDescending(c => c.Severity).ThenBy(c => c.CreatedAt).ThenBy(c => c.Key, StringComparer.Ordinal).ToList();
            var send = ordered.Take(max).ToList();
            var rest = ordered.Skip(max).ToList();
            for (var i = 0; i < send.Count; i++)
            {
                await OpenAsync(FindingAsk(send[i], i == send.Count - 1 ? rest : [], delivery), ct);
                opened++;
            }
        }

        return opened;
    }

    internal OpenAskRequest FindingAsk(AskFindingCandidate finding, IReadOnlyList<AskFindingCandidate> rest, string delivery = AskFindingSettings.DeliveryEach)
    {
        var pr = finding.PrNumber is { } n ? $"{finding.Repo}#{n}" : finding.Repo;
        var link = ReviewRunUrl.FindingLink(reviewSettings.Value.PublicBaseUrl, finding.RunId, finding.Key) ?? RunLink(finding.RunId);
        var severity = finding.Severity.ToString().ToLowerInvariant();
        var body = new StringBuilder();
        body.Append("Antiphon's review of **").Append(finding.PrTitle).Append("** (").Append(pr).Append(") raised a ").Append(severity)
            .Append(" finding on your pull request");
        if (!string.IsNullOrWhiteSpace(finding.FilePath))
            body.Append(" at `").Append(finding.FilePath).Append(finding.LineStart is { } line ? $":{line}" : "").Append('`');
        body.Append(":\n\n**").Append(finding.Key).Append(": ").Append(finding.Title).Append("**\n\n").Append(Cap(finding.Body.Trim(), 1500)).Append("\n\n");
        if (finding.ThreadUrl is { } thread)
            body.Append("[The PR thread](").Append(thread).Append(") · ");
        body.Append("[The finding in Antiphon](").Append(link).Append(')');
        if (rest.Count > 0)
        {
            body.Append("\n\nAlso in round ").Append(finding.Round).Append(", not sent here: ").Append(rest.Count).Append(" more (")
                .Append(string.Join("; ", rest.Take(5).Select(r => $"{r.Key} {r.Severity.ToString().ToLowerInvariant()}: {Cap(r.Title, 80)}")))
                .Append(rest.Count > 5 ? "; ..." : "").Append("). See them on the PR.");
        }

        return new OpenAskRequest(
            AskKinds.ReviewFinding, "review-finding", finding.FindingId.ToString("D"), link,
            $"{pr} {finding.Key} ({severity}): {finding.Title}", body.ToString(), AskActions.ReviewFinding(),
            [new AskRecipientDto(finding.AuthorLogin, "author of the pull request")],
            $"review-finding:{finding.RunId:D}:{finding.Round}:{finding.FindingId:D}", System, AllowsPrompt: true,
            new Dictionary<string, string?>
            {
                ["runId"] = finding.RunId.ToString("D"), ["findingId"] = finding.FindingId.ToString("D"), ["findingKey"] = finding.Key,
                ["severity"] = finding.Severity.ToString(), ["checkId"] = finding.CheckId, ["repo"] = finding.Repo, ["pr"] = finding.PrNumber?.ToString(),
                ["author"] = finding.AuthorLogin, ["round"] = finding.Round.ToString(CultureInfo.InvariantCulture),
                ["digest"] = rest.Count == 0 ? null : string.Join(",", rest.Select(r => r.Key)),
                ["delivery"] = delivery,
            });
    }

    private static string? FindingAction(ReviewFindingStatus status) => status switch
    {
        ReviewFindingStatus.Fixed or ReviewFindingStatus.WillFix or ReviewFindingStatus.Accepted => "fixed",
        ReviewFindingStatus.Disputed => "dispute",
        ReviewFindingStatus.Dismissed or ReviewFindingStatus.Deferred => "wontfix",
        _ => null,
    };

    // ---- the self-check (the grill's Q8) ----

    /// <summary>What is missing or inconsistent in the ask settings (logged at startup, the smoke test's first hop); empty when fine.</summary>
    public IReadOnlyList<string> SelfCheck()
    {
        var messaging = services.GetService<IOptions<Antiphon.Messaging.Client.AntiphonMessagingOptions>>()?.Value;
        return settings.Value.SelfCheck(reviewSettings.Value.PublicBaseUrl,
            messaging is { Enabled: true } && !string.IsNullOrWhiteSpace(messaging.BootstrapServers));
    }

    // ---- preferences (phase 3) ----

    public async Task<AskPreferencesDto> GetPreferencesAsync(string login, CancellationToken ct)
    {
        var stored = await store.FindPreferenceAsync(login, ct);
        return ToDto(stored);
    }

    public async Task<AskPreferencesDto> SetPreferencesAsync(string login, UpdateAskPreferencesRequest request, CancellationToken ct)
    {
        var stored = await store.FindPreferenceAsync(login, ct) ?? new AskPreference { Login = login };
        if (request.FindingAsks is { } findingAsks)
            stored.FindingAsks = findingAsks;
        // GitHub #284: opt out of (or back into) the personal review chaser.
        if (request.Chasers is { } chasers)
            stored.Chasers = chasers;
        // GitHub #298: opt in to (or out of) the personal review stats digest.
        if (request.StatsDigests is { } statsDigests)
            stored.StatsDigests = statsDigests;
        // The grill's Q5: how the person receives findings, their own per-round cap and their own minimum severity.
        if (request.FindingDelivery is { } delivery)
        {
            stored.FindingDelivery = delivery.Trim().ToLowerInvariant() switch
            {
                "" => null,
                AskFindingSettings.DeliveryEach => AskFindingSettings.DeliveryEach,
                AskFindingSettings.DeliveryDigest => AskFindingSettings.DeliveryDigest,
                _ => throw new ValidationException("findingDelivery",
                    "findingDelivery is each (one message per finding) or digest (listed in a digest only, answered in the inbox)."),
            };
        }

        if (request.FindingMaxPerRound is { } cap)
        {
            if (cap is < 0 or > AskFindingSettings.MaxPersonalCap)
                throw new ValidationException("findingMaxPerRound",
                    $"findingMaxPerRound is 1 to {AskFindingSettings.MaxPersonalCap} findings per pull request and round, or 0 for the default ({settings.Value.Findings.MaxPerPullRequestRound}).");
            stored.FindingMaxPerRound = cap == 0 ? null : cap;
        }

        if (request.FindingMinSeverity is { } severity)
        {
            if (severity.Trim().Length == 0)
                stored.FindingMinSeverity = null;
            else if (Enum.TryParse<ReviewSeverity>(severity.Trim(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
                     && !int.TryParse(severity.Trim(), out _))
                stored.FindingMinSeverity = parsed;
            else
                throw new ValidationException("findingMinSeverity", "findingMinSeverity is Nit, Minor, Major or Blocker, or empty for the default.");
        }

        // Phase 4: quiet hours, their time zone and the digest interval.
        if (request.QuietHours is { } quiet)
        {
            if (quiet.Trim().Length == 0)
                stored.QuietHours = null;
            else if (AskQuietHours.TryParse(quiet, out _, out _))
                stored.QuietHours = quiet.Trim();
            else
                throw new ValidationException("quietHours", "Quiet hours are HH:mm-HH:mm, for example 22:00-07:00 (the end may be the next day).");
        }

        if (request.TimeZone is { } zone)
        {
            if (!AskQuietHours.TryFindZone(zone, out _))
                throw new ValidationException("timeZone", $"Unknown time zone '{zone}'; use an IANA name such as Europe/London.");
            stored.TimeZone = zone.Trim().Length == 0 ? null : zone.Trim();
        }

        if (request.DigestMinutes is { } digest)
        {
            if (digest is < 0 or > AskQuietHours.MaxDigestMinutes)
                throw new ValidationException("digestMinutes", $"digestMinutes is 0 (at once) to {AskQuietHours.MaxDigestMinutes} (a week).");
            stored.DigestMinutes = digest;
        }

        stored.UpdatedAt = Now();
        await store.SavePreferenceAsync(stored, ct);
        return ToDto(await store.FindPreferenceAsync(login, ct));
    }

    private AskPreferencesDto ToDto(AskPreference? stored) =>
        new(stored?.FindingAsks ?? true, stored?.FindingMinSeverity ?? settings.Value.Findings.MinSeverity,
            stored?.FindingMaxPerRound ?? settings.Value.Findings.MaxPerPullRequestRound)
        {
            QuietHours = stored?.QuietHours, TimeZone = stored?.TimeZone, DigestMinutes = stored?.DigestMinutes ?? 0, LastDigestAt = stored?.LastDigestAt,
            ImmediateKinds = settings.Value.Digest.ImmediateKinds,
            FindingDelivery = stored?.FindingDelivery ?? AskFindingSettings.DeliveryEach,
            OwnFindingMinSeverity = stored?.FindingMinSeverity,
            OwnFindingMaxPerRound = stored?.FindingMaxPerRound,
            DefaultFindingMinSeverity = settings.Value.Findings.MinSeverity,
            DefaultFindingMaxPerRound = settings.Value.Findings.MaxPerPullRequestRound,
            Chasers = stored?.Chasers ?? true,
            StatsDigests = stored?.StatsDigests,
        };

    // ---- applying an answer to its subject ----

    private async Task<string> ApplyAsync(Ask ask, IReadOnlyDictionary<string, string?> data, AskActionDto action, string? reason, string viewer,
        Action<string>? requireScope, CancellationToken ct)
    {
        switch (ask.Kind)
        {
            case AskKinds.ReviewGate:
            {
                requireScope?.Invoke(ByoaScopes.ReviewsApprove);
                var gateId = Guid.Parse(data["gateId"]!);
                var reviews = services.GetRequiredService<ReviewService>();
                var merge = data.GetValueOrDefault("gateKind") == nameof(ReviewGateKind.MergeGate);
                switch (action.Id)
                {
                    case "accept":
                        await reviews.DecideAsync(gateId, new GateDecisionRequest(ReviewGateDecision.Approve), ct);
                        return merge ? $"Merge confirmed by {viewer}." : $"Gate approved by {viewer}; the run continues.";
                    case "reject":
                        await reviews.DecideAsync(gateId, new GateDecisionRequest(ReviewGateDecision.Close, reason), ct);
                        return $"Gate rejected by {viewer}: {reason}. The review is closed.";
                    default:
                        throw new BadRequestException($"A review gate ask has no action '{action.Id}'.", "ask_command_unknown");
                }
            }
            case AskKinds.CardQuestion:
            {
                var separator = action.Id.IndexOf(':');
                var question = action.Id[..separator];
                var option = action.Id[(separator + 1)..];
                var previous = ask.Thread.FirstOrDefault(t => t.Kind == "action" && t.ActionId is { } done && done.StartsWith(question + ":", StringComparison.Ordinal));
                if (previous is not null)
                    throw new ConflictException($"{question} already answered by {previous.Author} at {previous.At:yyyy-MM-dd HH:mm} UTC; change it on the grill page.",
                        "ask_already_answered");
                var grills = services.GetRequiredService<CardGrillService>();
                var request = option == "text"
                    ? new CardGrillAnswerRequest(question, Text: reason)
                    : new CardGrillAnswerRequest(question, Option: option, Note: reason);
                await grills.AnswerAsync(Guid.Parse(data["cardId"]!), Guid.Parse(data["sessionId"]!), viewer, request, ct);
                return option == "text" ? $"Recorded {viewer}'s answer to {question}." : $"Recorded {viewer}'s answer to {question}: {action.Label}.";
            }
            case AskKinds.ReviewFinding:
            {
                // Phase 3: the author's answer is a finding response (the API's checks, as the viewer), with its learn signal.
                requireScope?.Invoke(ByoaScopes.ReviewsWrite);
                var findingId = Guid.Parse(data["findingId"]!);
                var key = data.GetValueOrDefault("findingKey") ?? "The finding";
                var reviews = services.GetRequiredService<ReviewService>();
                var askLink = $"{reviewSettings.Value.PublicBaseUrl?.TrimEnd('/')}/inbox?ask={ask.Id:D}";
                switch (action.Id)
                {
                    case "fixed":
                        await reviews.RespondFromAskAsync(findingId, new FindingResponseRequest(ReviewFindingAction.Fixed, Text: reason),
                            ReviewReplyIntent.FixedOrWillFix, askLink, ct);
                        return $"{key} marked fixed by {viewer}; the next round verifies it.";
                    case "wontfix":
                    {
                        // The grill's Q6: a reasoned won't-fix is the author's call on their own pull request. It dismisses the finding
                        // (the same response as the review page's Dismiss, by design, this instance) and the reason feeds the learn loop.
                        var author = data.GetValueOrDefault("author");
                        if (string.IsNullOrWhiteSpace(author) || !string.Equals(author, viewer, StringComparison.OrdinalIgnoreCase))
                            throw new ForbiddenException(
                                $"Only the pull request's author ({author ?? "unknown"}) may /wontfix {key}; {viewer} can /dispute <reason> to send it to a reviewer.",
                                "ask_wontfix_not_author");
                        await reviews.RespondFromAskAsync(findingId, new FindingResponseRequest(ReviewFindingAction.Dismiss, ReviewReasonCategory.ByDesign,
                                ReviewDismissScope.Instance, $"Won't fix: {reason}"),
                            ReviewReplyIntent.ByDesign, askLink, ct);
                        return $"{key} dismissed by {viewer}: won't fix ({reason}). The reason is recorded for the learn loop.";
                    }
                    case "dispute":
                        await reviews.RespondFromAskAsync(findingId, new FindingResponseRequest(ReviewFindingAction.Dispute, Text: reason),
                            ReviewReplyIntent.FalsePositive, askLink, ct);
                        return $"{key} disputed by {viewer} ({reason}); a reviewer decides.";
                    case "fix":
                    {
                        // GitHub #236: Send agent to fix, as the person who pressed it (the same checks as the run page's button).
                        requireScope?.Invoke(ByoaScopes.AgentsWrite);
                        var runId = Guid.Parse(data["runId"]!);
                        var result = await services.GetRequiredService<ChangeService>().SendToFixAsync(runId,
                            new SendToFixRequest(FindingIds: [findingId], IncludeChecks: false, Note: reason), viewer, automatic: false,
                            $"Sent from the {key} ask by {viewer}", ct);
                        if (result.AlreadyRunning)
                            return result.Message ?? $"An agent is already fixing {key}.";
                        var how = result.Fix.Mode == ChangeFix.ModeResumed ? "the agent that built the change" : "a new agent on the PR branch";
                        return $"{viewer} sent {how} to fix {key} (task {result.Fix.AgentTaskId:D}); it pushes to the PR branch and the next round verifies it.";
                    }
                    default:
                        throw new BadRequestException($"A review finding ask has no action '{action.Id}'.", "ask_command_unknown");
                }
            }
            case AskKinds.AgentQuestion:
            {
                var label = action.Id == "answer" ? reason ?? "" : action.Label + (reason is null ? "" : $" ({reason})");
                if (Guid.TryParse(data.GetValueOrDefault("replySessionId"), out var session))
                {
                    await services.GetRequiredService<SessionMessageQueueService>().EnqueueAsync(session,
                        $"[Antiphon ask {ask.Id:D}] {viewer} answered \"{ask.Title}\": {label}", MessageSendMode.WhenIdle, ct);
                    return $"Answer recorded and sent to the asking agent: {label}.";
                }

                return $"Answer recorded: {label}.";
            }
            default:
                throw new BadRequestException($"Asks of kind {ask.Kind} take no actions here.", "ask_command_unknown");
        }
    }

    private async Task<Ask> RecordAnswerAsync(Guid id, string viewer, string channel, AskActionDto action, string? reason, string reply, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var ask = await store.FindAsync(id, tracked: true, ct) ?? throw new NotFoundException("Ask", id);
            var now = Now();
            var line = reason is null ? $"{action.Command.Split(' ')[0]}: {reply}" : $"{action.Command.Split(' ')[0]} {reason}: {reply}";
            if (ask.State != AskState.Open)
            {
                // The sweep saw the subject settled by this same action first: keep its close, add the action line.
                Touch(ask, now, viewer, channel, "action", Cap(line, MaxText), action.Id);
            }
            else
            {
                Touch(ask, now, viewer, channel, "action", Cap(line, MaxText), action.Id);
                if (ask.Kind != AskKinds.CardQuestion || AllQuestionsAnswered(ask))
                {
                    ask.State = AskState.Answered;
                    ask.AnsweredBy = viewer;
                    ask.AnsweredAt = now;
                    ask.AnswerActionId = action.Id;
                    ask.AnswerText = reason is null ? null : Cap(reason, MaxReason);
                }
            }

            if (await store.TrySaveAsync(ct))
                return (await store.FindAsync(id, tracked: false, ct))!;
        }

        throw new ConflictException("The ask kept changing; the action was applied, reload it.", "ask_busy");
    }

    private bool AllQuestionsAnswered(Ask ask)
    {
        var questions = (Data(ask).GetValueOrDefault("questions") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
        var answered = ask.Thread.Where(t => t.Kind == "action" && t.ActionId is not null)
            .Select(t => t.ActionId![..Math.Max(0, t.ActionId.IndexOf(':'))]).ToHashSet(StringComparer.Ordinal);
        return questions.All(answered.Contains);
    }

    // ---- prompts, deferral, escalation ----

    private async Task<AskActResultDto> PromptAsync(Guid id, string viewer, string channel, string text, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var ask = await store.FindAsync(id, tracked: true, ct) ?? throw new NotFoundException("Ask", id);
            var entry = Touch(ask, Now(), viewer, channel, "prompt", text);
            entry.Pending = true;
            var promptId = entry.Id;
            if (await store.TrySaveAsync(ct))
            {
                // Handed to the agent at once; one that cannot take it yet (no agent attached to the card) is retried by the sweep.
                await HandPromptsAsync(id, ct);
                var after = (await store.FindAsync(id, tracked: false, ct))!;
                var line = after.Thread.FirstOrDefault(t => t.Id == promptId);
                var reply = line is { Pending: true }
                    ? "No agent can take it yet; it waits and is sent when one can."
                    : after.Thread.Any(t => t.Seq > line?.Seq && t.Kind == "reply")
                        ? "The agent answered in this thread."
                        : "Sent to the agent; its answer will appear in this thread.";
                return new AskActResultDto(false, reply, ToDto(after, viewer, includeThread: true));
            }
        }

        throw new ConflictException("The ask kept changing; try again.", "ask_busy");
    }

    private async Task<AskActResultDto> DeferAsync(Guid id, string viewer, string channel, TimeSpan span, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var ask = await store.FindAsync(id, tracked: true, ct) ?? throw new NotFoundException("Ask", id);
            if (ask.State != AskState.Open)
                throw new ConflictException(Closed(ask), "ask_already_answered");
            var now = Now();
            ask.DeferredUntil = now + span;
            if (ask.ExpiresAt is { } expires && expires < ask.DeferredUntil)
                ask.ExpiresAt = ask.DeferredUntil.Value + Window(ask.Kind).GetValueOrDefault(TimeSpan.FromDays(1));
            ask.NextDueAt = NextDue(ask, settings.Value.For(ask.Kind));
            Touch(ask, now, viewer, channel, "note", $"Deferred by {viewer} until {ask.DeferredUntil:yyyy-MM-dd HH:mm} UTC.");
            if (await store.TrySaveAsync(ct))
            {
                var after = (await store.FindAsync(id, tracked: false, ct))!;
                return new AskActResultDto(false, $"Deferred until {after.DeferredUntil:yyyy-MM-dd HH:mm} UTC; it comes back with a reminder.",
                    ToDto(after, viewer, includeThread: true));
            }
        }

        throw new ConflictException("The ask kept changing; try again.", "ask_busy");
    }

    /// <summary>
    /// A due ask (the grill's Q7, <c>Asks:Kinds:&lt;kind&gt;</c>): a deferral ends with a reminder; one reminder after
    /// <c>RemindAfterMinutes</c>; recipients widen after <c>WidenAfterMinutes</c> (a gate's code owners and team, and <c>WidenTo</c>);
    /// at <c>ExpiresAfterMinutes</c> it expires, unless an agent question opted into <c>default:&lt;action&gt;</c>. Nothing acts on its
    /// own by default. Reminders are thread lines of kind <c>reminder</c>, which the chat router posts in each copy's thread.
    /// </summary>
    internal async Task<bool> EscalateAsync(Guid id, CancellationToken ct)
    {
        var ask = await store.FindAsync(id, tracked: true, ct);
        if (ask is null || ask.State != AskState.Open)
            return false;
        var now = Now();
        var kind = settings.Value.For(ask.Kind);
        var changed = false;
        if (ask.DeferredUntil is { } until)
        {
            if (until > now)
            {
                // Deferred: nothing is due before the deferral ends.
                if (ask.NextDueAt == until)
                    return false;
                ask.NextDueAt = until;
                return await store.TrySaveAsync(ct);
            }

            ask.DeferredUntil = null;
            ask.RemindedAt ??= now;
            Touch(ask, now, System, System, "reminder", "Reminder: the deferral is over; this still needs an answer.");
            changed = true;
        }

        if (ask.ExpiresAt is { } expires && expires <= now)
        {
            var escalation = (ask.Escalation ?? "").Trim();
            if (escalation.StartsWith("default:", StringComparison.OrdinalIgnoreCase) && ask.Kind == AskKinds.AgentQuestion
                && Actions(ask).FirstOrDefault(a => a.Answers && a.Id.Equals(escalation["default:".Length..], StringComparison.OrdinalIgnoreCase)) is { } fallback)
            {
                ask.State = AskState.Answered;
                ask.AnsweredBy = System;
                ask.AnsweredAt = now;
                ask.AnswerActionId = fallback.Id;
                ask.ClosedReason = "nobody answered; the default action applied";
                Touch(ask, now, System, System, "action", $"Nobody answered in time: the default, {fallback.Label}, applies.", fallback.Id);
            }
            else
            {
                ask.State = AskState.Expired;
                ask.ClosedReason = "expired unanswered";
                Touch(ask, now, System, System, "note", "Expired unanswered.");
            }

            changed = true;
        }
        else
        {
            var waitingFor = string.Join(", ", ask.Recipients.Select(r => r.Login));
            if (ask.RemindedAt is null && kind.RemindAfterMinutes is int remind and > 0 && ask.CreatedAt.AddMinutes(remind) <= now)
            {
                ask.RemindedAt = now;
                Touch(ask, now, System, System, "reminder",
                    $"Reminder: still waiting for {waitingFor} since {ask.CreatedAt:yyyy-MM-dd HH:mm} UTC"
                    + (ask.ExpiresAt is { } at ? $"; it expires at {at:yyyy-MM-dd HH:mm} UTC." : "."));
                changed = true;
            }

            if (ask.EscalatedAt is null && kind.WidenAfterMinutes is int widen and > 0 && ask.CreatedAt.AddMinutes(widen) <= now)
            {
                ask.EscalatedAt = now;
                var author = Data(ask).GetValueOrDefault("author");
                var added = new List<string>();
                var candidates = (Data(ask).GetValueOrDefault("widenTo") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Concat(kind.WidenTo.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()));
                foreach (var login in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (ask.Recipients.Any(r => r.Login.Equals(login, StringComparison.OrdinalIgnoreCase))
                        || string.Equals(login, author, StringComparison.OrdinalIgnoreCase))
                        continue;
                    ask.Recipients.Add(new AskRecipient
                    {
                        Id = Guid.NewGuid(), AskId = ask.Id, Login = login, Reason = $"nobody answered in {FormatMinutes(widen)}", AddedAt = now,
                    });
                    added.Add(login);
                }

                Touch(ask, now, System, System, "reminder", added.Count == 0
                    ? $"Nobody answered in {FormatMinutes(widen)}; there is nobody more to ask (no code owners or team beyond {waitingFor})."
                    : $"Nobody answered in {FormatMinutes(widen)}; also asked {string.Join(", ", added)}.");
                changed = true;
            }
        }

        var next = ask.State == AskState.Open ? NextDue(ask, kind) : null;
        if (!changed && next == ask.NextDueAt)
            return false;
        ask.NextDueAt = next;
        return await store.TrySaveAsync(ct);
    }

    /// <summary>When the sweep next looks at the ask: the reminder, the widening or the expiry still to come, not before a deferral ends.</summary>
    internal static DateTime? NextDue(Ask ask, AskKindSettings kind)
    {
        DateTime? next = null;
        void Consider(DateTime at) => next = next is { } n && n <= at ? n : at;
        if (ask.RemindedAt is null && kind.RemindAfterMinutes is int remind and > 0)
            Consider(ask.CreatedAt.AddMinutes(remind));
        if (ask.EscalatedAt is null && kind.WidenAfterMinutes is int widen and > 0)
            Consider(ask.CreatedAt.AddMinutes(widen));
        if (ask.ExpiresAt is { } expires)
            Consider(expires);
        if (next is { } due && ask.DeferredUntil is { } until && until > due)
            next = until;
        return next;
    }

    private static string FormatMinutes(int minutes) =>
        minutes % 1440 == 0 ? $"{minutes / 1440}d" : minutes % 60 == 0 ? $"{minutes / 60}h" : $"{minutes}m";

    /// <summary>Hands the ask's waiting prompts to its agent, oldest first, and records what became of each.</summary>
    internal async Task<int> HandPromptsAsync(Guid id, CancellationToken ct)
    {
        var snapshot = await store.FindAsync(id, tracked: false, ct);
        if (snapshot is null)
            return 0;
        var handled = 0;
        foreach (var prompt in snapshot.Thread.Where(t => t.Kind == "prompt" && t.Pending).OrderBy(t => t.Seq).ToList())
        {
            AskPromptOutcome outcome;
            try
            {
                outcome = await services.GetRequiredService<IAskAgent>().SubmitAsync(new AskPrompt(
                    snapshot.Id, snapshot.Kind, snapshot.SubjectKind, snapshot.SubjectId, snapshot.SubjectLink, snapshot.Title, snapshot.Body,
                    Data(snapshot), prompt.Author, prompt.Text,
                    snapshot.Thread.Where(t => t.Seq < prompt.Seq && t.Kind is "prompt" or "reply" or "action").Select(t => $"{t.Author}: {t.Text}").ToList()), ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "The agent for ask {Ask} could not take a prompt", id);
                outcome = AskPromptOutcome.Refused($"The agent could not take it ({e.GetType().Name}).");
            }

            if (outcome.Waiting)
                continue;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var ask = await store.FindAsync(id, tracked: true, ct);
                var line = ask?.Thread.FirstOrDefault(t => t.Id == prompt.Id);
                if (ask is null || line is not { Pending: true })
                    break;
                var now = Now();
                if (outcome.Reply is { } reply)
                {
                    line.Pending = false;
                    Touch(ask, now, outcome.ReplyAuthor ?? "agent", "agent", "reply", Cap(reply, MaxText));
                }
                else if (outcome.DeliveredTo is { } session)
                {
                    // Delivered: it waits for the agent's reply (POST /api/asks/{id}/reply), which clears it.
                    line.Pending = false;
                    Touch(ask, now, System, System, "note", $"Sent to agent session {session:D}; its answer will appear here.");
                }
                else
                {
                    line.Pending = false;
                    Touch(ask, now, System, System, "note", outcome.Unavailable ?? "No agent can take this.");
                }

                if (await store.TrySaveAsync(ct))
                {
                    handled++;
                    break;
                }
            }
        }

        return handled;
    }

    // ---- helpers ----

    private async Task AuditAsync(Ask ask, string viewer, string channel, string text, string? actionId, CancellationToken ct) =>
        await store.AppendAsync(ask.Id, new AskThreadEntry
        {
            At = Now(), Author = viewer, Channel = channel, Kind = "refusal", Text = Cap(text, MaxText), ActionId = actionId,
        }, ct);

    private static AskThreadEntry Touch(Ask ask, DateTime now, string author, string channel, string kind, string text, string? actionId = null)
    {
        ask.Version++;
        ask.UpdatedAt = now;
        var entry = Entry(ask, (ask.Thread.Count == 0 ? 0 : ask.Thread.Max(t => t.Seq)) + 1, now, author, channel, kind, text, actionId);
        ask.Thread.Add(entry);
        return entry;
    }

    private static AskThreadEntry Entry(Ask ask, int seq, DateTime now, string author, string channel, string kind, string text, string? actionId = null) => new()
    {
        Id = Guid.NewGuid(), AskId = ask.Id, Seq = seq, At = now, Author = author, Channel = channel, Kind = kind, Text = text, ActionId = actionId,
    };

    private static string Closed(Ask ask) => ask.State switch
    {
        AskState.Answered => $"Already answered by {ask.AnsweredBy} at {ask.AnsweredAt:yyyy-MM-dd HH:mm} UTC.",
        AskState.Expired => $"This ask expired unanswered at {ask.UpdatedAt:yyyy-MM-dd HH:mm} UTC.",
        _ => $"This ask was closed at {ask.UpdatedAt:yyyy-MM-dd HH:mm} UTC: {ask.ClosedReason}",
    };

    private static bool IsRecipient(Ask ask, string viewer) =>
        ask.Recipients.Any(r => string.Equals(r.Login, viewer, StringComparison.OrdinalIgnoreCase));

    private static bool CanSee(Ask ask, string viewer) =>
        IsRecipient(ask, viewer) || string.Equals(ask.CreatedBy, viewer, StringComparison.OrdinalIgnoreCase);

    // Phase 2: a chat provider key (slack, telegram) names the channel an action came from; anything else counts as the API.
    private static string Channel(string? channel) =>
        channel?.Trim().ToLowerInvariant() is { Length: > 0 and <= 32 } named && named.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')
            ? named
            : "api";

    private TimeSpan? Window(string kind) =>
        settings.Value.For(kind).ExpiresAfterMinutes is int minutes and > 0 ? TimeSpan.FromMinutes(minutes) : null;

    internal static IReadOnlyList<AskActionDto> Actions(Ask ask)
    {
        try
        {
            return JsonSerializer.Deserialize<List<AskActionDto>>(ask.ActionsJson, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static IReadOnlyDictionary<string, string?> Data(Ask ask)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string?>>(ask.DataJson, Json) ?? new Dictionary<string, string?>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, string?>();
        }
    }

    internal static AskDto ToDto(Ask ask, string viewer, bool includeThread) => new(
        ask.Id, ask.Version, ask.Kind, new AskSubjectDto(ask.SubjectKind, ask.SubjectId, ask.SubjectLink), ask.Title, ask.Body, Actions(ask),
        ask.AllowsPrompt, ask.Recipients.OrderBy(r => r.AddedAt).Select(r => new AskRecipientDto(r.Login, r.Reason)).ToList(), ask.State,
        ask.AnsweredBy, ask.AnsweredAt, ask.AnswerActionId, ask.AnswerText, ask.ExpiresAt, ask.Escalation, ask.DeferredUntil, ask.ClosedReason,
        ask.CreatedAt, ask.UpdatedAt, ask.State == AskState.Open && IsRecipient(ask, viewer),
        includeThread
            ? ask.Thread.OrderBy(t => t.Seq).Select(t => new AskThreadEntryDto(t.Seq, t.At, t.Author, t.Channel, t.Kind, t.Text, t.ActionId, t.Pending)).ToList()
            : []);

    private DateTime Now() => time.GetUtcNow().UtcDateTime;

    private static string Cap(string? text, int max) => text is null ? "" : text.Length <= max ? text : text[..max];
}
