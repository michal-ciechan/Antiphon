using System.Globalization;
using System.Text;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Execution;

internal static class ReviewSummaryRenderer
{
    public const int MaxCustomBodyBytes = 48 * 1024;
    private const int MaxLegacyBodyCharacters = 65536;
    private const string Heading = "**Antiphon review**, round ";
    private const string TruncationNotice = "_Some findings were omitted from this summary due to the size limit. View all findings in Antiphon._";
    private const string OverviewLabel = "**Model-written overview**";

    internal sealed record RenderedSummary(string Body, int SummaryOnlyCount);

    internal static Task<string> PreviewAsync(ReviewWalk walk, string template,
        Action<IReadOnlyDictionary<string, int>, IReadOnlyList<string>> inspect, CancellationToken ct) =>
        PreviewAsync(walk, template, null, inspect, ct);

    /// <summary>
    /// GitHub #278 follow-up: the run's summary in <paramref name="layout"/>, whatever the policy's SummaryShape and the node's template,
    /// for <c>POST /api/review-runs/{id}/template-preview</c> (<c>summary-layout</c>). A layout over the size limit is a <see cref="FormatException"/>.
    /// </summary>
    internal static Task<string> PreviewLayoutAsync(ReviewWalk walk, ReviewSummaryLayoutSettings layout, CancellationToken ct) =>
        PreviewAsync(walk, null, layout, null, ct);

    private static async Task<string> PreviewAsync(ReviewWalk walk, string? template, ReviewSummaryLayoutSettings? layout,
        Action<IReadOnlyDictionary<string, int>, IReadOnlyList<string>>? inspect, CancellationToken ct)
    {
        var execution = walk.LatestOf(ReviewPublishConfiguration.Step);
        var node = execution is not null ? walk.Workflow.Node(execution.NodeId)
            : walk.Workflow.Nodes.FirstOrDefault(node => node.Run == ReviewPublishConfiguration.Step);
        if (node is null || !ReviewPublishConfiguration.TryRead(walk.Workflow, node, out var configuration))
            throw new FormatException("The pinned workflow has no usable Publish node.");

        ReviewPublishInputs? inputs = null;
        var consumer = execution ?? new ReviewNodeExecution { Iteration = walk.Iteration.Iteration, Sequence = int.MaxValue };
        if (configuration is not null)
            ReviewPublishInputs.TryResolve(walk, consumer, configuration, out inputs, out _);

        var resolver = new ReviewInputResolver(walk, consumer);
        var verifyRow = inputs?.VerifyRow ?? (configuration is null ? resolver.LatestOf("VerifyFindings") : null);
        var verify = inputs?.Verify ?? ReviewInputResolver.Read<VerifyOutput>(verifyRow);
        var published = ReviewInputResolver.Read<PublishOutput>(execution);
        var keys = (published?.Inline ?? []).Concat(published?.SummaryOnly ?? []).Concat(published?.BelowBar ?? []).Distinct().ToList();
        Dictionary<string, ReviewFinding> findings = keys.Count == 0 ? new(StringComparer.Ordinal) :
            await walk.Store.FindingsByKeyAsync(walk.Key, keys, ct);
        var report = ReviewFixVerifySteps.Report(walk);
        // GitHub #200: the carried findings, as publish lists them (none before round 2).
        string? carried = null;
        IReadOnlyList<ReviewCarriedFinding>? carriedFindings = null;
        if (walk.Run.Round > 1 && walk.Services is not null && walk.Store is not null)
        {
            var earlier = await walk.Store.EarlierRoundFindingsAsync(walk.Key, ct);
            carriedFindings = ReviewCarriedFindings.Of(earlier, walk.Run.Round, walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy, report);
            carried = ReviewCarriedFindings.SummarySection(carriedFindings);
        }
        return Render(walk, node, configuration, inputs, Select(published?.Inline), Select(published?.SummaryOnly),
            published?.BelowBar.Count ?? 0, verify, verifyRow?.Status is ReviewNodeStatus.Skipped or ReviewNodeStatus.FailedContinued,
            walk.PublicRunLink, (template, "preview"),
            ReviewFixVerifySteps.SummarySection(report, ReviewWalk.Output<CollateOutput>(walk.LatestOf(ReviewWorkflowSteps.CollateFindings))?.ReviewerRows), inspect,
            published?.VerificationByFinding, carried, carriedFindings, Select(published?.BelowBar), layout).Body;

        List<ReviewFinding> Select(IReadOnlyList<string>? group) =>
            (group ?? []).Select(key => findings.GetValueOrDefault(key)).OfType<ReviewFinding>().ToList();
    }

