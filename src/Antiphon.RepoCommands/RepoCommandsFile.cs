using System.Globalization;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.RepoCommands;

/// <summary>
/// GitHub #257: one command a repo declares in <c>.antiphon/commands.yaml</c>. <see cref="Run"/> is argv (the program and its
/// arguments), never a shell string. <see cref="Os"/> is <c>windows</c>, <c>linux</c>, <c>macos</c> or <c>any</c>; <see cref="Needs"/>
/// are tags the machine that runs it must advertise (a runner's capability features, such as <c>herdr</c>). <see cref="Env"/> holds
/// non-secret values only: a name that looks like a secret is refused by the reader.
/// </summary>
public sealed record RepoCommandDefinition(
    string Name,
    IReadOnlyList<string> Run,
    string Os,
    IReadOnlyList<string> Needs,
    TimeSpan Timeout,
    IReadOnlyDictionary<string, string> Env)
{
    /// <summary>How a preview or a fire row shows the command: argv joined with spaces, each argument with a space quoted.</summary>
    public string Display => string.Join(' ', Run.Select(a => a.Contains(' ') || a.Length == 0 ? $"\"{a}\"" : a));
}

/// <summary>
/// GitHub #257: reads a repo's <c>.antiphon/commands.yaml</c>, the only place a Command schedule's command comes from (the API names a
/// command, it never carries command text):
/// <code>
/// commands:
///   herdr-upstream-check:
///     run: [scripts/antiphon.cmd, herdr-upstream-check]   # argv; a string here is refused (no shell)
///     os: windows                                          # windows | linux | macos | any (default any)
///     needs: [herdr]                                       # optional tags the machine must advertise
///     timeout: 45m                                         # default 30m, at most 6h
///     env: { HERDR_CHECK_STATE: .antiphon/state/herdr }    # optional, non-secret values only
/// </code>
/// A command with a problem is left out of <see cref="Commands"/>, and each problem names it, so one bad entry never runs and never
/// hides the others. The server reads the file at the default branch head; a runner reads it again from its own checkout at that
/// SHA before it runs anything.
/// </summary>
public sealed record RepoCommandsFile(IReadOnlyDictionary<string, RepoCommandDefinition> Commands, IReadOnlyList<string> Problems)
{
    public const string FilePath = ".antiphon/commands.yaml";
    public const int MaxCommands = 50;
    public const int MaxArgs = 64;
    public const int MaxArgChars = 1000;
    public const int MaxEnv = 32;
    public const int MaxEnvValueChars = 1000;
    public const int MaxTextChars = 64_000;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromHours(6);

    public static readonly IReadOnlyList<string> OsValues = [RepoCommandPlatform.Windows, RepoCommandPlatform.Linux, RepoCommandPlatform.MacOs, RepoCommandPlatform.Any];

    private static readonly Regex NamePattern = new("^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.CultureInvariant);
    private static readonly Regex TagPattern = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant);
    private static readonly Regex EnvNamePattern = new("^[A-Za-z_][A-Za-z0-9_]{0,127}$", RegexOptions.CultureInvariant);

