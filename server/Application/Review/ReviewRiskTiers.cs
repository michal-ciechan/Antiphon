using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.FileSystemGlobbing;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #196: one risk-tier path declaration as a run considered it: its globs, its tier (and that tier's rank), the layer that declared
/// it (<c>instance</c>, <c>org</c>, <c>team</c>, <c>facet</c>, <c>graph</c> or <c>repo</c>) and where (<see cref="Detail"/>), and its
/// optional name, reason and ref (the #197 label shape).
/// </summary>
public sealed record ReviewRiskTierDeclaration(IReadOnlyList<string> Match, string Tier, string Source, string Detail, ReviewLayerLabel? Label = null)
{
    /// <summary>The rank of <see cref="Tier"/> when the run decided; null for a tier that is not defined (the declaration was left out).</summary>
    public int? Rank { get; init; }

    /// <summary>GitHub #248: the alias the declaration named its tier by (<see cref="Tier"/> is then the canonical name); null for the name.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Alias { get; init; }

    public static ReviewRiskTierDeclaration Of(ReviewRiskTierPath path, string source, string prefix)
    {
        var label = new ReviewLayerLabel(path.Name, path.Reason, path.Ref);
        var globs = path.Match.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()).ToList();
        return new(globs, path.Tier.Trim(), source,
            $"{prefix}{(path.Name is { } name ? $" '{name}'" : "")} ({string.Join(", ", globs)})", label.IsEmpty ? null : label);
    }
}

/// <summary>
/// GitHub #196: the risk tier a run was put in, stamped on the run's policy (<c>riskTier</c>) at intake. <see cref="Label"/> carries the
/// tier's name, the reason (the deciding declarations' reasons, or why the default tier) and a ref, as a #197 label. <see cref="Files"/>
/// are the files that put the change in it (<see cref="FileCount"/> in all); <see cref="Mix"/> names each tier a mixed change touched.
/// <see cref="Applied"/> and <see cref="Effect"/> say what the tier's policy block did. #198's approval rationale reads it from the stamp.
/// </summary>
public sealed record ReviewRiskTierOutcome(string Tier, int Rank, ReviewLayerLabel Label)
{
    public const string ByPaths = "paths";
    public const string ByDefault = "default";
    public const string ByLabel = "label";
    public const string ByFact = "fact";

    /// <summary>What decided the tier: <c>paths</c> (declarations), <c>default</c> (files outside every declared tier), <c>label</c> or <c>fact</c>.</summary>
    public string DecidedBy { get; init; } = ByPaths;

    public bool IsDefault { get; init; }

    public string DefaultTier { get; init; } = ReviewRiskTiers.DefaultTierName;

    public int DefaultRank { get; init; }

    /// <summary>The files that put the change in this tier (at most <see cref="ReviewRiskTiers.MaxStampedFiles"/>).</summary>
    public IReadOnlyList<string> Files { get; init; } = [];

    public int FileCount { get; init; }

    /// <summary>The changed files the tier was decided over (generated and snapshot files are left out).</summary>
    public int CountedFiles { get; init; }

    /// <summary>For a mixed change, each tier its files fell in, riskiest first: <c>low: 2 files</c>.</summary>
    public IReadOnlyList<string> Mix { get; init; } = [];

    /// <summary>A PR label or path fact that raised (or, when the instance allows, lowered) the tier.</summary>
    public string? Change { get; init; }

    /// <summary>
    /// GitHub #248: the aliases the deciding declarations, rule or default tier named <see cref="Tier"/> by (<c>cat-d</c> for the tier
    /// <c>tooling</c>); null when they used its name.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? NamedAs { get; init; }

    /// <summary>GitHub #248: <c> (alias 'cat-d')</c> after the tier's name when an alias decided it; empty otherwise.</summary>
    public string AliasText(Func<string, string>? text = null)
    {
        if (NamedAs is not { Count: > 0 } aliases)
            return "";
        text ??= static s => s;
        return $" ({(aliases.Count == 1 ? "alias" : "aliases")} {string.Join(", ", aliases.Select(a => $"'{text(a)}'"))})";
    }

