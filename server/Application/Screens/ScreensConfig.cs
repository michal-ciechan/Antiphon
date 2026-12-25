using System.Globalization;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Screens;

/// <summary>One screenshot size: a name (shown in the Screens tab), a width and a height in CSS pixels.</summary>
public sealed record ScreensViewport(string Name, int Width, int Height);

/// <summary>
/// GitHub #238: a repo's <c>.antiphon/screens.yaml</c>, read at the PR's base (so a PR cannot change the command it runs). It says where the Storybook project lives and which
/// command captures a change's screens:
/// <code>
/// workdir: client                       # the folder holding package.json and .storybook (default client)
/// command: node scripts/screens-capture.mjs   # run in workdir of the project's checkout with the spec path appended
/// stories: "src/**/*.stories.tsx"       # story files, relative to workdir
/// viewports: [{ name: desktop, width: 1440, height: 900 }, { name: phone, width: 390, height: 844 }]
/// max-stories: 40
/// timeout: 20m
/// book: "src/scenarios/**/*.stories.tsx"   # GitHub #240: the scenario book's stories (true: this default); absent: no book
/// </code>
/// Every key is optional. A change with no file under <see cref="Workdir"/> has nothing to capture.
/// </summary>
public sealed record ScreensConfig(
    string Workdir,
    string Command,
    string Stories,
    IReadOnlyList<ScreensViewport> Viewports,
    int MaxStories,
    TimeSpan? Timeout,
    string? Book = null)
{
    public const string FilePath = ".antiphon/screens.yaml";
    public const int MaxViewports = 4;

    /// <summary>GitHub #240: the scenario book's story files when screens.yaml says <c>book: true</c>.</summary>
    public const string DefaultBook = "src/scenarios/**/*.stories.{ts,tsx}";

    public static readonly IReadOnlyList<ScreensViewport> DefaultViewports =
    [
        new("desktop", 1440, 900),
        new("phone", 390, 844),
    ];

    public static ScreensConfig Default { get; } =
        new("client", "node scripts/screens-capture.mjs", "src/**/*.stories.{ts,tsx,js,jsx}", DefaultViewports, 40, null);

    /// <summary>Whether a changed path (repo-relative) is under <see cref="Workdir"/>.</summary>
    public bool Touches(string path) =>
        Workdir is "" or "." || path.Replace('\\', '/').StartsWith(Workdir.TrimEnd('/') + "/", StringComparison.Ordinal);

    /// <summary>Parses the file; each problem (an unknown key, a bad value) is added to <paramref name="problems"/> and its default kept.</summary>
    public static ScreensConfig Parse(string text, List<string> problems)
    {
        var config = Default;
        YamlMappingNode? root;
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(text));
            root = stream.Documents.Count == 0 ? null : stream.Documents[0].RootNode as YamlMappingNode;
            if (stream.Documents.Count > 0 && root is null && stream.Documents[0].RootNode is not YamlScalarNode { Value: null or "" })
                problems.Add($"{FilePath}: the top level must be a mapping.");
        }
        catch (YamlException ex)
        {
            problems.Add($"{FilePath}: not valid YAML ({ex.Message}).");
            return config;
        }

        if (root is null)
            return config;
        foreach (var (keyNode, value) in root.Children)
        {
            var key = (keyNode as YamlScalarNode)?.Value ?? "";
            switch (key)
            {
                case "workdir":
                    if (Scalar(value) is { } workdir && SafeRelative(workdir) is { } safe)
                        config = config with { Workdir = safe };
                    else
                        problems.Add($"{FilePath}: workdir must be a relative folder inside the repo.");
                    break;
                case "command":
                    if (Scalar(value) is { Length: > 0 and <= 500 } command && !command.Contains('\n'))
                        config = config with { Command = command.Trim() };
                    else
                        problems.Add($"{FilePath}: command must be one line of at most 500 characters.");
                    break;
                case "stories":
                    if (Scalar(value) is { Length: > 0 and <= 300 } stories)
                        config = config with { Stories = stories.Trim() };
                    else
                        problems.Add($"{FilePath}: stories must be a glob.");
                    break;
                case "max-stories":
                    if (int.TryParse(Scalar(value), NumberStyles.Integer, CultureInfo.InvariantCulture, out var max) && max is > 0 and <= 200)
                        config = config with { MaxStories = max };
                    else
                        problems.Add($"{FilePath}: max-stories must be a number from 1 to 200.");
                    break;
                case "timeout":
                    if (Duration(Scalar(value)) is { } timeout)
                        config = config with { Timeout = timeout };
                    else
                        problems.Add($"{FilePath}: timeout must be a duration such as 20m or 1h.");
                    break;
                case "viewports":
                    if (ParseViewports(value, problems) is { Count: > 0 } viewports)
                        config = config with { Viewports = viewports };
                    break;
                case "book":
                    var book = Scalar(value)?.Trim();
                    if (book is "true")
                        config = config with { Book = DefaultBook };
                    else if (book is "false")
                        config = config with { Book = null };
                    else if (book is { Length: > 0 and <= 300 } && !book.Contains('\n'))
                        config = config with { Book = book };
                    else
                        problems.Add($"{FilePath}: book must be true or a glob of the scenario story files.");
                    break;
                default:
                    problems.Add($"{FilePath}: unknown key '{key}'.");
                    break;
            }
        }

        return config;
    }

    private static List<ScreensViewport>? ParseViewports(YamlNode node, List<string> problems)
    {
        if (node is not YamlSequenceNode list)
        {
            problems.Add($"{FilePath}: viewports must be a list of {{ name, width, height }}.");
            return null;
        }

        var result = new List<ScreensViewport>();
        foreach (var item in list.Children)
        {
            if (item is not YamlMappingNode map)
            {
                problems.Add($"{FilePath}: each viewport must be {{ name, width, height }}.");
                continue;
            }

            string? name = null;
            int width = 0, height = 0;
            foreach (var (k, v) in map.Children)
            {
                switch ((k as YamlScalarNode)?.Value)
                {
                    case "name": name = Scalar(v)?.Trim(); break;
                    case "width": int.TryParse(Scalar(v), NumberStyles.Integer, CultureInfo.InvariantCulture, out width); break;
                    case "height": int.TryParse(Scalar(v), NumberStyles.Integer, CultureInfo.InvariantCulture, out height); break;
                }
            }

            if (name is not { Length: > 0 and <= 40 } || !Regex.IsMatch(name, "^[A-Za-z0-9_-]+$") || width is < 200 or > 4000 || height is < 200 or > 4000)
                problems.Add($"{FilePath}: viewport '{name}' needs a name (letters, digits, - or _) and a width and height from 200 to 4000.");
            else if (result.Any(r => r.Name == name))
                problems.Add($"{FilePath}: viewport '{name}' is listed twice.");
            else
                result.Add(new ScreensViewport(name, width, height));
        }

        if (result.Count > MaxViewports)
        {
            problems.Add($"{FilePath}: at most {MaxViewports} viewports; the first {MaxViewports} are used.");
            result = result.Take(MaxViewports).ToList();
        }

        return result;
    }

    private static string? Scalar(YamlNode node) => node is YamlScalarNode scalar ? scalar.Value : null;

    private static string? SafeRelative(string path)
    {
        var p = path.Trim().Replace('\\', '/').Trim('/');
        if (p is "" or ".")
            return "";
        if (Path.IsPathRooted(p) || p.Contains(':') || p.Split('/').Any(part => part is ".." or ""))
            return null;
        return p;
    }

    internal static TimeSpan? Duration(string? text)
    {
        var m = Regex.Match(text?.Trim() ?? "", "^([0-9]+)\\s*(s|m|h)$");
        if (!m.Success)
            return null;
        var n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        var span = m.Groups[2].Value switch { "s" => TimeSpan.FromSeconds(n), "m" => TimeSpan.FromMinutes(n), _ => TimeSpan.FromHours(n) };
        return span > TimeSpan.Zero && span <= TimeSpan.FromHours(2) ? span : null;
    }
}