    public static RenderedSummary Render(ReviewWalk walk, WorkflowNode node, ReviewPublishConfiguration? configuration, ReviewPublishInputs? inputs,
        IReadOnlyList<ReviewFinding> inline, IReadOnlyList<ReviewFinding> summaryOnly, int belowBar, VerifyOutput? verify, bool verifySkipped,
        string? runLink = null, (string? Text, string Source) templateOverride = default, string? fixCheck = null,
        Action<IReadOnlyDictionary<string, int>, IReadOnlyList<string>>? inspect = null,
        IReadOnlyDictionary<string, ReviewVerification>? verificationByFinding = null, string? carried = null,
        IReadOnlyList<ReviewCarriedFinding>? carriedFindings = null, IReadOnlyList<ReviewFinding>? belowBarFindings = null,
        ReviewSummaryLayoutSettings? layoutPreview = null, IReadOnlySet<string>? noDiff = null)
    {
        // GitHub #278 follow-up: a layout preview renders the layout whatever the node's template says.
        object? raw = null;
        var authored = layoutPreview is null && node.Params.TryGetValue(ReviewPublishConfiguration.TemplateField, out raw);
        if (layoutPreview is null && templateOverride.Text is { } overrideText)
        {
            raw = overrideText;
            authored = true;
        }

        var newline = authored ? "\n" : Environment.NewLine;
        var attribution = ReviewCommand.RequestedBy(walk.Iteration.Trigger) is { } login
            ? $"{newline}requested by {login} via Re-request review" : "";
        var heading = $"{Heading}{walk.Run.Round} (iteration {walk.Iteration.Iteration}){attribution}{newline}{newline}";
        var standardHeader = runLink is null ? heading : $"{heading}{runLink}{newline}{newline}";
        // GitHub #197: each named policyPaths entry that applied to the run says so, with its reason; none adds nothing.
        var policy = walk.Services is null ? null : walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy;
        // GitHub #155 follow-up: findings shown on their facts score that the round row's FactsBlock rule keeps from blocking; with the
        // rule off (the default) there are none and the body is unchanged.
        var factsHeld = policy is null ? null : FactsHeld(ReviewRoundsPolicy.FactsHeld(inline.Concat(summaryOnly), walk.Run.Round, policy));
        var coverage = ReviewWalk.Output<CollateOutput>(walk.LatestOf("CollateFindings"))?.DiffCoverage;
        var footer = Footer(belowBar, verify, verifySkipped, newline, fixCheck, PolicyPaths(walk.Run.EffectivePolicy, newline), carried, factsHeld);
        string Closing(bool folded, int? extraGroupBytes = null)
        {
            // Keep the generated coverage fold live. SummaryLine protects its own path and group text.
            var text = folded ? ReviewCompactSummary.Inert(footer) : footer;
            return coverage?.SummaryLine(newline, folded, extraGroupBytes) is { } line ? text + newline + line + newline : text;
        }
        // GitHub #92: summary-only findings in full, when the repo's policy asks for it.
        var details = policy?.SummaryOnlyDetails ?? false;
        // GitHub #193: each entry's "Not inline" reason is the rule that placed it (as the run page names it), not always the diff.
        Func<ReviewFinding, string, string> notInline = (finding, location) =>
            ReviewFindingPlacementView.NotInlineReason(finding, policy, verificationByFinding?.GetValueOrDefault(finding.Key), location,
                noDiff?.Contains(finding.Key) == true);
        // GitHub #114: usage figures from stored rows only. ShowCost off (the default) adds nothing, so the default body is the
        // legacy body byte for byte; footer adds one line after the default body's own footer, never to an authored template.
        var display = policy is null ? ReviewCostDisplay.Hidden : ReviewCostDisplay.For(policy);
        ReviewRunUsage? usage = null;
        var costLine = policy is null ? null : ReviewRunUsage.FooterFor(walk, policy, "publish", newline);
        var costFooter = costLine is not null ? $"{newline}{costLine}{newline}" : "";
        // GitHub #278: SummaryShape compact folds the default body into one <details> block, the cost footer nested last; an authored
        // template keeps its own shape. Off (the default) adds nothing, so the default body is the legacy body byte for byte.
        Func<string, string> shape = body => body;
        var compact = ReviewCompactSummary.IsOn(policy);
        string DefaultClosing(int? extraGroupBytes = null) => Closing(compact, extraGroupBytes) + (compact ? "" : costFooter);
        // The open findings by severity, this round's and the still-open carried ones: the compact line and the #278 template slots.
        var counts = ReviewCompactSummary.Counts.Of(inline.Concat(summaryOnly).Select(f => f.Severity)
            .Concat((carriedFindings ?? []).Select(c => c.Severity)));
        // GitHub #278 follow-up: the verdict label and emoji the shared slots and a layout title name; the summary is posted before the
        // approval question, so it never says a person is required.
        var label = ReviewCompactSummary.LabelOf(counts, humanRequired: false);
        var layoutSettings = layoutPreview ?? policy?.SummaryLayout;
        (string Footer, string Details)? costSlots = null;
        if (compact)
        {
            // CARD-2487 review D-1: no model-written details tag (the deck card preview on the run link, a fix-check citation, a carried
            // finding's detail) may close the block early; the header and footer are server-written apart from such text.
            standardHeader = ReviewCompactSummary.Inert(standardHeader);
            var line = ReviewCompactSummary.Line(ReviewCompactSummary.Verdict(counts, null, "no open findings"), walk.Run.Round, counts,
                ReviewRunUsage.From(walk).RunUrl, ReviewCompactSummary.Cost(walk, policy!));
            shape = body => ReviewCompactSummary.Wrap(line, body, costLine, newline);
        }
        var runLinkPlaced = false;
        var usageHidden = false;
        // The composed overview is emitted once: at its slot, else after the header. Without a usable Prompt
        // answer it is empty, so the body is the legacy body byte for byte.
        var overview = Overview(inputs?.Composed, newline);
        var overviewBlock = overview is null ? "" : overview + newline + newline;
        var overviewPlaced = false;
        if (!authored)
        {
            // GitHub #278 follow-up: SummaryShape layout posts the policy's SummaryLayout; an authored template keeps its own shape.
            if (layoutPreview is not null || ReviewSummaryLayout.IsOn(policy))
            {
                if (Layout() is { } laid)
                    return new(laid, summaryOnly.Count);
                if (layoutPreview is not null)
                    throw new FormatException("The layout renders over the size limit.");
            }
            var legacy = shape(standardHeader + overviewBlock + Findings(inline, summaryOnly, literal: false, newline, details: details, notInline: notInline,
                inert: compact).Body + DefaultClosing());
            if (legacy.Length <= MaxLegacyBodyCharacters)
                return new(legacy, summaryOnly.Count);
            walk.Warnings.Add("Oversized Publish summary; used the bounded default summary.");
        }
        else
        {
            var sections = new Dictionary<string, string>(StringComparer.Ordinal);
            if (ReviewSummaryTemplate.TryParse(raw, configuration, out var template)
                && template!.TryRender(Resolve, MaxCustomBodyBytes, out var rendered))
            {
                if (overview is not null && !overviewPlaced)
                    rendered = $"{rendered.TrimEnd()}{newline}{newline}{overview}{newline}";
                var final = runLink is null || runLinkPlaced ? rendered : WithRunLink(rendered, runLink, newline);
                final += attribution;
                if (Encoding.UTF8.GetByteCount(final) <= MaxCustomBodyBytes)
                {
                    var sizes = sections.ToDictionary(s => s.Key, s => s.Value.Length, StringComparer.Ordinal);
                    if (inspect is not null)
                        inspect(sizes, []);
                    else if (templateOverride.Text is { } text)
                        ReviewStateTemplate.Record(walk, "publish", text, templateOverride.Source ?? "instance", sizes, final);
                    return new(final, summaryOnly.Count);
                }
            }
            if (inspect is not null)
                throw new FormatException("Invalid or oversized Publish summary template.");
            walk.Warnings.Add("Invalid or oversized Publish summary template; used the default summary.");

            string Resolve(string name)
            {
                if (!sections.TryGetValue(name, out var value))
                    sections[name] = value = Section(name);
                return value;
            }
        }

        // Reserve the fixed blocks and a group omission notice. Findings get first claim on the remaining bytes.
        var closing = DefaultClosing(0);
        var notice = $"{newline}{TruncationNotice}{newline}";
        var budget = MaxCustomBodyBytes - Encoding.UTF8.GetByteCount(shape(standardHeader + overviewBlock + closing + notice));
        if (budget < 0)
        {
            standardHeader = heading;
            budget = MaxCustomBodyBytes - Encoding.UTF8.GetByteCount(shape(standardHeader + overviewBlock + closing + notice));
        }

        var fallback = Findings(inline, summaryOnly, literal: true, newline, budget, details, notInline);
        if (coverage is { Groups.Count: > 0 })
            closing = DefaultClosing(budget - Encoding.UTF8.GetByteCount(fallback.Body));
        return new(shape(standardHeader + overviewBlock + fallback.Body + closing + (fallback.Truncated ? notice : "")), fallback.SummaryOnlyCount);

        string Section(string name) => name switch
        {
            "run.title" => Literal(walk.Run.Subject.Title),
            "run.subject" => Literal(walk.Run.Subject.PrNumber is { } number
                ? $"{walk.Run.Subject.Repo} #{number}" : walk.Run.Subject.Repo),
            "round" => walk.Run.Round.ToString(CultureInfo.InvariantCulture),
            "iteration" => walk.Iteration.Iteration.ToString(CultureInfo.InvariantCulture),
            "defaultBody" => (heading + Findings(inline, summaryOnly, literal: true, newline, details: details, notInline: notInline).Body + Closing(false)).TrimEnd(),
            "findings" => Findings(inline, summaryOnly, literal: true, newline, details: details, notInline: notInline).Body.TrimEnd(),
            "belowBar" => BelowBar(belowBar) ?? "",
            "verification" => Verification(verify, verifySkipped) ?? "",
            "categorisation" => Categorisation(inputs?.Categorisation),
            "blastRadius" => BlastRadius(walk.Run),
            "categories" => $"**Categories across all iterations** · {Categories(walk.Run.Categories)}",
            "selectedChecks" => SelectedChecks(inputs?.Selection, walk.CheckLinks()),
            "composedText" => Placed(),
            "runLink" => LinkPlaced(),
            // GitHub #278 point 5: the sections only defaultBody carried before, for an author's own shape.
            "fixCheck" => fixCheck?.ReplaceLineEndings(newline).TrimEnd() ?? "",
            "stillOpen" => carried?.ReplaceLineEndings(newline).TrimEnd() ?? "",
            "cost.footer" or "costDetails" when policy is null || (costSlots ??= ReviewRunUsage.FooterSlots(walk, policy, "publish", newline)) is null
                => Hidden(),
            "cost.footer" => costSlots!.Value.Footer,
            "costDetails" => costSlots!.Value.Details,
            // CARD-2501: the human verdict never shows on Publish: the needs-human question runs after it, so the slot is always empty.
            "human.reasons" => "",
            // GitHub #278: the verdict and its emoji, the open counts, the bare run URL and an HTML link to it, the PR and repo.
            _ when ReviewCompactSummary.SharedSlot(name, counts, label, layoutSettings?.Emoji, FixedCount,
                () => (usage ??= ReviewRunUsage.From(walk)).RunUrl, walk.Run.Subject.PrNumber, walk.Run.Subject.Repo, "") is { } shared => shared,
            // GitHub #132: decisions.escalations is a usage slot, filled from the stored GitHub #104 answer traces.
            _ when ReviewRunUsage.IsUsageSlot(name) && !display.ShowsSlots => Hidden(),
            _ when (usage ??= ReviewRunUsage.From(walk)).Slot(name, display) is { } value => value,
            _ => throw new InvalidOperationException("Unrecognised Publish summary slot."),
        };

        string Placed()
        {
            overviewPlaced = true;
            return overview ?? "";
        }

        int FixedCount() => ReviewFixVerifySteps.Report(walk)?.Verdicts.Count(v => v.Verdict == FixVerifyVerdicts.Fixed) ?? 0;

        // GitHub #278 follow-up: the layout body, or null (with a warning) when its title cannot render or the body is over the limit; the
        // caller then posts the default body. Folded, model-written text cannot close the block early (CARD-2487 review D-1).
        string? Layout()
        {
            var layout = ReviewSummaryLayout.For(layoutSettings, ReviewSummaryTemplateKind.Publish);
            if (ReviewSummaryLayout.TitleProblem(layout.Title, ReviewSummaryTemplateKind.Publish) is { } problem)
            {
                walk.Warnings.Add($"Review:Policy:SummaryLayout:Title {problem} Posted the default summary.");
                return null;
            }
            var inert = layout.Collapsed;
            Func<string?, string?> text = inert ? ReviewCompactSummary.Inert : value => value;
            // ShowCost off empties a usage placeholder without the template warning: {{#if cost.total}} is how a title leaves it out.
            var title = ReviewSummaryLayout.RenderTitle(layout.Title,
                name => ReviewRunUsage.IsUsageSlot(name) && !display.ShowsSlots ? "" : Section(name));
            var laid = ReviewSummaryLayout.Compose(layout, title, layout.Sections.Select(name => name switch
            {
                "overview" => overview,
                "findings" => Findings(inline, summaryOnly, literal: false, newline, details: details, notInline: notInline, inert: inert).Body,
                "belowBar" => BelowBarSection(layout.NestBelowBar),
                "factsHeld" => factsHeld,
                "verification" => Verification(verify, verifySkipped),
                "fixCheck" => text(fixCheck),
                "stillOpen" => text(carried),
                "policyPaths" => PolicyPaths(walk.Run.EffectivePolicy, newline),
                "runLink" => text(runLink),
                "cost" => policy is null ? null : ReviewRunUsage.LayoutSection(walk, policy, "publish", layout.NestCost, newline),
                // humanReasons: the summary is posted before the approval question, so no person is required yet.
                _ => null,
            }), newline);
            laid += attribution;
            if (laid.Length <= MaxLegacyBodyCharacters)
                return laid;
            walk.Warnings.Add("Oversized Publish summary layout; used the default summary.");
            return null;
        }

        // The below-bar count, or (nested) its findings listed in their own folded block under it.
        string? BelowBarSection(bool nested)
        {
            if (BelowBar(belowBar) is not { } line)
                return null;
            if (!nested || belowBarFindings is not { Count: > 0 })
                return line;
            var list = string.Join(newline, belowBarFindings.Select(f =>
                $"- {Literal(f.Key)} {f.Severity.ToString().ToLowerInvariant()} · {Literal(f.FilePath.Length == 0 ? "the pull request" : $"{f.FilePath}:{f.LineStart}")}: {Literal(f.Title)}"));
            return ReviewSummaryLayout.Fold($"{belowBar.ToString(CultureInfo.InvariantCulture)} more below this round's bar",
                $"{list}{newline}{newline}They are kept in Antiphon.", newline);
        }

        // GitHub #114: a template that places the run link itself gets no second link appended.
        string LinkPlaced()
        {
            runLinkPlaced = true;
            return runLink ?? "";
        }

        string Hidden()
        {
            if (!usageHidden)
                walk.Warnings.Add("Review:Policy:ShowCost is off, so the summary template's cost and usage slots are empty.");
            usageHidden = true;
            return "";
        }
    }

