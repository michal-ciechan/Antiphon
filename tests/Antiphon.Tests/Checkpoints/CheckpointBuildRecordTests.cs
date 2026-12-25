using System.Text.Json.Nodes;
using Antiphon.Checkpoints;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// Operator, 2026-12-21: checkpoint builds are warm, in the project's standard bin/ and obj/. The build record a build
// leaves in obj/ (CheckpointBuildBinding) is what lets a --no-build row trust the standard output: it holds the source,
// the properties and the length and write time of each entry assembly under bin/. No file is hashed. The class starts
// no child process and reads only its own temp folder.
[Category("Unit")]
public sealed class CheckpointBuildRecordTests : CheckpointTestBase
{
    private static readonly SourceObservation Clean = new(new string('a', 40), 0, new string('1', 64),
        new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero), "known");

    private static readonly string[] Properties = ["--property:RunAnalyzers=false"];

    [Test]
    public void record_lives_in_obj_and_verifies_the_standard_output()
    {
        var root = Project(out var assembly);
        var binding = CheckpointBuildBinding.Expected(root, "App", Properties, Clean);

        binding.PathName.ShouldBe(Path.Combine(root, "App", "obj", "checkpoint-build-source.json"));
        binding.Check().ShouldBe("unknown", "no record before the first build");
        Directory.CreateDirectory(binding.OutputPath);
        binding.Write().ShouldBeNull();

        CheckpointBuildBinding.Expected(root, "App", Properties, Clean).Check().ShouldBe("verified");
        var record = JsonNode.Parse(File.ReadAllText(binding.PathName))!;
        record["version"]!.GetValue<int>().ShouldBe(2);
        var assemblies = record["assemblies"]!.AsArray();
        assemblies.Count.ShouldBe(1);
        assemblies[0]!["path"]!.GetValue<string>().ShouldBe("bin/Debug/net9.0/App.dll");
        assemblies[0]!["length"]!.GetValue<long>().ShouldBe(new FileInfo(assembly).Length);
    }

    [Test]
    public void a_later_build_of_the_assembly_or_another_source_or_properties_is_a_mismatch()
    {
        var root = Project(out var assembly);
        var binding = CheckpointBuildBinding.Expected(root, "App", Properties, Clean);
        Directory.CreateDirectory(binding.OutputPath);
        binding.Write().ShouldBeNull();

        var other = new SourceObservation(new string('b', 40), 0, new string('2', 64), Clean.ObservedAtUtc, "known");
        CheckpointBuildBinding.Expected(root, "App", Properties, other).Check().ShouldBe("mismatch", "another commit");
        CheckpointBuildBinding.Expected(root, "App", [], Clean).Check().ShouldBe("mismatch", "other properties");
        var dirty = Clean with { DirtyFiles = 2 };
        CheckpointBuildBinding.Expected(root, "App", Properties, dirty).Check().ShouldBe("mismatch", "a dirty source");

        File.SetLastWriteTimeUtc(assembly, File.GetLastWriteTimeUtc(assembly).AddSeconds(5));
        binding.Check().ShouldBe("mismatch", "the assembly was written again after the record");
    }

    [Test]
    public void a_record_with_no_built_assembly_never_verifies()
    {
        var root = Project(out var assembly);
        File.Delete(assembly);
        var binding = CheckpointBuildBinding.Expected(root, "App", Properties, Clean);
        Directory.CreateDirectory(binding.OutputPath);
        binding.Write().ShouldBeNull();

        binding.Check().ShouldBe("mismatch");
    }

    [Test]
    public void invalidate_removes_the_record_before_a_build()
    {
        var root = Project(out _);
        var binding = CheckpointBuildBinding.Expected(root, "App", Properties, Clean);
        Directory.CreateDirectory(binding.OutputPath);
        binding.Write().ShouldBeNull();

        binding.Invalidate().ShouldBeNull();
        File.Exists(binding.PathName).ShouldBeFalse();
        binding.Check().ShouldBe("unknown");
        binding.Invalidate().ShouldBeNull("nothing to remove is not a refusal");
    }

    [Test]
    public void build_and_run_arguments_name_no_output_layout()
    {
        var properties = BuildStep.PropertyArguments([new("RunAnalyzers", "false")]);
        properties.ShouldBe(["--property:RunAnalyzers=false"], "no UseAppHost or reference-folder default off Windows");

        var build = BuildStep.BuildArguments("App/App.csproj", properties, 4);
        var run = BuildStep.RunArguments("App/App.csproj", properties, "/*/*/*/*", "results", "run.trx");
        foreach (var argument in build.Concat(run))
        {
            argument.ShouldNotContain("OutputPath");
            argument.ShouldNotContain("ArtifactsPath");
            argument.ShouldNotContain("BaseIntermediateOutputPath");
        }
        build.ShouldContain("-maxcpucount:4");
        run.ShouldContain("--no-build");
    }

    private string Project(out string assembly)
    {
        var root = TempDir();
        var project = Path.Combine(root, "App");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "App.csproj"), "<Project />");
        var bin = Path.Combine(project, "bin", "Debug", "net9.0");
        Directory.CreateDirectory(bin);
        assembly = Path.Combine(bin, "App.dll");
        File.WriteAllText(assembly, "built assembly");
        return root;
    }
}
