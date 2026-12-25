using System.Text;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.FileSystemGlobbing;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review;

/// <summary>A version bump in a deployment file, and the refs it maps to in its source repo (GitHub #95).</summary>
public sealed record ShippedBump(string File, string Key, string From, string To, string SourceRepo, string FromRef, string ToRef)
{
    /// <summary>
    /// CARD-2418 (D-6): the configured CI workflow (<see cref="ReviewShippedSource.Workflow"/>) whose runs map each version to the
    /// commit it was built from; null resolves <see cref="FromRef"/>..<see cref="ToRef"/>.
    /// </summary>
    public string? Workflow { get; init; }

    /// <summary>
    /// CARD-2418 (D-7): the configured registry (<see cref="ReviewShippedSource.ImageRegistry"/>) whose image tags carry the commit each
    /// version was built from; null, or with <see cref="Workflow"/> set, resolves <see cref="FromRef"/>..<see cref="ToRef"/>.
    /// </summary>
    public string? ImageRegistry { get; init; }

    /// <summary>CARD-2418 (D-7): the image repository on <see cref="ImageRegistry"/> whose tags are the versions.</summary>
    public string? ImageRepository { get; init; }

    /// <summary>CARD-2418 (D-9): the configured lower environment (<see cref="ReviewShippedSource.SoakEnvironment"/>); null reads none.</summary>
    public string? SoakEnvironment { get; init; }

    /// <summary>CARD-2418 (D-9): keys of the bump's file set at the head and not at the base, at most 20; null when none were read.</summary>
    public IReadOnlyList<string>? KeysAdded { get; init; }

    /// <summary>CARD-2418 (D-9): keys of the bump's file set at the base and not at the head, at most 20; null when none were read.</summary>
    public IReadOnlyList<string>? KeysRemoved { get; init; }

    /// <summary>
    /// CARD-2418 (D-9): the changed rollout keys of the bump's file (<c>**.strategy.type</c>, <c>**.maxUnavailable</c>,
    /// <c>**.replicas</c>) as <c>key=value</c>, at most 5; null when none changed.
    /// </summary>
    public IReadOnlyList<string>? RolloutChanges { get; init; }

    /// <summary>
    /// A bump is its file, key, versions, refs and configured lookups. The notes read from the file (<see cref="KeysAdded"/>,
    /// <see cref="KeysRemoved"/>, <see cref="RolloutChanges"/>) describe it and are not part of its identity.
    /// </summary>
    public bool Equals(ShippedBump? other) =>
        other is not null
        && (File, Key, From, To, SourceRepo, FromRef, ToRef) == (other.File, other.Key, other.From, other.To, other.SourceRepo, other.FromRef, other.ToRef)
        && (Workflow, ImageRegistry, ImageRepository, SoakEnvironment) == (other.Workflow, other.ImageRegistry, other.ImageRepository, other.SoakEnvironment);

    public override int GetHashCode() =>
        HashCode.Combine(HashCode.Combine(File, Key, From, To, SourceRepo, FromRef, ToRef), Workflow, ImageRegistry, ImageRepository, SoakEnvironment);
}

/// <summary>What the shipped-changes step read for one bump: the comparison and diff, or why the range was not resolved.</summary>
public sealed record ShippedRange(ShippedBump Bump, CodeHostComparison? Comparison, string? Diff, string? Failure)
{
    /// <summary>Past <see cref="ReviewShippedChanges.MaxResolvedBumps"/>: listed, never read from the code host.</summary>
    public bool OverCap { get; init; }

    /// <summary>
    /// CARD-2418 (D-1): the source repo's commits in the range, from <c>ListCommitsAsync</c> on the bump's refs after the compare
    /// succeeded. Null when the host cannot list them or the range was not compared.
    /// </summary>
    public IReadOnlyList<CodeHostCommit>? Commits { get; init; }

    /// <summary>CARD-2418 (D-1): why the commit list failed. The comparison, file list and diff stay.</summary>
    public string? CommitListFailure { get; init; }

    /// <summary>
    /// CARD-2418 (D-6, D-7): the head SHAs <see cref="ShippedBump.Workflow"/>'s runs built <see cref="ShippedBump.From"/> and
    /// <see cref="ShippedBump.To"/> from, or (D-7) the two image tags' revision labels, which the range compared instead of the
    /// template refs; null without a workflow or a found pair of labels.
    /// </summary>
    public string? FromSha { get; init; }

    /// <inheritdoc cref="FromSha"/>
    public string? ToSha { get; init; }

    /// <summary>The refs the range compared: the workflow SHAs when there are both, else the bump's template refs.</summary>
    public string ComparedFrom => FromSha is not null && ToSha is not null ? FromSha : Bump.FromRef;

    /// <inheritdoc cref="ComparedFrom"/>
    public string ComparedTo => FromSha is not null && ToSha is not null ? ToSha : Bump.ToRef;