    /// <summary>A fixed label and server-written attribution, then the model text as literal display text.</summary>
    private static string? Overview(ReviewComposedText? composed, string newline)
    {
        if (composed is null)
            return null;
        var by = composed.Model is { } model ? $"{Literal(model)} via {Literal(composed.Provider)}" : Literal(composed.Provider);
        return $"{OverviewLabel} · {by}{newline}{newline}{Literal(composed.Text)}";
    }

    /// <summary>Add the server-generated run link after rendering, outside template slots.</summary>
    private static string WithRunLink(string body, string runLink, string newline)
    {
        if (body.StartsWith(Heading, StringComparison.Ordinal) && body.IndexOf(newline, StringComparison.Ordinal) is var end && end >= 0)
            return body.Insert(end + newline.Length, $"{newline}{runLink}{newline}");

        return $"{body.TrimEnd()}{newline}{newline}{runLink}{newline}";
    }

    private static string Footer(int belowBar, VerifyOutput? verify, bool verifySkipped, string newline, string? fixCheck = null,
        string? policyPaths = null, string? carried = null, string? factsHeld = null)
    {
        var text = new StringBuilder();
        if (BelowBar(belowBar) is { } below)
            text.Append(newline).Append(below).Append(newline);
        // GitHub #155 follow-up: posted findings that do not block because of the round row's FactsBlock rule.
        if (factsHeld is not null)
            text.Append(newline).Append(factsHeld).Append(newline);
        if (Verification(verify, verifySkipped) is { } verification)
            text.Append(newline).Append(verification).Append(newline);
        // GitHub #115: the fix check's verdicts, including those of summary-only findings that have no thread to be told in.
        if (fixCheck is not null)
            text.Append(newline).Append(fixCheck.ReplaceLineEndings(newline)).Append(newline);
        // GitHub #200: every still-open finding from earlier rounds, with its fix verdict; none adds nothing.
        if (carried is not null)
            text.Append(newline).Append(carried).Append(newline);
        if (policyPaths is not null)
            text.Append(newline).Append(policyPaths).Append(newline);
        return text.ToString();
    }

