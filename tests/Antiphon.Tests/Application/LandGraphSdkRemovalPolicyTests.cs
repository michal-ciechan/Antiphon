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

    // CARD-2368: since the warm checkpoint builds (2026-12-21) Directory.Build.props sets RefAssembliesFolderName on Linux
    // instead of the checkpoint tool passing it as a global property, so the property is allowed and pinned to
    // compilation-references. That value approves; any other value is refused and writes no approval manifest. The method
    // name is historical.
    [Test]
    [Arguments("compilation-references")]
    [Arguments("refs")]
    public async Task C2368_TrackedRefAssembliesFolderNameIsRefused(string folder)
    {
        const string targets = "Directory.Build.targets";
        await using var repo = await AuditRepo.CreateAsync(new()
        {
            ["App/App.csproj"] = SdkProject(""),
            [targets] = $"<Project><PropertyGroup><RefAssembliesFolderName>{folder}</RefAssembliesFolderName></PropertyGroup></Project>",
        });
        var manifest = repo.Full("precheck-manifest.txt");

        var run = await RunPrecheckAsync(repo.Root, "-Update", manifest);

        var pinned = folder == "compilation-references";
        run.ExitCode.ShouldBe(pinned ? 0 : 1, run.Text);
        File.Exists(manifest).ShouldBe(pinned, run.Text);
        if (pinned)
            return;
        run.Text.ShouldContain("definition file sets a pinned property to a value the audit does not allow");
        run.Text.ShouldContain($"{targets} RefAssembliesFolderName");
    }

    // CARD-2368 (Review c6603400), kept as general hardening: the property walk is typed XML traversal and every pinned
    // assignment is found wherever it sits. A PropertyGroup child or a property child whose name collides with an
    // XmlNode member (ChildNodes, LocalName, InnerXml) must not hide a sibling or nested pinned value MSBuild still
    // evaluates; nor may a different casing or a Choose/When/Otherwise group. No approval manifest is written for them.
    [Test]
    [Arguments("allowed", 0)]
    [Arguments("allowed-casing", 0)]
    [Arguments("childnodes", 1)]
    [Arguments("localname", 1)]
    [Arguments("innerxml", 1)]
    [Arguments("casing", 1)]
    [Arguments("choose-when", 1)]
    [Arguments("choose-otherwise", 1)]
    public async Task C2368_PinnedPropertyTraversalSeesEveryAssignment(string variant, int expectedExit)
    {
        const string targets = "Directory.Build.targets";
        const string pinned = "<SatelliteResourceLanguages>en</SatelliteResourceLanguages>";
        const string escaped = "<SatelliteResourceLanguages>fr</SatelliteResourceLanguages>";
        var body = variant switch
        {
            "allowed" => $"<PropertyGroup><Nullable>enable</Nullable>{pinned}</PropertyGroup>",
            "allowed-casing" => "<PropertyGroup><Nullable>enable</Nullable><satelliteresourcelanguages>en</satelliteresourcelanguages></PropertyGroup>",
            "childnodes" => $"<PropertyGroup><ChildNodes>x</ChildNodes>{escaped}</PropertyGroup>",
            "localname" => "<PropertyGroup><Nullable>enable</Nullable><SatelliteResourceLanguages>fr<LocalName>Nullable</LocalName></SatelliteResourceLanguages></PropertyGroup>",
            "innerxml" => "<PropertyGroup><Nullable>enable</Nullable><SatelliteResourceLanguages>fr<InnerXml>en</InnerXml></SatelliteResourceLanguages></PropertyGroup>",
            "casing" => "<PropertyGroup><Nullable>enable</Nullable><SATELLITERESOURCELANGUAGES>fr</SATELLITERESOURCELANGUAGES></PropertyGroup>",
            "choose-when" => $"<Choose><When Condition=\"'$(Configuration)' == 'Debug'\"><PropertyGroup>{escaped}</PropertyGroup></When></Choose>",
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
            run.Text.ShouldContain($"{targets} SatelliteResourceLanguages", Case.Insensitive, variant);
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

    // CARD-2707: Directory.Build.targets may remove native package assets only through the two reviewed conditions,
    // inside AntiphonKeepCurrentPlatformNativeAssets. Any other condition, owner, target or form refuses.
    [Test]
    [Timeout(300_000)]
    public async Task C2707_NativeAssetRemovalAdmitsOnlyReviewedConditions()
    {
        const string item = "RuntimeTargetsCopyLocalItems";
        const string platform = "'%(RuntimeTargetsCopyLocalItems.AssetType)' == 'native' and '%(RuntimeTargetsCopyLocalItems.RuntimeIdentifier)' != '$(NETCoreSdkPortableRuntimeIdentifier)' and $([System.String]::new('%(RuntimeTargetsCopyLocalItems.RuntimeIdentifier)').Contains('-'))";
        const string grammar = "'%(RuntimeTargetsCopyLocalItems.NuGetPackageId)' == 'TreeSitter.DotNet' and $([System.Text.RegularExpressions.Regex]::IsMatch('%(RuntimeTargetsCopyLocalItems.Filename)', '^(lib)?tree-sitter-(?!(c|cpp|python)$)'))";
        string Removal(string condition) => $"<{item} Remove=\"@({item})\" Condition=\"{condition}\" />";
        foreach (var variant in new[] { "exact", "condition", "remove", "metadata", "owner", "target", "evaluation" })
        {
            var elements = variant switch
            {
                "condition" => Removal(platform.Replace("'native'", "'runtime'")),
                "remove" => Removal(grammar).Replace($"@({item})", "**/*"),
                "metadata" => Removal(grammar).Replace(" />", " Visible=\"false\" />"),
                _ => Removal(platform) + Removal(grammar),
            };
            var target = variant == "target" ? "Unreviewed" : "AntiphonKeepCurrentPlatformNativeAssets";
            var body = variant == "evaluation" ? $"<ItemGroup>{elements}</ItemGroup>"
                : $"<Target Name=\"{target}\" AfterTargets=\"ResolvePackageAssets\"><ItemGroup>{elements}</ItemGroup></Target>";
            await using var repo = await ScriptRepoAsync(new()
            {
                ["App/App.csproj"] = SdkProject(""),
                [variant == "owner" ? "tests/Shared/Native.targets" : "Directory.Build.targets"] = $"<Project>{body}</Project>",
            });
            var manifest = repo.Full("precheck-manifest.txt");
            var run = await RunPrecheckAsync(repo.Root, "-Update", manifest);
            run.ExitCode.ShouldBe(variant == "exact" ? 0 : 1, $"{variant}: {run.Text}");
            File.Exists(manifest).ShouldBe(variant == "exact", run.Text);
            if (variant != "exact") run.Text.ShouldContain(item, customMessage: variant);
        }
    }
}
