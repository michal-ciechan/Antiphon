using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #142: one physical line of a file: its text without the terminator, and the terminator (<c>\n</c>, <c>\r\n</c>, <c>\r</c> or empty).</summary>
public readonly record struct ReviewRawLine(string Text, string Terminator);

/// <summary>GitHub #142: a file's line-ending style.</summary>
public enum ReviewLineEndings
{
    /// <summary>No terminated line (empty, or one line with no newline).</summary>
    None,
    Lf,
    Crlf,
    Cr,
    Mixed,
}

/// <summary>GitHub #142: raw text that keeps every line terminator, for checks a parsed or normalised view cannot see. Pure.</summary>
public static class ReviewRawText
{
    /// <summary>The lines of <paramref name="text"/> with their own terminators; the last has an empty one when the file ends without a newline.</summary>
    public static IReadOnlyList<ReviewRawLine> Split(string text)
    {
        var lines = new List<ReviewRawLine>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                lines.Add(new(text[start..i], "\n"));
                start = i + 1;
            }
            else if (text[i] == '\r')
            {
                var crlf = i + 1 < text.Length && text[i + 1] == '\n';
                lines.Add(new(text[start..i], crlf ? "\r\n" : "\r"));
                if (crlf)
                    i++;
                start = i + 1;
            }
        }

        if (start < text.Length)
            lines.Add(new(text[start..], ""));
        return lines;
    }

    public static ReviewLineEndings Style(IReadOnlyList<ReviewRawLine> lines)
    {
        var kinds = lines.Select(l => l.Terminator).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        return kinds.Count switch
        {
            0 => ReviewLineEndings.None,
            1 => Of(kinds[0]),
            _ => ReviewLineEndings.Mixed,
        };
    }

    public static ReviewLineEndings Of(string terminator) => terminator switch
    {
        "\n" => ReviewLineEndings.Lf,
        "\r\n" => ReviewLineEndings.Crlf,
        "\r" => ReviewLineEndings.Cr,
        _ => ReviewLineEndings.None,
    };

    public static string Name(ReviewLineEndings style) => style switch
    {
        ReviewLineEndings.Lf => "LF",
        ReviewLineEndings.Crlf => "CRLF",
        ReviewLineEndings.Cr => "CR",
        ReviewLineEndings.Mixed => "mixed",
        _ => "none",
    };

    /// <summary>The terminator of an <c>end_of_line</c> value (<c>lf</c>, <c>crlf</c>, <c>cr</c>), or null for another.</summary>
    public static string? Terminator(string endOfLine) => endOfLine.Trim().ToLowerInvariant() switch
    {
        "lf" => "\n",
        "crlf" => "\r\n",
        "cr" => "\r",
        _ => null,
    };
}

/// <summary>GitHub #142: one rule value and the config line (or inference) it came from.</summary>
public sealed record ReviewConventionRule<T>(T Value, string Source)
{
    /// <summary>
    /// GitHub #195: true when the value is the edited file's own dominant style at the base, which replaced a config (or
    /// inferred) value it disagrees with; <see cref="ReviewConventionRule{T}.Source"/> then cites both.
    /// </summary>
    public bool FileOwn { get; init; }
}

/// <summary>
/// GitHub #142: the text conventions one file must meet. <see cref="TextNormalized"/> is true when .gitattributes marks it
/// <c>text</c> (or <c>text=auto</c>, or sets <c>eol</c>): git then stores it with LF, whatever the checkout's <c>eol</c>.
/// <see cref="Binary"/> skips every rule.
/// </summary>
public sealed record ReviewFileStandard
{
    public static readonly ReviewFileStandard None = new();

    public bool Binary { get; init; }
    public bool TextNormalized { get; init; }

    /// <summary><c>lf</c>, <c>crlf</c> or <c>cr</c>: the line ending the file stored in the repository must use.</summary>
    public ReviewConventionRule<string>? EndOfLine { get; init; }

    /// <summary>
    /// GitHub #186: true when <see cref="EndOfLine"/> is EditorConfig's <c>end_of_line</c>, which describes the working tree,
    /// not the stored blob (a client's <c>core.autocrlf</c> converts on commit): the files stored at the base win when they disagree.
    /// </summary>
    public bool EndOfLineIsWorkingTree { get; init; }

    public ReviewConventionRule<bool>? FinalNewline { get; init; }
    public ReviewConventionRule<bool>? TrimTrailingWhitespace { get; init; }

