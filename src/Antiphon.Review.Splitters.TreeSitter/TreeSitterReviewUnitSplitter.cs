using Antiphon.Server.Application.Interfaces;
using global::TreeSitter;

namespace Antiphon.Review.Splitters.TreeSitter;

public sealed class TreeSitterReviewUnitSplitter : IReviewUnitSplitter
{
    // The binding parses synchronously and cannot interrupt a native parse.
    private const int MaxSourceChars = 1_000_000;
    private const int MaxContainerDepth = 64;

    // A new grammar also needs its library name in AntiphonKeepCurrentPlatformNativeAssets (Directory.Build.targets).
    internal static readonly IReadOnlyDictionary<string, string> GrammarByExtension =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".py"] = "Python", [".pyi"] = "Python",
            [".c"] = "C",
            [".h"] = "Cpp", [".cc"] = "Cpp", [".cpp"] = "Cpp", [".cxx"] = "Cpp",
            [".hh"] = "Cpp", [".hpp"] = "Cpp", [".hxx"] = "Cpp", [".ipp"] = "Cpp",
        };

    public bool Supports(string path) => Grammar(path) is not null;

    public IReadOnlyList<ReviewUnitSpan> Split(string path, string text, int preferredMaxChars, CancellationToken ct)
        => Parse(path, text, preferredMaxChars, ct).Spans;

    public ReviewUnitParse Parse(string path, string text, int preferredMaxChars, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Grammar(path) is not { } grammar || text.Length > MaxSourceChars)
            return new([], [], []);

        try
        {
            using var language = new Language(grammar);
            using var parser = new Parser(language);
            using var tree = parser.Parse(text);
            ct.ThrowIfCancellationRequested();
            if (tree is null || tree.RootNode.HasError)
                return new([], [], []);

            var spans = new List<ReviewUnitSpan>();
            foreach (var node in tree.RootNode.NamedChildren)
                Visit(node, "", false, 0, text, spans, ct);
            return new(spans, Imports(tree.RootNode, 0, ct).Distinct(StringComparer.Ordinal).ToArray(), []);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
            or FileNotFoundException or InvalidOperationException or PlatformNotSupportedException)
        {
            return new([], [], []);
        }
    }

    private static IEnumerable<string> Imports(Node node, int depth, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        switch (node.Type)
        {
            case "preproc_include":
                if (node.GetChildForField("path") is { } include)
                    yield return include.Text.Trim('"', '<', '>');
                yield break;
            case "import_from_statement":
                if (node.GetChildForField("module_name") is { } module)
                {
                    yield return module.Text;
                    var separator = module.Text.EndsWith('.') ? "" : ".";
                    foreach (var child in node.NamedChildren.Where(child => child.StartIndex >= module.EndIndex
                                 && child.Type is "dotted_name" or "aliased_import"))
                        yield return module.Text + separator + (child.GetChildForField("name") ?? child).Text;
                }
                yield break;
            case "import_statement":
                foreach (var child in node.NamedChildren)
                    yield return (child.GetChildForField("name") ?? child).Text;
                yield break;
        }

        if (depth < MaxContainerDepth)
            foreach (var child in node.NamedChildren)
            foreach (var import in Imports(child, depth + 1, ct))
                yield return import;
    }

    private static string? Grammar(string path) => GrammarByExtension.GetValueOrDefault(Path.GetExtension(path));

    private static void Visit(Node extent, string owner, bool inType, int depth, string text,
        List<ReviewUnitSpan> spans, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var node = extent;
        while (Unwrap(node) is { } inner)
        {
            ct.ThrowIfCancellationRequested();
            node = inner;
        }

        if (depth < MaxContainerDepth && node.Type is "preproc_if" or "preproc_ifdef" or "preproc_elif" or "preproc_elifdef" or "preproc_else")
        {
            var directiveEnd = (node.GetChildForField("condition") ?? node.GetChildForField("name") ?? node.FirstChild)!.EndIndex;
            spans.Add(new("statement", node.Type, extent.StartIndex, directiveEnd));
            foreach (var child in node.NamedChildren.Where(child => child.StartIndex >= directiveEnd))
                Visit(child, owner, inType, depth + 1, text, spans, ct);
            return;
        }

        var name = node.GetChildForField("name")?.Text;
        var kind = node.Type switch
        {
            "class_definition" or "class_specifier" => "class",
            "struct_specifier" => "struct",
            "union_specifier" => "union",
            "namespace_definition" => "namespace",
            "function_definition" => inType ? "method" : "function",
            _ => "statement",
        };

        if (node.Type == "function_definition" && name is null)
        {
            name = DeclaratorName(node.GetChildForField("declarator"));
            if (name?.Contains("::", StringComparison.Ordinal) == true)
                kind = "method";
        }

        if (node.Type is "declaration" or "field_declaration" && DeclaratorName(node.GetChildForField("declarator"), requireFunction: true) is { } declared)
        {
            kind = inType ? "method" : "function";
            name = declared;
        }

        var qualified = name is null ? owner + node.Type : owner + name.Replace("::", ".", StringComparison.Ordinal);
        var body = node.GetChildForField("body");
        if (kind is "class" or "struct" or "union" or "namespace" && body is not null && depth < MaxContainerDepth)
        {
            // Keep the declaration prefix (including templates or decorators) separate from its members.
            var headerEnd = body.Type == "block" ? body.StartIndex : body.StartIndex + 1;
            while (headerEnd > extent.StartIndex && char.IsWhiteSpace(text[headerEnd - 1]))
                headerEnd--;
            spans.Add(new(kind, qualified, extent.StartIndex, headerEnd));
            var childOwner = name is null ? owner : qualified + ".";
            foreach (var member in body.NamedChildren)
                Visit(member, childOwner, kind != "namespace", depth + 1, text, spans, ct);
            return;
        }

        spans.Add(new(kind, qualified, extent.StartIndex, extent.EndIndex));
    }

    private static Node? Unwrap(Node node) => node.Type switch
    {
        "decorated_definition" => node.GetChildForField("definition"),
        "template_declaration" => node.LastNamedChild,
        "declaration" or "type_definition" or "field_declaration" => node.NamedChildren.FirstOrDefault(child =>
            child.Type is "class_specifier" or "struct_specifier" or "union_specifier" && child.GetChildForField("body") is not null),
        _ => null,
    };

    private static string? DeclaratorName(Node? declarator, bool requireFunction = false)
    {
        var function = false;
        while (declarator is not null)
        {
            function |= declarator.Type == "function_declarator";
            if (declarator.Type is "identifier" or "field_identifier" or "qualified_identifier" or "destructor_name" or "operator_name")
                return !requireFunction || function ? declarator.Text : null;
            declarator = declarator.GetChildForField("declarator");
        }
        return null;
    }
}
