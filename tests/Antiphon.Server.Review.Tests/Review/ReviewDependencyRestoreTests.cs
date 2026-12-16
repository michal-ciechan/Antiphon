using System.IO.Compression;
using System.Text;
using Antiphon.Server.Application.Review;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #222: one sandboxed <c>dotnet restore</c> against a folder of fake packages. Remote feeds stay off, so the
/// fixture ids cannot be satisfied by nuget.org.
/// </summary>
[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public class ReviewDependencyRestoreTests
{
    [Test]
    [Timeout(120_000)]
    public async Task Restore_against_a_local_feed_reports_the_diamond_and_the_framework_gap()
    {
        var feed = Path.Combine(Path.GetTempPath(), "antiphon-depgraph-feed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(feed);
        try
        {
            WritePackage(feed, "Antiphon.Review.Fixture.OpenApi", "2.0.0", "net9.0",
                ("Antiphon.Review.Fixture.Models", "[2.0.0, 3.0.0)"));
            WritePackage(feed, "Antiphon.Review.Fixture.Swagger", "1.0.0", "net9.0",
                ("Antiphon.Review.Fixture.Models", "1.2.0"));
            WritePackage(feed, "Antiphon.Review.Fixture.Models", "2.0.0", "net9.0");
            WritePackage(feed, "Antiphon.Review.Fixture.Models", "1.2.0", "net9.0");
            WritePackage(feed, "Antiphon.Review.Fixture.Legacy", "1.0.0", "net48");

            const string project = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net9.0</TargetFramework>
                    <NuGetAudit>false</NuGetAudit>
                    <ImplicitUsings>disable</ImplicitUsings>
                    <Nullable>disable</Nullable>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Antiphon.Review.Fixture.OpenApi" Version="2.0.0" />
                    <PackageReference Include="Antiphon.Review.Fixture.Swagger" Version="1.0.0" />
                    <PackageReference Include="Antiphon.Review.Fixture.Legacy" Version="1.0.0" />
                  </ItemGroup>
                </Project>
                """;
            var result = await new NuGetSandboxRestore { Timeout = TimeSpan.FromSeconds(60) }.RestoreAsync(new DependencyRestoreRequest(
                "src/Api/Api.csproj", project, new Dictionary<string, string>(), feed, false, null), CancellationToken.None);

            result.Failure.ShouldBeNull(result.Failure);
            result.AssetsJson.ShouldNotBeNull();
            var graph = ReviewDependencyGraph.ParseAssets(result.AssetsJson, "src/Api/Api.csproj").ShouldHaveSingleItem();
            var report = ReviewDependencyGraph.Render([new ProjectSide("src/Api/Api.csproj", "nuget", null, graph, null)]);
            report.Section.ShouldContain("Antiphon.Review.Fixture.Models resolved 2.0.0");
            report.Section.ShouldContain("DIAMOND SPLIT");
            report.Section.ShouldContain("Antiphon.Review.Fixture.Legacy 1.0.0 does not cover net9.0");
            report.Section.ShouldContain("Antiphon.Review.Fixture.Swagger 1.0.0 [added]");
            report.Section.ShouldContain("Antiphon.Review.Fixture.OpenApi 2.0.0 [added]");
        }
        finally
        {
            try
            {
                Directory.Delete(feed, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>
    /// GitHub #251: a restore that runs out of time (as one stuck on a feed this host cannot reach does) is unavailable for the rest
    /// of the change, so the next projects do not each wait as long. A local folder feed and a timeout too short for any restore.
    /// </summary>
    [Test]
    [Timeout(120_000)]
    public async Task A_restore_that_times_out_is_unavailable_and_names_its_feed()
    {
        var feed = Path.Combine(Path.GetTempPath(), "antiphon-depgraph-feed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(feed);
        try
        {
            var result = await new NuGetSandboxRestore { Timeout = TimeSpan.FromMilliseconds(50) }.RestoreAsync(new DependencyRestoreRequest(
                "src/Api/Api.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup></Project>",
                new Dictionary<string, string>(), feed, false, null), CancellationToken.None);

            result.AssetsJson.ShouldBeNull();
            result.Unavailable.ShouldBeTrue(result.Failure);
            result.Failure.ShouldBe(NuGetSandboxRestore.TimedOut(TimeSpan.FromMilliseconds(50), [feed]));
        }
        finally
        {
            try
            {
                Directory.Delete(feed, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static void WritePackage(string feed, string id, string version, string tfm, params (string Id, string Range)[] dependencies)
    {
        var deps = new StringBuilder();
        foreach (var (dependency, range) in dependencies)
            deps.Append("<dependency id=\"").Append(dependency).Append("\" version=\"").Append(range).Append("\" />");
        var nuspec = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
              <metadata>
                <id>{id}</id>
                <version>{version}</version>
                <authors>antiphon</authors>
                <description>Review graph fixture. Not a real package.</description>
                <dependencies>
                  <group targetFramework="{tfm}">{deps}</group>
                </dependencies>
              </metadata>
            </package>
            """;
        var path = Path.Combine(feed, id + "." + version + ".nupkg");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteEntry(zip, id + ".nuspec", nuspec);
        WriteEntry(zip, "lib/" + tfm + "/" + id + ".dll", "MZ");
    }

    private static void WriteEntry(ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(text);
    }
}
