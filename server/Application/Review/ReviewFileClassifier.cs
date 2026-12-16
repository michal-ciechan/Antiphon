using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>What kind of file a changed path is (GitHub #138). The order is the classifier's precedence, not the window's rank.</summary>
public enum ReviewFileClass
{
    Production,
    Test,
    Config,
    Docs,
    Snapshot,
    Generated,
}

/// <summary>
/// Classifies a changed path as production, test, config, docs, snapshot or fixture, or generated (GitHub #138), from
/// globs under <c>Review:Files:Classes</c> with built-in defaults. Pure: the same settings and path give the same class.
/// Precedence: <c>Production</c> globs (none by default, an override), then generated, snapshot, docs, test and config;
/// a path no glob matches is production. Globs match the repo-relative path with <c>/</c> separators, case-sensitively.
/// The decision diff window (<see cref="ReviewDiffWindow"/>) ranks and summarises by class; PR size exclusions
/// (GitHub #137) are meant to share it.
/// </summary>
public sealed class ReviewFileClassifier
{
    /// <summary>The built-in globs per class. Production has none: it is what nothing else matches.</summary>
    public static readonly IReadOnlyDictionary<ReviewFileClass, IReadOnlyList<string>> DefaultGlobs =
        new Dictionary<ReviewFileClass, IReadOnlyList<string>>
        {
            [ReviewFileClass.Production] = [],
            [ReviewFileClass.Generated] =
            [
                "**/*.g.cs", "**/*.g.i.cs", "**/*.generated.*", "**/*.Designer.cs", "**/Migrations/*.Designer.cs", "**/*ModelSnapshot.cs",
                "**/generated/**", "**/Generated/**", "**/__generated__/**", "**/dist/**", "**/node_modules/**", "**/obj/**", "**/bin/**",
                "**/vendor/**", "**/*.min.js", "**/*.min.css", "**/*.map",
                "**/package-lock.json", "**/npm-shrinkwrap.json", "**/pnpm-lock.yaml", "**/packages.lock.json", "**/go.sum", "**/*.lock",
            ],
            [ReviewFileClass.Snapshot] =
            [
                "**/*.verified.*", "**/*.received.*", "**/*.approved.*", "**/__snapshots__/**", "**/*.snap",
                "**/fixtures/**", "**/Fixtures/**", "**/__fixtures__/**", "**/testdata/**", "**/TestData/**",
            ],
            [ReviewFileClass.Docs] =
            [
                "**/*.md", "**/*.mdx", "**/*.rst", "**/*.adoc", "**/docs/**", "**/Docs/**",
            ],
            [ReviewFileClass.Test] =
            [
                "**/test/**", "**/tests/**", "**/Test/**", "**/Tests/**", "**/__tests__/**", "**/spec/**", "**/specs/**", "**/testing/**",
                "**/*.Tests/**", "**/*.Test/**", "**/*Tests.cs", "**/*Test.cs", "**/*Tests.java", "**/*Test.java",
                "**/*.test.*", "**/*.spec.*", "**/test_*.py", "**/*_test.py", "**/*_test.go",
            ],
            [ReviewFileClass.Config] =
            [
                "**/*.json", "**/*.yaml", "**/*.yml", "**/*.toml", "**/*.ini", "**/*.config", "**/*.props", "**/*.targets",
                "**/*.csproj", "**/*.sln", "**/*.slnx", "**/.editorconfig", "**/.gitignore", "**/.gitattributes",
            ],
        };

    /// <summary>The order globs are tried in; the first class that matches wins, and a path nothing matches is production.</summary>
    public static readonly IReadOnlyList<ReviewFileClass> Precedence =
    [
        ReviewFileClass.Production, ReviewFileClass.Generated, ReviewFileClass.Snapshot, ReviewFileClass.Docs,
        ReviewFileClass.Test, ReviewFileClass.Config,
    ];

    /// <summary>The classes the diff window shows as a count only when it does not fit, unless configured otherwise.</summary>
    public static readonly IReadOnlySet<ReviewFileClass> SummarisedByDefault =
        new HashSet<ReviewFileClass> { ReviewFileClass.Snapshot, ReviewFileClass.Generated };

    /// <summary>The classifier with the built-in globs.</summary>
    public static ReviewFileClassifier Default { get; } = new(new ReviewFileSettings());

    private readonly (ReviewFileClass Class, Matcher Matcher)[] _matchers;
    private readonly Dictionary<ReviewFileClass, IReadOnlyList<string>> _globs = new();
    private readonly HashSet<ReviewFileClass> _summarised = new();
    private readonly HashSet<ReviewFileClass> _wholeInPack = new();

    /// <summary>GitHub #331: the <c>InPack</c> values, in their one spelling.</summary>
    public const string InPackSummary = "summary";

    public const string InPackWhole = "whole";

    public ReviewFileClassifier(ReviewFileSettings settings)
    {
        var configured = new Dictionary<ReviewFileClass, ReviewFileClassSettings>();
        foreach (var (key, value) in settings.Classes ?? new())
        {
            if (TryParseClass(key, out var kind) && value is not null)
                configured[kind] = value;
        }

        var matchers = new List<(ReviewFileClass, Matcher)>();
        foreach (var kind in Precedence)
        {
            configured.TryGetValue(kind, out var own);
            var globs = (own?.Globs ?? DefaultGlobs[kind]).Concat(own?.ExtraGlobs ?? [])
                .Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()).Distinct(StringComparer.Ordinal).ToList();
            _globs[kind] = globs;
            if (own?.Summarise ?? SummarisedByDefault.Contains(kind))
                _summarised.Add(kind);
            if (own?.InPack == InPackWhole)
                _wholeInPack.Add(kind);
            if (globs.Count == 0)
                continue;
            var matcher = new Matcher(StringComparison.Ordinal);
            matcher.AddIncludePatterns(globs);
            matchers.Add((kind, matcher));
        }

        _summarised.Remove(ReviewFileClass.Production);
        _matchers = matchers.ToArray();
    }

    /// <summary>The class of a repo-relative path; <c>\</c> is read as <c>/</c> and a leading <c>/</c> is ignored.</summary>
    public ReviewFileClass Classify(string path)
    {
        var normalized = path.Replace('\\', '/').TrimStart('/');
        if (normalized.Length == 0)
            return ReviewFileClass.Production;
        foreach (var (kind, matcher) in _matchers)
        {
            if (matcher.Match(normalized).HasMatches)
                return kind;
        }

        return ReviewFileClass.Production;
    }

    /// <summary>The globs in effect for a class (defaults or configured, plus extras).</summary>
    public IReadOnlyList<string> GlobsFor(ReviewFileClass kind) => _globs[kind];

    /// <summary>Whether a diff window that does not fit shows this class as a count only. Never production.</summary>
    public bool IsSummarised(ReviewFileClass kind) => _summarised.Contains(kind);

    /// <summary>
    /// GitHub #331: whether the reviewer packs show this class as a count even when the whole diff fits: a summarised class unless its
    /// <c>InPack</c> is <c>whole</c>.
    /// </summary>
    public bool IsSummarisedInPack(ReviewFileClass kind) => _summarised.Contains(kind) && !_wholeInPack.Contains(kind);

    /// <summary>
    /// The diff window's rank: 0 production, 1 tests, 2 config and docs, 3 snapshots, fixtures and generated files.
    /// </summary>
    public static int Rank(ReviewFileClass kind) => kind switch
    {
        ReviewFileClass.Production => 0,
        ReviewFileClass.Test => 1,
        ReviewFileClass.Config or ReviewFileClass.Docs => 2,
        _ => 3,
    };

    /// <summary>The class as a noun for node summaries: "3 production files", "218 snapshot/fixture files".</summary>
    public static string Label(ReviewFileClass kind) => kind switch
    {
        ReviewFileClass.Production => "production",
        ReviewFileClass.Test => "test",
        ReviewFileClass.Config => "config",
        ReviewFileClass.Docs => "docs",
        ReviewFileClass.Snapshot => "snapshot/fixture",
        _ => "generated",
    };

    public static bool TryParseClass(string? name, out ReviewFileClass kind)
    {
        kind = ReviewFileClass.Production;
        var trimmed = (name ?? "").Trim();
        return trimmed.Length > 0 && !char.IsDigit(trimmed[0]) && Enum.TryParse(trimmed, ignoreCase: true, out kind) && Enum.IsDefined(kind);
    }

    /// <summary>What is wrong with <c>Review:Files</c>, each naming its key; empty when it is valid.</summary>
    public static IReadOnlyList<string> Problems(ReviewFileSettings settings)
    {
        var problems = new List<string>();
        foreach (var (key, value) in settings.Classes ?? new())
        {
            var prefix = $"{ReviewFileSettings.SectionName}:Classes:{key}";
            if (!TryParseClass(key, out var kind))
            {
                problems.Add($"{prefix} is not a file class; use one of {string.Join(", ", Enum.GetNames<ReviewFileClass>())}.");
                continue;
            }

            if (value is null)
                continue;
            if (kind == ReviewFileClass.Production && value.Summarise == true)
                problems.Add($"{prefix}:Summarise cannot be true: production files are always shown.");
            if (value.InPack is not null and not (InPackSummary or InPackWhole))
                problems.Add($"{prefix}:InPack must be {InPackSummary} or {InPackWhole}.");
            CheckGlobs(problems, $"{prefix}:Globs", value.Globs);
            CheckGlobs(problems, $"{prefix}:ExtraGlobs", value.ExtraGlobs);
        }

        return problems;
    }

    private static void CheckGlobs(List<string> problems, string key, string[]? globs)
    {
        if (globs is null)
            return;
        for (var i = 0; i < globs.Length; i++)
        {
            var glob = globs[i];
            if (string.IsNullOrWhiteSpace(glob))
                problems.Add($"{key}:{i} is empty.");
            else if (glob.Contains('\\'))
                problems.Add($"{key}:{i} ('{glob}') uses '\\'; globs use '/' separators.");
            else if (glob.TrimStart().StartsWith('/'))
                problems.Add($"{key}:{i} ('{glob}') starts with '/'; globs are relative to the repo root.");
            else if (glob.Split('/').Any(segment => segment.Trim() == ".."))
                problems.Add($"{key}:{i} ('{glob}') has a '..' segment.");
        }
    }
}

/// <summary>GitHub #138: an unknown class name, a summarised production class or a bad glob under <c>Review:Files</c> stops startup.</summary>
public sealed class ReviewFileSettingsValidator : IValidateOptions<ReviewFileSettings>
{
    public ValidateOptionsResult Validate(string? name, ReviewFileSettings options)
    {
        var problems = ReviewFileClassifier.Problems(options);
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}
