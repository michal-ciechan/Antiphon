using System.Collections.Concurrent;
using System.Reflection;
using Antiphon.Nightly;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;

namespace Antiphon.Tests;

/// <summary>
/// The test projects whose compiled assemblies the census checks read. This project builds each of them (its
/// ProjectReferences with ReferenceOutputAssembly=false) and reads them in their own output folders. An assembly that
/// was not built is an error that names it, never an empty census.
/// </summary>
internal static class CensusAssemblies
{
    internal const string Main = "Antiphon.Tests";
    internal const string Self = "Antiphon.Tests.AssemblyCensus";
    internal const string Checkpoints = "Antiphon.Tests.Checkpoints";

    // Group-110 round 16: the real-git and real-build contract classes of the same Antiphon.Tests.Checkpoints namespace
    // compile in their own assembly (the checkpoint-contracts suite). A census of the Checkpoints classes reads both.
    internal const string CheckpointContracts = "Antiphon.Tests.Checkpoints.Contracts";

    /// <summary>
    /// CARD-2082 follow-up: the server-free repository invariants of Antiphon.Tests compile in this project. The
    /// namespace stays Antiphon.Tests.Invariants.
    /// </summary>
    internal const string Invariants = "Antiphon.Tests.Invariants";

    internal const string ApiKeys = "Antiphon.Server.ApiKeys.Tests";
    internal const string ContextCompaction = "Antiphon.Server.ContextCompaction.Tests";
    internal const string Core = "Antiphon.Server.Core.Tests";
    internal const string DataRetention = "Antiphon.Server.DataRetention.Tests";
    internal const string HostCleanup = "Antiphon.HostCleanup.Tests";
    internal const string Persistence = "Antiphon.Server.Persistence.Tests";
    internal const string PhoneHome = "Antiphon.Server.PhoneHome.Tests";
    internal const string ReceiptScan = "Antiphon.Server.ReceiptScan.Tests";
    internal const string Settings = "Antiphon.Server.Settings.Tests";

    /// <summary>Every listed project: the same set as the project file's build-only references (CensusAssembliesTests).</summary>
    internal static readonly string[] Projects =
    [
        Main, Checkpoints, CheckpointContracts, Invariants, HostCleanup, LiveLaneRoster.LiveClaudeProject, ApiKeys,
        ContextCompaction, Core, DataRetention, Persistence, PhoneHome, ReceiptScan, Settings,
    ];

    private static readonly ConcurrentDictionary<string, Lazy<IReadOnlyList<LiveLaneNode>>> Listings = new(StringComparer.Ordinal);

    /// <summary>The TUnit cases of the projects, arguments expanded. Each assembly is listed once per run.</summary>
    internal static LiveLaneNode[] Cases(params string[] projects) =>
        [.. projects.SelectMany(project => Listings.GetOrAdd(project, static key => new(() => List(key))).Value)];

    /// <summary>
    /// The project's compiled assembly, for its metadata. LoadFrom resolves an assembly this host carries (TUnit, the
    /// support library) from this host, so attribute types compare equal, and any other one beside the listed assembly.
    /// </summary>
    internal static Assembly Load(string project) => System.Reflection.Assembly.LoadFrom(PathOf(project));

    /// <summary>Both Checkpoints assemblies: the logic suite, then the contracts suite.</summary>
    internal static IReadOnlyList<Assembly> LoadCheckpoints() => [Load(Checkpoints), Load(CheckpointContracts)];

    internal static string PathOf(string project) => PathOf(AppContext.BaseDirectory, project);

    /// <summary>
    /// The project's assembly for a census host in <paramref name="baseDirectory"/>. A default, relative or artifacts
    /// output gives every project its own folder, the same path but for the project's name. One absolute OutputPath
    /// builds them all into the host's folder.
    /// </summary>
    internal static string PathOf(string baseDirectory, string project)
    {
        var shared = Path.Combine(baseDirectory, project + ".dll");
        if (File.Exists(shared))
            return shared;
        var segments = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory)).Split(Path.DirectorySeparatorChar);
        var own = Array.FindLastIndex(segments, segment => segment.Equals(Self, StringComparison.OrdinalIgnoreCase));
        if (own >= 0)
            segments[own] = project;
        var path = Path.Combine(string.Join(Path.DirectorySeparatorChar, segments), project + ".dll");
        return File.Exists(path)
            ? path
            : throw new FileNotFoundException($"{project} is not built: {path} is missing. {Self} builds every project it lists; "
                + "build it with its project references.", path);
    }

    private static IReadOnlyList<LiveLaneNode> List(string project)
    {
        var scratch = OwnedTempRoot.CreateOwned();
        try
        {
            var discovery = LiveLaneDiscovery.Run(DockerStackDocuments.RepoRoot, project, PathOf(project), scratch);
            discovery.Ok.ShouldBeTrue(project + ": " + discovery.Error);
            return discovery.Nodes;
        }
        finally
        {
            OwnedTempRoot.Release(scratch);
        }
    }
}