    /// <summary>Every declaration the run considered, with its rank, so a later push can be checked against them.</summary>
    public IReadOnlyList<ReviewRiskTierDeclaration> Declarations { get; init; } = [];

    /// <summary>Whether guards bound the tier's layer: false only when the instance alone chose the tier and its policy.</summary>
    public bool Guarded { get; init; }

    /// <summary>Whether the tier's policy block was applied as a layer (false for a tier with none, or one every value of was refused).</summary>
    public bool Applied { get; init; }

    /// <summary>What the applied policy block did, for example <c>Majors and below are advice</c>; null when it did nothing.</summary>
    public string? Effect { get; init; }

    /// <summary>The tier's policy block as a layer (not stamped).</summary>
    [JsonIgnore]
    public JsonObject? Policy { get; init; }

    /// <summary>Worth a line in the run summary and the approval comment: the tier did something, is not the default, or the change was mixed.</summary>
    [JsonIgnore]
    public bool Noteworthy => Applied || !IsDefault || Mix.Count > 1 || Change is not null;

    /// <summary>
    /// One sentence for the summary and the approval comment: <c>Risk tier 'low' applied: dev-only simulator; Majors and below are advice.
    /// Files: a, b.</c> <paramref name="text"/> escapes literal text (Markdown) and <paramref name="link"/> renders the ref.
    /// </summary>
    public string Sentence(Func<string, string>? text = null, Func<string, string>? link = null)
    {
        text ??= static s => s;
        var sentence = new StringBuilder("Risk tier '").Append(text(Tier)).Append('\'').Append(AliasText(text));
        if (Applied)
            sentence.Append(" applied");
        if (Label.Reason is { } reason)
            sentence.Append(": ").Append(text(reason));
        if (Label.Ref is { } reference)
            sentence.Append(" (").Append((link ?? text)(reference)).Append(')');
        if (Effect is { } effect)
            sentence.Append("; ").Append(text(effect));
        sentence.Append('.');
        if (Change is { } change)
            sentence.Append(' ').Append(text(char.ToUpperInvariant(change[0]) + change[1..])).Append('.');
        if (Files.Count > 0)
        {
            sentence.Append(" Files: ").Append(string.Join(", ", Files.Take(5).Select(text)));
            if (FileCount > 5)
                sentence.Append($" and {FileCount - 5} more");
            sentence.Append('.');
        }

        if (Mix.Count > 1)
            sentence.Append(" A mixed change takes its highest-risk tier (").Append(string.Join(", ", Mix.Select(text))).Append(").");
        return sentence.ToString();
    }
}

/// <summary>
/// GitHub #196: declared per-path risk tiers. Pure: <see cref="ReviewPolicyResolver"/> gathers the declarations (the layered
/// <c>riskTiers.paths</c>, the repo file's and each bundle's top-level <c>riskTiers</c>) and applies the tier's policy block as a layer.
/// <para>
/// "Production files": the changed files whose <c>Review:Files</c> class is not <c>Generated</c> or <c>Snapshot</c> (machine-made files
/// follow whatever made them); tests, docs and config count, so a test of a production service keeps that change out of a low tier. When
/// every changed file is generated or a snapshot, all of them count. Each counted file takes the riskiest tier among the declarations
/// that match it (a file no declaration matches is in the default tier, <c>standard</c>), so a repo cannot lower what the instance or a
/// team declared; the change takes the riskiest tier of its files. A path fact rule raises a file's tier and a PR label rule the change's
/// (lowering only with <c>SourcesMayLower</c>).
/// </para>
/// </summary>
public static class ReviewRiskTiers
{
    public const string DefaultTierName = "standard";
    public const int MaxStampedFiles = 50;
    public const int MaxStampedDeclarations = 100;

