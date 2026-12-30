using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Antiphon.LandGraphAudit;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public sealed partial class LandGraphEvaluationTests
{
    private const string ManifestFile = "server/Application/Services/LandVerificationBuildGraph.manifest.txt";
    private const string EvaluationFile = "server/Application/Services/LandVerificationBuildGraph.evaluation.txt";

    [Test]
    [Arguments("attribute", true)]
    [Arguments("child", true)]
    [Arguments("attribute", false)]
    [Arguments("child", false)]
    [Timeout(60_000)]
    public async Task C1540_ProjectReferenceMetadataPrecheck(string form, bool reviewed)
    {
        var name = reviewed ? "IsAspireProjectResource" : "UnreviewedGraphMetadata";
        var reference = form == "attribute"
            ? $"<ProjectReference Include=\"../Library/Library.csproj\" {name}=\"false\" />"
            : $"<ProjectReference Include=\"../Library/Library.csproj\"><{name}>false</{name}></ProjectReference>";
        await using var repo = await ScriptRepoAsync(new()
        {
            ["App/App.csproj"] = SdkProject("<ItemGroup>" + reference + "</ItemGroup>"),
            ["Library/Library.csproj"] = SdkProject(""),
        });
        var manifest = repo.Full("precheck-manifest.txt");
        var run = await RunPrecheckAsync(repo.Root, "-Update", manifest);
        run.ExitCode.ShouldBe(reviewed ? 0 : 1, run.Text);
        File.Exists(manifest).ShouldBe(reviewed, run.Text);
        if (!reviewed)
        {
            run.Text.ShouldContain("metadata the audit does not allow");
            run.Text.ShouldContain(name);
        }
    }

    [Test]
    [Arguments("relative-dir")]
    [Arguments("identity")]
    [Arguments("task-properties")]
    [Arguments("property-body")]
    [Arguments("target-framework")]
    [Arguments("imported-directory")]
    [Arguments("condition-exists")]
    [Arguments("condition-read")]
    [Arguments("review-r2-thisfile")]
    [Arguments("review-r2-project")]
    [Timeout(300_000)]
    public async Task C1483_S5_UpdateRefusesWhenEvaluationRefuses(string variant)
    {
        var body = variant switch
        {
            "relative-dir" => """<Target Name="Hidden"><ItemGroup><_StagedHelperFiles Include="../global.json" /></ItemGroup><PropertyGroup><UsePublishedPackages>%(_StagedHelperFiles.RelativeDir)</UsePublishedPackages></PropertyGroup><ItemGroup><None Include="$(UsePublishedPackages)docs/data.json" /></ItemGroup></Target>""",
            "identity" => """<Target Name="Hidden"><ItemGroup><_AntiphonRepeatLine Include="../README.md" /></ItemGroup><PropertyGroup><PackageTags>%(_AntiphonRepeatLine.Identity)</PackageTags></PropertyGroup><ItemGroup><None Include="$(PackageTags)" /></ItemGroup></Target>""",
            "task-properties" => """<Target Name="Hidden"><MSBuild Projects="App.csproj" Properties="Configuration=Debug;CustomBeforeMicrosoftCommonTargets=../docs/evil.md" /></Target>""",
            "property-body" => """<Target Name="Hidden"><PropertyGroup><_StagedHelperDest>out;CustomBeforeMicrosoftCommonTargets=../docs/evil.md</_StagedHelperDest></PropertyGroup></Target>""",
            "target-framework" => """<Target Name="Hidden"><PropertyGroup><TargetFramework>net9.0;CustomBeforeMicrosoftCommonTargets=../docs/evil.md</TargetFramework></PropertyGroup></Target>""",
            "imported-directory" => """<Import Project="../eng/deep/shared.props" />""",
            "condition-exists" => """<PropertyGroup Condition="Exists('$(MSBuildThisFileDirectory)../docs/flag.md')"><PackageTags>yes</PackageTags></PropertyGroup>""",
            "condition-read" => """<PropertyGroup Condition="$([System.IO.File]::ReadAllText('$(MSBuildThisFileDirectory)../README.md')) == 'hello'"><PackageTags>yes</PackageTags></PropertyGroup>""",
            "review-r2-thisfile" => """<PropertyGroup><PackageTags>x.json;$(MSBuildThisFileDirectory)../docs/flag.md</PackageTags></PropertyGroup>""",
            "review-r2-project" => """<PropertyGroup><PackageTags>x.json;$(MSBuildProjectDirectory)/../docs/flag.md</PackageTags></PropertyGroup>""",
            _ => throw new ArgumentOutOfRangeException(nameof(variant)),
        };
        var files = new Dictionary<string, string>
        {
            ["App/App.csproj"] = SdkProject(body),
            ["README.md"] = "hello",
            ["docs/flag.md"] = "flag",
            ["docs/data.json"] = "{}",
            ["docs/evil.md"] = "<Project />",
        };
        if (variant == "imported-directory")
            files["eng/deep/shared.props"] = """<Project><ItemGroup><None Include="$(MSBuildProjectDirectory)/../docs/flag.md" /></ItemGroup></Project>""";
        await using var repo = await ScriptRepoAsync(files);
        if (variant == "imported-directory")
        {
            var evaluated = await repo.RunToolAsync();
            evaluated.ExitCode.ShouldBe(1, evaluated.Text);
            evaluated.PathText.ShouldContain("docs/flag.md");
        }
        var run = await RunScriptAsync(repo.Root, "-Update");
        run.ExitCode.ShouldBe(1, run.Text);
        if (variant is "relative-dir" or "identity" or "task-properties" or "property-body" or "target-framework")
            run.Text.ShouldContain("Target Hidden (missing pin)");
        if (variant == "imported-directory") run.PathText.ShouldContain("docs/flag.md");
        File.Exists(repo.Full(ManifestFile)).ShouldBeFalse(run.Text);
        File.Exists(repo.Full(EvaluationFile)).ShouldBeFalse(run.Text);
    }

    [Test]
    [Timeout(600_000)]
    public async Task C1483_S5_CheckRequiresEvaluationRecord()
    {
        await using var repo = await ScriptRepoAsync(new() { ["App/App.csproj"] = SdkProject("") });
        var update = await RunScriptAsync(repo.Root, "-Update");
        update.ExitCode.ShouldBe(0, update.Text);
        File.Exists(repo.Full(EvaluationFile)).ShouldBeTrue("Update must publish evaluation provenance");
        var original = await File.ReadAllLinesAsync(repo.Full(EvaluationFile));
        original.Length.ShouldBe(3);
        original[0].ShouldBe((await File.ReadAllLinesAsync(repo.Full(ManifestFile)))[0]);
        var replacement = await RunScriptAsync(repo.Root, "-Update");
        replacement.ExitCode.ShouldBe(0, replacement.Text);
        (await File.ReadAllLinesAsync(repo.Full(EvaluationFile))).ShouldBe(original);
        foreach (var variant in new[] { "valid", "missing", "digest", "sdk", "sdk-suffix", "malformed-sdk", "pins", "extra-line", "missing-line" })
        {
            var lines = original.ToArray();
            if (variant == "digest") lines[0] = new string('0', 64);
            if (variant == "sdk") lines[1] = "0.0.0";
            if (variant == "sdk-suffix") lines[1] = "10.0.402-not-a-host";
            if (variant == "malformed-sdk") lines[1] = "malformed-sdk";
            if (variant == "pins") lines[2] = new string('0', 40);
            if (variant == "extra-line") lines = [.. lines, "unexpected"];
            if (variant == "missing-line") lines = lines[..2];
            await File.WriteAllLinesAsync(repo.Full(EvaluationFile), lines);
            if (variant == "missing") File.Delete(repo.Full(EvaluationFile));
            var check = await RunScriptAsync(repo.Root, "-Check");
            check.ExitCode.ShouldBe(variant == "valid" ? 0 : 1, variant + ": " + check.Text);
        }
        var real = await AuditRepo.RealRepositoryCheckAsync();
        real.ExitCode.ShouldBe(0, real.Text);
    }

    [Test]
    [Arguments("0.0.0")]
    [Arguments("10.0.402-not-a-host")]
    [Arguments("10.0.203")]
    [Arguments("9.0.999")]
    [Arguments("11.0.100")]
    [Arguments("10.00.402")]
    [Arguments("10.0.0402")]
    [Arguments("10.0.402-preview.1")]
    [Timeout(60_000)]
    public async Task CheckRefusesSdkOutsideCommittedPolicy(string recordedSdk)
    {
        await using var repo = await UpdatedScriptRepoAsync(new() { ["App/App.csproj"] = SdkProject("") });
        var record = await File.ReadAllLinesAsync(repo.Full(EvaluationFile));
        record[1] = recordedSdk;
        await File.WriteAllLinesAsync(repo.Full(EvaluationFile), record);
        var check = await RunScriptAsync(repo.Root, "-Check");
        check.ExitCode.ShouldBe(1, check.Text);
        check.Text.ShouldContain("SDK provenance");
    }

    [Test]
    [Arguments("approved")]
    [Arguments("missing-tool")]
    [Arguments("sdk-doc-glob")]
    [Timeout(60_000)]
    public async Task CheckDifferentSdkRequiresEvaluation(string variant)
    {
        var project = variant == "sdk-doc-glob" ? "App.csproj" : "App/App.csproj";
        await using var repo = await UpdatedScriptRepoAsync(new()
        {
            [project] = variant == "sdk-doc-glob" ? "<Project />" : SdkProject(""),
            ["docs/guide.md"] = "# SDK default item witness",
        });
        var record = await File.ReadAllLinesAsync(repo.Full(EvaluationFile));
        if (variant == "sdk-doc-glob")
        {
            // The installed SDK's default None glob reaches docs from a root project.
            // The pre-check admits it; synthetic provenance must not bypass evaluation.
            await File.WriteAllTextAsync(repo.Full(project), SdkProject(""));
            await AuditRepo.GitAsync(repo.Root, "add", project);
            await AuditRepo.GitAsync(repo.Root, "-c", "user.name=c1483", "-c", "user.email=c1483@antiphon.test",
                "commit", "-qm", "SDK default docs glob");
            var pre = await RunPrecheckAsync(repo.Root, "-Update", repo.Full(ManifestFile));
            pre.ExitCode.ShouldBe(0, pre.Text);
            record[0] = (await File.ReadAllLinesAsync(repo.Full(ManifestFile)))[0];
        }
        var hostSdk = record[1];
        var differentSdk = hostSdk == "10.0.402" ? "10.0.403" : "10.0.402";
        if (variant == "missing-tool")
            File.Delete(repo.Full("tools/Antiphon.LandGraphAudit/bin-land-audit/Release/net10.0/Antiphon.LandGraphAudit.dll"));

        // Provenance equal to the host must not bypass evaluation either.
        foreach (var recordedSdk in new[] { differentSdk, hostSdk })
        {
            record[1] = recordedSdk;
            await File.WriteAllLinesAsync(repo.Full(EvaluationFile), record);
            var manifest = await File.ReadAllBytesAsync(repo.Full(ManifestFile));
            var evaluation = await File.ReadAllBytesAsync(repo.Full(EvaluationFile));
            var pins = await File.ReadAllBytesAsync(repo.Full(PinsFile));

            var check = await RunScriptAsync(repo.Root, "-Check");
            check.ExitCode.ShouldBe(variant == "approved" ? 0 : 1, $"recorded SDK {recordedSdk}: " + check.Text);
            if (variant == "approved") check.Lines.ShouldContain("approved", check.Text);
            if (variant == "missing-tool") check.Text.ShouldContain("built evaluator missing:");
            if (variant == "sdk-doc-glob")
            {
                check.PathText.ShouldContain("Microsoft.NET.Sdk.DefaultItems.props");
                check.PathText.ShouldContain("docs/guide.md");
                check.Text.ShouldContain("land graph evaluation refused (exit 1)");
            }
            (await File.ReadAllBytesAsync(repo.Full(ManifestFile))).ShouldBe(manifest);
            (await File.ReadAllBytesAsync(repo.Full(EvaluationFile))).ShouldBe(evaluation);
            (await File.ReadAllBytesAsync(repo.Full(PinsFile))).ShouldBe(pins);
        }
    }

    [Test]
    [Timeout(300_000)]
    public async Task C1483_S5_EvaluationFailurePreservesRecords()
    {
        foreach (var variant in new[] { "evaluation", "missing-tool", "dirty-project", "dirty-pins" })
        {
            await using var repo = await ScriptRepoAsync(new() { ["App/App.csproj"] = "<Project />" });
            if (variant == "evaluation")
            {
                // Missing entry point gives the real evaluator exit 2, after the pre-check approves.
                File.Delete(repo.Full("Antiphon.sln"));
                await AuditRepo.GitAsync(repo.Root, "add", "-u");
                await AuditRepo.GitAsync(repo.Root, "-c", "user.name=c1483", "-c", "user.email=c1483@antiphon.test", "commit", "-qm", "missing solution");
            }
            if (variant == "missing-tool") File.Delete(repo.Full("tools/Antiphon.LandGraphAudit/bin-land-audit/Release/net10.0/Antiphon.LandGraphAudit.dll"));
            if (variant == "dirty-project") await File.AppendAllTextAsync(repo.Full("App/App.csproj"), "<!-- dirty -->");
            if (variant == "dirty-pins") await File.AppendAllTextAsync(repo.Full(PinsFile), "# dirty\n");
            await File.WriteAllTextAsync(repo.Full(ManifestFile), "old manifest\n");
            await File.WriteAllTextAsync(repo.Full(EvaluationFile), "old evaluation\n");
            var run = await RunScriptAsync(repo.Root, "-Update");
            run.ExitCode.ShouldBe(1, variant + ": " + run.Text);
            run.Text.ShouldContain(variant switch
            {
                "evaluation" => "evaluation-failed:",
                "missing-tool" => "built evaluator missing:",
                _ => "source differs from HEAD",
            });
            (await File.ReadAllTextAsync(repo.Full(ManifestFile))).ShouldBe("old manifest\n");
            (await File.ReadAllTextAsync(repo.Full(EvaluationFile))).ShouldBe("old evaluation\n");
        }
    }

    [Test]
    [Timeout(300_000)]
    public async Task C1528_UpdateRefusalPreservesRecords()
    {
        foreach (var variant in new[] { "present", "projected", "metadata" })
        foreach (var priorRecords in new[] { false, true })
        {
            var fixture = FilesystemFixtures().Single(f => f.Id == variant);
            var files = fixture.Inputs();
            // Use the wrapper's established property/item/metadata names. This isolates the
            // evaluator decision from the older pre-check's separate name allowlists.
            var unsafeProject = files["App/App.csproj"].Replace("Probe", "None")
                .Replace("Rel", "PackagePath").Replace("Body", "PackagePath")
                .Replace("<EnableDefaultItems>false</EnableDefaultItems>", "")
                .Replace("sentinel.txt", "sentinel.json");
            files.Remove("App/sentinel.txt");
            files["App/sentinel.json"] = "{}";
            files["App/App.csproj"] = SdkProject("");
            await using var repo = await ScriptRepoAsync(files);
            byte[]? manifest = null;
            byte[]? evaluation = null;
            if (priorRecords)
            {
                var initial = await RunScriptAsync(repo.Root, "-Update");
                initial.ExitCode.ShouldBe(0, initial.Text);
                manifest = await File.ReadAllBytesAsync(repo.Full(ManifestFile));
                evaluation = await File.ReadAllBytesAsync(repo.Full(EvaluationFile));
            }
            await File.WriteAllTextAsync(repo.Full("App/App.csproj"), unsafeProject);
            await AuditRepo.GitAsync(repo.Root, "add", "App/App.csproj");
            await AuditRepo.GitAsync(repo.Root, "-c", "user.name=c1528", "-c", "user.email=c1528@antiphon.test",
                "commit", "-qm", "unsafe evaluation expression");
            var pre = await RunPrecheckAsync(repo.Root, "-Update", repo.Full("precheck-manifest.txt"));
            pre.ExitCode.ShouldBe(0, variant + ": the pre-check must admit this witness: " + pre.Text);
            var run = await RunScriptAsync(repo.Root, "-Update");
            run.ExitCode.ShouldBe(1, variant + ": " + run.Text);
            run.Text.ShouldContain("filesystem-function", Case.Sensitive, run.Text);
            run.Text.ShouldContain("land graph evaluation refused (exit 1)", Case.Sensitive, run.Text);
            if (priorRecords)
            {
                (await File.ReadAllBytesAsync(repo.Full(ManifestFile))).ShouldBe(manifest!);
                (await File.ReadAllBytesAsync(repo.Full(EvaluationFile))).ShouldBe(evaluation!);
            }
            else
            {
                File.Exists(repo.Full(ManifestFile)).ShouldBeFalse(run.Text);
                File.Exists(repo.Full(EvaluationFile)).ShouldBeFalse(run.Text);
            }
        }
    }

    [Test]
    [Timeout(60_000)]
    public async Task EvaluationBudgetDerivationUsesTwiceMeasuredP95AndWindowsFloor()
    {
        var linux = await PrintBudgetAsync(22328, 8000, false);
        linux.Pass.ShouldBe(45);
        linux.Copy.ShouldBe(16);
        linux.Total.ShouldBe(106);
        linux.Grace.ShouldBe(60);
        linux.Ceiling.ShouldBe(166);

        var windows = await PrintBudgetAsync(22328, 8000, true);
        windows.Pass.ShouldBe(240);
        windows.Copy.ShouldBe(240);
        windows.Total.ShouldBe(720);
        windows.Grace.ShouldBe(60);
        windows.Ceiling.ShouldBe(780);

        // 130000 ms is 130 s. Twice that is 260 s, above the 240 s Windows floor.
        var wider = await PrintBudgetAsync(130000, 1000, true);
        wider.Pass.ShouldBe(260);
        wider.Copy.ShouldBe(30);
        wider.Total.ShouldBe(550);
        wider.Grace.ShouldBe(60);
        wider.Ceiling.ShouldBe(610);

        var floor = await PrintBudgetAsync(0, 0, false);
        floor.Pass.ShouldBe(1);
        floor.Copy.ShouldBe(1);
        floor.Total.ShouldBe(3);
        floor.Grace.ShouldBe(60);
        floor.Ceiling.ShouldBe(63);

        var host = await PrintBudgetAsync(null, null, null);
        host.Pass.ShouldBe(OperatingSystem.IsWindows() ? 240 : 88);
        host.Copy.ShouldBe(OperatingSystem.IsWindows() ? 68 : 158);
        host.Total.ShouldBe(host.Pass * 2 + host.Copy);
        host.Grace.ShouldBe(60);
        host.Ceiling.ShouldBe(host.Total + host.Grace);
        // The audit's wait is the evaluator's own ceiling (the sum --print-budget prints as ceiling=), never a grace of its own.
        var gate = await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "tools", "Antiphon.LandGraphAudit.Core", "LandGraphAuditGate.cs"));
        gate.ShouldContain("return EvaluationBudget.ToolCeilingSeconds;", Case.Sensitive);
        gate.ShouldNotContain("grace = 30", Case.Sensitive);
        gate.ShouldNotContain("WitnessClock", Case.Sensitive);
        // The land-graph-audit command (the former graph script) passes the budget on and adds no wait of its own.
        var command = await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "scripts/lib/Antiphon.Nightly/LandGraphAuditRun.cs"));
        command.ShouldNotContain("grace", Case.Insensitive);
        command.ShouldNotContain("WitnessClock", Case.Sensitive);
        command.ShouldContain("\"--evaluation-budget-seconds\", options.EvaluationBudgetSeconds.ToString(CultureInfo.InvariantCulture)", Case.Sensitive);
        var budgetSource = await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "tools", "Antiphon.LandGraphAudit.Core", "EvaluationBudget.cs"));
        budgetSource.ShouldContain("public const int MeasuredCopyP95Milliseconds = 2253;", Case.Sensitive);
        budgetSource.ShouldContain("public const int MeasuredLinuxCopyP95Milliseconds = 79000;", Case.Sensitive);
        budgetSource.ShouldContain("public const int WindowsCopyMeasurementMultiplier = 30;", Case.Sensitive);
        budgetSource.ShouldContain("PROVISIONAL", Case.Sensitive);
    }

    // CARD-2000: bind the printed default to the same measurement used by the production copy clock.
    [Test]
    [Timeout(60_000)]
    public async Task HostCopyP95IsTheDefaultPrintAndProductionClock()
    {
        var host = await PrintBudgetAsync(null, null, null);
        host.Copy.ShouldBe((int)EvaluationBudget.CopyTimeout.TotalSeconds,
            "the production copy clock and the default --print-budget copy= must be the same seconds");
        var program = await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "tools", "Antiphon.LandGraphAudit", "Program.cs"));
        Regex.IsMatch(
            program,
            @"var copyDefault = windows is null\s*\?\s*EvaluationBudget\.HostCopyP95Milliseconds\b",
            RegexOptions.CultureInvariant).ShouldBeTrue(
            "when --windows is omitted, --print-budget must take EvaluationBudget.HostCopyP95Milliseconds");
    }

    [Test]
    [NativeLinuxOnly("The slow evaluator is a PATH shim named dotnet; Windows process start resolves dotnet.exe.")]
    [Timeout(180_000)]
    public async Task EvaluationBudgetRefusesSlowDotnet()
    {
        await using var repo = await ScriptRepoAsync(new() { ["App/App.csproj"] = SdkProject("") });
        var update = await RunScriptAsync(repo.Root, "-Update");
        update.ExitCode.ShouldBe(0, update.Text);
        var sdk = (await File.ReadAllLinesAsync(repo.Full(EvaluationFile)))[1];

        var slow = await RunCheckWithFakeDotnetAsync(repo.Root, sdk, sleepSeconds: 30, budgetSeconds: 1);
        slow.ExitCode.ShouldBe(1, slow.Text);
        slow.Lines.Count(line => line == "could not evaluate (time), graph not judged: evaluating Antiphon.sln exceeded 1 s").ShouldBe(1, slow.Text);
        slow.Text.ShouldNotContain("audit refused:", Case.Sensitive);
        slow.Text.ShouldNotContain("approved", Case.Sensitive);
    }

    [Test]
    [Timeout(180_000)]
    public async Task CanaryCopyIsIndependentOfTheSource()
    {
        const string original = "class Program { static void Main() {} }\n";
        await using var repo = await AuditRepo.CreateAsync(new()
        {
            ["App/Program.cs"] = original,
            ["App/App.csproj"] = SdkProject(""),
        });
        var source = repo.Full("App/Program.cs");
        File.SetAttributes(source, File.GetAttributes(source) | FileAttributes.ReadOnly);
        var run = await repo.RunToolAsync();
        run.ExitCode.ShouldBe(0, run.Text);
        run.Text.ShouldContain("approved", Case.Sensitive);
        (await File.ReadAllTextAsync(repo.Full("App/Program.cs"))).ShouldBe(original);
        File.GetAttributes(source).HasFlag(FileAttributes.ReadOnly).ShouldBeTrue();
        run.Text.ShouldNotContain("canary delete failed");
        repo.AssertUntouched();
        AbsentCanary(run.Text);
    }

    [Test]
    [Timeout(300_000)]
    public async Task KillDuringPass2LeavesParentListingUnchanged()
    {
        var parent = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "c1483-parent-" + Guid.NewGuid().ToString("N")[..12])).FullName;
        var record = Path.Combine(Path.GetTempPath(), "antiphon-landgraph-canary-record-" + Guid.NewGuid().ToString("N") + ".txt");
        var repo = await TinyAuditRepoAsync();
        try
        {
            var moved = Path.Combine(parent, "repo");
            Directory.Move(repo.Root, moved);
            var before = Directory.GetFileSystemEntries(parent).OrderBy(path => path, StringComparer.Ordinal).ToArray();
            var psi = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = moved,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.Environment["DOTNET_STARTUP_HOOKS"] = TestHelperOutput.PathOf("Antiphon.CustodyTestChild");
            psi.Environment["ANTIPHON_TEST_HOLD_PASS2"] = "1";
            psi.ArgumentList.Add(ToolDll());
            psi.ArgumentList.Add("--canary-record");
            psi.ArgumentList.Add(record);
            psi.ArgumentList.Add("--repo");
            psi.ArgumentList.Add(moved);
            psi.ArgumentList.Add("--solution");
            psi.ArgumentList.Add("Antiphon.sln");
            using var process = Process.Start(psi)!;
            var stderr = process.StandardError.ReadToEndAsync();
            string? canary = null;
            try
            {
                var held = false;
                using var sawPass2 = new CancellationTokenSource(TimeSpan.FromSeconds(180));
                while (await process.StandardOutput.ReadLineAsync(sawPass2.Token) is { } line)
                {
                    if (line.StartsWith("canary=", StringComparison.Ordinal)) canary = line["canary=".Length..].Trim();
                    if (line == "held=pass2") { held = true; break; }
                }
                held.ShouldBeTrue("the evaluator must be held in pass 2");
                canary.ShouldNotBeNull();
                (await File.ReadAllTextAsync(record)).ShouldBe(canary);
                Directory.Exists(canary).ShouldBeTrue(canary);
                process.HasExited.ShouldBeFalse();
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                await stderr;
            }
            process.ExitCode.ShouldNotBe(0);
            Directory.Exists(canary).ShouldBeTrue("SIGKILL leaves the canary for the script");
            using var errors = new StringWriter();
            LandGraphCanaryRemoval.Remove(record, moved, errors);
            errors.ToString().ShouldBeEmpty();
            Directory.Exists(canary).ShouldBeFalse(canary);
            Directory.GetFileSystemEntries(parent).OrderBy(path => path, StringComparer.Ordinal).ToArray().ShouldBe(before);
        }
        finally
        {
            if (Directory.Exists(parent)) StartRefGit.DeleteDirectory(parent);
            if (Directory.Exists(repo.Root)) StartRefGit.DeleteDirectory(repo.Root);
            if (File.Exists(record)) File.Delete(record);
        }
    }

    [Test]
    [Timeout(300_000)]
    public async Task ScriptKillDuringPass2LeavesParentListingUnchanged()
    {
        var parent = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "c1483-parent-" + Guid.NewGuid().ToString("N")[..12])).FullName;
        var repo = await ScriptRepoAsync(new()
        {
            ["App/Program.cs"] = "class Program { static void Main() {} }\n",
            ["App/App.csproj"] = SdkProject(""),
        });
        var moved = Path.Combine(parent, "repo");
        try
        {
            Directory.Move(repo.Root, moved);
            var before = Directory.GetFileSystemEntries(parent).OrderBy(path => path, StringComparer.Ordinal).ToArray();
            var update = await RunScriptAsync(moved, "-Update");
            update.ExitCode.ShouldBe(0, update.Text);
            Directory.GetFileSystemEntries(parent).OrderBy(path => path, StringComparer.Ordinal).ToArray().ShouldBe(before, update.Text);
            // The evaluator waits until this test signals. A fast machine cannot finish the
            // tiny graph inside the one-second budget. The command still has to exit 1 and leave no canary.
            var sdk = (await File.ReadAllLinesAsync(Path.Combine(moved, EvaluationFile)))[1];
            var check = await RunCheckHeldUntilSignalAsync(moved, sdk, budgetSeconds: 1);
            check.ExitCode.ShouldBe(1, check.Text);
            check.Lines.Count(line => line == "could not evaluate (time), graph not judged: evaluating Antiphon.sln exceeded 1 s").ShouldBe(1, check.Text);
            check.Text.ShouldNotContain("audit refused:", Case.Sensitive);
            check.Text.ShouldNotContain("approved", Case.Sensitive);
            Directory.GetFileSystemEntries(parent).OrderBy(path => path, StringComparer.Ordinal).ToArray().ShouldBe(before);
        }
        finally
        {
            if (Directory.Exists(parent)) StartRefGit.DeleteDirectory(parent);
            if (Directory.Exists(repo.Root)) StartRefGit.DeleteDirectory(repo.Root);
        }
    }

    private static async Task<AuditRepo> TinyAuditRepoAsync() =>
        await AuditRepo.CreateAsync(new()
        {
            ["App/Program.cs"] = "class Program { static void Main() {} }\n",
            ["App/App.csproj"] = SdkProject(""),
        });

    private static void AbsentCanary(string text)
    {
        var line = text.Split('\n').Select(item => item.Trim()).First(item => item.StartsWith("canary=", StringComparison.Ordinal));
        var path = line["canary=".Length..].Trim();
        path.ShouldNotBeNullOrWhiteSpace();
        Directory.Exists(path).ShouldBeFalse(path);
    }

    // The land-graph-audit command (antiphon-scripts) end to end, in process: the command line is parsed as the CLI parses
    // it (a malformed one answers the CLI's usage line and exit 2), the repository defaults to root, the environment is
    // this process's with the overrides applied (the audit's children then drop the MSBuild* names), and the tool, git
    // and the evaluator are real children whose output lands in the run's text.
    internal static async Task<ToolRun> RunGraphScriptAsync(string root, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?>? environment = null, int? timeoutSeconds = null)
    {
        return await Task.Run(() =>
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int code;
            try
            {
                var options = Antiphon.Nightly.LandGraphAuditRunOptions.Parse(arguments, root, LandGraphCommandHost.Environment(environment));
                code = Antiphon.Nightly.LandGraphAuditRun.Run(options, LandGraphCommandHost.Create(stdout, stderr), new System.IO.Abstractions.FileSystem()).ExitCode;
            }
            catch (Antiphon.Nightly.NightlyUsageException usage)
            {
                stderr.WriteLine("usage: antiphon-scripts land-graph-audit: " + usage.Message);
                code = 2;
            }
            return new ToolRun(code, stdout.ToString() + stderr.ToString()) { StandardOutput = stdout.ToString(), StandardError = stderr.ToString() };
        }).WaitAsync(TimeSpan.FromSeconds(timeoutSeconds ?? ToolCallerSeconds));
    }

    private static async Task<(int Pass, int Copy, int Total, int Grace, int Ceiling)> PrintBudgetAsync(int? passMs, int? copyMs, bool? windows)
    {
        var dll = ToolDll();
        File.Exists(dll).ShouldBeTrue(dll);
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(dll);
        psi.ArgumentList.Add("--print-budget");
        if (passMs is int pass)
        {
            psi.ArgumentList.Add("--measured-pass-p95-ms");
            psi.ArgumentList.Add(pass.ToString(CultureInfo.InvariantCulture));
        }
        if (copyMs is int copy)
        {
            psi.ArgumentList.Add("--measured-copy-p95-ms");
            psi.ArgumentList.Add(copy.ToString(CultureInfo.InvariantCulture));
        }
        if (windows is bool windowsHost)
        {
            psi.ArgumentList.Add("--windows");
            psi.ArgumentList.Add(windowsHost ? "true" : "false");
        }
        using var process = Process.Start(psi)!;
        var text = await process.StandardOutput.ReadToEndAsync() + await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        process.ExitCode.ShouldBe(0, text);
        int Read(string name)
        {
            var line = text.Split('\n').Select(l => l.Trim()).First(l => l.StartsWith(name + "=", StringComparison.Ordinal));
            return int.Parse(line[(name.Length + 1)..], CultureInfo.InvariantCulture);
        }
        return (Read("pass"), Read("copy"), Read("total"), Read("grace"), Read("ceiling"));
    }

    // Hold only the evaluator launch. The audit must kill it when the budget expires.
    private static async Task<ToolRun> RunCheckHeldUntilSignalAsync(string root, string sdk, int budgetSeconds)
    {
        string[] arguments = ["--check", "--evaluation-budget-seconds", budgetSeconds.ToString(CultureInfo.InvariantCulture)];
        if (OperatingSystem.IsWindows())
        {
            // ProcessStartInfo launches dotnet.exe directly, bypassing any dotnet.cmd on PATH.
            var name = "c1483-" + Guid.NewGuid().ToString("N");
            using var release = new EventWaitHandle(false, EventResetMode.ManualReset, name);
            try
            {
                return await RunGraphScriptAsync(root, arguments, new Dictionary<string, string?>
                {
                    ["DOTNET_STARTUP_HOOKS"] = TestHelperOutput.PathOf("Antiphon.CustodyTestChild"),
                    ["ANTIPHON_TEST_EVALUATOR_GATE"] = name,
                }, timeoutSeconds: 120);
            }
            finally { release.Set(); }
        }

        using var hold = ShellHold.Create();
        if (sdk.Contains('\'') || sdk.Contains('\n') || sdk.Contains('\r'))
            throw new InvalidOperationException("recorded SDK cannot be embedded in the dotnet shim");
        var shimDir = Path.Combine(Path.GetTempPath(), "c1483-dotnet-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(shimDir);
        var shim = Path.Combine(shimDir, "dotnet");
        var shimBody = UnixHeldDotnetShim(sdk, hold);
        shimBody.ShouldNotContain("approved", Case.Sensitive);
        await File.WriteAllTextAsync(shim, shimBody);
        File.SetUnixFileMode(shim, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var path = shimDir + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
            return await RunGraphScriptAsync(root, arguments,
                new Dictionary<string, string?> { ["PATH"] = path }, timeoutSeconds: 120);
        }
        finally
        {
            if (Directory.Exists(shimDir)) Directory.Delete(shimDir, recursive: true);
        }
    }

    private static string UnixHeldDotnetShim(string sdk, ShellHold hold) => """
        #!/bin/sh
        real_dotnet() {
          selfdir=$(CDPATH= cd -- "$(dirname "$0")" && pwd)
          rest=$PATH
          while [ -n "$rest" ]; do
            dir=${rest%%:*}
            case $rest in
              *:*) rest=${rest#*:} ;;
              *) rest= ;;
            esac
            if [ "$dir" = "$selfdir" ]; then
              continue
            fi
            if [ -x "$dir/dotnet" ] && [ ! -d "$dir/dotnet" ]; then
              printf '%s\n' "$dir/dotnet"
              return 0
            fi
          done
          return 1
        }
        if [ "$1" = "--version" ]; then
          printf '%s\n' "SDK_VERSION"
          exit 0
        fi
        for arg in "$@"; do
          if [ "$arg" = "audit" ] || [ "$arg" = "precheck" ]; then
            real=$(real_dotnet) || { printf 'real dotnet missing\n'; exit 127; }
            exec "$real" "$@"
          fi
        done
        READ_COMMAND
        real=$(real_dotnet) || { printf 'real dotnet missing\n'; exit 127; }
        exec "$real" "$@"
        """.Replace("SDK_VERSION", sdk, StringComparison.Ordinal).Replace("READ_COMMAND", hold.ReadCommand, StringComparison.Ordinal);

    private static async Task<ToolRun> RunCheckWithFakeDotnetAsync(string root, string sdk, int sleepSeconds, int budgetSeconds)
    {
        var shimDir = Path.Combine(Path.GetTempPath(), "c1483-dotnet-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(shimDir);
        var shim = Path.Combine(shimDir, "dotnet");
        // The command hosts the audit as `dotnet <dll> audit` (the pre-check runs inside it). That launch is not the
        // evaluator (and this process starts it from its own PATH); the tool's own children get the shim first. Forward an
        // audit launch to the real dotnet and keep every other invocation slow.
        var sleep = sleepSeconds.ToString(CultureInfo.InvariantCulture);
        var shimBody = """
            #!/bin/sh
            if [ "$1" = "--version" ]; then
              printf '%s\n' "SDK_VERSION"
              exit 0
            fi
            for arg in "$@"; do
              if [ "$arg" = "audit" ]; then
                selfdir=$(CDPATH= cd -- "$(dirname "$0")" && pwd)
                rest=$PATH
                real=
                while [ -n "$rest" ]; do
                  dir=${rest%%:*}
                  case $rest in
                    *:*) rest=${rest#*:} ;;
                    *) rest= ;;
                  esac
                  if [ "$dir" = "$selfdir" ]; then
                    continue
                  fi
                  if [ -x "$dir/dotnet" ] && [ ! -d "$dir/dotnet" ]; then
                    real=$dir/dotnet
                    break
                  fi
                done
                if [ -z "$real" ]; then
                  printf 'real dotnet missing\n'
                  exit 127
                fi
                exec "$real" "$@"
              fi
            done
            if [ "SLEEP_SECONDS" != "0" ]; then
              sleep SLEEP_SECONDS
            fi
            printf 'refused\n'
            exit 1
            """.Replace("SDK_VERSION", sdk, StringComparison.Ordinal).Replace("SLEEP_SECONDS", sleep, StringComparison.Ordinal);
        shimBody.ShouldNotContain("approved", Case.Sensitive);
        await File.WriteAllTextAsync(shim, shimBody);
        File.SetUnixFileMode(shim, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var path = shimDir + ":" + Environment.GetEnvironmentVariable("PATH");
            return await RunGraphScriptAsync(root, ["--check", "--evaluation-budget-seconds", budgetSeconds.ToString(CultureInfo.InvariantCulture)],
                new Dictionary<string, string?> { ["PATH"] = path }, timeoutSeconds: 60);
        }
        finally
        {
            if (Directory.Exists(shimDir)) Directory.Delete(shimDir, recursive: true);
        }
    }

    [Test]
    [Arguments("10.0.300", null)]
    [Arguments("10.0.402", null)]
    [Arguments("10.0.403", null)]
    [Arguments("malformed-sdk", "SDK provenance")]
    [Arguments("digest", "digest")]
    [Arguments("pins", "pins SHA")]
    [Arguments("missing-line", "three lines")]
    public async Task EvaluationRecordPreservesSdkProvenanceWithoutBindingTheCheckingHost(string variant, string? refusal)
    {
        // Every case starts from the same updated fixture (one real -Update, shared); each still runs its own -Check.
        await using var repo = await UpdatedScriptRepoAsync(new()
        {
            ["App/App.csproj"] = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup></Project>""",
        });
        var recordPath = repo.Full("server/Application/Services/LandVerificationBuildGraph.evaluation.txt");
        var record = await File.ReadAllLinesAsync(recordPath);
        record[1] = refusal is null ? variant : record[1];
        if (variant == "malformed-sdk") record[1] = variant;
        if (variant == "digest") record[0] = new string('0', 64);
        if (variant == "pins") record[2] = new string('0', 40);
        if (variant == "missing-line") record = record[..2];
        await File.WriteAllLinesAsync(recordPath, record);

        var checkedRecord = await RunScriptAsync(repo.Root, "-Check");
        checkedRecord.ExitCode.ShouldBe(refusal is null ? 0 : 1, checkedRecord.Text);
        if (refusal is not null) checkedRecord.Text.ShouldContain(refusal);
    }

    // A fixture repository for the land-graph-audit command: the empty pins file and the staged tool copied to the default
    // bin-land-audit folder. It has no tool project, so the command uses that DLL as given and never rebuilds it.
    internal static async Task<AuditRepo> ScriptRepoAsync(Dictionary<string, string> files)
    {
        files[PinsFile] = "";
        var repo = await AuditRepo.CreateAsync(files);
        var output = repo.Full("tools/Antiphon.LandGraphAudit/bin-land-audit/Release/net10.0");
        Directory.CreateDirectory(output);
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(ToolDll())!))
            File.Copy(file, Path.Combine(output, Path.GetFileName(file)));
        return repo;
    }

    // The pre-check runs in-process: LandGraphPrecheck is the code the land-graph-precheck command runs through the
    // LandGraphAudit tool, and the graph tests above run the land-graph-audit command end to end.
    internal static async Task<ToolRun> RunPrecheckAsync(string root, string mode, string? manifestPath = null)
    {
        if (mode is not ("-Update" or "-Check")) throw new ArgumentOutOfRangeException(nameof(mode));
        return await Task.Run(() =>
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var code = Antiphon.LandGraphAudit.LandGraphPrecheck.Run(root, mode == "-Check", mode == "-Update", manifestPath, stdout, stderr);
            return new ToolRun(code, stdout.ToString() + stderr.ToString())
            {
                StandardOutput = stdout.ToString(),
                StandardError = stderr.ToString(),
            };
        }).WaitAsync(TimeSpan.FromSeconds(360));
    }

    // -Update on identical fixture files writes identical records (the fixture solution's project GUIDs come from
    // the project paths). A test that only needs an updated fixture as its starting point gets a fresh fixture with
    // the records of the first real -Update for those files; it still runs its own -Check. Tests about -Update
    // itself call RunScriptAsync directly.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<(byte[] Manifest, byte[] Evaluation)>>>
        UpdatedRecords = new(StringComparer.Ordinal);

    internal static async Task<AuditRepo> UpdatedScriptRepoAsync(Dictionary<string, string> files)
    {
        var key = string.Join("\0", files.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => f.Key + "\0" + f.Value));
        var records = await UpdatedRecords.GetOrAdd(key, _ => new Lazy<Task<(byte[], byte[])>>(async () =>
        {
            await using var first = await ScriptRepoAsync(new Dictionary<string, string>(files));
            var update = await RunScriptAsync(first.Root, "-Update");
            update.ExitCode.ShouldBe(0, update.Text);
            return (await File.ReadAllBytesAsync(first.Full(ManifestFile)), await File.ReadAllBytesAsync(first.Full(EvaluationFile)));
        })).Value;
        var repo = await ScriptRepoAsync(new Dictionary<string, string>(files));
        await File.WriteAllBytesAsync(repo.Full(ManifestFile), records.Manifest);
        await File.WriteAllBytesAsync(repo.Full(EvaluationFile), records.Evaluation);
        return repo;
    }

    // The audit's body runs in process where the command would run the tool as given: LandGraphAuditGate is the code the
    // land-graph-audit command runs through the LandGraphAudit tool's 'audit' command, with the pre-check in process and
    // the MSBuild evaluation as a child process (the staged tool DLL). The command only resolves the tool and passes the
    // gate's output and exit code through, so a call whose tool the command would rebuild or fail to find runs the command
    // itself in process (RunGraphScriptAsync), as do the end-to-end tests (the kill, timeout and land-refresh tests).
    internal static async Task<ToolRun> RunScriptAsync(string root, string mode, params string[] extra)
    {
        if (mode is not ("-Update" or "-Check")) throw new ArgumentOutOfRangeException(nameof(mode));
        if (extra.Length != 0 && (extra.Length != 2 || extra[0] != "-ToolPath"))
            throw new ArgumentException("unsupported audit arguments");
        var toolPath = extra.Length == 2 ? extra[1] : null;
        var tool = CurrentToolWithoutRebuild(root, toolPath);
        if (tool is null)
        {
            var arguments = new List<string> { mode == "-Check" ? "--check" : "--update" };
            if (toolPath is not null) arguments.AddRange(["--tool-path", toolPath]);
            return await RunGraphScriptAsync(root, arguments);
        }
        return await RunGateAsync(root, mode, tool);
    }

    private static async Task<ToolRun> RunGateAsync(string root, string mode, string tool)
    {
        var repoRoot = Path.GetFullPath(root).TrimEnd('\\', '/');
        return await Task.Run(() =>
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var code = Antiphon.LandGraphAudit.LandGraphAuditGate.Run(
                new(repoRoot, mode == "-Check", mode == "-Update", LandRefresh: false, tool), stdout, stderr);
            return new ToolRun(code, stdout.ToString() + stderr.ToString())
            {
                StandardOutput = stdout.ToString(),
                StandardError = stderr.ToString(),
            };
        }).WaitAsync(TimeSpan.FromSeconds(ToolCallerSeconds));
    }

    // Past the tool ceiling, so this wait does not end a pass the tool still allows.
    // EvaluationBudgetRefusesSlowDotnet and CopyTimeoutExits2NamesTheCopy still end a runaway.
    private static int ToolCallerSeconds => EvaluationBudget.ToolCeilingSeconds + 30;

    // LandAuditTool.Resolve's answer where it needs no rebuild: an explicit DLL that exists, or (a fixture, which has no
    // tool project) the copied bin-land-audit DLL. Anything else is the command's to resolve.
    private static string? CurrentToolWithoutRebuild(string root, string? toolPath)
    {
        var repoRoot = Path.GetFullPath(root).TrimEnd('\\', '/');
        if (!string.IsNullOrEmpty(toolPath))
        {
            var explicitPath = Path.GetFullPath(toolPath);
            return File.Exists(explicitPath) ? explicitPath : null;
        }

        if (File.Exists(Path.Combine(repoRoot, "tools", "Antiphon.LandGraphAudit", "Antiphon.LandGraphAudit.csproj"))) return null;
        var dll = Path.Combine(repoRoot, "tools", "Antiphon.LandGraphAudit", "bin-land-audit", "Release", "net10.0", "Antiphon.LandGraphAudit.dll");
        return File.Exists(dll) ? dll : null;
    }
}
