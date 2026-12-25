using System.Text.RegularExpressions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// Operator, 2026-12-25: every build writes the project's default output. Directory.Build.targets refuses a custom one when it
/// runs (AntiphonRefuseCustomBuildOutput); this scan refuses the command that would ask for one, in scripts, tools,
/// sources, images, workflows, project files and the live documents. It reads whole commands, not lines: a release workflow
/// once kept its -o on the fifth line of a continued build. A publish or pack directory is not a build output. Each
/// exception is listed with the number of its commands and its reason, so a new one in a listed file is refused too and a
/// removed one leaves the list.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class CustomBuildOutputGuardTests
{
    private const string InstalledTool = "installs a tool under bin-launcher or bin-land-audit, built aside because the running copy cannot be overwritten";
    private const string LandCache = "the landing server's build cache, outside the land worktree that is deleted after each land";
    private const string NativeExecutable = "a Linux apphost in a folder of the test project's own default output";

    private static readonly IReadOnlyDictionary<string, (int Commands, string Reason)> Allowed = new Dictionary<string, (int, string)>(StringComparer.Ordinal)
    {
        ["scripts/antiphon"] = (1, InstalledTool),
        ["scripts/antiphon.cmd"] = (1, InstalledTool),
        ["docs/testing-and-build.md"] = (1, InstalledTool),
        ["scripts/lib/antiphon-cli.ps1"] = (1, InstalledTool),
        ["scripts/lib/Antiphon.CliLauncher/CliEntry.cs"] = (1, InstalledTool),
        ["scripts/lib/Antiphon.CliLauncher/CliPublisher.cs"] = (1, InstalledTool),
        ["scripts/lib/Antiphon.Nightly/LandAuditTool.cs"] = (1, InstalledTool),
        ["server/Infrastructure/Verification/CheckpointValidatorCommand.cs"] = (1, InstalledTool),
        ["server/Application/Services/AgentTaskLandService.cs"] = (3, LandCache),
        ["tests/Antiphon.Agents.Codex.Tests/Antiphon.Agents.Codex.Tests.csproj"] = (1, NativeExecutable),
        ["tests/Antiphon.Agents.Pty.Tests/Antiphon.Agents.Pty.Tests.csproj"] = (2, NativeExecutable),
        ["tests/Antiphon.E2E/Antiphon.E2E.csproj"] = (1, NativeExecutable),
        ["tests/Antiphon.PtyHost.Tests/Antiphon.PtyHost.Tests.csproj"] = (1, NativeExecutable),
        ["tests/Antiphon.Server.Herdr.Tests/Antiphon.Server.Herdr.Tests.csproj"] = (1, NativeExecutable),
        ["tests/Antiphon.SessionRunner.Tests/Antiphon.SessionRunner.Tests.csproj"] = (1, NativeExecutable),
        ["tests/Antiphon.Tests/Antiphon.Tests.csproj"] = (3, NativeExecutable),
        ["tests/Shared/OwnedPtyHost.targets"] = (1, NativeExecutable),
    };

    // A property on a command line or in an MSBuild task, the artifacts switch, or an element of a project file.
    private static readonly Regex CustomProperty = new(
        "[:;\"\\s](?:OutputPath|OutDir|BaseOutputPath|ArtifactsPath)=(?![\"\\s=])"
        + "|--artifacts-path"
        + "|<(?:OutputPath|OutDir|BaseOutputPath|ArtifactsPath)>",
        RegexOptions.CultureInvariant);

    // -o or --output of a build or a test run. What follows a bare -- belongs to the program that dotnet run starts.
    private static readonly Regex BuildWithOutput = new(
        "(?:(?<![\\w-])build(?![\\w-])|\\bdotnet[\"',\\s]+test\\b)(?:(?!\\s--\\s).)*[\"'\\s,](?:-o|--output)(?=[\"'\\s,=:])", RegexOptions.CultureInvariant);

    private static readonly Regex DockerBuild = new(@"\bdocker(?:\.exe)?\s+(?:build|buildx|compose)\b", RegexOptions.CultureInvariant);
    private static readonly Regex Separator = new(@"&&|\|\|?|;", RegexOptions.CultureInvariant);

    private static readonly Regex Code = new(@"\.(cs|ps1|psm1|sh|cmd|bat|cjs|mjs|js|yml|yaml)$|(^|/)Dockerfile[^/]*$|^scripts/antiphon$", RegexOptions.CultureInvariant);
    private static readonly Regex Project = new(@"\.(csproj|props|targets|rsp|pubxml)$", RegexOptions.CultureInvariant);
    private static readonly Regex Comment = new(@"^\s*(//|#|<!--|rem\s)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // Documents that people and agents follow. Plans, investigations, cards, epics and notes are records of their day.
    private static readonly Regex LiveDocument = new(
        @"^(?!docs/(superpowers|investigations|cards|plans|release-notes|rc-cut-plan|ux-review|ui-screenshots)/|.*/epics/)"
        + @"(docs/|server/Bundles/|samples/|\.claude/skills/antiphon-[^/]+/|[^/]+$).*\.md$|^[^/]+\.md$", RegexOptions.CultureInvariant);

    // The rule itself.
    private const string Owner = "Directory.Build.targets";

    [Test]
    public void No_script_tool_source_project_or_live_document_asks_for_a_custom_build_output()
    {
        var root = Root();
        var found = Files(root).Select(path => (Path: path, Commands: Refused(path, File.ReadAllText(Path.Combine(root, path)))))
            .Where(file => file.Commands.Count > 0).ToArray();

        var problems = found.Where(file => !Allowed.TryGetValue(file.Path, out var allowed) || allowed.Commands != file.Commands.Count)
            .Select(file => file.Path + (Allowed.TryGetValue(file.Path, out var allowed) ? $" ({file.Commands.Count} commands, {allowed.Commands} listed)" : "")
                + ":\n  " + string.Join("\n  ", file.Commands))
            .Concat(Allowed.Keys.Except(found.Select(file => file.Path)).Select(path => path + ": listed, but asks for none any more"));

        problems.ShouldBeEmpty("build into the project's default output; a real exception needs a path that "
            + "Directory.Build.targets names and an entry here with its reason");
    }

    [Test]
    [Arguments("dotnet build X.csproj --property:OutputPath=bin-x/", true)]
    [Arguments("\"build\", project, \"-o\", output", true)]
    [Arguments("dotnet build X.csproj --output out", true)]
    [Arguments("dotnet run --project X --artifacts-path a", true)]
    [Arguments("  <OutputPath>bin-x/</OutputPath>", true)]
    [Arguments("Targets=\"Build\" Properties=\"Configuration=Debug;OutDir=x/\"", true)]
    [Arguments("dotnet publish X.csproj -c Release -o /publish", false)]
    [Arguments("OutputPath = flags.Value(\"--output-path\", \"\");", false)]
    [Arguments("dotnet build X.csproj -c Release --nologo", false)]
    [Arguments("// dotnet build --artifacts-path was used here", false)]
    [Arguments("dotnet pack X.csproj -c Release -o out", false)]
    [Arguments("dotnet build X.csproj -c Release && dotnet publish X.csproj -o out", false)]
    [Arguments("dotnet publish X.csproj -o out && dotnet build Y.csproj -o other", true)]
    [Arguments("dotnet build X.csproj --output=out", true)]
    [Arguments("dotnet test X.csproj -o out", true)]
    [Arguments("dotnet run --project build -- -o report", false)]
    [Arguments("docker build -o out .", false)]
    [Arguments("dotnet ef migrations script 0 --no-build --output schema.sql", false)]
    public void Recognizes_a_custom_output(string line, bool expected) => (Refused("tool.cs", line).Count > 0).ShouldBe(expected);

    // Each language's own way to spread one command over several lines.
    [Test]
    [Arguments("shell", "run.sh", "dotnet build X -c Release \\\n  --no-restore \\\n  -o out", 1)]
    [Arguments("shell, publish", "run.sh", "dotnet publish X -c Release \\\n  -o out", 0)]
    [Arguments("shell array", "run.sh", "args=(build X\n  -c Release\n  -o out)\ndotnet \"${args[@]}\"", 1)]
    [Arguments("Dockerfile", "docker/Dockerfile", "RUN dotnet build X \\\n && dotnet publish Y \\\n -o /out", 0)]
    [Arguments("PowerShell", "run.ps1", "dotnet build X `\n  -c Release `\n  -o out", 1)]
    [Arguments("PowerShell array", "run.ps1", "$arguments = @('build', $project,\n  '-c', 'Release',\n  '-o', $out)\ndotnet @arguments", 1)]
    [Arguments("PowerShell array without commas", "run.ps1", "$arguments = @(\n  'build'\n  $project\n  '-o'\n  $out\n)\ndotnet @arguments", 1)]
    [Arguments("batch", "run.cmd", "dotnet build X ^\r\n  -c Release ^\r\n  --output out", 1)]
    [Arguments("C# array", "Tool.cs", "string[] args =\n[\n    \"build\", project,\n    \"-o\", output,\n];", 1)]
    [Arguments("YAML literal", "ci.yml", "jobs:\n  a:\n    steps:\n      - run: |\n          dotnet build X \\\n            -o out\n          dotnet out/X.dll", 1)]
    [Arguments("YAML literal, two commands", "ci.yml", "      - run: |\n          dotnet build X\n          dotnet pack X -o out", 0)]
    [Arguments("YAML folded", "ci.yml", "      - run: >\n          dotnet build X\n          -c Release\n          -o out", 1)]
    [Arguments("YAML folded, stripped", "ci.yml", "      - name: Build\n        run: >-\n          dotnet build X\n          -o out\n      - name: Next", 1)]
    [Arguments("YAML plain", "ci.yml", "      - run: dotnet build X\n          -c Release\n          -o out", 1)]
    [Arguments("YAML folded pack", "ci.yml", "      - run: >\n          dotnet pack X\n          -o out", 0)]
    [Arguments("document, fenced", "docs/x.md", "Build it:\n```bash\ndotnet build X \\\n  -o out\n```", 1)]
    [Arguments("document, inline", "docs/x.md", "Run `dotnet build X -o out` first.", 1)]
    [Arguments("document, prose", "docs/x.md", "A build with `-o` or `--output` is refused.", 0)]
    public void Reads_a_command_over_all_its_lines(string style, string path, string text, int expected) =>
        Refused(path, text).Count.ShouldBe(expected, style);

    // The build that this guard missed while it read single lines (.github/workflows/publish-nuget.yml until 2026-12-26).
    [Test]
    public void The_missed_release_workflow_build_is_reported() => Refused(".github/workflows/publish-nuget.yml", """
              - name: Restore EchoGateway from nuget.org and self-test
                run: |
                  set -euo pipefail
                  PROOF_OUT="$RUNNER_TEMP/nuget-proof/out"
                  dotnet build samples/EchoGateway -c Release \
                    -p:UsePublishedPackages=true \
                    -p:AntiphonMessagingVersion="$VERSION" \
                    --no-restore \
                    -o "$PROOF_OUT"
                  dotnet "$PROOF_OUT/EchoGateway.dll" --self-test
        """).ShouldHaveSingleItem().ShouldContain("samples/EchoGateway");

    private static List<string> Refused(string path, string text) =>
        [.. Commands(path, text).Where(command => CustomProperty.IsMatch(command)
            || Separator.Split(command).Any(part => BuildWithOutput.IsMatch(part) && !DockerBuild.IsMatch(part)))];

    /// <summary>The file's commands, each on one line however its language spread it. Comment lines are left out.</summary>
    private static IEnumerable<string> Commands(string path, string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        if (path.EndsWith(".md", StringComparison.Ordinal))
            lines = DocumentCommands(lines).ToArray();
        var yaml = path.EndsWith(".yml", StringComparison.Ordinal) || path.EndsWith(".yaml", StringComparison.Ordinal);
        var literal = -1; // the indent of the key whose | block is being read
        for (var i = 0; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i]) || Comment.IsMatch(lines[i]))
                continue;
            var command = lines[i];
            if (literal >= 0 && Indent(command) <= literal)
                literal = -1;
            if (yaml && literal < 0 && Regex.Match(command, @"^(\s*(?:-\s+)?)[\w.-]+:\s+(\S.*)$") is { Success: true } key)
            {
                if (key.Groups[2].Value.StartsWith('|'))
                    literal = Indent(command);
                else
                    // A folded (>) or plain value goes on over every deeper line.
                    while (i + 1 < lines.Length && Indent(lines[i + 1]) > key.Groups[1].Length)
                        command += " " + lines[++i].Trim();
            }

            // The limit ends a command that only looks unfinished, such as a bracket inside a string.
            for (var joined = 0; joined < 80 && i + 1 < lines.Length && Unfinished(path, command); joined++)
                if (!Comment.IsMatch(lines[++i]))
                    command = command.TrimEnd().TrimEnd('\\', '`', '^') + " " + lines[i].Trim();
            yield return command.Trim();
        }
    }

    private static bool Unfinished(string path, string command)
    {
        var end = command.TrimEnd();
        // In C# and JavaScript only an open list goes on. A shell also has an escaped line end and an open array.
        if (Regex.IsMatch(path, @"\.(cs|cjs|mjs|js|ps1|psm1|md)$") && end.Length > 0 && end[^1] is ',' or '[' or '(')
            return true;
        if (Regex.IsMatch(path, @"\.(cs|cjs|mjs|js)$"))
            return end.EndsWith('=');
        return command.Length > 0 && command[^1] is '\\' or '`' or '^'
            || Regex.IsMatch(command, @"@\(|=\(") && command.Count(c => c == '(') > command.Count(c => c == ')');
    }

    // A document's commands are its fenced lines and the inline code that starts with dotnet; prose is not a command.
    private static IEnumerable<string> DocumentCommands(string[] lines)
    {
        var fenced = false;
        foreach (var line in lines)
            if (Regex.IsMatch(line, @"^\s*(```|~~~)"))
                fenced = !fenced;
            else if (fenced)
                yield return line;
            else
                foreach (Match code in Regex.Matches(line, "`(dotnet [^`]+)`"))
                    yield return code.Groups[1].Value;
    }

    private static int Indent(string line) => string.IsNullOrWhiteSpace(line) ? int.MaxValue : line.Length - line.TrimStart().Length;

    private static IEnumerable<string> Files(string root)
    {
        foreach (var top in new[] { "scripts", "tools", "src", "server", "docker", ".github", "tests", "samples", "docs", ".claude/skills" })
        {
            var start = Path.Combine(root, top);
            if (!Directory.Exists(start)) continue;
            var pending = new Stack<string>([start]);
            while (pending.TryPop(out var directory))
            {
                foreach (var child in Directory.EnumerateDirectories(directory))
                    if (!Skipped(Path.GetFileName(child)) && Relative(root, child) != "server/Migrations")
                        pending.Push(child);
                foreach (var file in Directory.EnumerateFiles(directory).Select(file => Relative(root, file)))
                    // Test sources hold command lines as data; their project files and scripts build.
                    if (Project.IsMatch(file) || Code.IsMatch(file) && !(top == "tests" && file.EndsWith(".cs", StringComparison.Ordinal))
                        || LiveDocument.IsMatch(file))
                        yield return file;
            }
        }

        foreach (var file in Directory.EnumerateFiles(root).Select(file => Relative(root, file)))
            if (file != Owner && (Project.IsMatch(file) || Code.IsMatch(file) || LiveDocument.IsMatch(file)))
                yield return file;
    }

    // Build outputs, dependencies and recorded fixtures.
    private static bool Skipped(string name) =>
        name is "bin" or "obj" or "node_modules" or "fixtures" or "Fixtures" or "__tests__" or "workspace" || name.StartsWith("bin-", StringComparison.Ordinal);

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static string Root()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Antiphon.sln")))
                return directory.FullName;
        throw new DirectoryNotFoundException("Repository root was not found.");
    }
}
