using Antiphon.Tests.TestHelpers;
using System.Text.Json.Nodes;
using Antiphon.Checkpoints;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// The build record (obj/checkpoint-build-source.json) names the repository and the project as directories; any spelling
// of the same directory keeps it, and a different directory or source does not.
[Category("Unit")]
public sealed class CheckpointBuildBindingPathTests
{
    [Test]
    public void Equivalent_directory_spellings_preserve_binding()
    {
        foreach (var field in new[] { "repositoryRoot", "project" })
        {
            var variants = new List<Func<string, string>> { original => original,
                original => original + Path.DirectorySeparatorChar,
                original => original + Path.DirectorySeparatorChar + Path.DirectorySeparatorChar,
                original => Path.Combine(original, "."), original => Path.Combine(original, "child", "..") };
            if (OperatingSystem.IsWindows())
                variants.AddRange([original => original.Replace('\\', '/'), original => original.Replace('\\', '/') + "/",
                    original => original + "\\", original => original.ToUpperInvariant()]);
            foreach (var spelling in variants)
            {
                // Each spelling starts from an independently created stamp. Writes are
                // exclusive under CARD-1199, so a prior altered stamp cannot be reset by Write.
                using var fixture = new BindingFixture();
                var binding = fixture.Binding();
                fixture.CreateOutput(binding);
                binding.Write().ShouldBeNull("c1210-fresh-equivalent-stamp: " + field);
                var stamp = JsonNode.Parse(File.ReadAllText(binding.PathName))!;
                var variant = spelling(stamp[field]!.GetValue<string>());
                stamp[field] = variant;
                File.WriteAllText(binding.PathName, stamp.ToJsonString());
                binding.Check().ShouldBe("verified", "c1210-equivalent-path: " + field + "=" + variant);
            }
        }
        if (!OperatingSystem.IsWindows())
        {
            using var fixture = new BindingFixture();
            var binding = fixture.Binding();
            fixture.CreateOutput(binding);
            binding.Write().ShouldBeNull("c1210-fresh-case-distinct-stamp");
            var stamp = JsonNode.Parse(File.ReadAllText(binding.PathName))!;
            stamp["project"] = binding.Project.ToUpperInvariant();
            File.WriteAllText(binding.PathName, stamp.ToJsonString());
            binding.Check().ShouldBe("mismatch", "c1210-linux-path-case-is-distinct");
        }
    }

    [Test]
    public void Different_directory_or_provenance_is_refused()
    {
        using (var missing = new BindingFixture())
            missing.Binding().Check().ShouldBe("unknown", "c1210-missing-stamp");
        foreach (var field in new[] { "repositoryRoot", "project", "commit", "fingerprint",
            "sourceState", "version", "properties", "assemblies" })
        {
            using var fixture = new BindingFixture();
            var binding = fixture.Binding();
            fixture.CreateOutput(binding);
            JsonNode? value = field switch
            {
                "repositoryRoot" or "project" => JsonValue.Create(Path.Combine(fixture.Root, "different")),
                "commit" => JsonValue.Create(new string('b', 40)),
                "fingerprint" => JsonValue.Create(new string('2', 64)),
                "sourceState" => JsonValue.Create("dirty"),
                "version" => JsonValue.Create(1),
                "properties" => new JsonArray("RunAnalyzers=false"),
                "assemblies" => new JsonArray(),
                _ => throw new InvalidOperationException(field),
            };
            binding.Write().ShouldBeNull("c1210-fresh-negative-stamp: " + field);
            binding.Check().ShouldBe("verified", "c1210-negative-healthy-companion: " + field);
            var stamp = JsonNode.Parse(File.ReadAllText(binding.PathName))!;
            stamp[field] = value;
            File.WriteAllText(binding.PathName, stamp.ToJsonString());
            binding.Check().ShouldBe("mismatch", "c1210-provenance-refused: " + field);
        }
    }

    private sealed class BindingFixture : IDisposable
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("c1210-binding-").FullName;
        internal CheckpointBuildBinding Binding() => CheckpointBuildBinding.Expected(Root, "tests", [],
            new SourceObservation(new string('a', 40), 0, new string('1', 64), DateTimeOffset.UtcNow, "known"));
        // The standard build's entry assembly (bin/Debug/net9.0/tests.dll) and the obj/ folder the record goes in.
        internal void CreateOutput(CheckpointBuildBinding binding)
        {
            var bin = Path.Combine(Root, "tests", "bin", "Debug", "net9.0");
            Directory.CreateDirectory(bin);
            File.WriteAllText(Path.Combine(bin, "tests.dll"), "assembly");
            Directory.CreateDirectory(binding.OutputPath);
        }
        public void Dispose()
        {
            CheckpointNativeDiagnostics.Capture(nameof(CheckpointBuildBindingPathTests), [Root]);
            ReadOnlyDirectory.Delete(Root);
        }
    }
}
