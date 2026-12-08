using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public sealed partial class LandGraphEvaluationTests
{
    [Test]
    [Arguments("en", 0)]
    [Arguments("fr", 1)]
    [Arguments("$(Configuration)", 1)]
    public async Task Satellite_resource_languages_admits_only_the_reviewed_literal(string languages, int expectedExit)
    {
        const string project = "App/App.csproj";
        await using var repo = await AuditRepo.CreateAsync(new()
        {
            [project] = SdkProject($"<PropertyGroup><SatelliteResourceLanguages>{languages}</SatelliteResourceLanguages></PropertyGroup>"),
        });
        var manifest = repo.Full("precheck-manifest.txt");

        var run = await RunPrecheckAsync(repo.Root, "-Update", manifest);

        run.ExitCode.ShouldBe(expectedExit, run.Text);
        File.Exists(manifest).ShouldBe(expectedExit == 0, run.Text);
        if (expectedExit != 0)
        {
            run.Text.ShouldContain("definition file sets a pinned property to a value the audit does not allow");
            run.Text.ShouldContain($"{project} SatelliteResourceLanguages");
        }
    }

    // CARD-2368 (Review cbbb803b blocker 2): the SDK writes the reference copy to $(RefAssembliesFolderName) under the
    // build and publish directories, so a tracked assignment is pinned to the one reviewed leaf. A parent-relative or
    // other value refuses.
    [Test]
    [Arguments("compilation-references", 0)]
    [Arguments(@"..\x", 1)]
    [Arguments("../x", 1)]
    [Arguments("refs", 1)]
    [Arguments("$(Configuration)", 1)]
    public async Task C2368_RefAssembliesFolderNameAdmitsOnlyTheReviewedLeaf(string folder, int expectedExit)
    {
        const string targets = "Directory.Build.targets";
        await using var repo = await AuditRepo.CreateAsync(new()
        {
            ["App/App.csproj"] = SdkProject(""),
            [targets] = $"<Project><PropertyGroup Condition=\"'$(AntiphonCheckpointBuild)' == 'true'\"><RefAssembliesFolderName>{folder}</RefAssembliesFolderName></PropertyGroup></Project>",
        });
        var manifest = repo.Full("precheck-manifest.txt");

        var run = await RunPrecheckAsync(repo.Root, "-Update", manifest);

        run.ExitCode.ShouldBe(expectedExit, run.Text);
        File.Exists(manifest).ShouldBe(expectedExit == 0, run.Text);
        if (expectedExit != 0)
        {
            run.Text.ShouldContain("definition file sets a pinned property to a value the audit does not allow");
            run.Text.ShouldContain($"{targets} RefAssembliesFolderName");
        }
    }

    // CARD-2368 (Review c6603400): the pin reads every assignment through typed XML traversal. A PropertyGroup child
    // or a property child whose name collides with an XmlNode member (ChildNodes, LocalName, InnerXml) must not hide a
    // sibling or nested RefAssembliesFolderName value MSBuild still evaluates; nor may a different casing or a
    // Choose/When/Otherwise group. No approval manifest is written for any of them.
    [Test]
    [Arguments("allowed", 0)]
    [Arguments("allowed-casing", 0)]
    [Arguments("childnodes", 1)]
    [Arguments("localname", 1)]
    [Arguments("innerxml", 1)]
    [Arguments("casing", 1)]
    [Arguments("choose-when", 1)]
    [Arguments("choose-otherwise", 1)]
    public async Task C2368_RefAssembliesFolderNamePinSeesEveryAssignment(string variant, int expectedExit)
    {
        const string targets = "Directory.Build.targets";
        const string pinned = "<RefAssembliesFolderName>compilation-references</RefAssembliesFolderName>";
        const string escaped = @"<RefAssembliesFolderName>..\x</RefAssembliesFolderName>";
        var body = variant switch
        {
            "allowed" => $"<PropertyGroup><Nullable>enable</Nullable>{pinned}</PropertyGroup>",
            "allowed-casing" => "<PropertyGroup><Nullable>enable</Nullable><refassembliesfoldername>compilation-references</refassembliesfoldername></PropertyGroup>",
            "childnodes" => $"<PropertyGroup><ChildNodes>x</ChildNodes>{escaped}</PropertyGroup>",
            "localname" => @"<PropertyGroup><Nullable>enable</Nullable><RefAssembliesFolderName>..\x<LocalName>Nullable</LocalName></RefAssembliesFolderName></PropertyGroup>",
            "innerxml" => @"<PropertyGroup><Nullable>enable</Nullable><RefAssembliesFolderName>..\x<InnerXml>compilation-references</InnerXml></RefAssembliesFolderName></PropertyGroup>",
            "casing" => @"<PropertyGroup><Nullable>enable</Nullable><REFASSEMBLIESFOLDERNAME>..\x</REFASSEMBLIESFOLDERNAME></PropertyGroup>",
            "choose-when" => $"<Choose><When Condition=\"'$(AntiphonCheckpointBuild)' == 'true'\"><PropertyGroup>{escaped}</PropertyGroup></When></Choose>",
            "choose-otherwise" => $"<Choose><When Condition=\"false\" /><Otherwise><PropertyGroup><Nullable>enable</Nullable>{escaped}</PropertyGroup></Otherwise></Choose>",
            _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, null),
        };
        await using var repo = await AuditRepo.CreateAsync(new()
        {
            ["App/App.csproj"] = SdkProject(""),
            [targets] = $"<Project>{body}</Project>",
        });
        var manifest = repo.Full("precheck-manifest.txt");

        var run = await RunPrecheckAsync(repo.Root, "-Update", manifest);

        run.ExitCode.ShouldBe(expectedExit, $"{variant}: {run.Text}");
        File.Exists(manifest).ShouldBe(expectedExit == 0, $"{variant}: {run.Text}");
        if (expectedExit != 0)
        {
            run.Text.ShouldContain("definition file sets a pinned property to a value the audit does not allow", customMessage: variant);
            run.Text.ShouldContain($"{targets} RefAssembliesFolderName", Case.Insensitive, variant);
        }
    }

    [Test]
    [Arguments("_SourceItemsToCopyToOutputDirectory")]
    [Arguments("_SourceItemsToCopyToOutputDirectoryAlways")]
    [Arguments("_SourceItemsToCopyToOutputDirectoryIfDifferent")]
    [Arguments("AllItemsFullPathWithTargetPath")]
    [Timeout(300_000)]
    public async Task Fdd9519d_SdkItemsAdmitOnlyReviewedRemoval(string item)
    {
        const string owner = "tests/Shared/FakeProviderOutput.targets";
        var condition = $"'%({item}.TargetPath)' == 'fakeclaude' or '%({item}.TargetPath)' == 'fakegrok'";
        var removal = $"<{item} Remove=\"@({item})\" Condition=\"{condition}\" />";
        foreach (var variant in new[] { "exact", "include", "remove", "condition", "metadata", "owner", "target", "evaluation", "output" })
        {
            var element = variant switch
            {
                "include" => removal.Replace("Remove=", "Include="),
                "remove" => removal.Replace($"@({item})", "**/*"),
                "condition" => removal.Replace("fakeclaude", "unreviewed"),
                "metadata" => removal.Replace(" />", " CopyToOutputDirectory=\"Always\" />"),
                _ => removal,
            };
            var target = variant == "target" ? "Unreviewed" : "ExcludeRootFakeProviderAppHosts";
            var body = variant == "evaluation" ? $"<ItemGroup>{element}</ItemGroup>"
                : variant == "output" ? $"<Target Name=\"{target}\"><MSBuild Projects=\"App.csproj\"><Output TaskParameter=\"TargetOutputs\" ItemName=\"{item}\" /></MSBuild></Target>"
                : $"<Target Name=\"{target}\"><ItemGroup>{element}</ItemGroup></Target>";
            await using var repo = await ScriptRepoAsync(new()
            {
                ["App/App.csproj"] = SdkProject(""),
                [variant == "owner" ? "other/Unreviewed.targets" : owner] = $"<Project>{body}</Project>",
            });
            var manifest = repo.Full("precheck-manifest.txt");
            var run = await RunPrecheckAsync(repo.Root, "-Update", manifest);
            run.ExitCode.ShouldBe(variant == "exact" ? 0 : 1, $"{item}/{variant}: {run.Text}");
            File.Exists(manifest).ShouldBe(variant == "exact", run.Text);
            if (variant != "exact") run.Text.ShouldContain(item);
        }
    }
}
