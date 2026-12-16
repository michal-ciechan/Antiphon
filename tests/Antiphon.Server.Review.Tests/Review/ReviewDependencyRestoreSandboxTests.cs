using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #251: the dependency graph's sandboxed restore on a review-only deployment (read-only root filesystem, no route to
/// nuget.org). The restore keeps every file the CLI writes inside its own directory, takes its feeds from
/// <c>Review:DependencyGraph:FallbackSources</c> and <c>NuGetOrgMirror</c>, and states a CLI that dies at start once, as
/// unavailable, instead of a stack trace per project. None of these tests contacts a feed.
/// </summary>
[Category("Unit")]
public class ReviewDependencyRestoreSandboxTests
{
    private const string Internal = "https://feed.internal.test/v3/index.json";
    private const string Mirror = "https://mirror.internal.test/nuget/v3/index.json";

    [Test]
    public void The_restore_writes_its_home_caches_and_scratch_inside_its_sandbox()
    {
        var root = Path.Combine(Path.GetTempPath(), "antiphon-depgraph-test");
        var packages = Path.Combine(root, "packages");
        var environment = new Dictionary<string, string?> { ["HOME"] = "/home/app", ["XDG_DATA_HOME"] = "/home/app/.local/share" };

        NuGetSandboxRestore.SandboxEnvironment(environment, root, packages);

        foreach (var key in new[]
                 {
                     "HOME", "DOTNET_CLI_HOME", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "NUGET_PACKAGES", "NUGET_HTTP_CACHE_PATH",
                     "NUGET_PLUGINS_CACHE_PATH", "NUGET_SCRATCH",
                 })
        {
            environment[key].ShouldNotBeNull(key).ShouldStartWith(root, Case.Insensitive, key);
        }

        environment["HOME"].ShouldBe(environment["DOTNET_CLI_HOME"], "the CLI's first-run and shared-memory files go under HOME/.dotnet");
        environment["NUGET_PACKAGES"].ShouldBe(packages);
        environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"].ShouldBe("1");
        environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"].ShouldBe("false");
    }

    [Test]
    public void Fallback_sources_replace_nuget_org_only_when_the_repository_names_no_feed()
    {
        Sources(new NuGetSandboxRestore(), config: null).ShouldBe([NuGetSandboxRestore.DefaultFeed], "nothing configured: nuget.org, as before");

        var fallback = new NuGetSandboxRestore { FallbackSources = [Internal, @"C:\feeds\local"] };
        Sources(fallback, config: null).ShouldBe([Internal, @"C:\feeds\local"]);
        Sources(fallback, Config("https://feed.repo.test/v3/index.json")).ShouldBe(["https://feed.repo.test/v3/index.json"],
            "the repository's own nuget.config wins");
        Sources(fallback, config: null, remote: false).ShouldBe([@"C:\feeds\local"], "remote feeds off keeps the local fallback only");
    }

    [Test]
    public void A_nuget_org_mirror_stands_in_for_nuget_org_everywhere()
    {
        var mirrored = new NuGetSandboxRestore { NuGetOrgMirror = Mirror };
        Sources(mirrored, config: null).ShouldBe([Mirror], "the default feed");
        Sources(mirrored, Config("https://api.nuget.org/v3/index.json", Internal)).ShouldBe([Mirror, Internal],
            "a repository that names nuget.org");
        Sources(mirrored, Config("https://www.nuget.org/api/v2/")).ShouldBe([Mirror], "the v2 endpoint too");

        var both = new NuGetSandboxRestore { FallbackSources = [Internal], NuGetOrgMirror = Mirror };
        Sources(both, config: null).ShouldBe([Internal], "the fallback replaces the default before the mirror applies");
        NuGetSandboxRestore.IsNuGetOrg("https://nuget.org.evil.test/v3/index.json").ShouldBeFalse();
    }

    [Test]
    public void Settings_with_feeds_get_their_own_shared_restore_and_none_keep_the_shared_one()
    {
        NuGetSandboxRestore.From(new ReviewDependencyGraphSettings()).ShouldBeSameAs(NuGetSandboxRestore.Shared);
        var settings = new ReviewDependencyGraphSettings { FallbackSources = [Internal], NuGetOrgMirror = Mirror };
        var restore = NuGetSandboxRestore.From(settings);
        restore.ShouldBeSameAs(NuGetSandboxRestore.From(new ReviewDependencyGraphSettings { FallbackSources = [" " + Internal + " "], NuGetOrgMirror = Mirror }));
        restore.FallbackSources.ShouldBe([Internal]);
        restore.NuGetOrgMirror.ShouldBe(Mirror);
        restore.DotnetPath.ShouldBeNull();
    }