    /// <summary>The severities in rank order (GitHub #91's approval bar and the posting bar).</summary>
    public static readonly IReadOnlyList<string> Severities = ["nit", "minor", "major", "blocker"];

    public static int SeverityRank(string? severity) => severity is null ? -1 : Severities.ToList().IndexOf(severity);

    /// <summary>GitHub #249: <c>approval.blockAtLeast: none</c>: no open finding blocks bot approval.</summary>
    public const string NoBlock = "none";

    /// <summary>The values of <c>approval.blockAtLeast</c> in rank order: the severities, then <see cref="NoBlock"/> above them all.</summary>
    public static readonly IReadOnlyList<string> ApprovalBars = [.. Severities, NoBlock];

    public static int ApprovalBarRank(string? bar) => bar is null ? -1 : ApprovalBars.ToList().IndexOf(bar);

    /// <summary>A tier as the run uses it: the built-in one with any configured row over it.</summary>
    public sealed record Tier(string Name, int Rank, string? Reason, string? Ref, ReviewRiskTierPolicy? Policy)
    {
        /// <summary>GitHub #248: the tier's other names, trimmed and distinct.</summary>
        public IReadOnlyList<string> Aliases { get; init; } = [];
    }

    /// <summary>
    /// The built-in tiers: <c>low</c> (Majors and below are advice, the issue's dev-only simulator), <c>standard</c> (the default: no
    /// change) and <c>high</c> (no change until the instance gives it a policy block).
    /// </summary>
    public static readonly IReadOnlyList<Tier> BuiltIn =
    [
        new("low", 10, null, null, new ReviewRiskTierPolicy { Approval = new ReviewApprovalSettings { BlockAtLeast = "blocker" } }),
        new(DefaultTierName, 20, null, null, null),
        new("high", 30, null, null, null),
    ];

    private static readonly JsonSerializerOptions LayerJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The tiers in force: the built-in ones, then each configured row by name (its unset fields keep the built-in tier's).</summary>
    public static IReadOnlyDictionary<string, Tier> EffectiveTiers(ReviewRiskTierSettings? settings)
    {
        var tiers = BuiltIn.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var row in settings?.Tiers ?? [])
        {
            if (string.IsNullOrWhiteSpace(row.Name))
                continue;
            var name = row.Name.Trim();
            tiers.TryGetValue(name, out var builtIn);
            if (row.Rank is null && builtIn is null)
                continue;
            tiers[name] = new Tier(builtIn?.Name ?? name, row.Rank ?? builtIn!.Rank, row.Reason ?? builtIn?.Reason, row.Ref ?? builtIn?.Ref,
                row.Policy ?? builtIn?.Policy)
            {
                Aliases = row.Aliases?.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList() ?? builtIn?.Aliases ?? [],
            };
        }

        return tiers;
    }

    /// <summary>
    /// GitHub #248: the tier <paramref name="name"/> names, by its name or one of its aliases (case-insensitively); null when none.
    /// <paramref name="alias"/> is <paramref name="name"/> (trimmed) when it matched an alias, null when it matched the name.
    /// </summary>
    public static Tier? Find(IReadOnlyDictionary<string, Tier> tiers, string? name, out string? alias)
    {
        alias = null;
        var key = name?.Trim() ?? "";
        if (key.Length == 0)
            return null;
        if (tiers.TryGetValue(key, out var tier))
            return tier;
        tier = tiers.Values.Where(t => t.Aliases.Contains(key, StringComparer.OrdinalIgnoreCase)).OrderBy(t => t.Rank).FirstOrDefault();
        if (tier is not null)
            alias = key;
        return tier;
    }

