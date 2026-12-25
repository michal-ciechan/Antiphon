using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Application.Services;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review;

/// <summary>The owners of a change, and where they came from (GitHub #75): teams as <c>@org/team</c>, users as logins.</summary>
public sealed record ReviewOwnerResolution(IReadOnlyList<string> Teams, IReadOnlyList<string> Users, string Source)
{
    public bool Any => Teams.Count > 0 || Users.Count > 0;
    internal IReadOnlyList<ReviewExtensionCallAudit>? ExtensionCalls { get; init; }
}

/// <summary>One CODEOWNERS line: its pattern and owners (none: the line clears ownership for what it matches).</summary>
public sealed record CodeOwnersRule(string Pattern, Regex Match, IReadOnlyList<string> Owners);

/// <summary>
/// CODEOWNERS (GitHub's format) and the owner fallbacks (GitHub #75). Patterns follow gitignore: a pattern with a
/// slash before its end is anchored at the root, one without matches at any depth, a trailing slash or a folder
/// name covers everything under it (a last segment of a single <c>*</c>, as in <c>docs/*</c>, covers only the files
/// directly in that folder), <c>*</c> stays within a segment and <c>**</c> crosses them. The last matching line wins
/// for each file.
/// </summary>
public static class ReviewCodeOwners
{
    public static readonly IReadOnlyList<string> Locations = [".github/CODEOWNERS", "CODEOWNERS", "docs/CODEOWNERS"];

    /// <summary>
    /// Each rule's match bound (GitHub #75): CODEOWNERS is repository text, and stacked <c>**</c> segments backtrack
    /// heavily on deep paths. A rule that runs past it counts as no match for that path.
    /// </summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    public static IReadOnlyList<CodeOwnersRule> Parse(string text)
    {
        var rules = new List<CodeOwnersRule>();
        foreach (var raw in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            var hash = line.IndexOf(" #", StringComparison.Ordinal);
            if (hash >= 0)
                line = line[..hash].TrimEnd();
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || parts[0].StartsWith('!') || parts[0].StartsWith('['))
                continue;
            rules.Add(new CodeOwnersRule(parts[0], new Regex(ToRegex(parts[0]), RegexOptions.CultureInvariant, MatchTimeout), parts.Skip(1).ToList()));
        }