    [Test]
    public void A_dotnet_cli_that_dies_before_restoring_is_unavailable_for_the_host_and_named_by_its_exception()
    {
        // The output a review-only pod produced with a read-only HOME (GitHub #251).
        const string readOnlyHome = """
            System.IO.IOException: Read-only file system : '/home/app/.dotnet'
               at System.IO.FileSystem.CreateDirectory(String fullPath, UnixFileMode unixCreateMode)
               at System.IO.Directory.CreateDirectory(String path)
               at Microsoft.DotNet.Configurer.DotnetFirstTimeUseConfigurer.Configure()
               at Microsoft.DotNet.Cli.FirstRunExperience.Setup(ParseResult parseResult)
            """;
        NuGetSandboxRestore.Unrunnable(readOnlyHome, "dotnet")
            .ShouldBe(("dotnet restore could not start: System.IO.IOException: Read-only file system : '/home/app/.dotnet'", true));
        NuGetSandboxRestore.Unrunnable("Unhandled exception. System.InvalidOperationException: boom\n   at Microsoft.DotNet.Cli.Program.Main()", "dotnet")
            .ShouldBe(("dotnet restore could not start: System.InvalidOperationException: boom", true));

        const string restored = """
              Determining projects to restore...
            /src/Api/Api.csproj : error NU1301: Unable to load the service index for source https://api.nuget.org/v3/index.json.
            """;
        NuGetSandboxRestore.Unrunnable(restored, "dotnet").ShouldBeNull("a restore that reached its feeds is an ordinary failure");
        NuGetSandboxRestore.Unrunnable("error MSB4236: The SDK 'Microsoft.NET.Sdk' specified could not be found.", "dotnet").ShouldBeNull();
    }

    [Test]
    public void A_timed_out_restore_names_the_feeds_it_tried_and_the_settings_that_choose_them()
    {
        var text = NuGetSandboxRestore.TimedOut(TimeSpan.FromSeconds(45), [NuGetSandboxRestore.DefaultFeed]);

        text.ShouldStartWith("dotnet restore timed out after 45s using https://api.nuget.org/v3/index.json;");
        text.ShouldContain("Review:DependencyGraph:FallbackSources and NuGetOrgMirror");
        NuGetSandboxRestore.TimedOut(TimeSpan.FromSeconds(45), ["a", "b", "c", "d", "e"]).ShouldContain("using a, b, c and 2 more;");
    }

    [Test]
    public void Feed_settings_that_cannot_work_refuse_to_start_naming_their_keys()
    {
        var validator = new ReviewDependencyGraphSettingsValidator();
        validator.Validate(null, new ReviewSettings()).Succeeded.ShouldBeTrue("the defaults");
        var fine = new ReviewSettings();
        fine.DependencyGraph.FallbackSources = [Internal, Path.GetTempPath()];
        fine.DependencyGraph.NuGetOrgMirror = Mirror;
        validator.Validate(null, fine).Succeeded.ShouldBeTrue();

        var bad = new ReviewSettings();
        bad.DependencyGraph.FallbackSources = [Internal, " ", "feeds/local"];
        bad.DependencyGraph.NuGetOrgMirror = "ftp://mirror.internal.test/";
        var result = validator.Validate(null, bad);
        result.Failed.ShouldBeTrue();
        result.Failures.ShouldNotBeNull().ShouldBe([
            "Review:DependencyGraph:FallbackSources:1 is empty; give an http(s) feed URL or an absolute folder, or remove it.",
            "Review:DependencyGraph:FallbackSources:2 is 'feeds/local'; it must be an http(s) feed URL or an absolute folder.",
            "Review:DependencyGraph:NuGetOrgMirror is 'ftp://mirror.internal.test/'; it must be an http(s) feed URL or an absolute folder.",
        ]);
    }

    private static IReadOnlyList<string> Sources(NuGetSandboxRestore restore, string? config, bool remote = true)
    {
        var (sources, problem) = restore.Sources(new DependencyRestoreRequest(
            "src/Api/Api.csproj", "<Project />", new Dictionary<string, string>(), null, remote, config));
        problem.ShouldBeNull();
        return sources;
    }

    private static string Config(params string[] feeds) =>
        "<configuration><packageSources>"
        + string.Concat(feeds.Select((feed, i) => $"<add key=\"f{i}\" value=\"{feed}\" />"))
        + "</packageSources></configuration>";
}
