using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
        // Qualification output has none: CheckpointBuildBinding.Write records this build.
        // A reused bin directory keeps the stamp an earlier run of this helper recorded. That stamp
        // is recorded again when its bytes are still the ones this helper wrote (the receipt beside
        // it holds their digest), or when it is older than the assembly beside it (an earlier build).
        // A runner-written stamp has no receipt and is written after its build exits, and an
        // edited stamp no longer matches its receipt, so both stay and are refused.
        if (File.Exists(binding.PathName) && binding.Check() != "verified" && (WrittenHere(binding) || PredatesAssembly(binding)))
        {
            File.Delete(binding.PathName);
            File.Delete(Path.Combine(binding.OutputPath, ".checkpoint-output-ledger.json"));
        }
        if (!File.Exists(binding.PathName))
            WriteMissing(binding);
        AssertPresent(binding);
        return binding;
    }

    // Write() seals the output and returns output-owner-missing unless the owner file
    // CreateFreshDirectory leaves is already present. A qualification directory already
    // exists, so that fresh-directory call cannot mint the owner. The owner text is the
    // same SafeWrite.Text call; the stamp bytes come only from CheckpointBuildBinding.Write.
    private static void WriteMissing(CheckpointBuildBinding binding)
    {
        var owner = Path.Combine(binding.OutputPath, ".checkpoint-output-owner.json");
        if (!File.Exists(owner))
        {
            var owned = SafeWrite.Text(owner, Guid.NewGuid().ToString("N"), SafeWrite.Under(binding.OutputPath));
            owned.ShouldBeNull("c1050-child-source: checkpoint output owner");
        }
        File.WriteAllText(Receipt(binding), Digest(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(binding, CheckpointApp.Json))));
        var written = binding.Write();
        if (written == "pre-existing-build-source") return;
        written.ShouldBeNull("c1050-child-source: checkpoint build stamp writer");
    }

    private static string Receipt(CheckpointBuildBinding binding) => Path.Combine(binding.OutputPath, ".outer-row-stamp.sha256");

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static bool WrittenHere(CheckpointBuildBinding binding) =>
        File.Exists(Receipt(binding)) && File.ReadAllText(Receipt(binding)) == Digest(Encoding.UTF8.GetBytes(File.ReadAllText(binding.PathName)));

    private static bool PredatesAssembly(CheckpointBuildBinding binding)
    {
        var assembly = Path.Combine(binding.OutputPath, "Antiphon.Tests.dll");
        return File.Exists(assembly) && File.GetLastWriteTimeUtc(binding.PathName) < File.GetLastWriteTimeUtc(assembly);
    }

    public static void AssertPresent(CheckpointBuildBinding binding) =>
        File.Exists(binding.PathName).ShouldBeTrue("c1050-child-source: outer row build stamp required");
}
