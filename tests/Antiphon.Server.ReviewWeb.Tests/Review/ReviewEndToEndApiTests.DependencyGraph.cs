using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #222: a project file bump with a lock file puts the resolved diamond in every pack and in the verifier's inputs.
    /// The lock is in the tree, so the run does not restore and does not touch a feed.
    /// </summary>
    [Test]
    public async Task A_package_bump_puts_the_resolved_diamond_in_every_pack_and_the_verifier()
    {
        const int number = 22210;
        const string project = "src/Api/Api.csproj";
        const string lockPath = "src/Api/packages.lock.json";
        var (baseSha, headSha) = ShasFor(number);
        var capabilities = factory.Host.Capabilities;
        factory.Host.Capabilities = capabilities with { CanReadFiles = true };
        try
        {
            factory.Host.Open(number, "Bump OpenApi", "dana", baseSha, headSha,
                [.. Files, new(project, CodeHostFileStatus.Modified, 1, 1), new(lockPath, CodeHostFileStatus.Modified, 4, 4)], Diff);
            factory.Host.FileContents[(baseSha, lockPath)] = BaseApiLock;
            factory.Host.FileContents[(headSha, lockPath)] = HeadApiLock;
            factory.Decisions.Categorise(externalContract: 0.1);
            Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
            factory.Reviewer.Script(number, 1, "correctness",
                new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "OpenApi majors disagree",
                    "Swashbuckle still needs Microsoft.OpenApi 1.x."));
            using var client = factory.CreateClient();
            var id = await StartAsync(client, "acme/widgets", number);
            var run = await WaitForAsync(client, id, "AwaitingFixes");

            Node(run, 1, "packs").GetProperty("summary").GetString()!.ShouldContain("1 diamond split");
            var packs = await PackContentsAsync(id);
            packs.ShouldNotBeEmpty();
            packs.ShouldAllBe(p => p.Contains("## Dependency graph") && p.Contains("DIAMOND SPLIT")
                && p.Contains("assemblies load at start-up") && p.Contains("Swashbuckle.AspNetCore 9.0.6 [unchanged]"));
            var verify = factory.Completions.Requests.Single(r => r.CorrelationId == $"verify-{Guid.Parse(id):N}-1");
            verify.Inputs.Single(i => i.Name == "dependency-graph").Body.ShouldContain("Microsoft.OpenApi resolved 3.11.0");
            verify.Instructions.ShouldContain("start-up failure even when the diff calls only part of the old package");
        }
        finally
        {
            factory.Host.Capabilities = capabilities;
        }
    }

    private const string BaseApiLock = """
        { "version": 2, "dependencies": { "net10.0": {
            "Microsoft.AspNetCore.OpenApi": { "type": "Direct", "requested": "[10.0.0, )", "resolved": "10.0.0",
              "dependencies": { "Microsoft.OpenApi": "1.6.14" } },
            "Swashbuckle.AspNetCore": { "type": "Direct", "requested": "[9.0.6, )", "resolved": "9.0.6",
              "dependencies": { "Microsoft.OpenApi": "1.6.25" } },
            "Microsoft.OpenApi": { "type": "Transitive", "resolved": "1.6.25" } } } }
        """;

    private const string HeadApiLock = """
        { "version": 2, "dependencies": { "net10.0": {
            "Microsoft.AspNetCore.OpenApi": { "type": "Direct", "requested": "[11.0.1, )", "resolved": "11.0.1",
              "dependencies": { "Microsoft.OpenApi": "[3.11.0, 4.0.0)" } },
            "Swashbuckle.AspNetCore": { "type": "Direct", "requested": "[9.0.6, )", "resolved": "9.0.6",
              "dependencies": { "Microsoft.OpenApi": "1.6.25" } },
            "Microsoft.OpenApi": { "type": "Transitive", "resolved": "3.11.0" } } } }
        """;
}
