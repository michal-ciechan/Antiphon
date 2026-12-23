using System.Collections.Concurrent;
using Antiphon.Nightly;
using Antiphon.Tests.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// Read-only views of this checkout that several repository invariants ask for in one run. Each is built once, on first
/// use, and shared: the checkout does not change while the host runs. A test that scans a scratch repository, or that
/// compares two scans, still makes its own.
/// </summary>
internal static class CheckoutSnapshot
{
    internal static readonly CSharpParseOptions Options = new(LanguageVersion.Preview);
    private static readonly ConcurrentDictionary<string, Lazy<SyntaxTree>> Trees = new(StringComparer.Ordinal);
    private static readonly Lazy<LiveLaneGateScanResult> SharedGates = new(() => LiveLaneGateScan.Scan(DockerStackDocuments.RepoRoot));
    private static readonly Lazy<PlanCheckpointClassAudit.Result> SharedPlanAudit = new(() => PlanCheckpointClassAudit.Run(DockerStackDocuments.RepoRoot));

    /// <summary>The live gates of the checkout's test projects.</summary>
    internal static LiveLaneGateScanResult LiveGates() => SharedGates.Value;

    /// <summary>Every plan checkpoint row's class operands against the classes declared under tests/.</summary>
    internal static PlanCheckpointClassAudit.Result PlanClasses() => SharedPlanAudit.Value;

    /// <summary>The parsed source of a checkout file, named by its path from the checkout root with '/'.</summary>
    internal static SyntaxTree Tree(string path) => Trees.GetOrAdd(path, static key => new(() =>
        CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(DockerStackDocuments.RepoRoot, key)), Options, key))).Value;

    /// <summary>The tree of a file some test of this run has parsed already, else null.</summary>
    internal static SyntaxTree? ParsedTree(string path) => Trees.TryGetValue(path, out var tree) ? tree.Value : null;

    /// <summary>The parsed sources, in the order of <paramref name="paths"/>.</summary>
    internal static SyntaxTree[] ParseAll(IEnumerable<string> paths) => paths.AsParallel().AsOrdered().Select(Tree).ToArray();

    /// <summary>Paths of a checkout directory's files, directories that <paramref name="prune"/> names left out unwalked.</summary>
    internal static IEnumerable<string> Files(string directory, Func<string, bool> prune)
    {
        var root = DockerStackDocuments.RepoRoot;
        var pending = new Stack<string>([Path.Combine(root, directory)]);
        while (pending.TryPop(out var current))
        {
            foreach (var child in Directory.EnumerateDirectories(current))
                if (!prune(Path.GetFileName(child)))
                    pending.Push(child);
            foreach (var file in Directory.EnumerateFiles(current))
                yield return Path.GetRelativePath(root, file).Replace('\\', '/');
        }
    }
}
