using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Antiphon.Server.Application.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #75 acceptance: a CODEOWNERS match, no match, no file with a fallback, and nothing configured.</summary>
[Category("Unit")]
public class ReviewCodeOwnersResolveTests
{
    private const string Base = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly IReadOnlyList<Antiphon.Server.Application.Interfaces.CodeHostChangedFile> Changed =
        [new("server/Lease.cs", Antiphon.Server.Application.Interfaces.CodeHostFileStatus.Modified, 3, 1)];

    private static (ScriptedCodeHost Host, CodeHostBinding Binding) Host()
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        return (host, new CodeHostBinding(host, new Antiphon.Server.Application.Interfaces.CodeHostTarget("github",
            Antiphon.Server.Domain.Enums.ReviewHost.GitHub, "acme/widgets", 1)));
    }

    [Test]
    public async Task CODEOWNERS_wins_then_fallbacks_in_order_and_the_source_says_why()
    {
        var settings = new Antiphon.Server.Application.Settings.ReviewOwnerSettings
        {
            Fallbacks = ["catalog", "fixed"],
            Repos = { ["acme/widgets"] = new() { Owners = ["@acme/widgets-team", "dana"] } },
        };

        var (host, binding) = Host();
        host.FileContents[(Base, ".github/CODEOWNERS")] = "/server/ @acme/backend alice\n";
        var matched = await ReviewCodeOwners.ResolveAsync(binding, "acme/widgets", Base, Changed, settings, CancellationToken.None);
        matched.Teams.ShouldBe(["@acme/backend"]);
        matched.Users.ShouldBe(["alice"]);
        matched.Source.ShouldBe("CODEOWNERS (.github/CODEOWNERS)");

        host.FileContents[(Base, ".github/CODEOWNERS")] = "/client/ @acme/web\n";
        host.FileContents[(Base, "catalog-info.yaml")] = "spec:\n  owner: group:default/payments\n";
        var catalog = await ReviewCodeOwners.ResolveAsync(binding, "acme/widgets", Base, Changed, settings, CancellationToken.None);
        catalog.Teams.ShouldBe(["@payments"]);
        catalog.Source.ShouldBe(".github/CODEOWNERS matched none of the changed files; fallback: catalog owner (catalog-info.yaml)");

        var (_, bare) = Host();
        var fixedOwners = await ReviewCodeOwners.ResolveAsync(bare, "acme/widgets", Base, Changed, settings, CancellationToken.None);
        fixedOwners.Teams.ShouldBe(["@acme/widgets-team"], "no file is readable, so the catalog gives nothing");
        fixedOwners.Users.ShouldBe(["dana"]);
        fixedOwners.Source.ShouldBe("no CODEOWNERS; fallback: Review:Owners:Repos:acme/widgets");

        var nothing = await ReviewCodeOwners.ResolveAsync(bare, "acme/widgets", Base, Changed,
            new Antiphon.Server.Application.Settings.ReviewOwnerSettings(), CancellationToken.None);
        nothing.Any.ShouldBeFalse();
        nothing.Source.ShouldBe("no CODEOWNERS and no fallback configured");
    }

    [Test]
    public async Task A_repo_fallback_order_replaces_the_instance_order()
    {
        var settings = new Antiphon.Server.Application.Settings.ReviewOwnerSettings
        {
            Fallbacks = ["fixed", "catalog"],
            Repos = { ["acme/widgets"] = new() { Owners = ["dana"], Fallbacks = ["catalog", "fixed"] } },
        };
        var (host, binding) = Host();
        host.FileContents[(Base, "catalog-info.yaml")] = "spec:\n  owner: group:default/payments\n";

        var resolved = await ReviewCodeOwners.ResolveAsync(binding, "acme/widgets", Base, Changed, settings, CancellationToken.None);
        resolved.Teams.ShouldBe(["@payments"], "the repo's order puts catalog first");
        resolved.Users.ShouldBeEmpty();
        resolved.Source.ShouldBe("no CODEOWNERS; fallback: catalog owner (catalog-info.yaml)",
            "the instance order (fixed first) would have given dana");
    }

    [Test]
    public async Task No_fallback_that_gives_an_owner_says_which_were_tried()
    {
        var settings = new Antiphon.Server.Application.Settings.ReviewOwnerSettings { Fallbacks = ["catalog", "fixed"] };
        var (host, binding) = Host();
        host.FileContents[(Base, "catalog-info.yaml")] = "spec:\n  type: service\n";

        var resolved = await ReviewCodeOwners.ResolveAsync(binding, "acme/widgets", Base, Changed, settings, CancellationToken.None);
        resolved.Any.ShouldBeFalse();
        resolved.Source.ShouldBe("no CODEOWNERS, and no fallback (catalog, fixed) gave an owner");
    }

    [Test]
    [Arguments("CODEOWNERS")]
    [Arguments("docs/CODEOWNERS")]
    public async Task A_root_or_docs_CODEOWNERS_alone_is_read(string location)
    {
        var (host, binding) = Host();
        host.FileContents[(Base, location)] = "/server/ @acme/backend\n";

        var resolved = await ReviewCodeOwners.ResolveAsync(binding, "acme/widgets", Base, Changed,
            new Antiphon.Server.Application.Settings.ReviewOwnerSettings(), CancellationToken.None);
        resolved.Teams.ShouldBe(["@acme/backend"]);
        resolved.Source.ShouldBe($"CODEOWNERS ({location})");
    }

    [Test]
    public async Task The_first_CODEOWNERS_found_decides_even_when_it_matches_nothing()
    {
        var (host, binding) = Host();
        host.FileContents[(Base, ".github/CODEOWNERS")] = "/client/ @acme/web\n";
        host.FileContents[(Base, "CODEOWNERS")] = "/server/ @acme/backend\n";

        var resolved = await ReviewCodeOwners.ResolveAsync(binding, "acme/widgets", Base, Changed,
            new Antiphon.Server.Application.Settings.ReviewOwnerSettings(), CancellationToken.None);
        resolved.Any.ShouldBeFalse("GitHub uses only the first CODEOWNERS it finds, so the root file is not consulted");
        resolved.Source.ShouldBe(".github/CODEOWNERS matched none of the changed files and no fallback configured");
    }

    [Test]
    public async Task A_code_host_failure_while_reading_counts_as_no_file()
    {
        var (host, binding) = Host();
        host.FileContents[(Base, ".github/CODEOWNERS")] = "/server/ @acme/github-file\n";
        host.FileContents[(Base, "CODEOWNERS")] = "/server/ @acme/backend\n";
        host.ReadFailure = path => path == ".github/CODEOWNERS"
            ? new Antiphon.Server.Application.Interfaces.CodeHostException(
                Antiphon.Server.Application.Interfaces.CodeHostFailureKind.Unavailable, "502 from the host", 502)
            : null;

        var resolved = await ReviewCodeOwners.ResolveAsync(binding, "acme/widgets", Base, Changed,
            new Antiphon.Server.Application.Settings.ReviewOwnerSettings(), CancellationToken.None);
        resolved.Teams.ShouldBe(["@acme/backend"]);
        resolved.Source.ShouldBe("CODEOWNERS (CODEOWNERS)");
    }

    [Test]
    public async Task A_renamed_file_is_owned_by_its_new_path_only()
    {
        var (host, binding) = Host();
        host.FileContents[(Base, ".github/CODEOWNERS")] = "/server/ @acme/backend\n/client/ @acme/web\n";
        IReadOnlyList<Antiphon.Server.Application.Interfaces.CodeHostChangedFile> renamed =
            [new("client/Lease.ts", Antiphon.Server.Application.Interfaces.CodeHostFileStatus.Renamed, 0, 0, "server/Lease.cs")];

        var resolved = await ReviewCodeOwners.ResolveAsync(binding, "acme/widgets", Base, renamed,
            new Antiphon.Server.Application.Settings.ReviewOwnerSettings(), CancellationToken.None);
        resolved.Teams.ShouldBe(["@acme/web"]);
    }

    /// <summary>
    /// GitHub #323: with the on-disk store, what a commit holds (its CODEOWNERS, or that it has none) is kept, so a restart reads neither
    /// again; a failed read counts as no file, as before, but is not kept, so the next call reads again.
    /// </summary>
    [Test]
    public async Task C323_CODEOWNERS_at_a_commit_is_kept_in_the_store_across_a_restart_and_a_failed_read_is_not()
    {
        var root = Path.Combine(Path.GetTempPath(), "antiphon-store-tests", Guid.NewGuid().ToString("N"));
        Antiphon.Server.Infrastructure.Store.LocalStore Store() => new(root, new StaticMonitor(new StoreSettings()), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Antiphon.Server.Infrastructure.Store.LocalStore>.Instance);
        try
        {
            var (host, binding) = Host();
            host.MissingFilesReadAsNull = true;
            var reads = new List<string>();
            CodeHostException? failure = null;
            host.ReadFailure = path =>
            {
                lock (reads)
                    reads.Add(path);
                return failure;
            };
            host.FileContents[(Base, ".github/CODEOWNERS")] = "/server/ @acme/backend\n";
            var none = new string('b', 40);
            using (var store = Store())
            {
                (await ReviewCodeOwners.ReadRulesAsync(binding, Base, store, CancellationToken.None)).ShouldNotBeNull()
                    .Location.ShouldBe(".github/CODEOWNERS");
                (await ReviewCodeOwners.ReadRulesAsync(binding, none, store, CancellationToken.None)).ShouldBeNull();
            }

            reads.ShouldBe([".github/CODEOWNERS", ".github/CODEOWNERS", "CODEOWNERS", "docs/CODEOWNERS"]);
            reads.Clear();
            using var restarted = Store();
            (await ReviewCodeOwners.ReadRulesAsync(binding, Base, restarted, CancellationToken.None))!.Resolve(["server/Lease.cs"])
                .Teams.ShouldBe(["@acme/backend"]);
            (await ReviewCodeOwners.ReadRulesAsync(binding, none, restarted, CancellationToken.None))
                .ShouldBeNull("a commit with no CODEOWNERS is not asked again");
            reads.ShouldBeEmpty();

            var other = new string('c', 40);
            failure = new CodeHostException(CodeHostFailureKind.Unavailable, "502 from the host", 502);
            (await ReviewCodeOwners.ReadRulesAsync(binding, other, restarted, CancellationToken.None)).ShouldBeNull();
            failure = null;
            host.FileContents[(other, "CODEOWNERS")] = "* @acme/platform\n";
            (await ReviewCodeOwners.ReadRulesAsync(binding, other, restarted, CancellationToken.None)).ShouldNotBeNull()
                .Location.ShouldBe("CODEOWNERS", "the failure was not kept as no CODEOWNERS");
            restarted.Enumerate(ReviewCodeOwners.StoreNamespace).Select(e => e.Key).ShouldBe(
                [$"github:acme/widgets@{Base}", $"github:acme/widgets@{none}", $"github:acme/widgets@{other}"]);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private sealed class StaticMonitor(StoreSettings value) : IOptionsMonitor<StoreSettings>
    {
        public StoreSettings CurrentValue => value;

        public StoreSettings Get(string? name) => value;

        public IDisposable? OnChange(Action<StoreSettings, string?> listener) => null;
    }
}