    /// <summary>The changed files a tier (and a <c>policyPaths</c> entry with <c>appliesWhen: all</c>) is decided over; see the class summary.</summary>
    public static IReadOnlyList<string> CountedFiles(IEnumerable<string> changed, ReviewFileClassifier classifier)
    {
        var all = changed.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        var counted = all.Where(p => classifier.Classify(p) is not (ReviewFileClass.Generated or ReviewFileClass.Snapshot)).ToList();
        return counted.Count > 0 ? counted : all;
    }

    /// <summary>A tier's policy block as a layer tree (only the keys it sets); null when it sets none.</summary>
    public static JsonObject? PolicyLayer(ReviewRiskTierPolicy? policy)
    {
        if (policy is null)
            return null;
        var tree = JsonSerializer.SerializeToNode(policy, LayerJson) as JsonObject;
        return tree is { Count: > 0 } ? tree : null;
    }

    /// <summary>What decides a run's tier.</summary>
    /// <param name="Settings">The merged <c>riskTiers</c> (tier definitions, default tier, label and fact rules).</param>
    /// <param name="Declarations">Every path declaration, in layer order.</param>
    /// <param name="TierFromInstance">Whether a tier's definition came from the instance (or is built in), not a layer above it.</param>
    /// <param name="DefaultFromInstance">Whether the default tier was chosen by the instance.</param>
    public sealed record Input(ReviewRiskTierSettings? Settings, IReadOnlyList<ReviewRiskTierDeclaration> Declarations, IReadOnlyList<string> Counted,
        IReadOnlyList<string>? Labels, ReviewFactsSettings? Facts, Func<string, bool>? TierFromInstance = null, bool DefaultFromInstance = true);

    private sealed record FileTier(string Path, Tier Tier, ReviewRiskTierDeclaration? By, string? Via, string? Fact = null, string? Alias = null);

