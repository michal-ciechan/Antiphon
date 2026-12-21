using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>A service repo that relies on <c>acme/identity</c>'s packages (GitHub #232).</summary>
    private const string PackageConsumerRepo = "acme/identity-consumer";

    private static readonly ReviewPackageSource IdentityPackages = new() { IdPrefix = "Acme.Identity", Repo = "acme/identity", Paths = ["src"] };

    /// <summary>
    /// GitHub #232: the BuildPacks wiring (resolve, offer, section, summary), the reviewer request's checkout list and verify's
    /// package units for a change whose pack references a first-party package.
    /// </summary>
    [Test]
    public async Task C232_a_change_using_a_first_party_package_gets_its_source_in_the_pack_the_reviewer_folder_and_verify()
    {
        const int number = 23210;
        const string tagSha = "c232153c232153c232153c232153c232153c2321";
        var (baseSha, headSha) = ShasFor(number);
        var capabilities = factory.Host.Capabilities;
        factory.Host.Capabilities = capabilities with { CanReadFiles = true };
        try
        {
            var diff = Diff + "\ndiff --git a/src/Program.cs b/src/Program.cs\n--- a/src/Program.cs\n+++ b/src/Program.cs\n@@ -1,2 +1,3 @@\n"
                + " using Acme.Identity.AspNetCore;\n+app.MapGrpcService<StreamService>().RequireAuthorization();\n";
            factory.Host.Open(number, "Stream API for services", "dana", baseSha, headSha,
                [.. Files, new("src/Program.cs", CodeHostFileStatus.Modified, 1, 0)], diff);
            foreach (var sha in new[] { baseSha, headSha })
            {
                factory.Host.FileContents[(sha, "src/Widgets.csproj")] = "<Project Sdk=\"Microsoft.NET.Sdk.Web\"></Project>";
                factory.Host.FileContents[(sha, "src/packages.lock.json")] = """
                    { "version": 1, "dependencies": { "net9.0": {
                        "Acme.Identity.AspNetCore": { "type": "Direct", "requested": "[1.5.3, )", "resolved": "1.5.3", "dependencies": {} } } } }
                    """;
            }

            factory.Host.Tags["acme/identity"] = [new("v1.7.0", "c232170c232170c232170c232170c232170c2321"), new("v1.5.3", tagSha)];
            factory.Host.Releases["acme/identity"] = [new("v1.7.0", "1.7.0", "Let a validly signed token through when userinfo fails.", null)];
            factory.Host.FileContents[(tagSha, "src/UserInfoEvents.cs")] = """
                namespace Acme.Identity.AspNetCore;

                public sealed class UserInfoEvents
                {
                    public async Task OnTokenValidated(TokenValidatedContext context)
                    {
                        var roles = await userInfo.GetRolesAsync(context.SecurityToken);
                        if (roles.Count == 0)
                            context.Fail("no role claims from userinfo");
                    }
                }
                """;
            factory.Decisions.Categorise(externalContract: 0.1);
            Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
            factory.Reviewer.Script(number, 1, "correctness",
                new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Service callers fail in Acme.Identity.AspNetCore's OnTokenValidated",
                    "The package's OnTokenValidated calls userinfo and fails the token when no roles come back."));
            using var client = factory.CreateClient();
            var id = await StartAsync(client, PackageConsumerRepo, number);
            var run = await WaitForAsync(client, id, "AwaitingFixes");

            Node(run, 1, "packs").GetProperty("summary").GetString()!.ShouldContain(
                "Package sources: Acme.Identity.AspNetCore 1.5.3 -> acme/identity v1.5.3");
            var packs = await PackContentsAsync(id);
            packs.ShouldNotBeEmpty();
            packs.ShouldAllBe(p => p.Contains("## First-party package sources") && p.Contains("`.antiphon-packages/Acme.Identity.AspNetCore@1.5.3/`")
                && p.Contains("Let a validly signed token through when userinfo fails."), "the shared diff references the package");
            factory.Reviewer.Requests.Where(r => r.RunId == Guid.Parse(id)).ShouldAllBe(r => r.PackageCheckouts != null && r.PackageCheckouts.Count == 1
                && r.PackageCheckouts[0] == new ReviewPackageCheckout("acme/identity", tagSha, ".antiphon-packages/Acme.Identity.AspNetCore@1.5.3"));
            var verify = factory.Completions.Requests.Single(r => r.CorrelationId == $"verify-{Guid.Parse(id):N}-1");
            verify.Inputs.Single(i => i.Name.StartsWith("package-source.", StringComparison.Ordinal)).Body.ShouldContain("context.Fail(\"no role claims from userinfo\")");
            verify.Inputs.Single(i => i.Name == "package-sources").Body.ShouldContain("acme/identity at tag v1.5.3");
            verify.Instructions.ShouldContain("do not lower facts_ because the package is outside the diff");
        }
        finally
        {
            factory.Host.Capabilities = capabilities;
        }
    }
}
