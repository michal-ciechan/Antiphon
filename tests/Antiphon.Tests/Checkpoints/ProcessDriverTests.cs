using Antiphon.Checkpoints;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
public sealed class ProcessDriverTests : CheckpointTestBase
{
    [Test]
    public async Task C2269_task_storage_admission()
    {
        var dir = TempDir();
        var factory = new ScriptedBuildProcessFactory { Run = _ => 0 };
        var env = new Dictionary<string, string>
        {
            [StorageCase.Worktree] = dir, [StorageCase.Hold] = "23", ["TMPDIR"] = dir,
            ["ANTIPHON_TASK_ID"] = Guid.NewGuid().ToString(), ["ANTIPHON_SESSION_ID"] = Guid.NewGuid().ToString(),
            ["ANTIPHON_BUILD_SLOT_MAXCPUCOUNT"] = "3", ["OTHER"] = "preserved",
        };
        var result = await factory.Driver().RunAsync(new DriverRequest("dotnet",
            ["run", "--no-build", "--", "--treenode-filter", "/*/*/SampleTests/*"], dir, Environment: env),
            CancellationToken.None);
        result.ExitCode.ShouldBe(0);
        var child = factory.Runs.Single().StartInfo.Environment;
        child.ContainsKey(StorageCase.Worktree).ShouldBeFalse();
        child.ContainsKey(StorageCase.Hold).ShouldBeFalse();
        foreach (var key in new[] { "ANTIPHON_TASK_ID", "ANTIPHON_SESSION_ID", "ANTIPHON_BUILD_SLOT_MAXCPUCOUNT", "OTHER" })
            child[key].ShouldBe(env[key]);
    }

    [Test]
    public async Task children_send_no_dotnet_telemetry_unless_the_caller_chose()
    {
        var factory = new ScriptedBuildProcessFactory { Run = _ => 0 };
        // This host may carry the opt-outs itself, so the request drops the inherited values first.
        string[] inherited = ["TESTINGPLATFORM_", "DOTNET_CLI_TELEMETRY_"];
        var request = new DriverRequest("dotnet", ["run", "--no-build", "--", "--treenode-filter", "/*/*/SampleTests/*"], TempDir())
        {
            ClearedEnvironmentPrefixes = inherited,
        };
        await factory.Driver().RunAsync(request, CancellationToken.None);
        await factory.Driver().RunAsync(request with
        {
            Environment = new Dictionary<string, string> { ["TESTINGPLATFORM_TELEMETRY_OPTOUT"] = "0" },
        }, CancellationToken.None);

        var quiet = factory.Runs[0].StartInfo.Environment;
        quiet["TESTINGPLATFORM_TELEMETRY_OPTOUT"].ShouldBe("1");
        quiet["DOTNET_CLI_TELEMETRY_OPTOUT"].ShouldBe("1");
        factory.Runs[1].StartInfo.Environment["TESTINGPLATFORM_TELEMETRY_OPTOUT"].ShouldBe("0");
    }

    [Test]
    public void child_process_is_created_without_a_window()
    {
        var info = ProcessDriver.CreateStartInfo("dotnet", Path.GetTempPath());
        info.CreateNoWindow.ShouldBeTrue();
        info.UseShellExecute.ShouldBeFalse();
    }
}
