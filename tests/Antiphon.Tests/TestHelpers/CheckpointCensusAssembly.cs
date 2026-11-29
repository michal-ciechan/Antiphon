using System.Reflection;
using System.Runtime.Loader;

namespace Antiphon.Tests.TestHelpers;

internal static class CheckpointCensusAssembly
{
    private static readonly Lazy<Assembly> Loaded = new(() =>
        AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(
            AppContext.BaseDirectory, "ref-checkpoint-census", "Antiphon.Tests.Checkpoints.dll")));

    internal static Assembly Value => Loaded.Value;
}