    /// <summary>
    /// The run's tier, or null when nothing is declared (no declaration, no label or fact rule) or nothing changed: such a run behaves
    /// exactly as before. A declaration of an undefined tier is left out with a note in <paramref name="notes"/>.
    /// </summary>
    public static ReviewRiskTierOutcome? Decide(Input input, List<string> notes)
    {
        var settings = input.Settings;
        var labelRules = settings?.LabelRules ?? [];
        var factRules = settings?.FactRules ?? [];
        if (input.Declarations.Count == 0 && labelRules.Count == 0 && factRules.Count == 0 || input.Counted.Count == 0)
            return null;

        var tiers = EffectiveTiers(settings);
        var defaultTier = Find(tiers, settings?.DefaultTier, out var defaultAlias) ?? tiers[DefaultTierName];
        var declarations = new List<ReviewRiskTierDeclaration>();
        foreach (var declaration in input.Declarations)
        {
            if (declaration.Match.Count == 0)
                continue;
            if (Find(tiers, declaration.Tier, out var alias) is not { } tier)
            {
                notes.Add($"{declaration.Detail}: the risk tier '{declaration.Tier}' is not defined; the declaration was left out.");
                continue;
            }

            declarations.Add(declaration with { Tier = tier.Name, Rank = tier.Rank, Alias = alias });
        }

        var matchers = declarations.Select(d =>
        {
            var matcher = new Matcher(StringComparison.Ordinal);
            matcher.AddIncludePatterns(d.Match);
            return matcher;
        }).ToList();
        var mayLower = settings?.SourcesMayLower == true;
        var files = new List<FileTier>();
        foreach (var path in input.Counted)
        {
            var tier = defaultTier;
            var alias = defaultAlias;
            ReviewRiskTierDeclaration? by = null;
            for (var i = 0; i < declarations.Count; i++)
            {
                if (matchers[i].Match(path).HasMatches && (by is null || declarations[i].Rank > by.Rank))
                {
                    by = declarations[i];
                    tier = tiers[by.Tier];
                    alias = by.Alias;
                }
            }

            string? via = null;
            string? factText = null;
            if (factRules.Count > 0 && FactTier(path, input.Facts, factRules, tiers) is { } fact
                && (fact.Tier.Rank > tier.Rank || mayLower && fact.Tier.Rank < tier.Rank))
            {
                via = $"{(fact.Tier.Rank > tier.Rank ? "raised" : "lowered")} from '{tier.Name}' by the path fact {fact.Why}";
                factText = fact.Why;
                tier = fact.Tier;
                alias = fact.Alias;
                by = null;
            }

            files.Add(new FileTier(path, tier, by, via, factText, alias));
        }

        var top = files.Select(f => f.Tier).OrderByDescending(t => t.Rank).ThenBy(t => t.Name, StringComparer.Ordinal).First();
        var deciding = files.Where(f => f.Tier.Name == top.Name).ToList();
        var decidedBy = deciding.Any(f => f.Via is not null) ? ReviewRiskTierOutcome.ByFact
            : deciding.All(f => f.By is null) ? ReviewRiskTierOutcome.ByDefault : ReviewRiskTierOutcome.ByPaths;
        string? change = deciding.Select(f => f.Via).FirstOrDefault(v => v is not null);
        var namedAs = deciding.Select(f => f.Alias).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // A PR label rule: raises the change's tier, and lowers it only where the instance allows.
        var labels = input.Labels ?? [];
        var labelHit = labelRules
            .Where(r => labels.Contains(r.Label?.Trim() ?? "", StringComparer.OrdinalIgnoreCase))
            .Select(r => (Rule: r, Tier: Find(tiers, r.Tier, out var ruleAlias), Alias: ruleAlias)).Where(h => h.Tier is not null)
            .OrderByDescending(h => h.Tier!.Rank).FirstOrDefault();
        if (labelHit.Tier is { } labelTier && (labelTier.Rank > top.Rank || mayLower && labelTier.Rank < top.Rank))
        {
            change = $"{(labelTier.Rank > top.Rank ? "raised" : "lowered")} from '{top.Name}' by the PR label '{labelHit.Rule.Label.Trim()}'";
            top = labelTier;
            decidedBy = ReviewRiskTierOutcome.ByLabel;
            deciding = [];
            namedAs = labelHit.Alias is { } labelAlias ? [labelAlias] : [];
        }

        // Nothing declared that the run read, and no label or fact rule changed anything: the run has no tier, as before.
        if (declarations.Count == 0 && decidedBy == ReviewRiskTierOutcome.ByDefault && change is null)
            return null;

        var reason = decidedBy switch
        {
            ReviewRiskTierOutcome.ByLabel => Join($"PR label '{labelHit.Rule!.Label.Trim()}'", top.Reason),
            ReviewRiskTierOutcome.ByDefault => Join($"{Count(deciding.Count)} outside every declared tier", top.Reason),
            ReviewRiskTierOutcome.ByFact => Join($"path fact {string.Join(", ", deciding.Select(f => f.Fact).OfType<string>().Distinct().Take(3))}", top.Reason),
            _ => deciding.Select(f => f.By?.Label?.Reason).OfType<string>().Distinct(StringComparer.Ordinal).ToList() is { Count: > 0 } reasons
                ? string.Join("; ", reasons.Take(3))
                : top.Reason,
        };
        var reference = deciding.Select(f => f.By?.Label?.Ref).FirstOrDefault(r => r is not null) ?? top.Ref;
        var mix = files.GroupBy(f => f.Tier.Name).Select(g => (Tier: g.First().Tier, Count: g.Count()))
            .OrderByDescending(g => g.Tier.Rank).Select(g => $"{g.Tier.Name}: {Count(g.Count)}").ToList();

        // Guards bind the tier's layer unless the instance alone chose it: the tier's definition and every deciding declaration (a label or
        // fact rule is the instance's own).
        var fromInstance = input.TierFromInstance?.Invoke(top.Name) ?? true;
        var sources = decidedBy switch
        {
            ReviewRiskTierOutcome.ByPaths => deciding.Select(f => f.By?.Source).OfType<string>().All(IsInstance),
            ReviewRiskTierOutcome.ByDefault => input.DefaultFromInstance,
            _ => true,
        };

        return new ReviewRiskTierOutcome(top.Name, top.Rank, new ReviewLayerLabel(top.Name, reason, reference))
        {
            DecidedBy = decidedBy,
            IsDefault = string.Equals(top.Name, defaultTier.Name, StringComparison.OrdinalIgnoreCase),
            DefaultTier = defaultTier.Name,
            DefaultRank = defaultTier.Rank,
            Files = deciding.Select(f => f.Path).Take(MaxStampedFiles).ToList(),
            FileCount = deciding.Count,
            CountedFiles = files.Count,
            Mix = mix.Count > 1 ? mix : [],
            Change = change,
            NamedAs = namedAs.Count > 0 ? namedAs : null,
            Declarations = declarations.Take(MaxStampedDeclarations).ToList(),
            Guarded = !(fromInstance && sources),
            Policy = PolicyLayer(top.Policy),
        };

        static string? Join(string first, string? second) => second is null ? first : $"{first}; {second}";
        static bool IsInstance(string source) => source is ReviewPolicyLayering.InstanceLayer or ReviewPolicyLayering.DefaultLayer;
    }

