using System.Security.Cryptography;
using System.Text;
using Antiphon.Checkpoints;
using Shouldly;

namespace Antiphon.Tests.Scripts;

// Qualification runs plain `dotnet build`, which writes no build record. A checkpoint build leaves one in the project's
// standard obj/ (CheckpointBuildBinding, tests/Antiphon.Tests/obj/checkpoint-build-source.json). C1050 and C1210 both
// require a record for the output they execute: a checkpoint build's, accepted as it is, or one this helper records.
// C1210 runs Antiphon.Tests and C1050 runs Antiphon.ServerStack.Tests, so the caller names a project other than the first.
internal static class OuterRowBuildStamp
{
    private const string Project = "tests/Antiphon.Tests";

    public static CheckpointBuildBinding Binding(string repositoryRoot, SourceObservation source,
        IReadOnlyList<string>? properties = null, string project = Project) =>
        CheckpointBuildBinding.Expected(repositoryRoot, project, properties ?? [], source);

    public static CheckpointBuildBinding EnsureForBuildOutput(string repositoryRoot, SourceObservation source, string project = Project)
    {
        var binding = Binding(repositoryRoot, source, project: project);
        if (File.Exists(binding.PathName) && binding.Check() != "verified")
        {
            // A checkpoint build adds the analyzer default. Derive it from the policy, never from the record being checked.
            var checkpoint = Binding(repositoryRoot, source,
                ["--property:" + AnalyzerPolicy.Default.Key + "=" + AnalyzerPolicy.Default.Value], project);
            if (checkpoint.Check() == "verified")
                return checkpoint;
        }
        // A checkpoint build's record stays where it wrote it, including a corrupt or stale one. A record this helper
        // wrote is recorded again when its bytes are still the ones it wrote (the receipt beside it holds their digest),
        // or when it is older than an assembly it describes (an earlier build). A checkpoint build's record has no
        // receipt and is written after its build exits, and an edited record no longer matches its receipt, so both
        // stay and are refused.
        if (File.Exists(binding.PathName) && binding.Check() != "verified" && (WrittenHere(binding) || PredatesAssembly(binding, project)))
            File.Delete(binding.PathName);
        if (!File.Exists(binding.PathName))
            WriteMissing(binding);
        AssertPresent(binding);
        return binding;
    }

    private static void WriteMissing(CheckpointBuildBinding binding)
    {
        Directory.CreateDirectory(binding.OutputPath);
        binding.Write().ShouldBeNull("c1050-child-source: checkpoint build record writer");
        File.WriteAllText(Receipt(binding), Digest(File.ReadAllBytes(binding.PathName)));
    }

    private static string Receipt(CheckpointBuildBinding binding) => Path.Combine(binding.OutputPath, ".outer-row-stamp.sha256");

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static bool WrittenHere(CheckpointBuildBinding binding) =>
        File.Exists(Receipt(binding)) && File.ReadAllText(Receipt(binding)) == Digest(File.ReadAllBytes(binding.PathName));

    private static bool PredatesAssembly(CheckpointBuildBinding binding, string project)
    {
        var recorded = File.GetLastWriteTimeUtc(binding.PathName);
        var bin = Path.Combine(Path.GetDirectoryName(binding.OutputPath)!, "bin");
        return Directory.Exists(bin) && Directory.EnumerateFiles(bin, Path.GetFileName(project) + ".dll", SearchOption.AllDirectories)
            .Any(assembly => File.GetLastWriteTimeUtc(assembly) > recorded);
    }

    public static void AssertPresent(CheckpointBuildBinding binding) =>
        File.Exists(binding.PathName).ShouldBeTrue("c1050-child-source: outer row build stamp required");
}
