using System.Net;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>A deployment repo whose image tag points to <c>acme/orders</c> at <c>release/{version}</c> (GitHub #95).</summary>
    private const string ShippedDeploymentsRepo = "acme/deployments-shipped";

    private static readonly ReviewShippedSource OrdersSource = new()
    {
        Files = ["tenants/**/values.yaml"],
        Keys = ["**.image.tag"],
        SourceRepo = "acme/orders",
        RefTemplate = "release/{version}",
    };

    private const string OrdersDiff = "diff --git a/src/Orders/Publisher.cs b/src/Orders/Publisher.cs\n--- a/src/Orders/Publisher.cs\n"
        + "+++ b/src/Orders/Publisher.cs\n@@ -1 +1 @@\n-publish();\n+publishOutbox();\n";

    private async Task<(string Id, System.Text.Json.JsonElement Run)> ReviewShippedBumpAsync(int number)
    {
        var (baseSha, headSha) = ShasFor(number);
        factory.Host.Open(number, "Ship orders 1.2.150", "dana", baseSha, headSha,
            [new(ValuesPath, CodeHostFileStatus.Modified, 1, 1)], BumpDiff(ValuesPath, "1.2.100", "1.2.150"));
        factory.Host.FileContents[(baseSha, ValuesPath)] = "image:\n  tag: 1.2.100\n";
        factory.Host.FileContents[(headSha, ValuesPath)] = "image:\n  tag: 1.2.150\n";
        factory.Host.SourceComparisons[("acme/orders", "release/1.2.100", "release/1.2.150")] = new("release/1.2.100", "release/1.2.150", "", 3, 0,
        [
            new("src/Orders/Publisher.cs", CodeHostFileStatus.Modified, 1, 1),
            new("src/Orders/Migrations/20261101_AddOutbox.cs", CodeHostFileStatus.Added, 80, 0),
        ]);
        factory.Host.SourceDiffs[("acme/orders", "release/1.2.100", "release/1.2.150")] = OrdersDiff;
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();
        var id = await StartAsync(client, ShippedDeploymentsRepo, number);
        return (id, await WaitForGateAsync(client, id, "MergeGate"));
    }

    private async Task<List<string>> PackContentsAsync(string id)
    {
        await using var reader = factory.Services.CreateAsyncScope();
        var db = reader.ServiceProvider.GetRequiredService<AppDbContext>();
        var runId = Guid.Parse(id);
        return await db.ReviewContextPacks.AsNoTracking().Where(p => p.RunId == runId).Select(p => p.Content).ToListAsync();
    }

    [Test]
    public async Task A_bump_puts_the_source_range_it_ships_in_every_pack_and_the_packs_summary()
    {
        // GitHub #95: the BuildPacks wiring (ReviewSelectionSteps.BuildPacksAsync's ShippedRangesAsync + Section, and its summary notes).
        var capabilities = factory.Host.Capabilities;
        factory.Host.Capabilities = capabilities with { CanReadFiles = true };
        try
        {
            var (id, run) = await ReviewShippedBumpAsync(122);

            Node(run, 1, "packs").GetProperty("summary").GetString()!.ShouldContain(
                "reviewed bump 1.2.100 -> 1.2.150 = acme/orders release/1.2.100..release/1.2.150 (3 commits, 2 files)");
            var packs = await PackContentsAsync(id);
            packs.ShouldNotBeEmpty();
            packs.ShouldAllBe(p => p.Contains("## Shipped changes") && p.Contains("+publishOutbox();")
                && p.Contains("Migrations and schema files: src/Orders/Migrations/20261101_AddOutbox.cs"));
            factory.Host.SourceReads.Where(r => r.Repo == "acme/orders" && r.To == "release/1.2.150").Select(r => r.Kind).ShouldContain("diff");
        }
        finally
        {
            factory.Host.Capabilities = capabilities;
        }
    }

    [Test]
    public async Task A_code_host_that_reads_no_files_gives_no_shipped_section()
    {
        factory.Host.Capabilities.CanReadFiles.ShouldBeFalse("the scripted host's default");

        var (id, run) = await ReviewShippedBumpAsync(123);

        Node(run, 1, "packs").GetProperty("summary").GetString()!.ShouldNotContain("bump");
        var packs = await PackContentsAsync(id);
        packs.ShouldNotBeEmpty();
        packs.ShouldAllBe(p => !p.Contains("## Shipped changes"));
    }
}
