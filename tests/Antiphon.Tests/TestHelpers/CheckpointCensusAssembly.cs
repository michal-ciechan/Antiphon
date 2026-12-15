using System.Reflection;
using System.Runtime.Loader;

namespace Antiphon.Tests.TestHelpers;

internal static class CheckpointCensusAssembly
{
    internal const string Project = "Antiphon.Tests.Checkpoints";

    // Group-110 round 16: the real-git and real-build contract classes of the same Antiphon.Tests.Checkpoints namespace
    // compile in their own assembly (the checkpoint-contracts suite). A census of the Checkpoints classes reads both.
    internal const string ContractsProject = "Antiphon.Tests.Checkpoints.Contracts";

    internal static string StagedPath => Path.Combine(AppContext.BaseDirectory, "ref-checkpoint-census", Project + ".dll");

    internal static string ContractsStagedPath =>
        Path.Combine(AppContext.BaseDirectory, "ref-checkpoint-contracts-census", ContractsProject + ".dll");

    private static readonly Lazy<Assembly> Loaded = new(() => AssemblyLoadContext.Default.LoadFromAssemblyPath(StagedPath));

    private static readonly Lazy<Assembly> LoadedContracts = new(() => AssemblyLoadContext.Default.LoadFromAssemblyPath(ContractsStagedPath));

    internal static Assembly Value => Loaded.Value;

    internal static Assembly Contracts => LoadedContracts.Value;

    /// <summary>Both Checkpoints assemblies: the logic suite, then the contracts suite.</summary>
    internal static IReadOnlyList<Assembly> All => [Value, Contracts];
}