        return rules;
    }

    /// <summary>The owners of <paramref name="path"/>: the last rule that matches it, or none. A rule that times out does not match.</summary>
    public static IReadOnlyList<string> OwnersOf(IReadOnlyList<CodeOwnersRule> rules, string path)
    {
        for (var i = rules.Count - 1; i >= 0; i--)
        {
            if (Matches(rules[i].Match, path))
                return rules[i].Owners;
        }

        return [];
    }

    private static bool Matches(Regex match, string path)
    {
        try
        {
            return match.IsMatch(path);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    internal static string ToRegex(string pattern)
    {
        var anchored = pattern.StartsWith('/') || pattern.TrimEnd('/').Contains('/');
        var body = pattern.Trim('/');
        var regex = new StringBuilder("^");
        if (!anchored)
            regex.Append("(?:.*/)?");
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (c == '*' && i + 1 < body.Length && body[i + 1] == '*')
            {
                var slash = i + 2 < body.Length && body[i + 2] == '/';
                regex.Append(slash ? "(?:.*/)?" : ".*");
                i += slash ? 2 : 1;
            }
            else if (c == '*')
                regex.Append("[^/]*");
            else if (c == '?')
                regex.Append("[^/]");
            else
                regex.Append(Regex.Escape(c.ToString()));
        }

        // A name also covers everything under it when it is a folder; a last segment of a single star does not
        // (GitHub CODEOWNERS: docs/* matches docs/a.md, not docs/a/b.md).
        return regex.Append(body.EndsWith("/*", StringComparison.Ordinal) ? "$" : "(?:/.*)?$").ToString();
    }

    /// <summary><c>@org/team</c> is a team, <c>@login</c> a user; an e-mail address is not mapped to anyone.</summary>
    public static (List<string> Teams, List<string> Users) Split(IEnumerable<string> owners)
    {
        var teams = new List<string>();
        var users = new List<string>();
        foreach (var raw in owners.Select(o => o.Trim()).Where(o => o.Length > 0))
        {
            if (raw.StartsWith('@') && raw.Contains('/'))
                teams.Add(raw);
            else if (raw.StartsWith('@'))
                users.Add(raw[1..]);
            else if (!raw.Contains('@'))
                users.Add(raw);
        }

        return (teams.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), users.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>
    /// A Backstage-style catalog file's <c>spec.owner</c> (the first document that has one): <c>group:[ns/]name</c>
    /// is the team <c>@name</c>, <c>user:[ns/]name</c> a user, and a bare name a team.
    /// </summary>
    public static string? CatalogOwner(string yaml)
    {
        try
        {
            var stream = SafeYaml.Load(yaml);
            foreach (var document in stream.Documents)
            {
                if (document.RootNode is YamlMappingNode root && Child(root, "spec") is YamlMappingNode spec
                    && Child(spec, "owner") is YamlScalarNode { Value: { Length: > 0 } owner })
                {
                    var kind = owner.Contains(':') ? owner[..owner.IndexOf(':')] : "group";
                    var name = owner.Contains(':') ? owner[(owner.IndexOf(':') + 1)..] : owner;
                    name = name.Contains('/') ? name[(name.LastIndexOf('/') + 1)..] : name;
                    return kind.Equals("user", StringComparison.OrdinalIgnoreCase) ? name : "@" + name;
                }
            }
        }
        catch (YamlException)
        {
        }

        return null;
    }

    private static YamlNode? Child(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    /// <summary>
    /// The owners of <paramref name="files"/> at <paramref name="baseSha"/>: CODEOWNERS first, then the configured
    /// fallbacks in order. A file the host cannot read counts as absent; the source always says what happened.
    /// </summary>
    public static Task<ReviewOwnerResolution> ResolveAsync(CodeHostBinding binding, string repo, string baseSha,
        IReadOnlyList<CodeHostChangedFile> files, ReviewOwnerSettings settings, CancellationToken ct) =>
        ResolveAsync(binding, repo, baseSha, files, settings, null, ct);

    internal static async Task<ReviewOwnerResolution> ResolveAsync(CodeHostBinding binding, string repo, string baseSha,
        IReadOnlyList<CodeHostChangedFile> files, ReviewOwnerSettings settings, IReviewExtensionRegistry? registry, CancellationToken ct,
        ILocalStore? store = null)
    {
        var codeOwners = await ReadRulesAsync(binding, baseSha, store, ct);
        var owners = codeOwners?.Resolve(files.Select(file => file.Path));
        return owners is { Any: true } ? owners
            : await ResolveFallbackAsync(binding, repo, baseSha, codeOwners?.Location, settings, registry, ct);
    }

    internal sealed record OwnerFile(string Location, IReadOnlyList<CodeOwnersRule> Rules)
    {
        /// <summary>GitHub #323: the file's text, as the store keeps it.</summary>
        public string Text { get; init; } = "";

        public ReviewOwnerResolution Resolve(IEnumerable<string> paths)
        {
            var (teams, users) = Split(paths.SelectMany(path => OwnersOf(Rules, path)));
            return new(teams, users, $"CODEOWNERS ({Location})");
        }
    }

    /// <summary>GitHub #323: the store namespace of CODEOWNERS files, at a commit and each repo's default-branch copy.</summary>
    public const string StoreNamespace = StoreSettings.CodeOwners;

    /// <summary>GitHub #323: a CODEOWNERS read as the store keeps it; no location means the commit has none.</summary>
    internal sealed record StoredOwnerFile(string? Location, string? Text);

    internal static OwnerFile? FileOf(StoredOwnerFile stored) =>
        stored.Location is { } location && stored.Text is { } text ? new(location, Parse(text)) { Text = text } : null;

    /// <summary>The repository part of a store key: its canonical identity when known, as the in-memory owner caches key it.</summary>
    internal static string RepositoryKey(CodeHostBinding binding) =>
        binding.Target.Repository?.Key ?? $"{binding.Target.HostId}:{binding.Target.Repo}";

    internal static string AtCommitKey(CodeHostBinding binding, string sha) => $"{RepositoryKey(binding)}@{sha.ToLowerInvariant()}";

    internal static bool IsCommitSha(string sha) => sha.Length is 40 or 64 && sha.All(char.IsAsciiHexDigit);

    internal static Task<OwnerFile?> ReadRulesAsync(CodeHostBinding binding, string baseSha, CancellationToken ct) =>
        ReadRulesAsync(binding, baseSha, null, ct);

    /// <summary>
    /// The CODEOWNERS file at <paramref name="baseSha"/>, or null. A file the host cannot read counts as absent. GitHub #323: with a store
    /// and a full commit SHA, what the commit holds (the file, or that it has none) is kept in the <c>codeowners</c> namespace: a file at
    /// a commit never changes, so a restart does not fetch it again. A failed read is never kept; the next call reads again.
    /// </summary>
    internal static async Task<OwnerFile?> ReadRulesAsync(CodeHostBinding binding, string baseSha, ILocalStore? store, CancellationToken ct)
    {
        if (!binding.Host.Capabilities.CanReadFiles || baseSha.Length == 0)
            return null;
        if (store is null || !IsCommitSha(baseSha))
        {
            foreach (var location in Locations)
                if (await ReadAsync(binding, baseSha, location, ct) is { } text)
                    return new(location, Parse(text)) { Text = text };
            return null;
        }

        try
        {
            return await ReadRulesStrictAsync(binding, baseSha, store, ct);
        }
        catch (CodeHostException)
        {
            return null;
        }
    }

    /// <summary>GitHub #323: <see cref="ReadRulesAsync(CodeHostBinding, string, ILocalStore?, CancellationToken)"/>, except that a failed read
    /// throws <see cref="CodeHostException"/> (so a caller that keeps the answer does not keep a failure as "no CODEOWNERS").</summary>
    internal static async Task<OwnerFile?> ReadRulesStrictAsync(CodeHostBinding binding, string sha, ILocalStore? store, CancellationToken ct)
    {
        if (!binding.Host.Capabilities.CanReadFiles || sha.Length == 0)
            return null;
        if (store is null || !IsCommitSha(sha))
            return FileOf(await ReadStrictAsync(binding, sha, ct));
        var entry = await store.GetOrAddAsync(StoreNamespace, AtCommitKey(binding, sha),
            async c => new LocalStoreValue(JsonSerializer.SerializeToUtf8Bytes(await ReadStrictAsync(binding, sha, c))), ct);
        return entry.Json<StoredOwnerFile>() is { } stored ? FileOf(stored) : null;
    }

    private static async Task<StoredOwnerFile> ReadStrictAsync(CodeHostBinding binding, string sha, CancellationToken ct)
    {
        using var attribution = CodeHostCallContext.Owners();
        foreach (var location in Locations)
            if (await binding.Host.ReadFileAsync(binding.Target, sha, location, ct) is { } text)
                return new(location, text);
        return new(null, null);
    }

    internal static async Task<ReviewOwnerResolution> ResolveFallbackAsync(CodeHostBinding binding, string repo,
        string baseSha, string? codeOwnersPath, ReviewOwnerSettings settings, IReviewExtensionRegistry? registry, CancellationToken ct)
    {
        var why = codeOwnersPath is null ? "no CODEOWNERS" : $"{codeOwnersPath} matched none of the changed files";
        var fallbacks = settings.FallbacksFor(repo);
        HashSet<string>? attempted = null;
        List<ReviewExtensionCallAudit>? calls = null;
        var missingRepository = false;
        foreach (var fallback in fallbacks)
        {
            ct.ThrowIfCancellationRequested();
            switch (fallback.Trim().ToLowerInvariant())
            {
                case ReviewOwnerSettings.Catalog when binding.Host.Capabilities.CanReadFiles && baseSha.Length > 0:
                    if (await ReadAsync(binding, baseSha, settings.CatalogPath, ct) is { } catalog && CatalogOwner(catalog) is { } owner)
                    {
                        // A catalog group has no org prefix, so it is a team by kind, not by the @org/team shape.
                        var source = $"{why}; fallback: catalog owner ({settings.CatalogPath})";
                        return owner.StartsWith('@') ? Resolved([owner], [], source) : Resolved([], [owner], source);
                    }

                    break;
                case ReviewOwnerSettings.Fixed:
                    if (settings.FixedOwnersFor(repo) is { Count: > 0 } fixedOwners)
                    {
                        var (teams, users) = Split(fixedOwners);
                        if (teams.Count > 0 || users.Count > 0)
                            return Resolved(teams, users, $"{why}; fallback: Review:Owners:Repos:{repo}");
                    }

                    break;
                default:
                    if (registry is null || ReviewOwnerSettings.ExtensionName(fallback) is not { } name)
                        break;
                    if (binding.Target.Repository is not { } repository)
                    {
                        missingRepository = true;
                        break;
                    }
                    if (!(attempted ??= new(StringComparer.OrdinalIgnoreCase)).Add(name))
                        break;
                    var (request, hash) = ReviewExtensionCallAudit.Prepare(
                        new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["repo"] = JsonSerializer.SerializeToElement(repo) },
                        new(repository.Key, null, baseSha, null, 0));
                    var start = Stopwatch.GetTimestamp();
                    var result = await registry.InvokeAsync(name, request, ct);
                    ct.ThrowIfCancellationRequested();
                    (calls ??= []).Add(ReviewExtensionCallAudit.FromResult(name, hash, start, result));
                    if (ReadExtensionOwners(result) is { } owners)
                        return Resolved(owners.Teams, owners.Users, $"{why}; fallback: extension:{name}");
                    break;
            }
        }

        return Resolved([], [], fallbacks.Count == 0 ? $"{why} and no fallback configured"
            : $"{why}, and no fallback ({string.Join(", ", fallbacks)}) gave an owner");

        ReviewOwnerResolution Resolved(IReadOnlyList<string> teams, IReadOnlyList<string> users, string source) =>
            new(teams, users, missingRepository ? $"{source}; owner extension skipped: canonical repository identity unavailable" : source)
            {
                ExtensionCalls = calls,
            };
    }

    private static (List<string> Teams, List<string> Users)? ReadExtensionOwners(ReviewExtensionResult result)
    {
        if (result.Status != "ok" || result.Value is not { ValueKind: JsonValueKind.Object } value
            || !value.TryGetProperty("owners", out var owners) || owners.ValueKind != JsonValueKind.Array)
            return null;

        var tokens = new List<string>();
        foreach (var item in owners.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                return null;
            var token = item.GetString()!.Trim();
            if (token.Length > 0 && token != "@" && !token.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
                tokens.Add(token);
        }

        var (teams, users) = Split(tokens);
        return teams.Count > 0 || users.Count > 0 ? (teams, users) : null;
    }

    private static async Task<string?> ReadAsync(CodeHostBinding binding, string sha, string path, CancellationToken ct)
    {
        using var attribution = CodeHostCallContext.Owners();
        try
        {
            return await binding.Host.ReadFileAsync(binding.Target, sha, path, ct);
        }
        catch (CodeHostException)
        {
            return null;
        }
    }
}