    /// <summary>
    /// GitHub #197: one line per labelled policy layer (a named <c>policyPaths</c> entry) the run's stamp applied, such as
    /// <c>Path policy 'example-simulator' applied: Majors and Minors are advice</c>; the name and reason are literal text and an
    /// http(s) ref is a link. Null when none applied, so a run without one keeps its body byte for byte.
    /// </summary>
    internal static string? PolicyPaths(string? stampJson, string newline)
    {
        Func<string, string> link = r => ReviewLayerLabel.HttpLink(r) is { } url ? $"[ref]({url})" : Literal(r);
        var lines = ReviewPolicyLayering.LabelledLayersOf(stampJson).Select(l => l.AppliedSentence(Literal, link)!).ToList();
        // GitHub #196: a noteworthy risk tier comes first: its name, reason, what its policy did and the files that put the change in it.
        if (ReviewPolicyLayering.RiskTierOf(stampJson) is { Noteworthy: true } tier)
            lines.Insert(0, tier.Sentence(Literal, link));
        return lines.Count switch
        {
            0 => null,
            1 => lines[0],
            _ => string.Join(newline, lines.Select(l => $"- {l}")),
        };
    }

    private static (string Body, int SummaryOnlyCount, bool Truncated) Findings(IReadOnlyList<ReviewFinding> inline,
        IReadOnlyList<ReviewFinding> summaryOnly, bool literal, string newline, int? budget = null, bool details = false,
        Func<ReviewFinding, string, string>? notInline = null, bool inert = false)
    {
        var text = new StringBuilder();
        var inlineCount = AppendGroup(inline, $"Findings:{newline}", includeLine: false);
        var hint = ReviewConversationReplies.AnswerHint(summaryOnly);
        var summaryLabel = hint is null ? $"{newline}Listed here only:{newline}" : $"{newline}{hint}{newline}Listed here only:{newline}";
        var summaryOnlyCount = AppendGroup(summaryOnly, summaryLabel, includeLine: true);
        return (text.ToString(), summaryOnlyCount, inlineCount < inline.Count || summaryOnlyCount < summaryOnly.Count);

        int AppendGroup(IReadOnlyList<ReviewFinding> findings, string label, bool includeLine)
        {
            var count = 0;
            foreach (var finding in findings)
            {
                var key = Display(finding.Key);
                var severity = finding.Severity.ToString().ToLowerInvariant();
                var path = finding.FilePath.Length == 0 ? "the pull request" : includeLine ? $"{finding.FilePath}:{finding.LineStart}" : finding.FilePath;
                var location = literal ? Literal(path) : "\x60" + (inert ? ReviewCompactSummary.Inert(path) : path) + "\x60";
                var prefix = includeLine ? $"- {key}" : $"- **{key}**";
                var showDetails = includeLine && details && finding.Severity >= ReviewSeverity.Minor;
                var suffix = includeLine && !showDetails && ReviewRoundsPolicy.IsOutOfDiffAdvice(finding)
                    ? $" — {notInline?.Invoke(finding, location)}" : "";
                var record = $"{(count == 0 ? label : "")}{prefix} {severity} · {location}: {Display(finding.Title)}{suffix}{newline}"
                    + (showDetails ? Details(finding, location) : "");
                if (budget is int remaining)
                {
                    var bytes = Encoding.UTF8.GetByteCount(record);
                    if (bytes > remaining)
                        break;
                    budget = remaining - bytes;
                }

                text.Append(record);
                count++;
            }
            return count;
        }

        // CARD-2487 review D-1: in compact mode a model-written details tag is inert, so it cannot close the folded block early.
        string Display(string value) => literal ? Literal(value) : inert ? ReviewCompactSummary.Inert(value) : value;

        // GitHub #92: a summary-only finding at minor or above is posted in full, not as its title alone: the reason it is not
        // inline, its body and its suggested change, folded so the summary stays short. First-round nits keep one line.
        // GitHub #193: the reason is the rule that placed it (worth, analyzer placement, or the diff), server-written text.
        string Details(ReviewFinding finding, string location)
        {
            var reason = notInline?.Invoke(finding, location) ?? $"{location} is outside this PR's diff";
            var block = new StringBuilder()
                .Append("  <details><summary>Not inline: ").Append(reason).Append("</summary>")
                .Append(newline).Append(newline);
            var lines = (finding.Body ?? "").Trim().ReplaceLineEndings("\n").Split('\n');
            // CARD-2508 A-5: an HTML comment, pre or textarea the body opens and never closes is kept text, in both shapes, so it
            // cannot hide the rest of the summary. Literal text has no raw HTML to unhide. Review D-1: the scan reads the lines as
            // shown, so in compact mode an inert <details> line is text and an unclosed comment after it is still caught.
            var displayed = lines.Select(Display).ToList();
            var shown = literal ? displayed : ReviewCompactSummary.Unhide(displayed);
            foreach (var line in shown)
                block.Append("  ").Append(line).Append(newline);
            // CARD-2487 review D-1: in compact mode a fence the body never closes is closed here, before the suggestion and the
            // block's own </details>, so the rest of the summary is not read as code. CARD-2508 A-3: the lines as shown, so a fence
            // line inside a raw HTML block is not counted.
            if (inert && ReviewCompactSummary.UnclosedFence(shown) is { } unclosed)
                block.Append("  ").Append(unclosed).Append(newline);
            if (!string.IsNullOrWhiteSpace(finding.Suggestion))
            {
                // The suggestion is code, shown as written, in both modes: its fence is longer than any backtick run in it, so a
                // ``` line in the suggestion cannot close the fence and let raw markdown (or a </details>) into the PR.
                var suggestion = finding.Suggestion.Trim().ReplaceLineEndings("\n");
                var fence = Fence(suggestion);
                block.Append(newline).Append("  Suggested change:").Append(newline).Append("  ").Append(fence).Append(newline);
                foreach (var line in suggestion.Split('\n'))
                    block.Append("  ").Append(line).Append(newline);
                block.Append("  ").Append(fence).Append(newline);
            }

            return block.Append(newline).Append("  </details>").Append(newline).ToString();
        }
    }

