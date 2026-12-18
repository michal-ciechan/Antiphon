using System.IO.Abstractions;
using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Unit")]
public sealed class RetirementOriginControlTests
{
    private const string Origin = "https://fixture.invalid/retired.git";
    private const string Other = "https://fixture.invalid/Retired.git";
    private static readonly string Main = new string('1', 40) + "\trefs/heads/main\n";
    private static readonly string Second = new string('2', 40) + "\trefs/heads/second\n";
    private static readonly string Separate = new string('3', 40) + "\trefs/heads/separate\n";

    [Test]
    public void Shared_origin_is_queried_once_even_with_another_origin_between_repositories()
    {
        var result = Coordinate([(Origin, Main), (Other, Separate), (Origin, Second)],
            (url, _) => url == Other ? Separate : Main + Second);

        result.Exit.ShouldBe(0, result.Receipt);
        result.Responses.ShouldHaveSingleItem().ShouldContain(" ready ");
        result.Queries.ShouldBe(new[] { Origin, Other });
    }

    [Test]
    public void Next_control_reads_again_and_refuses_a_ref_withdrawn_only_from_the_second_proof()
    {
        var result = Coordinate([(Origin, Main), (Origin, Second)],
            (_, query) => query == 1 ? Main + Second : Main, nextControl: true);

        result.Queries.ShouldBe(new[] { Origin, Origin });
        result.Responses.ShouldHaveSingleItem().ShouldContain(" ready ");
        result.Exit.ShouldBe(2);
        result.Receipt.ShouldContain("failure-reason=withdrawn-ref\n");
        result.Diagnosis.ShouldContain("repo=repos/2 ref=refs/heads/second");
        result.Diagnosis.ShouldEndWith("new=deleted");
    }

    [Test]
    [Arguments("repo", "proof-read")]
    [Arguments("bundle", "bundle-hash")]
    public void Reuse_still_checks_the_second_repository(string damage, string step)
    {
        var result = Coordinate([(Origin, Main), (Origin, Main)], (_, _) => Main, damage: damage);

        result.Exit.ShouldBe(2);
        result.Responses.ShouldBeEmpty();
        result.Queries.ShouldBe(new[] { Origin });
        result.Receipt.ShouldContain("failure-reason=proof\n");
        result.Receipt.ShouldContain("control-step=" + step + "\n");
    }

    [Test]
    [Timeout(10_000)]
    public void Proof_stale_late_live_read_cannot_answer_ready()
    {
        // ControlStep uses a real Stopwatch. Cross the minimum supported control window once,
        // even though the transport returns a valid advertisement.
        var result = Coordinate([(Origin, Main), (Origin, Second)], (_, _) =>
        {
            Thread.Sleep(3050);
            return Main + Second;
        }, window: "3000");

        result.Queries.ShouldBe(new[] { Origin });
        result.Exit.ShouldBe(2);
        result.Responses.ShouldBeEmpty();
        result.Receipt.ShouldContain("failure-reason=control-deadline\n");
        result.Receipt.ShouldContain("control-step=ls-remote\n");
        result.Receipt.ShouldContain("control-limit-ms=3000\n");
    }

    private sealed record Result(int Exit, string Receipt, string Diagnosis, List<string> Queries, string[] Responses);

    // Script only the remote peer, staged proof inputs and live Git transport. The coordinator
    // binds the real proof set digest, checks each file and decides which controls to answer.
    private static Result Coordinate((string Origin, string Expected)[] rows, Func<string, int, string> advertise,
        bool nextControl = false, string? damage = null, string? window = null)
    {
        const string operation = "c100800000000000000000000000000000001";
        const string project = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        var phase = new string('b', 32);
        var inventory = new string('c', 64);
        var nonce = new string('d', 32);
        using var world = new C590BridgeWorld();
        if (window != null) world.Variables["ANTIPHON_RETIRE_CONTROL_WINDOW_MS"] = window;
        var controls = "C1609_CONTROL_REQUEST " + new string('1', 32) + " ready {7} {9}";
        if (nextControl) controls += "\nC1609_CONTROL_REQUEST " + new string('2', 32) + " audit {7} {9}";
        var protocol = new JsonArray(
            new JsonObject { ["out"] = "C1609_PROOF_REQUEST " + new string('a', 32) + " " + phase + " initial none " + inventory },
            new JsonObject { ["read"] = true },
            new JsonObject { ["outFields"] = controls },
            new JsonObject { ["read"] = true });
        if (nextControl) protocol.Add(new JsonObject { ["read"] = true });
        world.Rules([new JsonObject { ["name"] = "ssh", ["protocol"] = protocol }]);
        var queries = new List<string>();
        world.Git = call =>
        {
            var args = call.Arguments.SkipWhile(arg => arg != "ls-remote").ToArray();
            queries.Add(args[1]);
            return new C1609ProcessResult(0, advertise(args[1], queries.Count));
        };

        using var output = new StringWriter();
        using var error = new StringWriter();
        var session = new C590Bridge.Session(world.Checkout, world.Host(output, error), new FileSystem(),
            new C590BridgeSeams { World = world, Processes = world }, false)
        {
            ProofExports = (root, _, _, _, _, _, _, _, _, _, _) =>
            {
                var dir = Directory.CreateDirectory(Path.Combine(root, "proof")).FullName;
                var list = Directory.CreateDirectory(Path.Combine(root, "inventory-" + phase)).FullName;
                var origins = new List<string>();
                for (var i = 0; i < rows.Length; i++)
                {
                    var (url, expected) = rows[i];
                    var repo = "repos/" + (i + 1);
                    var hash = C1609HostProof.Sha256(url);
                    var name = C1609HostProof.Sha256(repo + "\n" + url);
                    origins.Add($"C1008_PRIVATE_ORIGIN repo={repo} origin={url} originHash={hash} proofName={name}");
                    var file = Path.Combine(dir, name);
                    var bundle = "graph for " + repo;
                    File.WriteAllText(file + ".bundle", i == 1 && damage == "bundle" ? "damaged" : bundle);
                    if (i == 1 && damage == "repo") repo = "repos/1";
                    File.WriteAllText(file, $"c1008-host-proof 2\noperation {operation}\norigin {hash}\nrepo {repo}\n" +
                        $"created 1700000000\nnonce {nonce}\ninventory {inventory}\nbundle {C1609HostProof.Sha256(bundle)}\n" +
                        $"advertisement {C1609HostProof.Sha256(expected)}\ncount 1\ncompleted 1700000000\n{expected}");
                }
                File.WriteAllLines(Path.Combine(list, "private-origins.txt"), origins);
                File.WriteAllText(Path.Combine(list, "trusted-origins.json"),
                    new JsonObject { ["schema"] = 1, ["projectId"] = project, ["origins"] = new JsonArray(Origin, Other) }.ToJsonString());
                return ["export C1008_HOST_PROOF='proof'", "export C1008_OPERATION_STARTED='1700000000'",
                    $"export C1609_PROOF_NONCE='{nonce}'", $"export C1609_PROOF_INVENTORY='{inventory}'"];
            },
        };
        var receipt = Path.Combine(world.Root, "remote-output.txt");
        var exit = session.Coordinate("true", world.Root, "run", operation, project, receipt);
        var answers = world.Calls.Single(c => c["end"] != null)["responses"]!.AsArray()
            .Select(r => r!.GetValue<string>()).Where(r => r.StartsWith("C1609_CONTROL_RESPONSE ", StringComparison.Ordinal)).ToArray();
        return new Result(exit, File.ReadAllText(receipt), session.Proof.OriginMovedDiagnosis, queries, answers);
    }
}