    private static string Count(int files) => files == 1 ? "1 file" : $"{files} files";

    /// <summary>The riskiest tier a fact rule gives <paramref name="path"/>, from its path facts and the static app facts.</summary>
    private static (Tier Tier, string Why, string? Alias)? FactTier(string path, ReviewFactsSettings? facts, IReadOnlyList<ReviewRiskTierFactRule> rules,
        IReadOnlyDictionary<string, Tier> tiers)
    {
        if (facts is null)
            return null;
        var known = ReviewPathFacts.Extract(facts.PathPatterns, [path])
            .ToDictionary(f => f.Key, f => f.Value.ToList(), StringComparer.OrdinalIgnoreCase);
        foreach (var app in known.GetValueOrDefault("app")?.ToList() ?? [])
        {
            foreach (var (key, value) in facts.Apps.GetValueOrDefault(app) ?? [])
            {
                if (!string.IsNullOrWhiteSpace(key) && value is not null)
                    ReviewPathFacts.Add(known, $"app.{key.Trim()}", value.Trim());
            }
        }

        (Tier Tier, string Why, string? Alias)? best = null;
        foreach (var rule in rules)
        {
            if (known.TryGetValue(rule.Fact?.Trim() ?? "", out var values) && values.Contains(rule.Value?.Trim() ?? "", StringComparer.OrdinalIgnoreCase)
                && Find(tiers, rule.Tier, out var alias) is { } tier && (best is null || tier.Rank > best.Value.Tier.Rank))
                best = (tier, $"{rule.Fact!.Trim()}={rule.Value!.Trim()}", alias);
        }

        return best;
    }

    /// <summary>
    /// The outcome once its policy block was resolved as a layer: whether it applied, and what it did (the approval bar it set, the other
    /// values it set, and any a guard kept).
    /// </summary>
    public static ReviewRiskTierOutcome Settle(ReviewRiskTierOutcome outcome, ReviewResolvedPolicy resolved)
    {
        var layer = resolved.Layers.LastOrDefault(l => l.Layer == ReviewPolicyLayering.RiskTierLayer);
        var set = resolved.Values.Where(v => v.Source == ReviewPolicyLayering.RiskTierLayer).ToList();
        var parts = new List<string>();
        if (set.FirstOrDefault(v => v.Path == "approval.blockAtLeast")?.Value is JsonValue bar && bar.GetValueKind() == JsonValueKind.String)
            parts.Add(BarEffect(bar.GetValue<string>()));
        var others = set.Where(v => v.Path != "approval.blockAtLeast").Select(v => v.Path.IndexOf('[') is >= 0 and var at ? v.Path[..at] : v.Path)
            .Distinct(StringComparer.Ordinal).ToList();
        if (others.Count > 0)
            parts.Add($"sets {string.Join(", ", others)}");
        var refused = (resolved.Guards ?? []).Where(d => d.Layer == layer?.Detail).Select(d => d.Target).Distinct(StringComparer.Ordinal).ToList();
        if (refused.Count > 0)
            parts.Add($"a guard kept {string.Join(", ", refused)}");
        return outcome with { Applied = layer?.Applied == true, Effect = parts.Count == 0 ? null : string.Join("; ", parts) };
    }