    /// <summary>A backtick fence longer than the longest backtick run in <paramref name="code"/>, at least three.</summary>
    private static string Fence(string code)
    {
        int longest = 0, run = 0;
        foreach (var c in code)
        {
            run = c == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        return new string('`', Math.Max(3, longest + 1));
    }

    private static string? BelowBar(int count) => count > 0 ? $"{count} more below this round's bar are kept in Antiphon." : null;

    /// <summary>
    /// GitHub #155 follow-up: <c>**Shown, not blocking** · F2 minor: placed on facts 0.90, but worth 0.50 is below the blocking floor
    /// 0.60 (FactsBlock worthFloor)</c>; null when the FactsBlock rule held none back. Server-written keys, severities and numbers only.
    /// </summary>
    private static string? FactsHeld(IReadOnlyList<string> held) =>
        held.Count == 0 ? null : $"**Shown, not blocking** · {string.Join("; ", held)}";

    private static string? Verification(VerifyOutput? verify, bool skipped) => (skipped, verify) switch
    {
        (true, _) => "_These findings were not verified: no verifier is configured._",
        (_, { Dropped.Count: > 0 }) => $"{verify.Dropped.Count} findings were disproved by the verifier and dropped.",
        _ => null,
    };

    private static string Categorisation(CategorisationOutcome? outcome) => outcome is null
        ? "**Categorisation this iteration** · Unavailable"
        : $"**Categorisation this iteration** · {Literal(outcome.ChangeKind)}\n"
          + $"{Scores(outcome.Reach, outcome.ExternalContract, outcome.Data, outcome.RollbackAtRelease, outcome.ReversalAfterMonths, outcome.Exposure)}"
          + $"\n**Categories this iteration** · {Categories(outcome.Categories)}";

    private static string BlastRadius(ReviewRun run) =>
        $"**Blast radius across all iterations**\n"
        + Scores(run.BlastReach, run.BlastExternalContract, run.BlastData, run.BlastRollbackAtRelease, run.BlastReversalAfterMonths, run.BlastExposure);

    private static string Scores(int? reach, int? externalContract, int? data, int? rollback, int? reversal, int? exposure) =>
        string.Join("\n", new[]
        {
            Score("Reach", reach, ["One place", "A few", "A module", "Many modules", "System-wide"]),
            Score("External contract", externalContract, ["None", "Unlikely", "Possible", "Likely", "Certain"]),
            Score("Persistent data", data, ["None", "Unlikely", "Possible", "Likely", "Certain"]),
            Score("Rollback at release", rollback, ["Trivial", "Easy", "Moderate", "Hard", "Very hard"]),
            Score("Reversal after months", reversal, ["Trivial", "Easy", "Moderate", "Hard", "One-way door"]),
            Score("Exposure", exposure, ["Internal only", "Low", "Medium", "High", "Critical path"]),
        });

    private static string Score(string label, int? score, string[] levels) => score is >= 1 and <= 5
        ? $"- {label}: {score} · {levels[score.Value - 1]}"
        : $"- {label}: Unavailable";

    private static string Categories(IReadOnlyList<string> categories) => categories.Count == 0
        ? "Unavailable"
        : string.Join(", ", categories.Select(Literal));

    /// <summary>The selected checks, one a line; GitHub #202: with <paramref name="links"/> each id links to the check's detail page.</summary>
    private static string SelectedChecks(SelectOutput? selection, ReviewCheckLinks? links = null)
    {
        const string heading = "**Selected checks**";
        if (selection is null)
            return heading + " · Unavailable";
        var mentions = links?.Body();
        var checks = selection.Candidates.Where(c => c.Selected).OrderBy(c => c.Id, StringComparer.Ordinal)
            .Select(c => $"- {mentions?.Link(c.Id) ?? Literal(c.Id)} · {Literal(c.Title)}").ToList();
        return checks.Count == 0 ? heading + " · None" : heading + "\n" + string.Join("\n", checks);
    }

    internal static string Literal(string? value)
    {
        var text = new StringBuilder();
        foreach (var rune in (value ?? "").EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format)
            {
                if (text.Length == 0 || text[^1] != ' ')
                    text.Append(' ');
            }
            else if (rune.IsAscii && !char.IsAsciiLetterOrDigit((char)rune.Value))
            {
                // Entities keep dynamic punctuation out of Markdown syntax. A zero-width space also
                // breaks mentions, issue references and common autolinks in rendered text.
                text.Append("&#").Append(rune.Value).Append(';');
                if (rune.Value is '@' or '#' or '.' or ':')
                    text.Append("&#8203;");
            }
            else
            {
                text.Append(rune.ToString());
            }
        }

        return text.ToString().Trim();
    }
}
