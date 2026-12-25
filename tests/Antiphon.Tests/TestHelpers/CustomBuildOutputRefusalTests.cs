using System.Diagnostics;
using System.Xml.Linq;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// Operator, 2026-12-25: Directory.Build.targets fails a build whose output is not the project's own bin/. The real target
// decides on OutDir, so one MSBuild process asks it about every form on one small project. Four real command lines are the
// contract: what the command line sets reaches the target. A <root> is the fixture folder.
[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class CustomBuildOutputRefusalTests
{
    private const string Refusal = "Custom build outputs are not allowed in this repository";

    /// <param name="Name">Names the case in the driver project, in the build text and in a failure.</param>
    /// <param name="Properties">The global properties the build has.</param>
    /// <param name="OutDir">The output they give, relative to the project.</param>
    private sealed record OutputCase(string Name, string Properties, string OutDir);

    private static readonly OutputCase[] RefusedForms =
    [
        new("OutputPath", "OutputPath=bin-x/", "bin-x/"),
        new("OutDir", "OutDir=out/", "out/"),
        new("BaseOutputPath", "BaseOutputPath=based/", "based/Debug/net9.0/"),
        new("dotnet build -o", "OutputPath=<root>/dash-o/;_CommandLineDefinedOutputPath=true", "<root>/dash-o/"),
        new("--artifacts-path", "ArtifactsPath=<root>/artifacts", "<root>/artifacts/bin/App/debug/"),
        new("the bin folder of another project", "OutDir=<root>/Other/bin/Debug/net9.0/", "<root>/Other/bin/Debug/net9.0/"),
        new("a folder whose name only starts with bin", "OutputPath=binaries/", "binaries/"),
        new("a folder whose name only starts with an exception", "OutDir=<root>/bin-launcher-old/", "<root>/bin-launcher-old/"),
    ];

    private static readonly OutputCase[] AcceptedForms =
    [
        new("the default output", "Configuration=Debug", "bin/Debug/net9.0/"),
        new("the default Release output", "Configuration=Release", "bin/Release/net9.0/"),
        new("bin-launcher", "ArtifactsPath=<root>/bin-launcher/tool/build", "<root>/bin-launcher/tool/build/bin/App/debug/"),
        new("bin-land-audit", "OutputPath=<root>/bin-land-audit/build-1/out/", "<root>/bin-land-audit/build-1/out/"),
        new("land-verify", "ArtifactsPath=<root>/antiphon/land-verify/v1/a", "<root>/antiphon/land-verify/v1/a/bin/App/debug/"),
        new("antiphon-land-verify-", "ArtifactsPath=<root>/antiphon-land-verify-1", "<root>/antiphon-land-verify-1/bin/App/debug/"),
        new("antiphon-land-cold-", "ArtifactsPath=<root>/antiphon-land-cold-1", "<root>/antiphon-land-cold-1/bin/App/debug/"),
        new("ptyhost-native", "OutDir=<root>/Tests/bin/Debug/net9.0/ptyhost-native/", "<root>/Tests/bin/Debug/net9.0/ptyhost-native/"),
        new("fake-native-", "OutDir=<root>/Tests/bin/Debug/net9.0/fake-native-claude/", "<root>/Tests/bin/Debug/net9.0/fake-native-claude/"),
    ];

    [Test]
    [Timeout(180_000)]
    public async Task Every_custom_output_is_refused_and_only_the_default_and_the_named_exceptions_pass(CancellationToken cancellationToken)
    {
        await WithFixture(async root =>
        {
            await WriteDriverAsync(root);
            var build = await RunAsync(root, "msbuild Cases.proj", cancellationToken);
            var text = build.Text.Replace('\\', '/');

            // PrepareForBuild creates the output folder, so the folder says that the case had the output it names.
            List<string> wrong = [];
            foreach (var form in RefusedForms)
            {
                if (!text.Contains($"would be built into '{Rooted(root, form.OutDir)}'. {Refusal}", StringComparison.Ordinal))
                    wrong.Add($"{form.Name}: no refusal names {form.OutDir}");
                if (text.Contains($"accepted [{form.Name}]", StringComparison.Ordinal))
                    wrong.Add($"{form.Name}: accepted, must be refused");
                if (Directory.Exists(FullPath(root, form.OutDir)))
                    wrong.Add($"{form.Name}: refused only after {form.OutDir} was created");
            }

            foreach (var form in AcceptedForms)
            {
                if (!text.Contains($"accepted [{form.Name}]", StringComparison.Ordinal))
                    wrong.Add($"{form.Name}: not accepted");
                if (!Directory.Exists(FullPath(root, form.OutDir)))
                    wrong.Add($"{form.Name}: {form.OutDir} was not created");
            }

            wrong.ShouldBeEmpty(string.Join(Environment.NewLine, wrong) + Environment.NewLine + build.Text);
        });
    }

    [Test]
    [Timeout(300_000)]
    public async Task The_command_lines_reach_the_check(CancellationToken cancellationToken)
    {
        await WithFixture(async root =>
        {
            foreach (var refused in new[] { "build App/App.csproj -o <root>/out", "build App/App.csproj --property:OutputPath=bin-x/" })
            {
                var build = await RunAsync(root, refused, cancellationToken);
                build.Exit.ShouldNotBe(0, refused + Environment.NewLine + build.Text);
                build.Text.ShouldContain(Refusal, customMessage: refused);
                Directory.EnumerateFiles(root, "App.dll", SearchOption.AllDirectories).ShouldBeEmpty(refused);
            }

            foreach (var (accepted, output) in new[]
                     {
                         ("build App/App.csproj", "App/bin/Debug/net9.0"),
                         ("publish App/App.csproj -c Release -o <root>/published", "published"),
                     })
            {
                var build = await RunAsync(root, accepted, cancellationToken);
                build.Exit.ShouldBe(0, accepted + Environment.NewLine + build.Text);
                File.Exists(Path.Combine(root, output, "App.dll")).ShouldBeTrue(accepted + Environment.NewLine + build.Text);
            }
        });
    }

    private static string Rooted(string root, string value) => value.Replace("<root>", root.Replace('\\', '/'), StringComparison.Ordinal);

    private static string FullPath(string root, string outDir) => Path.GetFullPath(Rooted(root, outDir), Path.Combine(root, "App"));

    /// <summary>One project that prepares App for a build once per case. A refused case does not stop the next one.</summary>
    private static Task WriteDriverAsync(string root)
    {
        var cases = RefusedForms.Concat(AcceptedForms).Select(form => new XElement("OutputCase",
            new XAttribute("Include", form.Name), new XElement("Set", Rooted(root, form.Properties))));
        var driver = new XElement("Project", new XAttribute("DefaultTargets", "Cases"),
            new XElement("ItemGroup", cases),
            new XElement("Target", new XAttribute("Name", "Cases"),
                new XElement("MSBuild",
                    new XAttribute("Projects", "App/App.csproj"),
                    new XAttribute("Targets", "ReportAccepted"),
                    new XAttribute("Properties", "OutputCaseName=%(OutputCase.Identity);%(OutputCase.Set)"),
                    new XAttribute("ContinueOnError", "true"))));
        return File.WriteAllTextAsync(Path.Combine(root, "Cases.proj"), driver.ToString());
    }

    private static async Task WithFixture(Func<string, Task> body)
    {
        var root = Directory.CreateTempSubdirectory("custom-output-").FullName;
        try
        {
            var target = XDocument.Load(Path.Combine(RepoRoot(), "Directory.Build.targets")).Descendants("Target")
                .Single(element => (string?)element.Attribute("Name") == "AntiphonRefuseCustomBuildOutput");
            var report = new XElement("Target", new XAttribute("Name", "ReportAccepted"), new XAttribute("DependsOnTargets", "PrepareForBuild"),
                new XElement("Message", new XAttribute("Importance", "high"), new XAttribute("Text", "accepted [$(OutputCaseName)]")));
            await File.WriteAllTextAsync(Path.Combine(root, "Directory.Build.props"), "<Project />");
            await File.WriteAllTextAsync(Path.Combine(root, "Directory.Build.targets"), new XElement("Project", target, report).ToString());
            Directory.CreateDirectory(Path.Combine(root, "App"));
            await File.WriteAllTextAsync(Path.Combine(root, "App", "App.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup></Project>");
            await File.WriteAllTextAsync(Path.Combine(root, "App", "Value.cs"), "namespace App; public static class Value { public static int One => 1; }");
            await body(root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<(int Exit, string Text)> RunAsync(string root, string arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var argument in arguments.Split(' '))
            start.ArgumentList.Add(argument.Replace("<root>", root.Replace('\\', '/')));
        foreach (var argument in new[] { "--nologo", "-nodeReuse:false", "-tl:off", "-v:minimal" })
            start.ArgumentList.Add(argument);
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet did not start");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        return (process.ExitCode, await stdout + await stderr);
    }

    private static string RepoRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Antiphon.sln")))
                return directory.FullName;
        throw new InvalidOperationException("repository root not found above " + AppContext.BaseDirectory);
    }
}