    /// <summary>
    /// CARD-2418 (D-9): the newest deployments to <see cref="ShippedBump.SoakEnvironment"/> on the source repo, read after the compare
    /// succeeded; null when no environment is configured, the read failed, or the host has no deployments API.
    /// </summary>
    public IReadOnlyList<CodeHostDeployment>? SoakDeployments { get; init; }

    /// <summary>CARD-2418 (D-9): why the soak environment's deployments were not read (a failure kind and status, never a request).</summary>
    public string? SoakFailure { get; init; }

    public string Note => Failure is null
        ? $"reviewed bump {Bump.From} -> {Bump.To} = {Bump.SourceRepo} {ComparedFrom}..{ComparedTo} ({Comparison!.AheadBy} commits, {Comparison.Files.Count} files)"
        : $"bump {Bump.From} -> {Bump.To} in {Bump.File}: source range not resolved ({Failure})";
}

/// <summary>
/// GitHub #95: a PR that only bumps an image tag or version is reviewed as the one changed line, while the risk is the
/// code the bump ships. With <c>ShippedSources</c> configured, a changed value under one of an entry's keys is a bump;
/// its old and new versions map to refs in the source repo, and that compare range (commit count, files with migrations
/// and schema first, and the diff within the budget) joins every reviewer's pack as "Shipped changes".
/// </summary>
public static class ReviewShippedChanges
{
    public static Task<IReadOnlyList<ShippedBump>> DetectAsync(ICodeHost host, CodeHostTarget target, CodeHostRange range,
        IReadOnlyList<CodeHostChangedFile> files, IReadOnlyList<ReviewShippedSource> sources, CancellationToken ct) =>
        DetectAsync(host, target, range, files, sources, [], ct);