    // A value under a name with one of these words (split on '_') would be a secret committed to the repo: refused, not run.
    private static readonly HashSet<string> SecretWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "TOKEN", "TOKENS", "SECRET", "SECRETS", "PASSWORD", "PASSWORDS", "PASSWD", "APIKEY", "CREDENTIAL", "CREDENTIALS", "AUTH", "PAT",
    };

    private static readonly HashSet<string> SecretPairs = new(StringComparer.OrdinalIgnoreCase) { "API_KEY", "PRIVATE_KEY", "ACCESS_KEY", "SECRET_KEY", "CLIENT_SECRET" };

    private static readonly Regex DurationPattern = new(@"^\s*(\d{1,5})\s*(s|m|h)\s*$", RegexOptions.CultureInvariant);

    public static RepoCommandsFile Empty { get; } = new(new Dictionary<string, RepoCommandDefinition>(), []);

    /// <summary>The named command, or null with why (undeclared, or declared with a problem).</summary>
    public RepoCommandDefinition? Find(string name, out string? why)
    {
        if (Commands.TryGetValue(name, out var found))
        {
            why = null;
            return found;
        }

        var own = Problems.Where(p => p.StartsWith($"{FilePath}: commands.{name}", StringComparison.Ordinal)).ToList();
        why = own.Count > 0
            ? $"'{name}' is declared in {FilePath} with problems: {string.Join(" ", own)}"
            : $"'{name}' is not declared in {FilePath}{(Commands.Count == 0 ? "" : $" (declared: {string.Join(", ", Commands.Keys.Order(StringComparer.Ordinal))})")}.";
        return null;
    }

    public static RepoCommandsFile Parse(string? text)
    {
        var problems = new List<string>();
        var commands = new Dictionary<string, RepoCommandDefinition>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text))
            return new RepoCommandsFile(commands, problems);
        if (text.Length > MaxTextChars)
        {
            problems.Add($"{FilePath}: is {text.Length} characters; the file is at most {MaxTextChars}.");
            return new RepoCommandsFile(commands, problems);
        }

        YamlMappingNode? root;
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(text));
            root = stream.Documents.Count == 0 ? null : stream.Documents[0].RootNode as YamlMappingNode;
            if (stream.Documents.Count > 0 && root is null && stream.Documents[0].RootNode is not YamlScalarNode { Value: null or "" })
                problems.Add($"{FilePath}: the top level must be a mapping with a commands key.");
        }
        catch (YamlException ex)
        {
            problems.Add($"{FilePath}: not valid YAML ({ex.Message}).");
            return new RepoCommandsFile(commands, problems);
        }

        if (root is null)
            return new RepoCommandsFile(commands, problems);
        foreach (var (keyNode, value) in root.Children)
        {
            var key = (keyNode as YamlScalarNode)?.Value ?? "";
            if (key != "commands")
            {
                problems.Add($"{FilePath}: unknown key '{key}' (the file has one key, commands).");
                continue;
            }

            if (value is YamlScalarNode { Value: null or "" })
                continue;
            if (value is not YamlMappingNode list)
            {
                problems.Add($"{FilePath}: commands must be a mapping of name to command.");
                continue;
            }

            foreach (var (nameNode, body) in list.Children)
            {
                var name = (nameNode as YamlScalarNode)?.Value ?? "";
                if (!NamePattern.IsMatch(name))
                {
                    problems.Add($"{FilePath}: commands.{name}: a name is lower-case letters, digits, '.', '_' or '-' (at most 64), starting with a letter or digit.");
                    continue;
                }

                if (commands.Count >= MaxCommands)
                {
                    problems.Add($"{FilePath}: commands.{name}: the file declares at most {MaxCommands} commands.");
                    continue;
                }

                if (ParseCommand(name, body, problems) is { } command)
                    commands[name] = command;
            }
        }

        return new RepoCommandsFile(commands, problems);
    }

    private static RepoCommandDefinition? ParseCommand(string name, YamlNode body, List<string> problems)
    {
        var at = $"{FilePath}: commands.{name}";
        if (body is not YamlMappingNode map)
        {
            problems.Add($"{at}: must be a mapping with run (and optionally os, needs, timeout, env).");
            return null;
        }

        var before = problems.Count;
        IReadOnlyList<string>? run = null;
        var os = RepoCommandPlatform.Any;
        IReadOnlyList<string> needs = [];
        var timeout = DefaultTimeout;
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (keyNode, value) in map.Children)
        {
            var key = (keyNode as YamlScalarNode)?.Value ?? "";
            switch (key)
            {
                case "run":
                    run = ParseRun(at, value, problems);
                    break;
                case "os":
                    var osText = Scalar(value)?.Trim().ToLowerInvariant();
                    if (osText is not null && OsValues.Contains(osText))
                        os = osText;
                    else
                        problems.Add($"{at}.os: must be one of {string.Join(", ", OsValues)}.");
                    break;
                case "needs":
                    needs = ParseNeeds(at, value, problems);
                    break;
                case "timeout":
                    if (Duration(Scalar(value)) is { } span && span <= MaxTimeout)
                        timeout = span;
                    else
                        problems.Add($"{at}.timeout: must be a duration such as 45m or 2h, at most {MaxTimeout.TotalHours:0}h.");
                    break;
                case "env":
                    ParseEnv(at, value, env, problems);
                    break;
                default:
                    problems.Add($"{at}: unknown key '{key}' (run, os, needs, timeout, env).");
                    break;
            }
        }

        if (run is null && problems.Count == before)
            problems.Add($"{at}: run is required (argv, such as run: [scripts/check.sh, --quiet]).");
        return problems.Count == before && run is not null
            ? new RepoCommandDefinition(name, run, os, needs, timeout, env)
            : null;
    }

    private static IReadOnlyList<string>? ParseRun(string at, YamlNode value, List<string> problems)
    {
        if (value is YamlScalarNode scalar)
        {
            problems.Add($"{at}.run: is a string ('{Cap(scalar.Value ?? "", 80)}'); write it as a list (argv), such as run: [scripts/check.sh, --quiet]. "
                + "A command runs as a process with no shell.");
            return null;
        }

        if (value is not YamlSequenceNode list || list.Children.Count == 0)
        {
            problems.Add($"{at}.run: must be a non-empty list: the program, then its arguments.");
            return null;
        }

        if (list.Children.Count > MaxArgs)
        {
            problems.Add($"{at}.run: has {list.Children.Count} entries; at most {MaxArgs}.");
            return null;
        }

        var args = new List<string>();
        foreach (var item in list.Children)
        {
            if (item is not YamlScalarNode { Value: { } arg } || arg.Length > MaxArgChars || arg.Contains('\n') || arg.Contains('\0'))
            {
                problems.Add($"{at}.run: each entry is one line of text, at most {MaxArgChars} characters.");
                return null;
            }

            args.Add(arg);
        }

        if (args[0].Trim().Length == 0)
        {
            problems.Add($"{at}.run: the program (the first entry) is empty.");
            return null;
        }

        if (RepoCommandPlatform.EscapesCheckout(args[0]))
        {
            problems.Add($"{at}.run: the program '{args[0]}' is outside the checkout; name a program on PATH or a path inside the repo.");
            return null;
        }

        return args;
    }

    private static IReadOnlyList<string> ParseNeeds(string at, YamlNode value, List<string> problems)
    {
        if (value is not YamlSequenceNode list)
        {
            problems.Add($"{at}.needs: must be a list of tags, such as needs: [herdr].");
            return [];
        }

        var tags = new List<string>();
        foreach (var item in list.Children)
        {
            if (Scalar(item)?.Trim() is { } tag && TagPattern.IsMatch(tag))
                tags.Add(tag);
            else
                problems.Add($"{at}.needs: each tag is letters, digits, '.', '_' or '-' (at most 64).");
        }

        return tags.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void ParseEnv(string at, YamlNode value, Dictionary<string, string> env, List<string> problems)
    {
        if (value is not YamlMappingNode map)
        {
            problems.Add($"{at}.env: must be a mapping of NAME: value.");
            return;
        }

        foreach (var (keyNode, item) in map.Children)
        {
            var name = (keyNode as YamlScalarNode)?.Value ?? "";
            if (!EnvNamePattern.IsMatch(name))
            {
                problems.Add($"{at}.env: '{Cap(name, 40)}' is not a variable name (letters, digits and '_', not starting with a digit).");
                continue;
            }

            if (LooksSecret(name))
            {
                problems.Add($"{at}.env.{name}: looks like a secret; commands.yaml is committed, so it holds non-secret values only. "
                    + "Give the machine that runs the command its own secret instead.");
                continue;
            }

            if (name.StartsWith("ANTIPHON_COMMAND_", StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"{at}.env.{name}: ANTIPHON_COMMAND_* is set by Antiphon for every run.");
                continue;
            }

            if (Scalar(item) is not { } text || text.Length > MaxEnvValueChars || text.Contains('\0'))
            {
                problems.Add($"{at}.env.{name}: must be text of at most {MaxEnvValueChars} characters.");
                continue;
            }

            if (env.Count >= MaxEnv)
            {
                problems.Add($"{at}.env: at most {MaxEnv} variables.");
                return;
            }

            env[name] = text;
        }
    }

    internal static bool LooksSecret(string name)
    {
        var words = name.Split('_', StringSplitOptions.RemoveEmptyEntries);
        if (words.Any(SecretWords.Contains))
            return true;
        for (var i = 0; i + 1 < words.Length; i++)
        {
            if (SecretPairs.Contains(words[i] + "_" + words[i + 1]))
                return true;
        }

        return false;
    }

    internal static TimeSpan? Duration(string? text)
    {
        if (text is null || DurationPattern.Match(text) is not { Success: true } m)
            return null;
        var n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        var span = m.Groups[2].Value switch { "s" => TimeSpan.FromSeconds(n), "m" => TimeSpan.FromMinutes(n), _ => TimeSpan.FromHours(n) };
        return span > TimeSpan.Zero ? span : null;
    }

    private static string? Scalar(YamlNode node) => node is YamlScalarNode s ? s.Value : null;

    private static string Cap(string text, int max) => text.Length <= max ? text : text[..max] + "...";
}
