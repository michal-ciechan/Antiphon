using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Antiphon.Analyzers;

/// <summary>
/// CARD-1729 layering. Every server file (server/, without the migrations) belongs to the layer the map gives it (the project
/// it compiles in or will move to), and a layer names only the types of the layers its edges allow (<see cref="LayerMap"/>,
/// src/Antiphon.Analyzers/Layering/layers.txt, embedded). Most edges are project references by now, so the compiler already
/// enforces them; this checks the rest: Host and Application files sharing Antiphon.Server, files mapped to a layer they do
/// not compile in yet, and project references wider than the edges (Runners references Persistence).
/// ANT1012: a name in a server file binds to a type of a layer its layer may not name, and the allow list (allowlist.txt,
/// embedded) has no row for the file and the type. A type compiled in this project takes the layer of its file; a type of
/// another server project takes that project's layer (<see cref="AssemblyLayers"/>). ANT1013: a row whose file this project
/// compiles matches nothing. ANT1014: a server file no rule maps, or a partial type with parts in two layers. ANT1015: the map
/// or the allow list does not parse.
/// Replaces the syntax census of C1729LayeringGuardTests, which keeps the path checks (every tracked server file mapped, no
/// dead rule, rows naming tracked files).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class LayeringAnalyzer : DiagnosticAnalyzer
{
    public const string CrossingId = "ANT1012";
    public const string StaleRowId = "ANT1013";
    public const string MapId = "ANT1014";
    public const string ParseId = "ANT1015";

    /// <summary>The layer of the types another server project compiles.</summary>
    public static readonly ImmutableDictionary<string, string> AssemblyLayers = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Antiphon.Server.Core"] = "Core",
        ["Antiphon.Server.Persistence"] = "Persistence",
        ["Antiphon.Server.Migrations"] = "Persistence",
        ["Antiphon.Server.Git"] = "Git",
        ["Antiphon.Server.Runners"] = "Runners",
        ["Antiphon.Server.Integrations"] = "Integrations",
        ["Antiphon.Server.Herdr"] = "Herdr",
        ["Antiphon.Server.Codex"] = "Codex",
        ["Antiphon.Server.Review"] = "Review",
    }.ToImmutableDictionary(StringComparer.Ordinal);

    private static readonly Lazy<LayerMap> EmbeddedMap = new(() => LayerMap.Parse(Resource("layers.txt")));
    private static readonly Lazy<LayerAllowList> EmbeddedAllowList = new(() => LayerAllowList.Parse(Resource("allowlist.txt")));

    private static readonly DiagnosticDescriptor Crossing = new(
        CrossingId,
        "Layering crossing",
        "{0} ({1}) names {2} ({3}, {4}); {1} may not depend on {3}",
        "Antiphon.Layering",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "CARD-1729. Reverse the dependency (an interface in the lower layer) or move the type to a layer the file may " +
            "reach. src/Antiphon.Analyzers/Layering/allowlist.txt rows are for crossings a planned slice removes.");

    private static readonly DiagnosticDescriptor StaleRow = new(
        StaleRowId,
        "Stale layering allow-list row",
        "{0} no longer names {1}; delete its row from src/Antiphon.Analyzers/Layering/allowlist.txt",
        "Antiphon.Layering",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    private static readonly DiagnosticDescriptor Unmapped = new(
        MapId,
        "Server file outside the layer map",
        "{0}",
        "Antiphon.Layering",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor Unparsed = new(
        ParseId,
        "Layer map or allow list does not parse",
        "src/Antiphon.Analyzers/Layering/{0}: {1}",
        "Antiphon.Layering",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    private readonly LayerMap? _map;
    private readonly LayerAllowList? _allowList;

    public LayeringAnalyzer()
    {
    }

    /// <summary>For tests: a map and an allow list in place of the embedded files.</summary>
    public LayeringAnalyzer(string mapText, string allowListText)
    {
        _map = LayerMap.Parse(mapText);
        _allowList = LayerAllowList.Parse(allowListText);
    }

    /// <summary>The committed map, as embedded in this assembly.</summary>
    public static LayerMap Map => EmbeddedMap.Value;

    /// <summary>The committed allow list, as embedded in this assembly.</summary>
    public static LayerAllowList AllowList => EmbeddedAllowList.Value;

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(Crossing, StaleRow, Unmapped, Unparsed);

    /// <summary>A server source the map covers: under server/, outside the migrations.</summary>
    public static bool IsMapped(string path) =>
        path.StartsWith("server/", StringComparison.Ordinal) && !path.StartsWith("server/Migrations/", StringComparison.Ordinal);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(Start);
    }

    private void Start(CompilationStartAnalysisContext start)
    {
        var compilation = start.Compilation;
        if (!RepositoryScope.IsServer(compilation)) return;
        var map = _map ?? Map;
        var allowList = _allowList ?? AllowList;
        if (map.Errors.Length > 0 || allowList.Errors.Length > 0)
        {
            start.RegisterCompilationEndAction(end =>
            {
                foreach (var error in map.Errors)
                    end.ReportDiagnostic(Diagnostic.Create(Unparsed, Location.None, "layers.txt", error));
                foreach (var error in allowList.Errors)
                    end.ReportDiagnostic(Diagnostic.Create(Unparsed, Location.None, "allowlist.txt", error));
            });
            return;
        }

        AssemblyLayers.TryGetValue(compilation.AssemblyName ?? "", out var ownLayer);
        var layers = new Layers(map, ownLayer);

        // Type names by layer: a file binds only the names of the layers it may not name.
        var namesByLayer = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void Add(INamedTypeSymbol type, string? layer)
        {
            if (layer is null) return;
            if (!namesByLayer.TryGetValue(layer, out var names)) namesByLayer[layer] = names = new HashSet<string>(StringComparer.Ordinal);
            names.Add(type.Name);
            // [Marker] names MarkerAttribute.
            if (type.Name.EndsWith("Attribute", StringComparison.Ordinal) && type.Name.Length > "Attribute".Length)
                names.Add(type.Name.Substring(0, type.Name.Length - "Attribute".Length));
        }

        foreach (var type in Types(compilation.Assembly.GlobalNamespace))
            Add(type, layers.Of(type)?.Layer);
        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
            if (AssemblyLayers.TryGetValue(assembly.Name, out var layer))
                foreach (var type in Types(assembly.GlobalNamespace)) Add(type, layer);
        var aliases = AliasNames.Collect(compilation, start.CancellationToken);
        var candidates = new ConcurrentDictionary<string, HashSet<string>>(StringComparer.Ordinal);
        HashSet<string> CandidatesFor(string from) => candidates.GetOrAdd(from, _ =>
        {
            var names = new HashSet<string>(aliases, StringComparer.Ordinal);
            foreach (var entry in namesByLayer)
                if (!map.MayDepend(from, entry.Key)) names.UnionWith(entry.Value);
            return names;
        });

        var allowed = new AllowListUse(allowList.Rows.Select(row => (row.Slice, row.From, row.Type)).ToImmutableArray());
        start.RegisterSyntaxTreeAction(tree =>
        {
            var path = RepositoryPath.Display(tree.Tree.FilePath);
            if (IsMapped(path) && map.LayerOf(path) is null)
                tree.ReportDiagnostic(Diagnostic.Create(Unmapped, Location.Create(tree.Tree, new TextSpan(0, 0)),
                    path + " matches no rule in src/Antiphon.Analyzers/Layering/layers.txt; add it to a rule"));
        });
        start.RegisterSemanticModelAction(model => Scan(model, layers, CandidatesFor, allowed));
        start.RegisterSymbolAction(symbol => SplitType(symbol, map), SymbolKind.NamedType);
        start.RegisterCompilationEndAction(end => allowed.ReportStale(end, StaleRow));
    }

    private static void Scan(SemanticModelAnalysisContext context, Layers layers, Func<string, HashSet<string>> candidatesFor, AllowListUse allowed)
    {
        var tree = context.SemanticModel.SyntaxTree;
        var path = RepositoryPath.Display(tree.FilePath);
        if (!IsMapped(path) || layers.Map.LayerOf(path) is not { } layer) return;
        var candidates = candidatesFor(layer);
        if (candidates.Count == 0) return;
        foreach (var token in tree.GetRoot(context.CancellationToken).DescendantTokens())
        {
            if (!token.IsKind(SyntaxKind.IdentifierToken) || token.Parent is not SimpleNameSyntax name || !candidates.Contains(token.ValueText))
                continue;
            // An alias declaration is reported where the alias is used.
            if (name.FirstAncestorOrSelf<UsingDirectiveSyntax>() is { Alias: not null }) continue;
            var info = context.SemanticModel.GetSymbolInfo(name, context.CancellationToken);
            var symbol = info.Symbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null);
            if (symbol is IAliasSymbol alias) symbol = alias.Target;
            if (symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor) symbol = constructor.ContainingType;
            if (symbol is not INamedTypeSymbol type) continue;
            type = type.OriginalDefinition;
            if (layers.Of(type) is not { } declared || layers.Map.MayDepend(layer, declared.Layer)) continue;
            if (allowed.Allows(path, type.Name)) continue;
            context.ReportDiagnostic(Diagnostic.Create(Crossing, name.GetLocation(), path, layer, type.Name, declared.Layer, declared.Where));
        }
    }

    private static void SplitType(SymbolAnalysisContext context, LayerMap map)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.DeclaringSyntaxReferences.Length < 2) return;
        var layers = type.DeclaringSyntaxReferences.Select(reference => RepositoryPath.Display(reference.SyntaxTree.FilePath))
            .Where(IsMapped).Select(map.LayerOf).Where(layer => layer is not null).Distinct().OrderBy(layer => layer, StringComparer.Ordinal).ToArray();
        if (layers.Length < 2) return;
        context.ReportDiagnostic(Diagnostic.Create(Unmapped, type.Locations.FirstOrDefault(location => location.IsInSource) ?? Location.None,
            "partial type " + type.ToDisplayString() + " has parts in layers " + string.Join(" and ", layers) + "; keep a type's parts in one layer"));
    }

    private static IEnumerable<INamedTypeSymbol> Types(INamespaceSymbol ns)
    {
        foreach (var member in ns.GetMembers())
        {
            if (member is INamespaceSymbol child)
                foreach (var type in Types(child)) yield return type;
            else if (member is INamedTypeSymbol type)
                foreach (var nested in WithNested(type)) yield return nested;
        }
    }

    private static IEnumerable<INamedTypeSymbol> WithNested(INamedTypeSymbol type)
    {
        yield return type;
        foreach (var nested in type.GetTypeMembers())
            foreach (var inner in WithNested(nested)) yield return inner;
    }

    private static string Resource(string name)
    {
        using var stream = typeof(LayeringAnalyzer).Assembly.GetManifestResourceStream("Antiphon.Analyzers.Layering." + name)
            ?? throw new InvalidOperationException("Antiphon.Analyzers embeds no " + name);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private sealed class Layers
    {
        private readonly string? _ownLayer;

        public Layers(LayerMap map, string? ownLayer)
        {
            Map = map;
            _ownLayer = ownLayer;
        }

        public LayerMap Map { get; }

        /// <summary>
        /// The layer of a type and where it is declared. A type compiled here: by its primary server file (one named for it, else
        /// the first; a generated part does not decide), or this project's layer when no part is under server/. A type of another
        /// server project: that project's layer.
        /// </summary>
        public (string Layer, string Where)? Of(INamedTypeSymbol type)
        {
            if (type.Locations.Any(location => location.IsInSource))
            {
                var files = type.DeclaringSyntaxReferences.Select(reference => RepositoryPath.Display(reference.SyntaxTree.FilePath))
                    .Distinct(StringComparer.Ordinal).OrderBy(file => file, StringComparer.Ordinal).ToArray();
                var server = files.Where(file => file.StartsWith("server/", StringComparison.Ordinal)).ToArray();
                if (server.Length == 0) return _ownLayer is null || files.Length == 0 ? null : (_ownLayer, files[0]);
                var primary = server.FirstOrDefault(file => file.EndsWith("/" + type.Name + ".cs", StringComparison.Ordinal)) ?? server[0];
                return IsMapped(primary) && Map.LayerOf(primary) is { } layer ? (layer, primary) : null;
            }

            var assembly = type.ContainingAssembly?.Name;
            return assembly is not null && AssemblyLayers.TryGetValue(assembly, out var assemblyLayer) ? (assemblyLayer, assembly) : null;
        }
    }
}