    /// <summary><c>space</c> or <c>tab</c>.</summary>
    public ReviewConventionRule<string>? IndentStyle { get; init; }

    /// <summary>GitHub #195: the width of one indentation level in spaces (EditorConfig <c>indent_size</c>); checked by the opt-in <c>indent-size</c> rule.</summary>
    public ReviewConventionRule<int>? IndentSize { get; init; }

    public bool DeclaresAll => EndOfLine is not null && FinalNewline is not null && TrimTrailingWhitespace is not null && IndentStyle is not null;
}

/// <summary>GitHub #142: one <c>.gitattributes</c> line: a pattern and its attributes.</summary>
public sealed record ReviewGitAttributesLine(string Pattern, IReadOnlyList<string> Attributes);

/// <summary>GitHub #142: one <c>.editorconfig</c> file: its folder, whether it is <c>root = true</c>, and its sections in order.</summary>
public sealed record ReviewEditorConfig(string Directory, bool Root, IReadOnlyList<ReviewEditorConfigSection> Sections);

public sealed record ReviewEditorConfigSection(string Glob, IReadOnlyDictionary<string, string> Properties);

/// <summary>
/// GitHub #142: the three yamllint rules the conventions step reads from a <c>.yamllint</c> file: <c>new-lines</c> (with its
/// <c>type</c>: unix, dos or platform), <c>trailing-spaces</c> and <c>new-line-at-end-of-file</c>, after <c>extends</c>.
/// </summary>
public sealed record ReviewYamlLint(string File, string? NewLinesType, bool TrailingSpaces, bool FinalNewline, IReadOnlyList<string> YamlFiles,
    IReadOnlyList<string> Ignore);

/// <summary>
/// GitHub #142: reads a repo's declared text conventions from <c>.gitattributes</c>, <c>.editorconfig</c> and <c>.yamllint</c>,
/// and resolves the standard for one path. Pure: the caller reads the files.
/// </summary>
public static partial class ReviewFileConventionSources
{
    public static readonly IReadOnlyList<string> YamlLintFiles = [".yamllint", ".yamllint.yaml", ".yamllint.yml"];

    // ---- .gitattributes

    public static IReadOnlyList<ReviewGitAttributesLine> ParseGitAttributes(string text)
    {
        var lines = new List<ReviewGitAttributesLine>();
        foreach (var raw in ReviewRawText.Split(text))
        {
            var line = raw.Text.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("[attr]", StringComparison.Ordinal))
                continue;
            var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            var pattern = parts[0].Trim('"');
            if (pattern.Length == 0 || pattern.StartsWith('!'))
                continue;
            lines.Add(new ReviewGitAttributesLine(pattern, parts[1..]));
        }

