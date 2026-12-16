using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #222: resolved dependency graphs in the reviewer pack, including a NuGet diamond the resolver stays silent on.</summary>
[Category("Unit")]
public class ReviewDependencyGraphTests
{
    private const string Base = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Head = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Test]
    public async Task A_lock_file_diff_flags_the_diamond_major_jumps_and_the_unbumped_package()
    {
        var restore = new RecordingRestore();
        var report = await Collect(restore, "src/Api/Api.csproj", HeadLock, BaseLock);

        restore.Calls.ShouldBe(0, "a packages.lock.json is the resolved graph; restore must not run");
        report.Section.ShouldContain("## Dependency graph");
        report.Section.ShouldContain("assemblies load at start-up");
        report.Section.ShouldContain("Major-version jumps:");
        report.Section.ShouldContain("Microsoft.AspNetCore.OpenApi 10.0.0 -> 11.0.1");
        report.Section.ShouldContain("Microsoft.OpenApi 1.6.25 -> 3.11.0");
        report.Section.ShouldContain("Microsoft.OpenApi resolved 3.11.0");
        report.Section.ShouldContain("Microsoft.AspNetCore.OpenApi 11.0.1: [3.11.0, 4.0.0)");
        report.Section.ShouldContain("Swashbuckle.AspNetCore 9.0.6: 1.6.25");
        report.Section.ShouldContain("DIAMOND SPLIT: lower bounds need major 1 and major 3.");
        report.Section.ShouldContain("Swashbuckle.AspNetCore 9.0.6 [unchanged]");
        report.Section.ShouldContain("Microsoft.AspNetCore.OpenApi 11.0.1 [bumped]");
        report.Section.ShouldContain("Microsoft.OpenApi 1.6.25");
        report.Notes.ShouldContain("1 project");
        report.Notes.ShouldContain("2 major jumps");
        report.Notes.ShouldContain("1 diamond split");
    }

    [Test]
    public void Assets_flag_a_package_whose_only_lib_does_not_cover_the_target_framework()
    {
        var graphs = ReviewDependencyGraph.ParseAssets(AssetsWithGap, "src/Api/Api.csproj");
        var report = ReviewDependencyGraph.Render([new("src/Api/Api.csproj", "nuget", null, graphs.Single(), null)]);

        report.Section.ShouldContain("DIAMOND SPLIT");
        report.Section.ShouldContain("Antiphon.Review.Fixture.Legacy 1.0.0 does not cover net9.0");
        report.Section.ShouldContain("newest packaged lib is net48");
        report.Notes.ShouldContain("1 target-framework gap");
    }

    [Test]
    public void An_npm_lock_flags_a_shared_dependency_whose_ranges_need_different_majors()
    {
        var head = ReviewDependencyGraph.ParsePackageLock("""
            { "packages": {
                "": { "dependencies": { "left-pad": "^2.0.0", "swash": "1.0.0" } },
                "node_modules/left-pad": { "version": "2.0.0", "dependencies": { "shared": "^2.0.0" } },
                "node_modules/swash": { "version": "1.0.0", "dependencies": { "shared": "^1.2.0" } },
                "node_modules/shared": { "version": "2.1.0" } } }
            """, "package.json");
        var before = ReviewDependencyGraph.ParsePackageLock("""
            { "packages": {
                "": { "dependencies": { "left-pad": "^1.0.0", "swash": "1.0.0" } },
                "node_modules/left-pad": { "version": "1.3.0", "dependencies": { "shared": "^1.0.0" } },
                "node_modules/swash": { "version": "1.0.0", "dependencies": { "shared": "^1.2.0" } },
                "node_modules/shared": { "version": "1.4.0" } } }
            """, "package.json");
        var report = ReviewDependencyGraph.Render([new("package.json", "npm", before, head, null)]);

        report.Section.ShouldContain("left-pad 1.3.0 -> 2.0.0");
        report.Section.ShouldContain("shared resolved 2.1.0");
        report.Section.ShouldContain("DIAMOND SPLIT: lower bounds need major 1 and major 2.");
        report.Section.ShouldContain("swash 1.0.0 [unchanged]");
        report.Section.ShouldContain("left-pad 2.0.0 [bumped]");
    }

    [Test]
    public void A_poetry_lock_flags_the_same_split()
    {
        var graph = ReviewDependencyGraph.ParsePoetryLock("""
            [[package]]
            name = "sample-openapi"
            version = "2.0.0"

            [package.dependencies]
            sample-models = ">=2.0,<3.0"

            [[package]]
            name = "sample-swagger"
            version = "1.0.0"

            [package.dependencies]
            sample-models = ">=1.2"

            [[package]]
            name = "sample-models"
            version = "2.0.0"
            """, "poetry.lock");
        var report = ReviewDependencyGraph.Render([new("poetry.lock", "pip", null, graph, null)]);

        report.Section.ShouldContain("sample-models resolved 2.0.0");
        report.Section.ShouldContain("DIAMOND SPLIT: lower bounds need major 1 and major 2.");
        report.Section.ShouldContain("sample-openapi 2.0.0 [added]");
    }

    [Test]
    public void Go_mod_lists_a_major_jump_and_says_groups_were_not_read()
    {
        var head = ReviewDependencyGraph.ParseGoMod("""
            module example.com/app
            go 1.22
            require (
                example.com/openapi v2.0.0
                example.com/models v1.5.0 // indirect
            )
            """, "go.mod");
        var before = ReviewDependencyGraph.ParseGoMod("""
            module example.com/app
            go 1.22
            require example.com/openapi v1.4.0
            """, "go.mod");
        var report = ReviewDependencyGraph.Render([new("go.mod", "go", before, head, null)]);

        report.Section.ShouldContain("example.com/openapi v1.4.0 -> v2.0.0");
        report.Section.ShouldContain("go mod graph, which this cut does not run");
        report.Section.ShouldContain("example.com/models v1.5.0 added");
        report.Section.ShouldContain("Shared dependencies: none");
    }

    [Test]
    public void Requirements_diff_declared_pins_when_there_is_no_lock()
    {
        var head = ReviewDependencyGraph.ParseRequirements("sample-openapi==2.0.0\nsample-swagger==1.0.0\n", "requirements.txt");
        var before = ReviewDependencyGraph.ParseRequirements("sample-openapi==1.2.0\nsample-swagger==1.0.0\n", "requirements.txt");
        var report = ReviewDependencyGraph.Render([new("requirements.txt", "pip", before, head, null)]);

        report.Section.ShouldContain("sample-openapi 1.2.0 -> 2.0.0 (major)");
        report.Section.ShouldContain("declared pins");
        report.Section.ShouldContain("sample-swagger 1.0.0 [unchanged]");
    }

    [Test]
    public void Package_json_without_a_lock_reports_declared_ranges_as_unresolved()
    {
        var head = ReviewDependencyGraph.ParsePackageJson("""{ "dependencies": { "left-pad": "^2.0.0" } }""", "package.json");
        var before = ReviewDependencyGraph.ParsePackageJson("""{ "dependencies": { "left-pad": "^1.3.0" } }""", "package.json");
        var report = ReviewDependencyGraph.Render([new("package.json", "npm", before, head, null)]);

        report.Section.ShouldContain("left-pad ^1.3.0 -> ^2.0.0 (major)");
        report.Section.ShouldContain("no lock file, so nothing was resolved");
    }

    [Test]
    public async Task A_project_without_a_lock_restores_both_sides_and_keeps_the_assets_graph()
    {
        var restore = new RecordingRestore { Assets = AssetsWithGap };
        var host = ReadingHost();
        host.FileContents[(Base, "src/Api/Api.csproj")] = "<Project><PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup></Project>";
        host.FileContents[(Head, "src/Api/Api.csproj")] = host.FileContents[(Base, "src/Api/Api.csproj")];
        var report = await ReviewDependencyGraph.CollectAsync(host, Target, new CodeHostRange(Base, Head),
            [new("src/Api/Api.csproj", CodeHostFileStatus.Modified, 1, 1)], restore, CancellationToken.None);

        restore.Calls.ShouldBe(2, "base and head are restored when the repository has no lock file");
        restore.SawRemoteAllowed.ShouldBeTrue();
        restore.SawPackageSource.ShouldBeNull();
        report.Section.ShouldContain("project.assets.json (sandboxed restore)");
        report.Section.ShouldContain("DIAMOND SPLIT");
        report.Section.ShouldContain("does not cover net9.0");
    }

    [Test]
    public async Task A_host_with_no_sdk_is_named_once_and_spends_no_restore()
    {
        // GitHub #246: in the runtime-only image every project read "restore failed: dotnet restore exited 145: ... No .NET SDKs were
        // found" (ten lines each) and the rest "restore cap of 4 reached". The first unavailable answer now stops the restores.
        var restore = new RecordingRestore { Unavailable = NuGetSandboxRestore.NoSdk("dotnet") };
        var host = ReadingHost();
        string[] projects = ["src/Api/Api.csproj", "src/Jobs/Jobs.csproj", "src/Web/Web.csproj"];
        foreach (var project in projects)
            foreach (var sha in new[] { Base, Head })
                host.FileContents[(sha, project)] =
                    "<Project><ItemGroup><PackageReference Include=\"Serilog\" Version=\"4.0.0\" /></ItemGroup></Project>";

        var report = await ReviewDependencyGraph.CollectAsync(host, Target, new CodeHostRange(Base, Head),
            [.. projects.Select(p => new CodeHostChangedFile(p, CodeHostFileStatus.Modified, 1, 1))], restore, CancellationToken.None);

        restore.Calls.ShouldBe(1, "no restore is asked for after the host says it has no SDK");
        report.Section.Split("Restore unavailable: no .NET SDK on this host").Length.ShouldBe(2, "said once, at the top");
        report.Section.ShouldNotContain("restore failed");
        report.Section.ShouldNotContain("restore cap");
        report.Section.Split("project file (declared versions; resolved graph unavailable)").Length.ShouldBe(projects.Length + 1);
        report.Section.ShouldContain("- Serilog 4.0.0 [unchanged]");
        report.Notes.ShouldEndWith(", restore unavailable (no .NET SDK on this host)");
        report.Notes.ShouldNotContain("not fully resolved");
    }

    [Test]
    public void A_restore_that_finds_no_sdk_or_none_matching_global_json_is_unavailable_and_others_are_ordinary_failures()
    {
        const string noSdk = "The command could not be loaded, possibly because:\n  * You intended to execute a .NET application:\n"
            + "      The application 'restore' does not exist.\n  * You intended to execute a .NET SDK command:\n      No .NET SDKs were found.";
        NuGetSandboxRestore.Unrunnable(noSdk, "dotnet").ShouldBe((NuGetSandboxRestore.NoSdk("dotnet"), true));

        const string pinned = "A compatible .NET SDK was not found.\n\nRequested SDK version: 10.0.100\nglobal.json file: /tmp/x/global.json";
        NuGetSandboxRestore.Unrunnable(pinned, "dotnet")
            .ShouldBe(("no .NET SDK on this host matches the repository's global.json (it asks for 10.0.100)", false), "this repository only");

        NuGetSandboxRestore.Unrunnable("error NU1101: Unable to find package Acme.Missing.", "dotnet").ShouldBeNull();
        NuGetSandboxRestore.NoSdk("/opt/sdk/dotnet").ShouldStartWith("no .NET SDK under /opt/sdk/dotnet (set Review:DependencyGraph:DotnetPath");
    }

    [Test]
    public async Task A_dotnet_path_with_no_host_answers_unavailable_without_restoring()
    {
        var missing = Path.Combine(Path.GetTempPath(), "antiphon-no-sdk-" + Guid.NewGuid().ToString("N"), "dotnet");
        var restore = new NuGetSandboxRestore { DotnetPath = missing };

        var result = await restore.RestoreAsync(new DependencyRestoreRequest(
            "src/Api/Api.csproj", "<Project />", new Dictionary<string, string>(), "C:\\feed", false, null), CancellationToken.None);

        result.Unavailable.ShouldBeTrue();
        result.AssetsJson.ShouldBeNull();
        result.Failure.ShouldBe(NuGetSandboxRestore.NoSdk(missing));
        NuGetSandboxRestore.For(missing).ShouldBeSameAs(NuGetSandboxRestore.For(" " + missing + " "), "one probe per host");
        NuGetSandboxRestore.For(null).ShouldBeSameAs(NuGetSandboxRestore.Shared);
    }

    [Test]
    public async Task A_readme_change_adds_nothing()
    {
        var restore = new RecordingRestore();
        var report = await ReviewDependencyGraph.CollectAsync(ReadingHost(), Target, new CodeHostRange(Base, Head),
            [new("README.md", CodeHostFileStatus.Modified, 1, 1)], restore, CancellationToken.None);

        report.ShouldBe(DependencyGraphReport.Empty);
        restore.Calls.ShouldBe(0);
    }

    [Test]
    public async Task A_host_that_cannot_read_files_adds_nothing()
    {
        var host = new ScriptedCodeHost();
        var report = await ReviewDependencyGraph.CollectAsync(host, Target, new CodeHostRange(Base, Head),
            [new("src/Api/Api.csproj", CodeHostFileStatus.Modified, 1, 1)], new RecordingRestore(), CancellationToken.None);

        report.ShouldBe(DependencyGraphReport.Empty);
    }

    [Test]
    public void NuGet_config_sources_follow_clear_and_the_sandbox_config_lists_only_what_it_was_given()
    {
        var sources = ReviewDependencyGraph.NuGetSources("""
            <configuration><packageSources>
              <add key="old" value="https://example.test/v3/index.json" />
              <clear />
              <add key="local" value="C:\feed" />
            </packageSources></configuration>
            """);
        sources.ShouldBe(["C:\\feed"]);
        var config = NuGetSandboxRestore.Config(sources, "C:\\packages");
        config.ShouldContain("<clear />");
        config.ShouldContain("C:\\feed");
        config.ShouldNotContain("http");
    }

    [Test]
    public async Task Restore_refuses_a_remote_feed_when_remote_feeds_are_off_and_does_not_start_dotnet()
    {
        var result = await new NuGetSandboxRestore().RestoreAsync(new DependencyRestoreRequest(
            "src/Api/Api.csproj", "<Project />", new Dictionary<string, string>(), null, false,
            """<configuration><packageSources><add key="nuget" value="https://api.nuget.org/v3/index.json" /></packageSources></configuration>"""),
            CancellationToken.None);

        result.AssetsJson.ShouldBeNull();
        result.Failure.ShouldNotBeNull().ShouldContain("no local package source");
    }

    private static async Task<DependencyGraphReport> Collect(RecordingRestore restore, string project, string headLock, string baseLock)
    {
        var host = ReadingHost();
        host.FileContents[(Base, "src/Api/packages.lock.json")] = baseLock;
        host.FileContents[(Head, "src/Api/packages.lock.json")] = headLock;
        return await ReviewDependencyGraph.CollectAsync(host, Target, new CodeHostRange(Base, Head),
            [new(project, CodeHostFileStatus.Modified, 1, 1), new("src/Api/packages.lock.json", CodeHostFileStatus.Modified, 4, 4)],
            restore, CancellationToken.None);
    }

    private static ScriptedCodeHost ReadingHost()
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        return host;
    }

    private static readonly CodeHostTarget Target = new("github", ReviewHost.GitHub, "acme/widgets", 222);

    private const string BaseLock = """
        { "version": 2, "dependencies": { "net10.0": {
            "Microsoft.AspNetCore.OpenApi": { "type": "Direct", "requested": "[10.0.0, )", "resolved": "10.0.0",
              "dependencies": { "Microsoft.OpenApi": "1.6.14" } },
            "Swashbuckle.AspNetCore": { "type": "Direct", "requested": "[9.0.6, )", "resolved": "9.0.6",
              "dependencies": { "Microsoft.OpenApi": "1.6.25" } },
            "Microsoft.OpenApi": { "type": "Transitive", "resolved": "1.6.25" } } } }
        """;

    private const string HeadLock = """
        { "version": 2, "dependencies": { "net10.0": {
            "Microsoft.AspNetCore.OpenApi": { "type": "Direct", "requested": "[11.0.1, )", "resolved": "11.0.1",
              "dependencies": { "Microsoft.OpenApi": "[3.11.0, 4.0.0)" } },
            "Swashbuckle.AspNetCore": { "type": "Direct", "requested": "[9.0.6, )", "resolved": "9.0.6",
              "dependencies": { "Microsoft.OpenApi": "1.6.25" } },
            "Microsoft.OpenApi": { "type": "Transitive", "resolved": "3.11.0" } } } }
        """;

    private const string AssetsWithGap = """
        {
          "targets": { ".NETCoreApp,Version=v9.0": {
            "Antiphon.Review.Fixture.OpenApi/2.0.0": {
              "type": "package",
              "dependencies": { "Antiphon.Review.Fixture.Models": "[2.0.0, 3.0.0)" },
              "compile": { "lib/net9.0/Antiphon.Review.Fixture.OpenApi.dll": {} }
            },
            "Antiphon.Review.Fixture.Swagger/1.0.0": {
              "type": "package",
              "dependencies": { "Antiphon.Review.Fixture.Models": "1.2.0" },
              "compile": { "lib/net9.0/Antiphon.Review.Fixture.Swagger.dll": {} }
            },
            "Antiphon.Review.Fixture.Models/2.0.0": {
              "type": "package",
              "compile": { "lib/net9.0/Antiphon.Review.Fixture.Models.dll": {} }
            },
            "Antiphon.Review.Fixture.Legacy/1.0.0": {
              "type": "package",
              "compile": { "lib/net48/_._": {} }
            }
          } },
          "libraries": {
            "Antiphon.Review.Fixture.Legacy/1.0.0": { "type": "package", "files": [ "lib/net48/Antiphon.Review.Fixture.Legacy.dll" ] },
            "Antiphon.Review.Fixture.OpenApi/2.0.0": { "type": "package", "files": [ "lib/net9.0/Antiphon.Review.Fixture.OpenApi.dll" ] }
          },
          "project": { "frameworks": { "net9.0": { "dependencies": {
            "Antiphon.Review.Fixture.OpenApi": { "version": "[2.0.0, )" },
            "Antiphon.Review.Fixture.Swagger": { "version": "[1.0.0, )" },
            "Antiphon.Review.Fixture.Legacy": { "version": "[1.0.0, )" }
          } } } }
        }
        """;

    private sealed class RecordingRestore : IDependencyGraphRestore
    {
        public int Calls;
        public bool SawRemoteAllowed;
        public string? SawPackageSource;
        public string? Assets { get; set; }
        public string? Unavailable { get; set; }

        public Task<DependencyRestoreResult> RestoreAsync(DependencyRestoreRequest request, CancellationToken ct)
        {
            Calls++;
            SawRemoteAllowed = request.AllowRemoteFeeds;
            SawPackageSource = request.PackageSource;
            if (Unavailable is not null)
                return Task.FromResult(new DependencyRestoreResult(null, Unavailable) { Unavailable = true });
            return Task.FromResult(new DependencyRestoreResult(Assets, Assets is null ? "no assets" : null));
        }
    }
}
