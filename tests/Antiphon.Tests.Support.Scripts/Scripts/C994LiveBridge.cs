using System.Text.Json.Nodes;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;

namespace Antiphon.Tests.Scripts;

/// <summary>The real retire-temp bridge over ssh and scp shims, against the evidence a host run left behind.</summary>
internal static class C994LiveBridge
{
    internal static async Task CheckLiveBridge(C1008HostFixture host, bool copyFailure)
    {
        var hostEvidence = Path.Combine(host.Root, "evidence/retire-temp-containers");
        var receipt = JsonNode.Parse(File.ReadAllText(hostEvidence + "/temp-containers.json"))!;
        var root = host.Root + "/live-bridge";
        Directory.CreateDirectory(root + "/bin");
        var shim = """
            #!/usr/bin/env node
            const fs=require('fs'),path=require('path'),cp=require('child_process');
            const root=process.env.C994_TEST_BRIDGE_ROOT,kind=path.basename(process.argv[1]),args=process.argv.slice(2);
            fs.appendFileSync(root+'/arguments.jsonl',JSON.stringify({kind,args})+'\n');
            if(kind==='ssh'&&args.at(-1).startsWith('export ')) {
              const remote=args.at(-1),match=remote.match(/bash '(\/home\/mc\/antiphon-c590\/retirement-tools\/[0-9a-f]{32}\/c590-remote\.sh)'$/);
              if(!match)throw Error('unexpected host executable');
              const end=match[0];
              const script=remote.slice(0,-end.length)+"printf '%s\\n' \"$C994_VERSION\" \"$C994_OPERATION\" \"$C994_PROJECT\" \"$C994_PROJECT_ID\" \"$C994_DRY_RUN\" \"$C994_RETIRED_AT\"";
              const child=cp.spawnSync('bash',['-c',script],{encoding:'utf8',timeout:5000});
              if(child.status!==0)process.exit(2);
              fs.writeFileSync(root+'/host-values.json',JSON.stringify(child.stdout.trimEnd().split('\n')));
            }
            if(kind==='scp'&&args.includes('-r')) {
              if(process.env.C994_TEST_COPY_FAILURE==='1')process.exit(37);
              fs.cpSync(process.env.C994_TEST_HOST_EVIDENCE,args.at(-1)+'/retire-temp-containers',{recursive:true});
            }
            """;
        foreach (var name in new[] { "ssh", "scp" }) {
            var file = root + "/bin/" + name;
            File.WriteAllText(file, shim);
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        foreach (var offset in new[] { false, true }) {
            var destination = root + (offset ? "/offset" : "/utc");
            Directory.CreateDirectory(destination + "/retire-temp-containers");
            // A failed copy must remain red even when an earlier valid local reply exists.
            if (copyFailure) File.Copy(hostEvidence + "/c590-result.json", destination + "/retire-temp-containers/c590-result.json", true);
            var context = new JsonObject {
                ["version"] = 1, ["operationId"] = receipt["operationId"]!.DeepClone(),
                ["project"] = receipt["project"]!.DeepClone(), ["projectId"] = receipt["projectId"]!.DeepClone(),
                ["dryRun"] = false, ["retiredAt"] = offset ? "2026-10-03T11:30:00+02:00" : "2026-10-03T09:30:00Z"
            };
            var manifest = new JsonObject { ["evidenceRoot"] = destination,
                ["sourceSha"] = receipt["sourceSha"]!.DeepClone(), ["runId"] = receipt["runId"]!.DeepClone(),
                ["tempContainerCleanup"] = context };
            File.WriteAllText(root + "/manifest.json", manifest.ToJsonString());
            // Unit 66: the live bridge (C590Bridge) in process on its production children, with the node shims first on the overlay PATH.
            var environment = new Dictionary<string, string>
            {
                ["PATH"] = root + "/bin" + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"), ["C994_TEST_BRIDGE_ROOT"] = root,
                ["C994_TEST_HOST_EVIDENCE"] = hostEvidence, ["C994_TEST_COPY_FAILURE"] = copyFailure ? "1" : "0",
            };
            using var output = new StringWriter();
            using var error = new StringWriter();
            var files = new System.IO.Abstractions.FileSystem();
            var raw = File.ReadAllText(root + "/manifest.json");
            var exit = Antiphon.Nightly.C590Bridge.LiveCase("retire-temp-containers", Antiphon.Nightly.RollingPs.ParseEnumerated(raw), raw, false, DockerStackDocuments.RepoRoot,
                Antiphon.Nightly.NightlyHost.Production(output, error), files, new Antiphon.Nightly.C590BridgeSeams
                {
                    World = new Antiphon.Nightly.C590BridgeOs(output, error, environment),
                    Processes = new Antiphon.Nightly.C1609BoundedProcesses(files, environment: environment),
                });
            var run = (Exit: exit, Output: output.ToString() + error.ToString());
            await Task.CompletedTask;
            run.Exit.ShouldBe(copyFailure ? 2 : 0, "c994-receipt-copy c994-literal-transport: " + run.Output);
            if (copyFailure) run.Output.ShouldContain("RecycleReceiptUnavailable", customMessage: "c994-receipt-copy");
            var values = JsonNode.Parse(File.ReadAllText(root + "/host-values.json"))!.AsArray().Select(x => x!.GetValue<string>()).ToArray();
            values.ShouldBe(new[] { "1", context["operationId"]!.GetValue<string>(), "antiphon-runner-temp",
                context["projectId"]!.GetValue<string>(), "0", "2026-10-03T09:30:00.0000000+00:00" }, "c994-literal-transport");
            if (!copyFailure) File.ReadAllText(destination + "/retire-temp-containers/temp-containers.json")
                .ShouldBe(File.ReadAllText(hostEvidence + "/temp-containers.json"), "c994-receipt-copy: identical content");
        }
        var calls = File.ReadAllLines(root + "/arguments.jsonl").Select(x => JsonNode.Parse(x)!).ToArray();
        var ssh = calls.Where(x => x["kind"]!.GetValue<string>() == "ssh").ToArray();
        ssh.Length.ShouldBe(6, "c1609-literal-transport: private stage, hash verification and phase per invocation");
        var staged = calls.Where(x => x["kind"]!.GetValue<string>() == "scp" &&
            !x["args"]!.AsArray().Any(a => a!.GetValue<string>() == "-r")).ToArray();
        staged.Length.ShouldBe(8, "c1609-literal-transport: all four tools for both invocations");
        staged.All(x => x["args"]!.AsArray().Last()!.GetValue<string>().Contains("/retirement-tools/", StringComparison.Ordinal))
            .ShouldBeTrue("c1609-literal-transport: no shared script overwrite");
        foreach (var call in ssh) {
            var args = call["args"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray();
            args.Length.ShouldBe(10, "c994-literal-transport: remote command is one literal argument");
            args[^2].ShouldBe("mc@server2");
        }
    }
}
