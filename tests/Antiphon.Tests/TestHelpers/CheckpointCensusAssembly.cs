using System.Reflection;
using System.Runtime.Loader;

namespace Antiphon.Tests.TestHelpers;

internal static class CheckpointCensusAssembly
{
    internal const string Project = "Antiphon.Tests.Checkpoints";

    internal static string StagedPath => Path.Combine(AppContext.BaseDirectory, "ref-checkpoint-census", Project + ".dll");

    private static readonly Lazy<Assembly> Loaded = new(() => AssemblyLoadContext.Default.LoadFromAssemblyPath(StagedPath));

    internal static Assembly Value => Loaded.Value;
}