    /// <summary>
    /// The bumps in the changed files: values under a keyed source's <c>Keys</c>, a gitlink's two SHAs, and (CARD-2418 D-5)
    /// mapped entries of a named source's sequence. Nothing is requested beyond the two reads of each matching file.
    /// </summary>
    public static async Task<IReadOnlyList<ShippedBump>> DetectAsync(ICodeHost host, CodeHostTarget target, CodeHostRange range,
        IReadOnlyList<CodeHostChangedFile> files, IReadOnlyList<ReviewShippedSource> sources, IReadOnlyList<ReviewShippedNamedSource> namedSources,
        CancellationToken ct)
    {
        var bumps = new List<ShippedBump>();
        foreach (var file in files.Where(f => f.Status == CodeHostFileStatus.Modified))
        {
            var matching = sources.Where(s => s.Files.Count > 0 && Matches(s.Files, file.Path) && !string.IsNullOrWhiteSpace(s.SourceRepo)).ToList();
            var named = namedSources.Where(s => s is { Files.Count: > 0, Repos.Count: > 0 } && Matches(s.Files, file.Path)).ToList();
            if (matching.Count == 0 && named.Count == 0)
                continue;

            // CARD-2418 (D-4): a submodule gitlink names its two commits; it has no YAML to read and no version to template.
            if (IsCommitSha(file.GitLinkFromSha) && IsCommitSha(file.GitLinkToSha))
            {
                if (!string.Equals(file.GitLinkFromSha, file.GitLinkToSha, StringComparison.Ordinal))
                {
                    foreach (var source in matching)
                        bumps.Add(new ShippedBump(file.Path, GitLinkKey, file.GitLinkFromSha!, file.GitLinkToSha!, source.SourceRepo.Trim(),
                            file.GitLinkFromSha!, file.GitLinkToSha!) { SoakEnvironment = Soak(source) });
                }

                continue;
            }

            IReadOnlyList<(string Path, string? Before, string? After)> changed;
            FileNotes notes;
            try
            {
                var before = await host.ReadFileAsync(target, range.BaseSha, file.Path, ct);
                var after = await host.ReadFileAsync(target, range.HeadSha, file.Path, ct);
                if (before is null || after is null)
                    continue;
                changed = matching.Count > 0 ? ReviewSimpleChange.ChangedValues(before, after) : [];
                notes = matching.Count > 0 ? NotesOf(changed) : TryNotesOf(before, after);
                foreach (var source in named)
                    bumps.AddRange(NamedBumps(file.Path, before, after, source).Select(b => notes.Apply(b)));
            }
            catch (Exception ex) when (ex is CodeHostException or YamlException)
            {
                continue;
            }

            foreach (var (path, from, to) in changed)
            {
                // A quoting or tag change keeps the version: it ships nothing.
                if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to) || string.Equals(from, to, StringComparison.Ordinal))
                    continue;
                foreach (var source in matching.Where(s => s.Keys.Any(k => ReviewSimpleChange.KeyMatches(k, path))))
                {
                    var template = string.IsNullOrWhiteSpace(source.RefTemplate) ? "{version}" : source.RefTemplate;
                    bumps.Add(notes.Apply(new ShippedBump(file.Path, path, from, to, source.SourceRepo.Trim(),
                        template.Replace("{version}", from, StringComparison.Ordinal), template.Replace("{version}", to, StringComparison.Ordinal))
                    {
                        Workflow = string.IsNullOrWhiteSpace(source.Workflow) ? null : source.Workflow.Trim(),
                        ImageRegistry = string.IsNullOrWhiteSpace(source.ImageRegistry) || string.IsNullOrWhiteSpace(source.ImageRepository)
                            ? null : source.ImageRegistry.Trim(),
                        ImageRepository = string.IsNullOrWhiteSpace(source.ImageRegistry) || string.IsNullOrWhiteSpace(source.ImageRepository)
                            ? null : source.ImageRepository.Trim(),
                        SoakEnvironment = Soak(source),
                    }));
                }
            }
        }

        return bumps.DistinctBy(b => (b.SourceRepo, b.FromRef, b.ToRef)).ToList();
    }

    /// <summary>
    /// CARD-2418 (D-5): the mapped entries of <paramref name="source"/>'s sequence whose version text changed between
    /// <paramref name="before"/> and <paramref name="after"/>. An entry is keyed by its pair field when that scalar is non-empty,
    /// otherwise by its name field; a key absent from <c>Repos</c>, present on one side only, or listed twice on a side gives no
    /// bump, and neither does a version that is not a plain ref. Throws <see cref="YamlException"/> for text that is not YAML or
    /// passes the walk's depth or node cap.
    /// </summary>
    internal static IReadOnlyList<ShippedBump> NamedBumps(string file, string before, string after, ReviewShippedNamedSource source)
    {
        if (!IsFieldName(source.Sequence) || !IsFieldName(source.NameField) || !IsFieldName(source.VersionField)
            || source.PairField is { Length: > 0 } pair && !IsFieldName(pair))
            return [];
        var repos = new Dictionary<string, ReviewShippedNamedRepo>(source.Repos, StringComparer.Ordinal);
        var from = NamedVersions(before, source);
        var to = NamedVersions(after, source);
        var bumps = new List<ShippedBump>();
        foreach (var (key, oldVersion) in from)
        {
            if (oldVersion is null || !to.TryGetValue(key, out var newVersion) || newVersion is null
                || string.Equals(oldVersion, newVersion, StringComparison.Ordinal)
                || !repos.TryGetValue(key, out var repo) || string.IsNullOrWhiteSpace(repo?.SourceRepo))
                continue;
            var template = string.IsNullOrWhiteSpace(repo!.RefTemplate) ? "{version}" : repo.RefTemplate;
            bumps.Add(new ShippedBump(file, $"{source.Sequence}[{key}].{source.VersionField}", oldVersion, newVersion, repo.SourceRepo.Trim(),
                template.Replace("{version}", oldVersion, StringComparison.Ordinal), template.Replace("{version}", newVersion, StringComparison.Ordinal)));
        }

        return bumps;
    }

    /// <summary>Most entries one named sequence is read for; a longer sequence is not a deployment manifest and gives no bump.</summary>
    private const int MaxNamedEntries = 1_000;

    /// <summary>Longest entry key read: anything longer is not a chart or image name.</summary>
    private const int MaxNamedText = 256;

    /// <summary>
    /// Each entry key's version in the top-level <see cref="ReviewShippedNamedSource.Sequence"/> of every document, or null for a key
    /// that is ambiguous (listed twice) or whose version is not a plain ref. Only the root mapping, the sequence and each entry's
    /// direct scalar fields are read; nothing is walked recursively.
    /// </summary>
    private static Dictionary<string, string?> NamedVersions(string text, ReviewShippedNamedSource source)
    {
        var versions = new Dictionary<string, string?>(StringComparer.Ordinal);
        var stream = SafeYaml.Load(text, NamedMaxDepth, NamedMaxNodes);
        foreach (var document in stream.Documents)
        {
            if (document.RootNode is not YamlMappingNode root || Child(root, source.Sequence) is not YamlSequenceNode sequence
                || sequence.Children.Count > MaxNamedEntries)
                continue;
            foreach (var item in sequence.Children)
            {
                if (item is not YamlMappingNode entry)
                    continue;
                var key = Field(entry, source.PairField) is { Length: > 0 } paired ? paired : Field(entry, source.NameField);
                if (key is not { Length: > 0 and <= MaxNamedText })
                    continue;
                var version = Field(entry, source.VersionField);
                versions[key] = versions.ContainsKey(key) || !IsRefText(version) ? null : version;
            }
        }

        return versions;
    }

    /// <summary>The same caps <see cref="ReviewSimpleChange.ChangedValues"/> refuses a values file at.</summary>
    private const int NamedMaxDepth = 64;

    private const int NamedMaxNodes = 20_000;

    /// <summary>The value under the first scalar key equal (ordinally) to <paramref name="name"/>; a linear scan, no node hashing.</summary>
    private static YamlNode? Child(YamlMappingNode map, string name)
    {
        foreach (var (key, value) in map.Children)
        {
            if (key is YamlScalarNode { Value: { } text } && string.Equals(text, name, StringComparison.Ordinal))
                return value;
        }

        return null;
    }

    /// <summary>An entry's direct scalar field, trimmed; null when the field is absent, not a scalar, or the name is unset.</summary>
    private static string? Field(YamlMappingNode entry, string? name) =>
        name is { Length: > 0 } && Child(entry, name) is YamlScalarNode scalar ? scalar.Value?.Trim() : null;

    /// <summary>Longest version text read: an OCI tag is at most 128 characters.</summary>
    private const int MaxNamedVersion = 128;

    /// <summary>
    /// A version text that can stand in a ref: 1 to 128 ASCII letters, digits, <c>.</c>, <c>_</c>, <c>-</c> or <c>+</c> (an OCI
    /// tag or a semantic version with build metadata), not starting with <c>.</c> or <c>-</c>, and with no <c>..</c>.
    /// </summary>
    private static bool IsRefText(string? text)
    {
        if (text is not { Length: > 0 and <= MaxNamedVersion } || text[0] is '.' or '-' || text.Contains("..", StringComparison.Ordinal))
            return false;
        foreach (var c in text)
        {
            if (c is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '_' or '-' or '+'))
                return false;
        }

        return true;
    }

    /// <summary>A configured field or sequence name: one plain YAML key, bounded, with no whitespace or control characters.</summary>
    private static bool IsFieldName(string? name) => name is { Length: > 0 and <= 64 } && name.All(c => !char.IsWhiteSpace(c) && !char.IsControl(c));

    /// <summary>CARD-2418 (D-9): the configured soak environment, trimmed, or null when it is empty.</summary>
    private static string? Soak(ReviewShippedSource source) =>
        string.IsNullOrWhiteSpace(source.SoakEnvironment) ? null : source.SoakEnvironment.Trim();

    /// <summary>Most added or removed config key names kept per bump.</summary>
    private const int MaxNotedKeys = 20;

    /// <summary>Most changed rollout keys kept per bump.</summary>
    private const int MaxRolloutChanges = 5;

    /// <summary>Longest config key, rollout key or rollout value text kept in a note.</summary>
    private const int MaxNoteText = 200;

    /// <summary>CARD-2418 (D-9): the keys of a deployment file that say how it rolls out.</summary>
    private static readonly string[] RolloutKeys = ["**.strategy.type", "**.maxUnavailable", "**.replicas"];

    /// <summary>CARD-2418 (D-9): what the deployment file's changed leaves say beyond the version: keys added or removed, and rollout keys.</summary>
    private sealed record FileNotes(IReadOnlyList<string>? Added, IReadOnlyList<string>? Removed, IReadOnlyList<string>? Rollout)
    {
        public static readonly FileNotes None = new(null, null, null);

        public ShippedBump Apply(ShippedBump bump) => bump with { KeysAdded = Added, KeysRemoved = Removed, RolloutChanges = Rollout };
    }

    /// <summary>
    /// CARD-2418 (D-9): leaves set on one side only (the other side absent, empty or whitespace), at most
    /// <see cref="MaxNotedKeys"/> each, and changed rollout keys as <c>key=value</c> (the head value), at most
    /// <see cref="MaxRolloutChanges"/>. Lists with nothing in them are null.
    /// </summary>
    private static FileNotes NotesOf(IReadOnlyList<(string Path, string? Before, string? After)> changed)
    {
        var added = changed.Where(c => string.IsNullOrWhiteSpace(c.Before) && !string.IsNullOrWhiteSpace(c.After))
            .Select(c => Cut(c.Path, MaxNoteText)).Distinct(StringComparer.Ordinal).Take(MaxNotedKeys).ToList();
        var removed = changed.Where(c => !string.IsNullOrWhiteSpace(c.Before) && string.IsNullOrWhiteSpace(c.After))
            .Select(c => Cut(c.Path, MaxNoteText)).Distinct(StringComparer.Ordinal).Take(MaxNotedKeys).ToList();
        var rollout = changed.Where(c => RolloutKeys.Any(k => ReviewSimpleChange.KeyMatches(k, c.Path)))
            .Select(c => $"{Cut(c.Path, MaxNoteText)}={(string.IsNullOrWhiteSpace(c.After) ? "(removed)" : Cut(c.After.Trim(), MaxNoteText))}")
            .Distinct(StringComparer.Ordinal).Take(MaxRolloutChanges).ToList();
        return new FileNotes(added.Count > 0 ? added : null, removed.Count > 0 ? removed : null, rollout.Count > 0 ? rollout : null);
    }

    /// <summary>The notes of a file that only a named source reads: a file the value walk refuses keeps its bumps and has no notes.</summary>
    private static FileNotes TryNotesOf(string before, string after)
    {
        try
        {
            return NotesOf(ReviewSimpleChange.ChangedValues(before, after));
        }
        catch (YamlException)
        {
            return FileNotes.None;
        }
    }

    /// <summary>CARD-2418 (D-4): the <see cref="ShippedBump.Key"/> of a submodule gitlink bump.</summary>
    public const string GitLinkKey = "gitlink";

    private static bool IsCommitSha(string? text) => text is not null && GitCommitSha.IsCommitSha(text.AsSpan());

    /// <summary>
    /// Bumps resolved per PR. Each costs a compare and a diff call and adds up to 100 file lines and at least 2,000 characters
    /// of diff to every pack, outside <c>PackDiffTokenBudget</c>; the rest are listed by name only.
    /// </summary>
    public const int MaxResolvedBumps = 5;

    /// <summary>Most over-cap bumps the section lists one per line.</summary>
    private const int MaxListedOverCap = 50;

    /// <summary>Longest workflow file name or id accepted.</summary>
    private const int MaxWorkflowName = 100;

    /// <summary>
    /// CARD-2418 (D-6): one path segment of letters, digits, <c>.</c>, <c>_</c> or <c>-</c> (a workflow file name such as
    /// <c>release.yml</c>, or a decimal id), at most <see cref="MaxWorkflowName"/> characters, and not <c>.</c> or <c>..</c>
    /// (a URL would collapse those into another path).
    /// </summary>
    internal static bool IsWorkflowName(string name)
    {
        if (name.Length is 0 or > MaxWorkflowName || name is "." or "..")
            return false;
        foreach (var c in name)
        {
            if (c is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '_' or '-'))
                return false;
        }

        return true;
    }

    /// <summary>
    /// The compare range and diff of each bump, through the code host the source repo is bound to. Bumps past
    /// <see cref="MaxResolvedBumps"/> are not read: each comes back <see cref="ShippedRange.OverCap"/>. <paramref name="images"/> reads a
    /// bump's image revision labels (CARD-2418 D-7); null (no registry reader) compares the template refs.
    /// </summary>
    public static async Task<IReadOnlyList<ShippedRange>> ResolveAsync(CodeHostRouter router, ReviewHost hostKind,
        IReadOnlyList<ShippedBump> bumps, CancellationToken ct, IImageRevisionReader? images = null)
    {
        var ranges = new List<ShippedRange>();
        foreach (var bump in bumps)
        {
            if (ranges.Count >= MaxResolvedBumps)
            {
                ranges.Add(new ShippedRange(bump, null, null, $"over the cap of {MaxResolvedBumps} resolved bumps per PR") { OverCap = true });
                continue;
            }

            try
            {
                var binding = router.Resolve(hostKind, bump.SourceRepo, null, null, null);
                var (fromRef, toRef) = (bump.FromRef, bump.ToRef);
                string? fromSha = null, toSha = null;
                if (bump.Workflow is { } configured && !string.IsNullOrWhiteSpace(configured))
                {
                    // CARD-2418 (D-6): the versions map to the commits the workflow's runs built. A miss or a failed lookup is an
                    // unresolved range; it never falls back to the template refs.
                    var workflow = configured.Trim();
                    var failure = !IsWorkflowName(workflow)
                        ? "the configured workflow is not one file name or numeric workflow id"
                        : null;
                    if (failure is null)
                    {
                        try
                        {
                            fromSha = await binding.Host.WorkflowHeadShaAsync(binding.Target, workflow, bump.From, bump.FromRef, ct);
                            failure = fromSha is null ? $"no workflow run named {bump.From} in {workflow}" : null;
                            if (failure is null)
                            {
                                toSha = await binding.Host.WorkflowHeadShaAsync(binding.Target, workflow, bump.To, bump.ToRef, ct);
                                failure = toSha is null ? $"no workflow run named {bump.To} in {workflow}" : null;
                            }
                        }
                        catch (CodeHostException ex)
                        {
                            // The host's message names the request path; the kind and status are enough.
                            failure = $"workflow {workflow} runs were not read ({ex.Kind}{(ex.StatusCode is { } status ? $", HTTP {status}" : "")})";
                        }
                    }

                    if (failure is not null)
                    {
                        ranges.Add(new ShippedRange(bump, null, null, failure));
                        continue;
                    }

                    (fromRef, toRef) = (fromSha!, toSha!);
                }
                else if (images is not null && bump.ImageRegistry is { } registry && bump.ImageRepository is { } image)
                {
                    // CARD-2418 (D-7): each version's image revision label is the commit it was built from. A missing label, or a registry
                    // that is not allowlisted, keeps the template refs; a failed read is an unresolved range and never falls back to them.
                    var (fromLabel, failure) = await ImageRevisionAsync(images, registry, image, bump.From, ct);
                    string? toLabel = null;
                    if (failure is null)
                        (toLabel, failure) = await ImageRevisionAsync(images, registry, image, bump.To, ct);
                    if (failure is not null)
                    {
                        ranges.Add(new ShippedRange(bump, null, null, failure));
                        continue;
                    }

                    if (fromLabel is not null && toLabel is not null)
                        (fromSha, toSha, fromRef, toRef) = (fromLabel, toLabel, fromLabel, toLabel);
                }

                var comparison = await binding.Host.CompareAsync(binding.Target, fromRef, toRef, ct);
                string? diff = null;
                try
                {
                    diff = await binding.Host.GetDiffAsync(binding.Target, new CodeHostRange(fromRef, toRef), ct);
                }
                catch (CodeHostException)
                {
                    // A diff too large to render still leaves the file list.
                }

                IReadOnlyList<CodeHostCommit>? commits = null;
                string? commitListFailure = null;
                try
                {
                    commits = await binding.Host.ListCommitsAsync(binding.Target, fromRef, toRef, ct);
                }
                catch (CodeHostException ex)
                {
                    // A failed commit list is not a failed compare: the range stays resolved.
                    commitListFailure = ex.Message;
                }

                IReadOnlyList<CodeHostDeployment>? soak = null;
                string? soakFailure = null;
                if (bump.SoakEnvironment is { } environment && !string.IsNullOrWhiteSpace(environment))
                {
                    // CARD-2418 (D-9): one deployments list of the lower environment. A failed read keeps the range resolved, and its
                    // note names the failure kind and status only: the host's message names the request.
                    try
                    {
                        soak = await binding.Host.ListDeploymentsAsync(binding.Target, environment.Trim(), MaxSoakDeployments, ct);
                        soakFailure = soak is null ? "the host has no deployments API" : null;
                    }
                    catch (CodeHostException ex)
                    {
                        soakFailure = $"{ex.Kind}{(ex.StatusCode is { } status ? $", HTTP {status}" : "")}";
                    }
                }

                ranges.Add(new ShippedRange(bump, comparison, diff, null)
                {
                    Commits = commits, CommitListFailure = commitListFailure, FromSha = fromSha, ToSha = toSha,
                    SoakDeployments = soak, SoakFailure = soakFailure,
                });
            }
            catch (Exception ex) when (ex is CodeHostException or InvalidOperationException or ArgumentException)
            {
                ranges.Add(new ShippedRange(bump, null, null, ex.Message));
            }
        }

        return ranges;
    }

    /// <summary>
    /// CARD-2418 (D-7): one tag's revision label: the SHA when found and a full lowercase commit SHA, null (template refs) when missing
    /// or not allowlisted, or a failure that names the version and the reader's failure kind, never a token or request URL.
    /// </summary>
    private static async Task<(string? Sha, string? Failure)> ImageRevisionAsync(IImageRevisionReader images, string registry, string image,
        string version, CancellationToken ct)
    {
        var revision = await images.ReadRevisionAsync(registry, image, version, ct);
        return revision.Status switch
        {
            ImageRevisionStatus.Found when revision.Sha is { } sha && IsLowerCommitSha(sha) => (sha, null),
            ImageRevisionStatus.Found => (null, $"the image revision label of {version} is not a full commit SHA"),
            ImageRevisionStatus.Failed => (null, $"the image revision label of {version} was not read ({Cut(revision.Failure ?? "failed", MaxImageFailureChars)})"),
            _ => (null, null),
        };
    }

    private const int MaxImageFailureChars = 200;

    /// <summary>Exactly 40 lowercase hex characters (D-7: <c>^[0-9a-f]{40}$</c>).</summary>
    private static bool IsLowerCommitSha(string sha) => sha.Length == 40 && sha.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>The pack section: per bump, the range, its files (migrations and schema first) and the diff within the budget.</summary>
    public static string Section(IReadOnlyList<ShippedRange> ranges, int diffBudget)
    {
        if (ranges.Count == 0)
            return "";
        var text = new StringBuilder().AppendLine().AppendLine("## Shipped changes")
            .AppendLine("This PR changes versions that deploy other code. Review that code as the change this PR ships. Anchor a finding")
            .AppendLine("on the bumped line, and give the real repo, file and line in its body.");
        var resolved = ranges.Where(r => !r.OverCap).ToList();
        var share = Math.Max(2_000, diffBudget / Math.Max(1, resolved.Count));
        foreach (var range in resolved)
        {
            var bump = range.Bump;
            text.AppendLine().Append("### ").Append(bump.Key).Append(" in ").Append(bump.File).Append(": ").Append(bump.From)
                .Append(" -> ").AppendLine(bump.To);
            if (range.Failure is not null)
            {
                text.Append("Source range not resolved: ").AppendLine(range.Failure);
                continue;
            }

            var comparison = range.Comparison!;
            text.Append(bump.SourceRepo).Append(' ').Append(range.ComparedFrom).Append("..").Append(range.ComparedTo).Append(": ")
                .Append(comparison.AheadBy).Append(" commits, ").Append(comparison.Files.Count).AppendLine(" files.");
            if (bump.Workflow is { } workflow && range.FromSha is { } fromSha && range.ToSha is { } toSha)
            {
                text.Append("Built by workflow ").Append(workflow).Append(": ").Append(bump.From).Append(" at ").Append(fromSha).Append(", ")
                    .Append(bump.To).Append(" at ").Append(toSha).AppendLine(".");
            }
            else if (bump.ImageRepository is { } image && range.FromSha is { } fromLabel && range.ToSha is { } toLabel)
            {
                text.Append("Image ").Append(image).Append(" revision labels: ").Append(bump.From).Append(" at ").Append(fromLabel).Append(", ")
                    .Append(bump.To).Append(" at ").Append(toLabel).AppendLine(".");
            }
            AppendCommits(text, range, comparison.AheadBy);
            AppendDeploymentNotes(text, range, comparison, ranges);
            var risky = comparison.Files.Where(f => IsSchemaOrMigration(f.Path)).ToList();
            if (risky.Count > 0)
                text.AppendLine("Migrations and schema files: " + string.Join(", ", risky.Select(f => f.Path)));
            foreach (var file in comparison.Files.OrderBy(f => IsSchemaOrMigration(f.Path) ? 0 : 1).Take(100))
                text.AppendLine(ReviewIntake.FileLine(file));
            if (comparison.Files.Count > 100)
                text.Append("... and ").Append(comparison.Files.Count - 100).AppendLine(" more files");
            if (!string.IsNullOrEmpty(range.Diff))
            {
                var window = ReviewDiffWindow.Build(range.Diff, share);
                text.AppendLine(window.Complete ? "Diff:" : $"Diff ({window.Describe()}):").AppendLine(window.Text);
            }
        }

        var over = ranges.Where(r => r.OverCap).ToList();
        if (over.Count > 0)
        {
            text.AppendLine().Append("### Not resolved: over the cap of ").Append(MaxResolvedBumps).AppendLine(" bumps per PR");
            foreach (var bump in over.Take(MaxListedOverCap).Select(r => r.Bump))
            {
                text.Append("- ").Append(bump.Key).Append(" in ").Append(bump.File).Append(": ").Append(bump.From).Append(" -> ").Append(bump.To)
                    .Append(" (").Append(bump.SourceRepo).Append(' ').Append(bump.FromRef).Append("..").Append(bump.ToRef).AppendLine(")");
            }

            if (over.Count > MaxListedOverCap)
                text.Append("... and ").Append(over.Count - MaxListedOverCap).AppendLine(" more bumps");
        }

        return text.ToString();
    }

    /// <summary>Most non-merge commit subjects the section lists per range, newest kept.</summary>
    private const int MaxListedSubjects = 40;

    private const int MaxSubjectChars = 120;

    private const int MaxCommitListFailureChars = 200;

    /// <summary>
    /// CARD-2418 (D-1): the range's commit subjects, newest <see cref="MaxListedSubjects"/>, short SHA first, merges counted and not
    /// listed. Nothing when the host returned no list; one line when the list failed.
    /// </summary>
    private static void AppendCommits(StringBuilder text, ShippedRange range, int aheadBy)
    {
        if (range.CommitListFailure is { } failure)
        {
            text.Append("Commit subjects were not listed: ").AppendLine(Cut(failure, MaxCommitListFailureChars));
            return;
        }

        if (range.Commits is not { } commits)
            return;
        if (commits.Count == 0)
        {
            text.AppendLine("Commit subjects: none.");
            return;
        }

        if (commits.Count < aheadBy)
            text.Append("Host listed ").Append(commits.Count).Append(" of ").Append(aheadBy).AppendLine(" commits.");
        var listed = commits.Where(c => !c.IsMerge).ToList();
        text.AppendLine("Commits:");
        foreach (var commit in listed.TakeLast(MaxListedSubjects))
        {
            var subject = Cut(commit.Subject, MaxSubjectChars);
            text.Append("- ").Append(Cut(commit.Sha, 7));
            if (subject.Length > 0)
                text.Append(' ').Append(subject);
            text.AppendLine();
        }

        if (listed.Count > MaxListedSubjects)
            text.Append("and ").Append(listed.Count - MaxListedSubjects).AppendLine(" older commit subjects.");
        var merges = commits.Count - listed.Count;
        if (merges > 0)
            text.Append("Merge commits omitted: ").Append(merges).AppendLine(".");
    }

    /// <summary>Most deployments of the soak environment read per resolved range.</summary>
    private const int MaxSoakDeployments = 20;

    /// <summary>Most other bumps a same-build line names.</summary>
    private const int MaxSameBuild = 20;

    /// <summary>
    /// CARD-2418 (D-9): the deployment notes of a resolved range, in this order: rollback (the first path with a <c>/migrations/</c>
    /// segment), config keys added and removed in the deployment file, other bumps to the same build, the rollout keys that changed (or
    /// that none did), and whether the soak environment deployed the range's head commit successfully. Notes only: nothing here changes
    /// <see cref="NormalReason"/> or check selection.
    /// </summary>
    private static void AppendDeploymentNotes(StringBuilder text, ShippedRange range, CodeHostComparison comparison, IReadOnlyList<ShippedRange> ranges)
    {
        var bump = range.Bump;
        if (comparison.Files.FirstOrDefault(f => ("/" + f.Path).Contains("/migrations/", StringComparison.OrdinalIgnoreCase)) is { } migration)
            text.Append("Rollback: ").Append(migration.Path).AppendLine(" is in the range; a rollback has to undo that migration.");
        if (bump.KeysAdded is { Count: > 0 } added)
            text.Append("Config keys added: ").Append(string.Join(", ", added)).AppendLine(".");
        if (bump.KeysRemoved is { Count: > 0 } removed)
            text.Append("Config keys removed: ").Append(string.Join(", ", removed)).AppendLine(".");

        var sameBuild = ranges
            .Where(r => !ReferenceEquals(r, range) && string.Equals(r.Bump.To, bump.To, StringComparison.Ordinal)
                && !(string.Equals(r.Bump.File, bump.File, StringComparison.Ordinal) && string.Equals(r.Bump.Key, bump.Key, StringComparison.Ordinal)))
            .Select(r => $"{r.Bump.Key} in {r.Bump.File}")
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (sameBuild.Count > 0)
        {
            text.Append("Same build ").Append(bump.To).Append(" also changes ").Append(string.Join(", ", sameBuild.Take(MaxSameBuild)));
            if (sameBuild.Count > MaxSameBuild)
                text.Append(" and ").Append(sameBuild.Count - MaxSameBuild).Append(" more");
            text.AppendLine(".");
        }

        if (bump.RolloutChanges is { Count: > 0 } rollout)
        {
            foreach (var change in rollout)
                text.Append("Deployment: ").Append(change).AppendLine(".");
        }
        else
        {
            text.Append("Deployment strategy: not named in ").Append(bump.File).AppendLine(".");
        }

        if (bump.SoakEnvironment is not { } environment || string.IsNullOrWhiteSpace(environment))
        {
            text.AppendLine("Soak: no lower environment is configured.");
            return;
        }

        environment = environment.Trim();
        if (range.SoakFailure is not null || range.SoakDeployments is null)
        {
            text.Append("Soak: ").Append(environment).Append(" was not read (")
                .Append(Cut(range.SoakFailure ?? "not requested", MaxSoakFailureChars)).AppendLine(").");
            return;
        }

        var sha = string.IsNullOrEmpty(comparison.ToSha) ? range.ComparedTo : comparison.ToSha;
        var soaked = range.SoakDeployments.FirstOrDefault(d => string.Equals(d.Sha, sha, StringComparison.OrdinalIgnoreCase)
            && string.Equals(d.State, "success", StringComparison.OrdinalIgnoreCase));
        if (soaked is not null)
            text.Append("Soak: ").Append(environment).Append(" has ").Append(sha).Append(" (").Append(soaked.State).AppendLine(").");
        else
            text.Append("Soak: ").Append(environment).Append(" has no successful deployment of ").Append(sha).AppendLine(".");
    }

    private const int MaxSoakFailureChars = 200;

    private static string Cut(string value, int max) => value.Length <= max ? value : value[..max];

    /// <summary>The packs step's summary lines: one note per resolved bump, then one line counting the bumps past the cap.</summary>
    public static string Notes(IReadOnlyList<ShippedRange> ranges)
    {
        var notes = string.Concat(ranges.Where(r => !r.OverCap).Select(r => "\n" + r.Note));
        var over = ranges.Count(r => r.OverCap);
        return over == 0 ? notes : notes + $"\n{over} more bumps not resolved (over the cap of {MaxResolvedBumps} per PR)";
    }

    /// <summary>
    /// The first migration or schema path in a resolved comparison, in range order then file order, or null.
    /// A failed compare, a missing comparison, and a bump past the cap add nothing.
    /// </summary>
    internal static string? NormalReason(IReadOnlyList<ShippedRange> ranges)
    {
        foreach (var range in ranges)
        {
            if (range.OverCap || range.Failure is not null || range.Comparison is null)
                continue;
            foreach (var file in range.Comparison.Files)
            {
                if (IsSchemaOrMigration(file.Path))
                    return $"shipped range contains a migration or schema path ({file.Path}): the normal review";
            }
        }

        return null;
    }

    internal static bool IsSchemaOrMigration(string path) =>
        ("/" + path).Contains("/migrations/", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".proto", StringComparison.OrdinalIgnoreCase)
        || path.Contains("schema", StringComparison.OrdinalIgnoreCase);

    private static bool Matches(IReadOnlyList<string> globs, string path)
    {
        var matcher = new Matcher(StringComparison.OrdinalIgnoreCase);
        matcher.AddIncludePatterns(globs);
        return matcher.Match(path).HasMatches;
    }
}
