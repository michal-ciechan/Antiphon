using Antiphon.Checkpoints;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
public sealed class ProcessDriverTests : CheckpointTestBase
{
    [Test, NotInParallel]
    public async Task C0825_checkpoint_children_strip_inherited_runner_configuration()
    {
        string[] keys =
        [
            "ASPNETCORE_URLS", "DOTNET_URLS", "ASPNETCORE_HTTP_PORTS", "DOTNET_HTTPS_PORTS",
            "sessionrunner__Herdr__Enabled", "PhoneHome__ServerOrigin", "PhoneHome__SecretPath",
            "ConnectionStrings__DefaultConnection", "CUSTOMCONNSTR_Messaging", "Messaging__BootstrapServers",
            "ANTIPHON_API", "ANTIPHON_TASK_TOKEN", "ANTIPHON_TASK_ID", "ANTIPHON_SESSION_ID", "CLAUDE_CODE_OAUTH_TOKEN",
            StorageCase.Worktree, StorageCase.Hold, "ANTIPHON_CHECKPOINT_NONCE",
        ];
        var saved = keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var key in keys)
                Environment.SetEnvironmentVariable(key, "inherited-test-sentinel");
            var factory = new ScriptedBuildProcessFactory { Build = _ => 0, Run = _ => 0 };
            var driver = factory.Driver();
            var root = TempDir();
            var path = Environment.GetEnvironmentVariable("PATH");
            path.ShouldNotBeNullOrEmpty();
            await driver.RunAsync(new DriverRequest("dotnet", ["build", "sample"], root), CancellationToken.None);
            await driver.RunAsync(new DriverRequest("dotnet",
                ["run", "--no-build", "--", "--treenode-filter", "/*/*/SampleTests/*"], root,
                Environment: new Dictionary<string, string>
                {
                    ["ASPNETCORE_URLS"] = "http://127.0.0.1:0",
                    ["ANTIPHON_CHECKPOINT_NONCE"] = "row-supplied-nonce",
                }),
                CancellationToken.None);

            var build = factory.Builds.Single().StartInfo.Environment;
            var run = factory.Runs.Single().StartInfo.Environment;
            keys.Where(build.ContainsKey).ShouldBeEmpty("the build sees no inherited production keys");
            keys.Except(["ASPNETCORE_URLS", "ANTIPHON_CHECKPOINT_NONCE"]).Where(run.ContainsKey).ShouldBeEmpty("the test host sees no inherited production keys");
            run["ASPNETCORE_URLS"].ShouldBe("http://127.0.0.1:0");
            run["ANTIPHON_CHECKPOINT_NONCE"].ShouldBe("row-supplied-nonce");
            build["PATH"].ShouldBe(path);
            run["PATH"].ShouldBe(path);
            foreach (var key in keys)
                Environment.GetEnvironmentVariable(key).ShouldBe("inherited-test-sentinel");
        }
        finally
        {
            foreach (var (key, value) in saved)
                Environment.SetEnvironmentVariable(key, value);
        }
    }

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
        child.ContainsKey("ANTIPHON_TASK_ID").ShouldBeFalse();
        child.ContainsKey("ANTIPHON_SESSION_ID").ShouldBeFalse();
        foreach (var key in new[] { "ANTIPHON_BUILD_SLOT_MAXCPUCOUNT", "OTHER" })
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