    /// <summary>The approval bar in words: <c>blocker</c> makes Majors and below advice; GitHub #249: <c>none</c> makes every finding advice.</summary>
    public static string BarEffect(string blockAtLeast) => blockAtLeast switch
    {
        NoBlock => "no finding blocks approval (every finding is advice)",
        "blocker" => "Majors and below are advice",
        "major" => "Minors and below are advice",
        "minor" => "Nits are advice",
        _ => "every finding above the posting bar blocks approval",
    };

    /// <summary>
    /// GitHub #196: whether the tier decided at intake still holds for the change as it is now (the policy is stamped once, at intake). A
    /// push that adds a file of a riskier tier (by the stamped declarations, else the default tier) returns why a person must decide;
    /// null when the tier holds, applied nothing, or a PR label decided it.
    /// </summary>
    public static string? Lapsed(ReviewRiskTierOutcome outcome, IEnumerable<string> changedNow, ReviewFileClassifier classifier)
    {
        if (!outcome.Applied || outcome.DecidedBy == ReviewRiskTierOutcome.ByLabel)
            return null;
        var declarations = outcome.Declarations.Where(d => d.Rank is not null && d.Match.Count > 0).Select(d =>
        {
            var matcher = new Matcher(StringComparison.Ordinal);
            matcher.AddIncludePatterns(d.Match);
            return (Declaration: d, Matcher: matcher);
        }).ToList();
        foreach (var path in CountedFiles(changedNow, classifier))
        {
            var (tier, rank, matched) = (outcome.DefaultTier, outcome.DefaultRank, false);
            foreach (var (declaration, matcher) in declarations)
            {
                if (matcher.Match(path).HasMatches && (!matched || declaration.Rank > rank))
                    (tier, rank, matched) = (declaration.Tier, declaration.Rank!.Value, true);
            }

            if (rank > outcome.Rank)
                return $"risk tier '{outcome.Tier}' was decided at intake, but {path} is now in the riskier tier '{tier}' (GitHub #196)";
        }

        return null;
    }

    /// <summary>What is wrong with a <c>RiskTiers</c> section, each naming its key; empty when it is usable.</summary>
    public static IReadOnlyList<string> Problems(string prefix, ReviewRiskTierSettings? settings)
    {
        var problems = new List<string>();
        if (settings is null)
            return problems;
        var builtIn = BuiltIn.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < (settings.Tiers?.Count ?? 0); i++)
        {
            var row = settings.Tiers![i];
            var key = $"{prefix}:Tiers:{i}";
            if (string.IsNullOrWhiteSpace(row.Name))
            {
                problems.Add($"{key}:Name is required.");
                continue;
            }

            if (!seen.Add(row.Name.Trim()))
                problems.Add($"{key} repeats the tier '{row.Name.Trim()}'.");
            if (row.Rank is null && !builtIn.Contains(row.Name.Trim()))
                problems.Add($"{key} ('{row.Name.Trim()}') needs a Rank (higher is riskier; low is 10, standard 20, high 30).");
            if (row.Policy?.Approval?.BlockAtLeast is { } bar && ApprovalBarRank(bar) < 0)
                problems.Add($"{key}:Policy:Approval:BlockAtLeast '{bar}' is not {string.Join(", ", ApprovalBars)}.");
            for (var j = 0; j < (row.Aliases?.Count ?? 0); j++)
            {
                if (string.IsNullOrWhiteSpace(row.Aliases![j]))
                    problems.Add($"{key}:Aliases:{j} is blank.");
            }
            for (var j = 0; j < (row.Policy?.Post?.Count ?? 0); j++)
            {
                if (SeverityRank(row.Policy!.Post![j].MinSeverity) < 0)
                    problems.Add($"{key}:Policy:Post:{j}:MinSeverity '{row.Policy.Post[j].MinSeverity}' is not {string.Join(", ", Severities)}.");
                // GitHub #155 follow-up: a tier's row may set FactsBlock too.
                ReviewPolicySettingsValidator.FactsBlock(problems, $"{key}:Policy:Post:{j}", row.Policy.Post[j]);
            }
        }

