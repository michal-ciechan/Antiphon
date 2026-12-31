using System.Text.Json.Nodes;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// The receipt refusals of CheckpointReceiptSafetyTests from the tool as a process: its exit code and output reach the
/// caller within four seconds, and it writes nothing. One process per verb; every other shape is decided in process there.
/// </summary>
[Category("Unit")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointReceiptProcessContractTests : CheckpointTestBase
{
    [Test]
    [Arguments("report", 2, "refused: state-receipt-unreadable: ")]
    [Arguments("status", 2, "refused: state-receipt-unreadable: ")]
    [Arguments("stop", 2, "refused: state-receipt-unreadable: ")]
    [Arguments("clean", 2, "refused: state-receipt-unreadable")]
    [Arguments("wait", 6, "executor died without phase=done")]
    [Arguments("validate", 0, "CHECKPOINT SOURCE VALID")]
    public async Task a_state_without_rows_ends_each_verb_with_its_documented_exit(string verb, int exit, string reason)
    {
        var (root, run) = CheckpointReceiptCase.Create(TempDir());
        Edit(Path.Combine(run, "state.json"), json => json.AsObject().Remove("rows"));
        var before = Files(run);

        var result = await CheckpointReceiptCase.Child(root, run, verb);

        result.Exit.ShouldBe(exit, result.Output);
        result.Output.ShouldContain(reason.EndsWith(": ", StringComparison.Ordinal) ? reason + run : reason);
        if (verb == "clean") result.Output.ShouldContain("receipt-");
        ShouldHoldTheSameBytes(before);
    }

    [Test]
    public async Task validate_refuses_a_blank_row_identity()
    {
        var (root, run) = CheckpointReceiptCase.Create(TempDir());
        Edit(Path.Combine(run, "report.json"), json => json["rows"]![0]!["id"] = "");
        var before = Files(run);

        var result = await CheckpointReceiptCase.Child(root, run, "validate");

        result.Exit.ShouldBe(2, result.Output);
        result.Output.ShouldContain("CHECKPOINT SOURCE INVALID reason=");
        ShouldHoldTheSameBytes(before);
        Files(run).Keys.Order().ShouldBe(before.Keys.Order());
    }

    [Test]
    [Arguments("symlink")]
    [Arguments("directory")]
    public async Task a_state_that_is_no_regular_file_is_refused(string kind)
    {
        var (controlRoot, controlRun) = CheckpointReceiptCase.Create(TempDir());
        var control = await CheckpointReceiptCase.Child(controlRoot, controlRun, "report-json");
        control.Exit.ShouldBe(0, "healthy control: " + control.Output);
        foreach (var verb in new[] { "report", "report-json", "stop" })
        {
            var (root, run) = CheckpointReceiptCase.Create(TempDir());
            var path = Path.Combine(run, "state.json");
            var original = File.ReadAllBytes(path);
            File.Delete(path);
            if (kind == "directory") Directory.CreateDirectory(path);
            else
            {
                File.WriteAllBytes(path + ".target", original);
                File.CreateSymbolicLink(path, path + ".target");
            }
            try
            {
                var result = await CheckpointReceiptCase.Child(root, run, verb);
                result.Exit.ShouldBe(2, verb + ": " + result.Output);
                result.Output.ShouldContain("refused:", Case.Sensitive, verb);
                if (kind == "symlink") File.ReadAllBytes(path + ".target").ShouldBe(original);
            }
            finally
            {
                if (kind == "directory") Directory.Delete(path);
                else File.Delete(path);
            }
        }
    }

    private static void Edit(string path, Action<JsonNode> change)
    {
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        change(json);
        File.WriteAllText(path, json.ToJsonString());
    }

    private static Dictionary<string, byte[]> Files(string run) => Directory.GetFiles(run).ToDictionary(file => file, File.ReadAllBytes);

    private static void ShouldHoldTheSameBytes(Dictionary<string, byte[]> before)
    {
        foreach (var (file, bytes) in before) File.ReadAllBytes(file).ShouldBe(bytes, file);
    }
}
