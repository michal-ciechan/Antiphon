using System.IO.Abstractions;
using Antiphon.Nightly;
using Antiphon.Tests.Application;
using Antiphon.Tests.Scripts.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-1586: the linked-input guard (Antiphon.Nightly.ServerDockerInputs, the check-server-docker-inputs command that replaced
/// scripts/check-server-docker-inputs.ps1 in unit 46 of the 2026-11-22 plan) in process on offline fixture trees. The twelve
/// cases of the deleted driver scripts/test-server-docker-inputs.ps1 keep their trees and exit codes; the rest pin the COPY
/// forms and refusals the guard reads. No Docker, network or application host.
/// </summary>
[Category("Unit")]
public sealed class ServerDockerInputsTests
{
    private const string ServerProject = """<Project><ItemGroup><Compile Include="../scripts/lib/Server.cs" Link="Server.cs" /></ItemGroup></Project>""";

    [Test]
    public void Published_server_and_runner_projects_have_all_inputs_before_publish()
    {
        var run = Check(DelegateScriptRunner.RepoRoot);
        run.Exit.ShouldBe(ServerDockerInputs.Complete, run.Output);
    }

    [Test]
    [Arguments("Directory.Build.props", """<Import Project="$(MSBuildThisFileDirectory)required.props" />""", "required.props", "<Project />")]
    [Arguments("Directory.Build.targets", """<ItemGroup><EmbeddedResource Include="$(MSBuildThisFileDirectory)required.txt" /></ItemGroup>""", "required.txt", "resource")]
    [Arguments("src/Directory.Build.props", """<Import Project="$(MSBuildThisFileDirectory)required.props" />""", "src/required.props", "<Project />")]
    public void Applicable_build_files_are_read_and_resolve_paths_from_their_directory(string buildFile, string body, string input, string content)
    {
        WithFixture(root =>
        {
            Write(root, "COPY scripts/lib/*.cs scripts/lib/\nCOPY Directory.Build.* ./", ignore: input);
            File.WriteAllText(Path.Combine(root, buildFile), $"<Project>{body}</Project>");
            File.WriteAllText(Path.Combine(root, input), content);
            var run = Check(root);
            run.Exit.ShouldBe(ServerDockerInputs.Missing, run.Output);
            run.Lines.ShouldContain($"DOCKER INPUT missing {input} (dockerignore excludes input)");
        });
    }

    [Test]
    [Arguments("Directory.Packages.props")]
    [Arguments("NuGet.config")]
    public void Root_restore_inputs_need_a_copy(string input)
    {
        WithFixture(root =>
        {
            Write(root, "COPY scripts/lib/*.cs scripts/lib/");
            File.WriteAllText(Path.Combine(root, input), "<configuration />");
            var run = Check(root);
            run.Exit.ShouldBe(ServerDockerInputs.Missing, run.Output);
            run.Lines.ShouldContain($"DOCKER INPUT missing {input} (no COPY to /src/{input} before publish)");
        });
    }

    [Test]
    public void Build_file_discovery_stops_at_the_nearest_file_of_each_kind()
    {
        WithFixture(root =>
        {
            Write(root, "COPY scripts/lib/*.cs scripts/lib/");
            foreach (var directory in new[] { "server", "src" })
                File.WriteAllText(Path.Combine(root, directory, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(root, "Directory.Build.props"), "<shadowed>");
            var run = Check(root);
            run.Exit.ShouldBe(ServerDockerInputs.Complete, run.Output);
        });
    }

    [Test]
    [Arguments("""<Import Project="$(MSBuildThisFileDirectory)optional.props" Condition="Exists('$(MSBuildThisFileDirectory)optional.props')" />""", 0, "missing=0")]
    [Arguments("""<Import Project="$(MSBuildThisFileDirectory)optional.props" Condition="Exists('$(MSBuildThisFileDirectory)different.props')" />""", 1, "optional.props (source absent)")]
    [Arguments("""<Import Project="$(OtherDirectory)optional.props" Condition="Exists('$(OtherDirectory)optional.props')" />""", 2, "Dynamic Import Project")]
    [Arguments("""<ItemGroup Condition="'$([System.IO.Path]::GetDirectoryName($(MSBuildProjectDirectory)))' == '$(MSBuildThisFileDirectory)tests'"><Compile Include="$(Unknown)/Test.cs" /></ItemGroup>""", 0, "missing=0")]
    [Arguments("""<ItemGroup Condition="'$(Configuration)' == 'Release'"><Compile Include="$(Unknown)/Prod.cs" /></ItemGroup>""", 2, "Dynamic Compile Include")]
    public void Build_files_admit_only_the_supported_condition_and_property_forms(string body, int expected, string output)
    {
        WithFixture(root =>
        {
            Write(root, "COPY scripts/lib/*.cs scripts/lib/\nCOPY Directory.Build.targets ./");
            File.WriteAllText(Path.Combine(root, "Directory.Build.targets"), $"<Project>{body}</Project>");
            var run = Check(root);
            run.Exit.ShouldBe(expected, run.Output);
            run.Output.ShouldContain(output);
        });
    }

    [Test]
    [Arguments("Compile")]
    [Arguments("AdditionalFiles")]
    public void A_projects_local_non_resource_include_is_outside_the_guard(string kind)
    {
        WithFixture(root =>
        {
            Write(root, "COPY scripts/lib/*.cs scripts/lib/", ignore: "server/Local.txt", serverProject:
                $"<Project><ItemGroup><{kind} Include=\"Local.txt\" /><Compile Include=\"../scripts/lib/Server.cs\" /></ItemGroup></Project>");
            File.WriteAllText(Path.Combine(root, "server/Local.txt"), "local");
            var run = Check(root);
            run.Exit.ShouldBe(ServerDockerInputs.Complete, run.Output);
        });
    }

    [Test]
    public void Referenced_project_import_and_embedded_resource_need_server_copies()
    {
        WithFixture(root =>
        {
            Write(root, "COPY scripts/lib/*.cs scripts/lib/");
            File.WriteAllText(Path.Combine(root, "src/Helper/Helper.csproj"),
                """<Project><Import Project="../../rules.props" /></Project>""");
            File.WriteAllText(Path.Combine(root, "rules.props"),
                """<Project><ItemGroup><EmbeddedResource Include="..\..\rules.txt" Link="local.txt" /></ItemGroup></Project>""");
            File.WriteAllText(Path.Combine(root, "rules.txt"), "required");
            var run = Check(root);
            run.Exit.ShouldBe(ServerDockerInputs.Missing);
            run.Lines.ShouldContain("DOCKER INPUT missing rules.props (no COPY to /src/rules.props before publish)");
            run.Lines.ShouldContain("DOCKER INPUT missing rules.txt (no COPY to /src/rules.txt before publish)");
        });
    }

    [Test]
    public void Runner_checks_every_publish_with_its_own_context_and_copy_rules()
    {
        WithFixture(root =>
        {
            Write(root, "COPY scripts/lib/*.cs scripts/lib/");
            var runner = Path.Combine(root, "docker/session-runner-grok/Dockerfile");
            File.AppendAllText(runner, " && dotnet publish src/Helper/Helper.csproj\n");
            File.WriteAllText(runner + ".dockerignore", "scripts/lib/Helper.cs\n");
            var run = Check(root);
            run.Exit.ShouldBe(ServerDockerInputs.Missing);
            run.Lines.ShouldContain("DOCKER INPUT missing docker/session-runner-grok/Dockerfile: scripts/lib/Helper.cs (dockerignore excludes input)");

            File.WriteAllText(runner + ".dockerignore", "");
            File.WriteAllText(runner, File.ReadAllText(runner).Replace("COPY . .", "COPY src/ src/"));
            run = Check(root);
            run.Exit.ShouldBe(ServerDockerInputs.Missing);
            run.Lines.ShouldContain("DOCKER INPUT missing docker/session-runner-grok/Dockerfile: scripts/lib/Helper.cs (no COPY to /src/scripts/lib/Helper.cs before publish)");
        });
    }

    [Test]
    [Arguments("missing-copy", "", 1, "", "", "", false)]
    [Arguments("glob-copy", "COPY scripts/lib/*.cs scripts/lib/", 0, "", "", "", false)]
    [Arguments("directory-copy", "COPY scripts/lib/ scripts/lib/", 0, "", "", "", false)]
    [Arguments("json-copy", """COPY ["scripts/lib/Server.cs", "scripts/lib/Helper.cs", "scripts/lib/"]""", 0, "", "", "", false)]
    [Arguments("wrong-destination", "COPY scripts/lib/*.cs other/", 1, "", "", "", false)]
    [Arguments("wrong-stage", "", 1, "", "FROM sdk AS other\nWORKDIR /src\nCOPY scripts/lib/*.cs scripts/lib/", "", false)]
    [Arguments("after-publish", "", 1, "", "", "COPY scripts/lib/*.cs scripts/lib/", false)]
    [Arguments("ignored-source", "COPY scripts/lib/*.cs scripts/lib/", 1, "**/*.cs", "", "", false)]
    [Arguments("reincluded-source", "COPY scripts/lib/*.cs scripts/lib/", 0, "**/*.cs\n!scripts/lib/*.cs", "", "", false)]
    [Arguments("excluded-parent", "COPY scripts/lib/*.cs scripts/lib/", 1, "scripts/\n!scripts/lib/*.cs", "", "", false)]
    [Arguments("missing-source", "COPY scripts/lib/*.cs scripts/lib/", 1, "", "", "", true)]
    [Arguments("unsupported-copy-option", "COPY --exclude=*.cs scripts/lib/ scripts/lib/", 2, "", "", "", false)]
    public void Driver_cases_keep_their_exit_codes(string name, string copy, int expected, string ignore, string before, string after, bool missingSource)
    {
        WithFixture(root =>
        {
            Write(root, copy, ignore: ignore, before: before, after: after, missingSource: missingSource);
            var run = Check(root);
            run.Exit.ShouldBe(expected, name + "\n" + run.Output);
            if (expected == 1) run.Output.ShouldContain("DOCKER INPUT missing scripts/lib/");
            if (expected == 2) run.Lines.ShouldHaveSingleItem().ShouldStartWith("DOCKER INPUT error: ");
            else run.Lines.Last().ShouldStartWith("DOCKER INPUT projects=3 linked=2 missing=" + (run.Lines.Length - 1));
        });
    }

    [Test]
    public void Each_missing_input_names_its_reason_in_path_order()
    {
        WithFixture(root =>
        {
            Write(root, "COPY scripts/lib/Server.cs scripts/lib/", ignore: "scripts/lib/Server.cs", missingSource: true);
            var run = Check(root);
            run.Exit.ShouldBe(ServerDockerInputs.Missing);
            run.Lines.ShouldBe([
                "DOCKER INPUT missing scripts/lib/Helper.cs (source absent)",
                "DOCKER INPUT missing scripts/lib/Server.cs (dockerignore excludes input)",
                "DOCKER INPUT projects=3 linked=2 missing=2",
            ]);

            Write(root, "COPY scripts/lib/*.cs other/");
            Check(root).Lines.ShouldBe([
                "DOCKER INPUT missing scripts/lib/Helper.cs (no COPY to /src/scripts/lib/Helper.cs before publish)",
                "DOCKER INPUT missing scripts/lib/Server.cs (no COPY to /src/scripts/lib/Server.cs before publish)",
                "DOCKER INPUT projects=3 linked=2 missing=2",
            ]);
        });
    }

    [Test]
    [Arguments("COPY . .", "WORKDIR /src", 0)]
    [Arguments("COPY scripts/lib/*.cs scripts/lib/", "WORKDIR /\nWORKDIR src", 0)]
    [Arguments("COPY --chown=1000:1000 --chmod=644 scripts/lib/ scripts/lib/", "WORKDIR /src", 0)]
    [Arguments("COPY scripts/lib/Server.cs scripts/lib/Helper.cs scripts/lib", "WORKDIR /src", 0)]
    [Arguments("COPY scripts/lib/Server.cs \\\n  scripts/lib/Helper.cs \\\n  scripts/lib/", "WORKDIR /src", 0)]
    [Arguments("COPY \"scripts/lib/Server.cs\" \"scripts/lib/Helper.cs\" scripts/lib/", "WORKDIR /src", 0)]
    [Arguments("COPY scripts/**/*.cs scripts/lib/", "WORKDIR /src", 0)]
    [Arguments("COPY scripts/lib/?elper.cs scripts/lib/Server.cs scripts/lib/", "WORKDIR /src", 0)]
    [Arguments("COPY --from=other /x scripts/lib/", "WORKDIR /src", 1)]
    [Arguments("COPY scripts/lib/Server.cs scripts/lib/Server.cs", "WORKDIR /src", 1)]
    [Arguments("COPY $SRC scripts/lib/", "WORKDIR /src", 2)]
    [Arguments("COPY scripts/lib/", "WORKDIR /src", 2)]
    [Arguments("""COPY ["scripts/lib/Server.cs", 1, "scripts/lib/"]""", "WORKDIR /src", 2)]
    [Arguments("""COPY ["scripts/lib/Server.cs", "scripts/lib/" """, "WORKDIR /src", 2)]
    public void Copy_forms_resolve_against_the_workdir(string copy, string workdir, int expected)
    {
        WithFixture(root =>
        {
            Write(root, copy, workdir: workdir);
            var run = Check(root);
            run.Exit.ShouldBe(expected, copy + "\n" + run.Output);
        });
    }

    [Test]
    public void Stage_and_instructions_match_without_case_and_a_missing_stage_or_publish_fails_closed()
    {
        WithFixture(root =>
        {
            Write(root, "copy scripts/lib/*.cs scripts/lib/", stage: "from sdk as Server-Build");
            Check(root).Exit.ShouldBe(ServerDockerInputs.Complete);

            Write(root, "COPY scripts/lib/*.cs scripts/lib/", stage: "FROM sdk AS build");
            Check(root).Lines.ShouldBe(["DOCKER INPUT error: Missing server-build stage or dotnet publish"]);
        });
    }

    [Test]
    public void Dockerfile_dockerignore_wins_over_dockerignore_and_no_ignore_file_fails_closed()
    {
        WithFixture(root =>
        {
            Write(root, "COPY scripts/lib/*.cs scripts/lib/", ignore: "**/*.cs");
            File.WriteAllText(Path.Combine(root, "Dockerfile.dockerignore"), "# nothing excluded\n");
            Check(root).Exit.ShouldBe(ServerDockerInputs.Complete);

            File.WriteAllText(Path.Combine(root, "Dockerfile.dockerignore"), "**/*.cs\n");
            File.WriteAllText(Path.Combine(root, ".dockerignore"), "\n");
            Check(root).Exit.ShouldBe(ServerDockerInputs.Missing);

            File.Delete(Path.Combine(root, "Dockerfile.dockerignore"));
            File.Delete(Path.Combine(root, ".dockerignore"));
            var run = Check(root);
            run.Exit.ShouldBe(ServerDockerInputs.Error);
            run.Output.ShouldStartWith("DOCKER INPUT error: ");
        });
    }

    [Test]
    [Arguments("""<Compile Include="$(Root)/x.cs" />""", 2, "DOCKER INPUT error: Dynamic Compile Include needs guard support: $(Root)/x.cs")]
    [Arguments("""<Compile Include="../../../x.cs" />""", 2, "DOCKER INPUT error: Path escapes root: ../../x.cs")]
    [Arguments("""<Compile Include="../scripts/lib/Server.cs;../scripts/lib/Helper.cs" />""", 0, "DOCKER INPUT projects=3 linked=2 missing=0")]
    [Arguments("""<Compile Include="Local.cs" /><Compile Remove="../scripts/lib/Other.cs" />""", 0, "DOCKER INPUT projects=3 linked=1 missing=0")]
    [Arguments("<Compile", 2, "DOCKER INPUT error: ")]
    // CARD-1729: a wildcard include stands for the files it matches, each checked like a literal one.
    [Arguments("""<Compile Include="../scripts/lib/*.cs" />""", 0, "DOCKER INPUT projects=3 linked=2 missing=0")]
    [Arguments("""<Compile Include="..\scripts\**\S*.cs" />""", 0, "DOCKER INPUT projects=3 linked=2 missing=0")]
    [Arguments("""<Compile Include="../scripts/none/**/*.cs" />""", 2, "DOCKER INPUT error: Wildcard Compile Include matches no file: ../scripts/none/**/*.cs")]
    public void Linked_includes_are_read_from_every_project(string items, int expected, string line)
    {
        WithFixture(root =>
        {
            Write(root, "COPY scripts/lib/*.cs scripts/lib/", serverProject: "<Project><ItemGroup>" + items + "</ItemGroup></Project>");
            var run = Check(root);
            run.Exit.ShouldBe(expected, run.Output);
            run.Lines.Last().ShouldStartWith(line);
        });
    }

    [Test]
    public void A_repository_without_server_or_linked_inputs_fails_closed()
    {
        WithFixture(root =>
        {
            Check(root).Exit.ShouldBe(ServerDockerInputs.Error);

            Write(root, "COPY scripts/lib/*.cs scripts/lib/", serverProject: "<Project />");
            File.WriteAllText(Path.Combine(root, "src", "Helper", "Helper.csproj"), "<Project />\n");
            Check(root).Lines.ShouldBe(["DOCKER INPUT error: No projects or linked inputs found"]);
        });
    }

    [Test]
    public void Ci_runs_the_command_after_the_dotnet_setup()
    {
        var workflow = File.ReadAllText(Path.Combine(DelegateScriptRunner.RepoRoot, ".github/workflows/ci.yml")).ReplaceLineEndings("\n");
        var job = CiJob(workflow);
        var setup = job.IndexOf("uses: actions/setup-dotnet@", StringComparison.Ordinal);
        var check = job.IndexOf("- name: Check server Docker linked inputs\n        shell: bash\n        run: ./scripts/antiphon check-server-docker-inputs\n",
            StringComparison.Ordinal);
        setup.ShouldBeGreaterThan(0);
        check.ShouldBeGreaterThan(setup, "the guard needs the .NET SDK the job sets up");
        workflow.ShouldNotContain("server-docker-inputs.ps1");
    }

    // The ci job ends at the next job key, or at the end of the file when it is last.
    private static string CiJob(string workflow)
    {
        const string marker = "\n  ci:\n";
        var start = workflow.IndexOf(marker, StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0);
        for (var i = start + marker.Length; i < workflow.Length;)
        {
            var end = workflow.IndexOf('\n', i);
            if (end < 0) end = workflow.Length;
            var line = workflow.AsSpan(i, end - i);
            if (line.Length > 3 && line[0] == ' ' && line[1] == ' ' && line[2] != ' ' && line[^1] == ':'
                && line[2..^1].IndexOf(' ') < 0)
                return workflow[start..(i - 1)];
            if (end == workflow.Length) break;
            i = end + 1;
        }

        return workflow[start..];
    }

    private static (int Exit, string Output, string[] Lines) Check(string repository)
    {
        using var output = new StringWriter();
        var host = new NightlyHost
        {
            Clock = TimeProvider.System,
            Git = new FakeGit().Run,
            Launcher = new RecordingLauncher(_ => throw new InvalidOperationException("the guard starts nothing")),
            Processes = new FakeProcessTable(),
            Probe = new FakeHostProbe(),
            Out = output,
            Error = output,
            Trace = TextWriter.Null,
            Variables = _ => null,
        };
        var exit = ServerDockerInputs.Run(ServerDockerInputsOptions.Parse(["--repository", repository], "unused"), host, new FileSystem());
        var text = output.ToString().ReplaceLineEndings("\n");
        return (exit, text, text.TrimEnd('\n').Split('\n'));
    }

    // The driver's tree: server/Server.csproj and src/Helper/Helper.csproj each link one scripts/lib source; the Dockerfile's
    // server-build stage copies both project directories, then the case's COPY, then publishes.
    private static void Write(string root, string copy, string ignore = "", string before = "", string after = "", bool missingSource = false,
        string workdir = "WORKDIR /src", string stage = "FROM sdk AS server-build", string serverProject = ServerProject)
    {
        foreach (var directory in new[] { "server", "src/Helper", "src/Runner", "docker/session-runner-grok", "scripts/lib" })
            Directory.CreateDirectory(Path.Combine(root, directory));
        File.WriteAllText(Path.Combine(root, "src/Runner/Runner.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(root, "docker/session-runner-grok/Dockerfile"),
            "FROM sdk AS build\nWORKDIR /src\nCOPY . .\nRUN dotnet publish src/Runner/Runner.csproj");
        serverProject = serverProject.Replace("<Project>", """<Project><ItemGroup><ProjectReference Include="../src/Helper/Helper.csproj" OutputItemType="Analyzer" /></ItemGroup>""");
        File.WriteAllText(Path.Combine(root, "server", "Server.csproj"), serverProject + "\n");
        File.WriteAllText(Path.Combine(root, "src", "Helper", "Helper.csproj"),
            """<Project><ItemGroup><Compile Include="../../scripts/lib/Helper.cs"><Link>Helper.cs</Link></Compile></ItemGroup></Project>""" + "\n");
        File.WriteAllText(Path.Combine(root, "scripts", "lib", "Server.cs"), "class Server {}\n");
        var helper = Path.Combine(root, "scripts", "lib", "Helper.cs");
        if (missingSource) File.Delete(helper);
        else File.WriteAllText(helper, "class Helper {}\n");
        File.WriteAllText(Path.Combine(root, ".dockerignore"), ignore + "\n");
        File.WriteAllText(Path.Combine(root, "Dockerfile"), string.Join("\n",
            before, stage, workdir, "COPY server/ server/", "COPY src/ src/", copy, "RUN dotnet publish server/Server.csproj", after) + "\n");
    }

    private static void WithFixture(Action<string> test)
    {
        var root = Directory.CreateTempSubdirectory("card1586-");
        try
        {
            test(root.FullName);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