        return lines;
    }

    /// <summary>
    /// What <paramref name="lines"/> say about <paramref name="path"/>: <c>text</c> (set, auto or unset), <c>eol</c> and <c>binary</c>,
    /// the last matching line winning per attribute, and the line that decided the text state.
    /// </summary>
    public static (string? Text, string? Eol, bool Binary, string? Source) GitAttributesFor(IReadOnlyList<ReviewGitAttributesLine> lines, string path)
    {
        var match = MatchGitAttributes(lines, path);
        return (match.Text, match.Eol, match.Binary, match.Source);
    }

    internal readonly record struct GitAttributesMatch(string? Text, string? Eol, bool Binary, string? Source, bool Generated);

    internal static GitAttributesMatch MatchGitAttributes(IReadOnlyList<ReviewGitAttributesLine> lines, string path)
    {
        string? text = null;
        string? eol = null;
        var binary = false;
        var generated = false;
        string? source = null;
        foreach (var line in lines)
        {
            if (!GlobMatches(line.Pattern, path, braces: false))
                continue;
            var decided = false;
            foreach (var attribute in line.Attributes)
            {
                switch (attribute.ToLowerInvariant())
                {
                    // Generation is independent of the line that decided text normalization.
                    case "linguist-generated" or "linguist-generated=true":
                        generated = true;
                        break;
                    case "-linguist-generated" or "!linguist-generated":
                    case var value when value.StartsWith("linguist-generated=", StringComparison.Ordinal):
                        generated = false;
                        break;
                    case "text" or "crlf" or "crlf=input":
                        (text, binary, decided) = ("set", false, true);
                        break;
                    case "text=auto":
                        (text, binary, decided) = ("auto", false, true);
                        break;
                    case "-text" or "-crlf":
                        (text, decided) = ("unset", true);
                        break;
                    case "!text":
                        (text, decided) = (null, true);
                        break;
                    case "binary":
                        (text, binary, decided) = ("unset", true, true);
                        break;
                    case "eol=lf":
                        (eol, decided) = ("lf", true);
                        break;
                    case "eol=crlf":
                        (eol, decided) = ("crlf", true);
                        break;
                    case "-eol" or "!eol":
                        (eol, decided) = (null, true);
                        break;
                }
            }

            if (decided)
                source = $".gitattributes: {line.Pattern} {string.Join(' ', line.Attributes)}";
        }

        return new(text, eol, binary, source, generated);
    }

    // ---- .editorconfig

    public static ReviewEditorConfig ParseEditorConfig(string text, string directory)
    {
        var root = false;
        var sections = new List<ReviewEditorConfigSection>();
        string? glob = null;
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void Flush()
        {
            if (glob is not null)
                sections.Add(new ReviewEditorConfigSection(glob, properties));
        }

        foreach (var raw in ReviewRawText.Split(text))
        {
            var line = raw.Text.Trim();
            if (line.Length == 0 || line[0] is '#' or ';')
                continue;
            if (line[0] == '[')
            {
                var close = line.LastIndexOf(']');
                if (close <= 1)
                    continue;
                Flush();
                glob = line[1..close];
                properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                continue;
            }

            var equals = line.IndexOf('=');
            if (equals <= 0)
                continue;
            var key = line[..equals].Trim().ToLowerInvariant();
            var value = line[(equals + 1)..].Trim().ToLowerInvariant();
            if (glob is null)
            {
                if (key == "root")
                    root = value == "true";
                continue;
            }

            properties[key] = value;
        }

        Flush();
        return new ReviewEditorConfig(directory, root, sections);
    }

    /// <summary>
    /// The EditorConfig properties for <paramref name="path"/> from <paramref name="configs"/> (outermost folder first), each with
    /// the file and section it came from. A <c>root = true</c> file drops the ones above it; nearer files and later sections win.
    /// </summary>
    public static IReadOnlyDictionary<string, (string Value, string Source)> EditorConfigFor(IReadOnlyList<ReviewEditorConfig> configs, string path)
    {
        var start = 0;
        for (var i = 0; i < configs.Count; i++)
        {
            if (configs[i].Root)
                start = i;
        }

        var result = new Dictionary<string, (string Value, string Source)>(StringComparer.OrdinalIgnoreCase);
        foreach (var config in configs.Skip(start))
        {
            var relative = config.Directory.Length == 0 ? path
                : path.StartsWith(config.Directory + "/", StringComparison.Ordinal) ? path[(config.Directory.Length + 1)..] : null;
            if (relative is null)
                continue;
            var file = config.Directory.Length == 0 ? ".editorconfig" : config.Directory + "/.editorconfig";
            foreach (var section in config.Sections)
            {
                if (!GlobMatches(section.Glob, relative, braces: true))
                    continue;
                foreach (var (key, value) in section.Properties)
                    result[key] = (value, $"{file} [{section.Glob}] {key} = {value}");
            }
        }

        return result;
    }

    // ---- .yamllint

    /// <summary>A <c>.yamllint</c> file's three rules, or null when it is not a YAML mapping.</summary>
    public static ReviewYamlLint? ParseYamlLint(string text, string file)
    {
        YamlMappingNode root;
        try
        {
            var stream = SafeYaml.Load(text);
            if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode mapping)
                return null;
            root = mapping;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }

        // The default and relaxed presets both enable the three rules (new-lines as unix).
        var extends = Scalar(root, "extends")?.Trim().ToLowerInvariant();
        var preset = extends is "default" or "relaxed";
        string? newLines = preset ? "unix" : null;
        var trailing = preset;
        var final = preset;
        if (Child(root, "rules") is YamlMappingNode rules)
        {
            switch (Child(rules, "new-lines"))
            {
                case YamlScalarNode { Value: "disable" }:
                    newLines = null;
                    break;
                case YamlScalarNode { Value: "enable" }:
                    newLines = "unix";
                    break;
                case YamlMappingNode options:
                    newLines = (Scalar(options, "type") ?? newLines ?? "unix").Trim().ToLowerInvariant();
                    break;
            }

            trailing = Enabled(Child(rules, "trailing-spaces"), trailing);
            final = Enabled(Child(rules, "new-line-at-end-of-file"), final);
        }

        var yamlFiles = List(Child(root, "yaml-files"));
        var ignore = Child(root, "ignore") is YamlScalarNode { Value: { } block }
            ? ReviewRawText.Split(block).Select(l => l.Text.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList()
            : List(Child(root, "ignore"));
        return new ReviewYamlLint(file, newLines, trailing, final, yamlFiles.Count > 0 ? yamlFiles : ["*.yaml", "*.yml", ".yamllint"], ignore);

        static bool Enabled(YamlNode? node, bool inherited) => node switch
        {
            YamlScalarNode { Value: "disable" } => false,
            YamlScalarNode { Value: "enable" } => true,
            YamlMappingNode => true,
            _ => inherited,
        };
    }

    /// <summary>True when <paramref name="lint"/> lints <paramref name="path"/>: a <c>yaml-files</c> glob matches and no <c>ignore</c> line does.</summary>
    public static bool Lints(ReviewYamlLint lint, string path) =>
        lint.YamlFiles.Any(g => GlobMatches(g, path, braces: false)) && !lint.Ignore.Any(g => GlobMatches(g.TrimEnd('/'), path, braces: false)
            || GlobMatches(g.TrimEnd('/') + "/**", path, braces: false));

    // ---- the standard for one path

    /// <summary>
    /// The declared standard for <paramref name="path"/>. Line endings, by <paramref name="lineEndingsSource"/> (GitHub #186):
    /// for <c>auto</c> and <c>editorconfig</c>, a .gitattributes <c>text</c>/<c>eol</c> means LF in the repository (git
    /// normalises on commit), else yamllint <c>new-lines</c> for a YAML file it lints, else EditorConfig <c>end_of_line</c>
    /// (marked <see cref="ReviewFileStandard.EndOfLineIsWorkingTree"/> under <c>auto</c>, so the stored files can override it);
    /// <c>gitattributes</c> reads .gitattributes only; <c>blobs</c> and <c>off</c> declare none (the caller reads the blobs).
    /// Final newline and trailing whitespace: yamllint for its files, else EditorConfig. Indentation: EditorConfig <c>indent_style</c>
    /// and (GitHub #195) a numeric <c>indent_size</c>.
    /// </summary>
    public static ReviewFileStandard Resolve(string path, IReadOnlyList<ReviewGitAttributesLine>? attributes,
        IReadOnlyList<ReviewEditorConfig> editorConfigs, ReviewYamlLint? yamlLint,
        string lineEndingsSource = ReviewFileConventionsSettings.AutoLineEndings) =>
        ResolveMatched(path, MatchGitAttributes(attributes ?? [], path), editorConfigs, yamlLint, lineEndingsSource);

    internal static ReviewFileStandard ResolveMatched(string path, GitAttributesMatch attributes,
        IReadOnlyList<ReviewEditorConfig> editorConfigs, ReviewYamlLint? yamlLint, string lineEndingsSource)
    {
        var (text, eol, binary, attributeSource, _) = attributes;
        if (binary)
            return new ReviewFileStandard { Binary = true };
        var normalized = text is "set" or "auto" || (eol is not null && text is not "unset");
        var editor = EditorConfigFor(editorConfigs, path);
        var lint = yamlLint is not null && Lints(yamlLint, path) ? yamlLint : null;
        var declaresEndOfLine = lineEndingsSource is ReviewFileConventionsSettings.AutoLineEndings or ReviewFileConventionsSettings.EditorConfigLineEndings;

        ReviewConventionRule<string>? endOfLine = null;
        var workingTree = false;
        if (normalized && (declaresEndOfLine || lineEndingsSource == ReviewFileConventionsSettings.GitAttributesLineEndings))
            endOfLine = new("lf", $"{attributeSource} (git stores text with LF)");
        else if (declaresEndOfLine && lint is { NewLinesType: "unix" or "dos" } linted)
            endOfLine = new(linted.NewLinesType == "unix" ? "lf" : "crlf", $"{linted.File}: new-lines type {linted.NewLinesType}");
        else if (declaresEndOfLine && editor.TryGetValue("end_of_line", out var editorEol) && ReviewRawText.Terminator(editorEol.Value) is not null)
            (endOfLine, workingTree) = (new(editorEol.Value, editorEol.Source), lineEndingsSource == ReviewFileConventionsSettings.AutoLineEndings);

        ReviewConventionRule<bool>? finalNewline = lint is { FinalNewline: true }
            ? new(true, $"{lint.File}: new-line-at-end-of-file")
            : Bool(editor, "insert_final_newline");
        ReviewConventionRule<bool>? trim = lint is { TrailingSpaces: true }
            ? new(true, $"{lint.File}: trailing-spaces")
            : Bool(editor, "trim_trailing_whitespace");
        ReviewConventionRule<string>? indent = editor.TryGetValue("indent_style", out var style) && style.Value is "space" or "tab"
            ? new(style.Value, style.Source)
            : null;
        ReviewConventionRule<int>? size = editor.TryGetValue("indent_size", out var width) && int.TryParse(width.Value, out var spaces) && spaces is > 0 and <= 16
            ? new(spaces, width.Source)
            : null;
        return new ReviewFileStandard
        {
            TextNormalized = normalized,
            EndOfLine = endOfLine,
            EndOfLineIsWorkingTree = workingTree,
            FinalNewline = finalNewline,
            TrimTrailingWhitespace = trim,
            IndentStyle = indent,
            IndentSize = size,
        };

        static ReviewConventionRule<bool>? Bool(IReadOnlyDictionary<string, (string Value, string Source)> editor, string key) =>
            editor.TryGetValue(key, out var value) && value.Value is "true" or "false" ? new(value.Value == "true", value.Source) : null;
    }

    // ---- globs

    /// <summary>
    /// A .gitattributes or .editorconfig glob against a path relative to the file's folder. A glob with no <c>/</c> (other
    /// than a trailing one) matches the file name at any depth; one with a <c>/</c> is anchored at the folder (a leading
    /// <c>/</c> is dropped). <c>*</c> and <c>?</c> stay inside one name, <c>**</c> crosses folders, <c>[...]</c> is a class;
    /// with <paramref name="braces"/>, <c>{a,b}</c> is an alternative and <c>{1..9}</c> a number (EditorConfig).
    /// </summary>
    public static bool GlobMatches(string glob, string path, bool braces)
    {
        var g = glob.Trim();
        if (g.Length == 0)
            return false;
        var anchored = g.TrimEnd('/').Contains('/');
        g = g.TrimStart('/');
        var body = GlobRegex(g, braces);
        var pattern = anchored ? $"^{body}$" : $"^(?:.*/)?{body}$";
        try
        {
            return Regex.IsMatch(path, pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    internal static string GlobRegex(string glob, bool braces)
    {
        var text = new StringBuilder();
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            switch (c)
            {
                case '*' when i + 1 < glob.Length && glob[i + 1] == '*':
                    i++;
                    if (i + 1 < glob.Length && glob[i + 1] == '/')
                    {
                        i++;
                        text.Append("(?:.*/)?");
                    }
                    else
                    {
                        text.Append(".*");
                    }

                    break;
                case '*':
                    text.Append("[^/]*");
                    break;
                case '?':
                    text.Append("[^/]");
                    break;
                case '[':
                {
                    var close = glob.IndexOf(']', i + 1);
                    if (close < 0)
                    {
                        text.Append(Regex.Escape("["));
                        break;
                    }

                    var set = glob[(i + 1)..close];
                    if (set.StartsWith('!'))
                        set = "^" + set[1..];
                    text.Append('[').Append(set.Replace(@"\", @"\\", StringComparison.Ordinal)).Append(']');
                    i = close;
                    break;
                }
                case '{' when braces:
                {
                    var close = glob.IndexOf('}', i + 1);
                    if (close < 0)
                    {
                        text.Append(Regex.Escape("{"));
                        break;
                    }

                    var inner = glob[(i + 1)..close];
                    if (NumberRange().IsMatch(inner))
                        text.Append(@"-?\d+");
                    else if (!inner.Contains(','))
                        text.Append(Regex.Escape("{" + inner + "}"));
                    else
                        text.Append("(?:").Append(string.Join('|', inner.Split(',').Select(part => GlobRegex(part, braces: false)))).Append(')');
                    i = close;
                    break;
                }
                default:
                    text.Append(Regex.Escape(c.ToString()));
                    break;
            }
        }

        return text.ToString();
    }

    [GeneratedRegex(@"^-?\d+\.\.-?\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex NumberRange();

    private static YamlNode? Child(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    private static string? Scalar(YamlMappingNode node, string key) => Child(node, key) is YamlScalarNode scalar ? scalar.Value : null;

    private static IReadOnlyList<string> List(YamlNode? node) => node switch
    {
        YamlSequenceNode sequence => sequence.Children.OfType<YamlScalarNode>().Select(s => s.Value ?? "").Where(v => v.Length > 0).ToList(),
        YamlScalarNode { Value: { Length: > 0 } single } => [single],
        _ => [],
    };
}
