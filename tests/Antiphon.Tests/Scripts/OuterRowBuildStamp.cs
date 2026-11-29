using Antiphon.Checkpoints;
using Shouldly;

namespace Antiphon.Tests.Scripts;

// Qualification runs plain `dotnet build` and never writes checkpoint-build-source.json.
// A checkpoint row does. C1050 and C1210 both require that stamp for the output they execute.
internal static class OuterRowBuildStamp
{
    public static string OutputDirectory(string baseDirectory)
    {
        var output = CheckpointBuildBinding.NormalizeDirectory(baseDirectory);
        if (File.Exists(Path.Combine(output, "checkpoint-build-source.json"))) return output;
        var parent = Directory.GetParent(output);
        if (parent is not null && File.Exists(Path.Combine(parent.FullName, "checkpoint-build-source.json")))
            return CheckpointBuildBinding.NormalizeDirectory(parent.FullName);
        return output;
    }

    public static CheckpointBuildBinding Binding(string repositoryRoot, string outputDirectory, SourceObservation source) =>
        CheckpointBuildBinding.Expected(repositoryRoot, "tests/Antiphon.Tests",
            Path.GetRelativePath(Path.Combine(repositoryRoot, "tests/Antiphon.Tests"), outputDirectory), [], source);

    public static CheckpointBuildBinding EnsureForBuildOutput(string baseDirectory, string repositoryRoot, SourceObservation source)
    {
        var binding = Binding(repositoryRoot, OutputDirectory(baseDirectory), source);
        if (File.Exists(binding.PathName) && binding.Check() != "verified")
        {
            // The checkpoint driver adds these two properties for isolated output.
            // Derive them from this output, never from the stamp being checked.
            var isolated = CheckpointBuildBinding.Expected(repositoryRoot, "tests/Antiphon.Tests", binding.OutputPath,
                ["--property:ArtifactsPath=" + Path.Combine(binding.OutputPath, "artifacts").Replace('\\', '/'),
                 "--property:UseArtifactsOutput=true"], source);
            if (isolated.Check() == "verified")
                return isolated;
        }
        // A row-built stamp stays where the runner wrote it, including a corrupt or stale one.
        // Qualification output has no stamp. Record its source for the child check.
        if (!File.Exists(binding.PathName))
            WriteMissing(binding);
        AssertPresent(binding);
        return binding;
    }

    private static void WriteMissing(CheckpointBuildBinding binding)
    {
        var written = binding.WriteSourceStamp();
        if (written == "pre-existing-build-source") return;
        written.ShouldBeNull("c1050-child-source: checkpoint build stamp writer");
    }

    public static void AssertPresent(CheckpointBuildBinding binding) =>
        File.Exists(binding.PathName).ShouldBeTrue("c1050-child-source: outer row build stamp required");
}