        var tiers = EffectiveTiers(settings);
        foreach (var group in tiers.Values.GroupBy(t => t.Rank).Where(g => g.Count() > 1))
            problems.Add($"{prefix}:Tiers: the tiers {string.Join(", ", group.Select(t => $"'{t.Name}'"))} share the rank {group.Key}; each tier needs its own.");
        // GitHub #248: an alias names one tier, and is not another tier's name.
        var aliasOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tier in tiers.Values.OrderBy(t => t.Rank).ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var alias in tier.Aliases)
            {
                if (tiers.TryGetValue(alias, out var named) && !string.Equals(named.Name, tier.Name, StringComparison.OrdinalIgnoreCase))
                    problems.Add($"{prefix}:Tiers: the alias '{alias}' of the tier '{tier.Name}' is the name of the tier '{named.Name}'.");
                else if (aliasOf.TryGetValue(alias, out var other) && !string.Equals(other, tier.Name, StringComparison.OrdinalIgnoreCase))
                    problems.Add($"{prefix}:Tiers: the tiers '{other}' and '{tier.Name}' share the alias '{alias}'; an alias names one tier.");
                else
                    aliasOf.TryAdd(alias, tier.Name);
            }
        }

        if (settings.DefaultTier is { } defaultTier && Find(tiers, defaultTier, out _) is null)
            problems.Add($"{prefix}:DefaultTier '{defaultTier}' is not a defined tier.");
        for (var i = 0; i < (settings.Paths?.Count ?? 0); i++)
        {
            var path = settings.Paths![i];
            var key = $"{prefix}:Paths:{i}";
            if (Find(tiers, path.Tier, out _) is null)
                problems.Add($"{key}:Tier '{path.Tier}' is not a defined tier.");
            if (path.Match is not { Count: > 0 } || path.Match.All(string.IsNullOrWhiteSpace))
                problems.Add($"{key}:Match lists no glob.");
            foreach (var glob in path.Match ?? [])
            {
                if (glob?.Contains('\\') == true || glob?.TrimStart().StartsWith('/') == true)
                    problems.Add($"{key}:Match '{glob}' must be repo-relative with '/' separators.");
            }
        }

        for (var i = 0; i < (settings.LabelRules?.Count ?? 0); i++)
        {
            var rule = settings.LabelRules![i];
            if (string.IsNullOrWhiteSpace(rule.Label))
                problems.Add($"{prefix}:LabelRules:{i}:Label is required.");
            if (Find(tiers, rule.Tier, out _) is null)
                problems.Add($"{prefix}:LabelRules:{i}:Tier '{rule.Tier}' is not a defined tier.");
        }

        for (var i = 0; i < (settings.FactRules?.Count ?? 0); i++)
        {
            var rule = settings.FactRules![i];
            if (string.IsNullOrWhiteSpace(rule.Fact) || string.IsNullOrWhiteSpace(rule.Value))
                problems.Add($"{prefix}:FactRules:{i} needs a Fact and a Value.");
            if (Find(tiers, rule.Tier, out _) is null)
                problems.Add($"{prefix}:FactRules:{i}:Tier '{rule.Tier}' is not a defined tier.");
        }

        return problems;
    }
}
