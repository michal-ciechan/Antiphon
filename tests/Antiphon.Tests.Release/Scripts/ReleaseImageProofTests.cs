using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LibGit2Sharp;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class ReleaseImageProofTests
{
    private const string Line = "rc/2026-12-29";

    private static string Candidate(NightlyRunWorld world, string sha) =>
        ReleaseGateCredit.CandidateRoot(world.Releases, ReleaseGateCredit.Candidate(Line, sha).CandidateId);

    private static NightlyRunResult Launch(NightlyRunWorld world, string sha, string mode)
    {
        world.SelectionAttempts = _ => throw new NightlyRefusal("selection-reached");
        return world.Run(o =>
        {
            o.Profile = o.Trigger = "rc";
            o.Ref = Line;
            o.ReleaseRoot = world.Releases;
            o.ExpectedSha = sha;
            o.SelectionMode = mode;
            o.NoSync = true;
        });
    }

    [Test]
    [Arguments("Full", null, "missing")]
    [Arguments("Impact", "{", "invalid")]
    public void Refuses_before_start_and_preserves_previous_run(string mode, string? contents, string reason)
    {
        using var world = new NightlyRunWorld("image-admission");
        File.WriteAllText(world.LastRunPath, """{"runId":"earlier"}""");
        var candidate = Candidate(world, NightlyRunWorld.Sha);
        Directory.CreateDirectory(candidate);
        if (contents != null) File.WriteAllText(Path.Combine(candidate, "release-image-proof.json"), contents);

        var result = Launch(world, NightlyRunWorld.Sha, mode);

        result.Refusal.ShouldBe("release-image-proof-" + reason);
        result.ExitCode.ShouldBe(3);
        File.ReadAllText(world.LastRunPath).ShouldBe("""{"runId":"earlier"}""");
        world.Launcher.Launches.ShouldBeEmpty();
    }

    [Test]
    public void Builds_only_archived_inputs_and_checks_both_apphosts_in_one_disconnected_container()
    {
        using var docker = new DockerFixture();
        docker.Run().ShouldBe(0, docker.Errors);
        var builds = docker.Leases.Take(4).ToArray();
        docker.Leases.Count.ShouldBe(5);
        builds.Select(b => Option(b.Command, "--target")).ShouldBe(["session-testing", "runtime", "receipt-probe", "runtime"]);
        builds.Select(b => Option(b.Command, "--file")).ShouldBe([Runner, Runner, Runner, "Dockerfile"]);
        foreach (var build in builds)
        {
            build.Command[3].ShouldBe("build");
            Option(build.Command, "--build-arg").ShouldBe("SOURCE_REVISION=" + docker.Pin);
            build.Command.ShouldNotContain("--push");
            Directory.Exists(build.WorkingDirectory).ShouldBeFalse();
        }
        docker.Archived.ShouldBe("pinned");
        docker.ExtraFiles.ShouldBeEmpty();
        var run = docker.Leases.Last().Command;
        run[3].ShouldBe("run");
        run.ShouldContain("--rm");
        Option(run, "--network").ShouldBe("none");
        Option(run, "--entrypoint").ShouldBe("/bin/bash");
        Option(run, "--user").ShouldBe("1654:1654");
        run.ShouldContain(Id(1));
        run.Any(arg => arg.StartsWith("--mount") || arg.StartsWith("--volume") || arg.StartsWith("-v") || arg == "--privileged").ShouldBeFalse();
        var script = Option(run, "-c");
        script.ShouldNotContain("\r");
        foreach (var token in new[] { "net9.0", "net10.0", "dotnet restore", "dotnet build", "/Offline", "<clear/>", "global.json" })
            script.ShouldContain(token);
        foreach (var cmd in docker.Commands) cmd.Take(3).ShouldBe(["docker", "--context", "private-builder"]);
        docker.Removed.ShouldBe(docker.Tags);
        docker.Tags.Distinct().Count().ShouldBe(4);
        docker.Tags.ShouldAllBe(tag => tag.StartsWith("antiphon-proof-"));

        var proof = docker.Receipt["proof"]!;
        proof["sha"]!.GetValue<string>().ShouldBe(docker.Pin);
        proof["result"]!.GetValue<string>().ShouldBe("passed");
        proof["checks"]!["net10.0"]!.GetValue<string>().ShouldBe("passed");
        var images = proof["images"]!.AsArray();
        images.Select(i => i!["id"]!.GetValue<string>()).ShouldBe(Enumerable.Range(1, 4).Select(Id));
        images.ShouldAllBe(i => i!["bytes"]!.GetValue<long>() == 123456 && i["minutes"]!.GetValue<double>() >= 0);
        var paths = proof["inputs"]!.AsObject();
        foreach (var path in new[] { "Dockerfile", Runner, ".dockerignore", "global.json",
            "client/index.html", "src/app.cs", "server/Program.cs", "scripts/lib/Shared.cs", "docker/stack/init-state.sh", "docker/git-minimum-version.sh" })
            paths.ContainsKey(path).ShouldBeTrue(path);
        Launch(docker.World, docker.Pin, "Full").Refusal.ShouldBe("selection-reached");
    }

    [Test]
    [Arguments("NuGet.config")]
    [Arguments("Directory.Packages.props")]
    [Arguments(".globalconfig")]
    [Arguments("future settings/inputs.bin")]
    public void Runner_copies_unlisted_inputs_and_refuses_changed_bytes(string path)
    {
        using var docker = new DockerFixture(path);
        docker.Run().ShouldBe(0, docker.Errors);
        var changed = docker.Commit(path, "changed");
        docker.CopyTo(changed);
        Launch(docker.World, changed, "Full").Refusal.ShouldBe("release-image-proof-tree-mismatch:" + path);
        docker.Contexts.Take(3).ShouldAllBe(files => files.Contains(path));
        docker.Contexts.Last().ShouldNotContain(path);
    }

    [Test]
    public void Each_archive_follows_its_pinned_copy_and_ignore_rules()
    {
        using var docker = new DockerFixture(serverIgnore: "src/ignored.cs\n");
        docker.Run().ShouldBe(0, docker.Errors);
        var runner = docker.Contexts.First();
        var server = docker.Contexts.Last();
        runner.ShouldContain("scripts/lib/tool/Cli.cs");
        runner.ShouldContain("src/ignored.cs");
        runner.ShouldNotContain("new/extra.cfg");
        runner.ShouldContain("new/keep.cfg");
        runner.ShouldNotContain("tests/derived-impact-index.json");
        server.ShouldContain("scripts/lib/Shared.cs");
        server.ShouldNotContain("scripts/lib/tool/Cli.cs");
        server.ShouldNotContain("src/ignored.cs");
        server.ShouldContain("new/extra.cfg");
        server.ShouldContain("Dockerfile.dockerignore");
        server.ShouldNotContain("tests/derived-impact-index.json");
        docker.Receipt["proof"]!["inputs"]!.AsObject().Select(p => p.Key).Order().ShouldBe(runner.Union(server).Order());
        var next = docker.Commit("new/extra.cfg", "server only");
        docker.CopyTo(next);
        Launch(docker.World, next, "Impact").Refusal.ShouldBe("release-image-proof-tree-mismatch:new/extra.cfg");
    }

    [Test]
    public void Tests_and_index_can_move_but_a_copied_roster_cannot()
    {
        using var docker = new DockerFixture("docs/candidate-roster.json");
        docker.Run().ShouldBe(0, docker.Errors);
        docker.Commit("tests/skip-roster.cs", "new roster");
        var tests = docker.Commit("tests/derived-impact-index.json", "new index");
        docker.CopyTo(tests);
        Launch(docker.World, tests, "Full").Refusal.ShouldBe("selection-reached");
        var roster = docker.Commit("docs/candidate-roster.json", "new list");
        docker.CopyTo(roster);
        Launch(docker.World, roster, "Impact").Refusal.ShouldBe("release-image-proof-tree-mismatch:docs/candidate-roster.json");
    }

    [Test]
    public void Pulls_and_records_resolved_bases_for_each_target()
    {
        using var docker = new DockerFixture();
        docker.Run().ShouldBe(0, docker.Errors);
        docker.Leases.Take(4).ShouldAllBe(build => build.Command.Contains("--pull"));
        var record = docker.Receipt;
        var images = record["proof"]!["images"]!.AsArray();
        for (int i = 0; i < 4; i++)
        {
            var bases = images[i]!["bases"]!.AsObject();
            bases.Count.ShouldBe(2);
            bases["pkg:docker/sdk@10"]!.GetValue<string>().ShouldBe(Id(i + 5));
            bases["pkg:docker/runtime@9"]!.GetValue<string>().ShouldBe(Id(9));
        }
        images[1]!["bases"] = new JsonObject();
        Reseal(docker, record);
        Launch(docker.World, docker.Pin, "Full").Refusal.ShouldBe("release-image-proof-images-incomplete");
    }

    [Test]
    public void Interrupted_second_build_removes_attempted_tags_and_unpack_directory()
    {
        using var docker = new DockerFixture { Fault = "interrupt" };
        docker.Run().ShouldBe(BuildSlot.Interrupted);
        docker.Tags.Count.ShouldBe(2);
        docker.Removed.ShouldBe(docker.Tags);
        docker.Leases.Count.ShouldBe(2);
        Directory.Exists(docker.Leases[1].WorkingDirectory).ShouldBeFalse();
        Launch(docker.World, docker.Pin, "Full").Refusal.ShouldBe("release-image-proof-red:build-runtime:exit-130");
    }

    [Test]
    public void Interrupted_probe_removes_its_container_before_its_images()
    {
        using var docker = new DockerFixture { Fault = "interrupt-probe" };
        docker.Run().ShouldBe(BuildSlot.Interrupted);
        docker.RunningContainer.ShouldBeNull();
        docker.Removed.ShouldBe(docker.Tags);
        var probe = docker.Leases.Last().Command;
        var name = Option(probe, "--name");
        name.ShouldBe(docker.Tags[0].Split(':')[0]);
        docker.Commands.Where(command => command[3] == "container").Single()
            .ShouldBe(["docker", "--context", "private-builder", "container", "rm", "--force", name]);
        var removals = docker.World.Launcher.Launches.Where(launch => launch.Arguments[3] == "rm").ToArray();
        removals.Length.ShouldBe(5);
        removals.ShouldAllBe(launch => launch.ProtectFromCtrlC && launch.TimeoutMilliseconds > 0 && launch.TimeoutMilliseconds <= 30_000);
        Directory.Exists(docker.Leases.Last().WorkingDirectory).ShouldBeFalse();
        Launch(docker.World, docker.Pin, "Full").Refusal.ShouldBe("release-image-proof-red:probe:exit-130");
    }

    [Test]
    public void Bare_ignore_negation_refuses_before_building()
    {
        using var docker = new DockerFixture(serverIgnore: "src/ignored.cs\n  !  \n");
        docker.Run().ShouldNotBe(0);
        docker.Leases.ShouldBeEmpty();
        docker.Receipt["proof"]!["result"]!.GetValue<string>().ShouldBe("archive:bare-ignore-negation:Dockerfile.dockerignore");
    }

    [Test]
    public void Reuses_a_different_pin_only_for_an_identical_build_tree()
    {
        using var docker = new DockerFixture();
        docker.Run().ShouldBe(0, docker.Errors);
        var next = docker.Commit("docs/release.md", "new instructions");
        next.ShouldNotBe(docker.Pin);
        docker.CopyTo(next);
        Launch(docker.World, next, "Impact").Refusal.ShouldBe("selection-reached");

        var changed = docker.Commit("scripts/lib/Shared.cs", "new compiled input");
        docker.CopyTo(changed);
        Launch(docker.World, changed, "Full").Refusal.ShouldBe("release-image-proof-tree-mismatch:scripts/lib/Shared.cs");
    }

    [Test]
    public void Rejects_tampering_and_incomplete_resealed_evidence()
    {
        using var docker = new DockerFixture();
        docker.Run().ShouldBe(0, docker.Errors);
        var record = docker.Receipt;
        var proof = record["proof"]!;
        proof["images"]![0]!["bytes"] = 999;
        File.WriteAllText(docker.PathOfProof, record.ToJsonString());
        Launch(docker.World, docker.Pin, "Full").Refusal.ShouldBe("release-image-proof-digest");

        proof["checks"]!.AsObject().Remove("net9.0");
        Reseal(docker, record);
        Launch(docker.World, docker.Pin, "Impact").Refusal.ShouldBe("release-image-proof-check-missing:net9.0");
        proof["images"]!.AsArray().RemoveAt(2);
        Reseal(docker, record);
        Launch(docker.World, docker.Pin, "Impact").Refusal.ShouldBe("release-image-proof-images-incomplete");
    }

    private static void Reseal(DockerFixture docker, JsonNode record)
    {
        record["digest"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(record["proof"]!.ToJsonString())));
        File.WriteAllText(docker.PathOfProof, record.ToJsonString());
    }

    [Test]
    [Arguments("build", "build-runtime:exit-9")]
    [Arguments("bases", "build-session-testing:bases")]
    [Arguments("label", "inspect-session-testing:revision")]
    [Arguments("version", "probe:version-codex")]
    [Arguments("offline", "probe:missing-net10.0")]
    [Arguments("native", "probe:net9.0-run")]
    [Arguments("cleanup", "remove:")]
    public void Failed_proof_removes_only_its_tags_and_cannot_launch(string failure, string reason)
    {
        using var docker = new DockerFixture();
        docker.Fault = failure;
        docker.Run().ShouldNotBe(0);
        docker.Tags.Count.ShouldBe(failure == "build" ? 2 : failure is "label" or "bases" ? 1 : 4);
        docker.Removed.ShouldBe(docker.Tags);
        var result = Launch(docker.World, docker.Pin, "Full");
        result.Refusal.ShouldStartWith("release-image-proof-red:" + reason);
        result.ExitCode.ShouldBe(3);
        File.Exists(docker.World.LastRunPath).ShouldBeFalse();
    }

    private const string Runner = "docker/session-runner-grok/Dockerfile";
    private static string Id(int index) => "sha256:" + new string((char)('0' + index), 64);
    private static string Option(IReadOnlyList<string> command, string option) =>
        command.SkipWhile(arg => arg != option).Skip(1).First();

    // Real Git objects. Set up the commit graph in process, stage only
    // the named changes and leave both dirty and untracked bytes in the checkout.
    private sealed class DockerFixture : IDisposable
    {
        public NightlyRunWorld World { get; } = new("image proof");
        private readonly Repository _repo;
        public string Pin { get; }
        public string Fault { get; set; } = "";
        public string PathOfProof => Path.Combine(Candidate(World, Pin), "release-image-proof.json");
        public JsonNode Receipt => JsonNode.Parse(File.ReadAllText(PathOfProof))!;
        public string Errors => World.Fixture.Error.ToString();
        public List<BuildSlotOptions> Leases { get; } = [];
        public List<IReadOnlyList<string>> Commands { get; } = [];
        public List<string> Tags { get; } = [];
        public List<string> Removed { get; } = [];
        public string? RunningContainer { get; private set; }
        public string Archived { get; private set; } = "";
        public List<string> ExtraFiles { get; } = [];
        public List<string[]> Contexts { get; } = [];

        public DockerFixture(string? extra = null, string? serverIgnore = null)
        {
            _repo = new Repository(Repository.Init(World.Clone));
            _repo.Config.Set("core.autocrlf", false);
            foreach (var path in new[] { "server/Program.cs", "src/app.cs", "client/index.html",
                "src/ignored.cs", "tests/derived-impact-index.json", "new/extra.cfg", "new/keep.cfg",
                "scripts/lib/Shared.cs", "scripts/lib/tool/Cli.cs", "docker/stack/init-state.sh", "docker/git-minimum-version.sh" })
                Put(path, "pinned");
            if (extra != null) Put(extra, "pinned");
            Put(".dockerignore", "tests/\ndocs/*.md\n**/*.cfg\n!new/keep.cfg\n");
            if (serverIgnore != null) Put("Dockerfile.dockerignore", serverIgnore);
            Put("Dockerfile", "FROM sdk AS build\nCOPY src/ server/ client/ ./\nCOPY scripts/lib/*.cs scripts/lib/\nCOPY new/ /new/\nFROM runtime\nCOPY --from=build /out /app\n");
            Put("global.json", "{}");
            Put(Runner, "FROM sdk\nCOPY . .\nARG GIT_VERSION=2.47.3\nARG CODEX_VERSION=1.2.3\nARG GROK_VERSION=1.0.41\nARG CLAUDE_CODE_VERSION=2.1.0\nARG JQ_VERSION=1.7.1\n");
            LibGit2Sharp.Commands.Stage(_repo, "*");
            Pin = Commit("docs/release.md", "old instructions");
            Put("src/app.cs", "dirty");
            Put(".dockerignore", "*\n");
            Put("Dockerfile", "COPY . .\n");
            Put("src/untracked", "untracked");
            World.Behaviour = launch =>
            {
                var args = launch.Arguments;
                Commands.Add([launch.FileName, .. args]);
                if (args[2] == "container" && args[3] == "rm" && args[4] == "--force")
                {
                    if (RunningContainer == args.Last()) RunningContainer = null;
                    return new NightlyLaunchResult { ExitCode = 0 };
                }
                if (args[2] == "image" && args[3] == "rm")
                {
                    if (RunningContainer != null && args.Last() == Tags[0]) return new NightlyLaunchResult { ExitCode = 1 };
                    Removed.Add(args.Last());
                    return new NightlyLaunchResult { ExitCode = Fault == "cleanup" && Removed.Count == 1 ? 1 : 0 };
                }
                if (args[3] != "inspect" || args.Last() != Tags.Last()) return new NightlyLaunchResult { ExitCode = 1 };
                var revision = Fault == "label" ? NightlyRunWorld.Sha : Pin;
                return new NightlyLaunchResult { ExitCode = 0, StandardOutputText = $"{Id(Tags.Count)} 123456 {revision}\n" };
            };
        }

        private void Put(string path, string content)
        {
            var file = Path.Combine(World.Clone, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
        }

        public string Commit(string path, string content)
        {
            Put(path, content);
            LibGit2Sharp.Commands.Stage(_repo, path);
            var author = new Signature("fixture", "image@example.invalid", DateTimeOffset.UnixEpoch);
            var sha = _repo.Commit("change " + path, author, author).Sha;
            World.Git = new FakeGit(sha);
            return sha;
        }

        public void CopyTo(string pin)
        {
            var next = Candidate(World, pin);
            Directory.CreateDirectory(next);
            File.Copy(PathOfProof, Path.Combine(next, Path.GetFileName(PathOfProof)));
        }

        public int Run() => ReleaseImageProof.Run(["--sha", Pin, "--context", "private-builder", "--output", Candidate(World, Pin)],
            World.Clone, World.Host(), (slot, capture) =>
            {
                Leases.Add(slot);
                Commands.Add(slot.Command);
                if (slot.Command[3] == "build")
                {
                    Contexts.Add(Directory.GetFiles(slot.WorkingDirectory, "*", SearchOption.AllDirectories)
                        .Select(file => Path.GetRelativePath(slot.WorkingDirectory, file).Replace('\\', '/')).ToArray());
                    if (Tags.Count == 0)
                    {
                        Archived = File.ReadAllText(Path.Combine(slot.WorkingDirectory, "src/app.cs"));
                        foreach (var file in new[] { "src/untracked", "docs/release.md", ".git/config" })
                            if (File.Exists(Path.Combine(slot.WorkingDirectory, file))) ExtraFiles.Add(file);
                    }
                    Tags.Add(Option(slot.Command, "--tag"));
                    if (Fault == "interrupt" && Tags.Count == 2) return BuildSlot.Interrupted;
                    if (slot.Command.Contains("--metadata-file"))
                    {
                        var materials = new[]
                        {
                            new { uri = "pkg:docker/sdk@10", digest = new { sha256 = Id(Tags.Count + 4)[7..] } },
                            new { uri = "pkg:docker/runtime@9", digest = new { sha256 = Id(9)[7..] } },
                        };
                        object provenance = Tags.Count == 4 ? new { buildDefinition = new { resolvedDependencies = materials } }
                            : new { materials = Fault == "bases" ? [] : materials };
                        File.WriteAllText(Option(slot.Command, "--metadata-file"), System.Text.Json.JsonSerializer.Serialize(
                            new Dictionary<string, object> { ["buildx.build.provenance"] = provenance }));
                    }
                    return Fault == "build" && Tags.Count == 2 ? 9 : 0;
                }
                if (slot.Command[3] != "run") return 1;
                if (Fault == "interrupt-probe")
                {
                    RunningContainer = slot.Command.Contains("--name") ? Option(slot.Command, "--name") : "docker-assigned-name";
                    return BuildSlot.Interrupted;
                }
                if (Fault == "native")
                {
                    capture.WriteLine("PROBE_FAILED net9.0-run");
                    return 1;
                }
                capture.WriteLine("PROBE git git version 2.47.3\nPROBE grok grok 1.0.41 (abc)\nPROBE claude 2.1.0 (Claude Code)\nPROBE jq jq-1.7.1");
                capture.WriteLine("PROBE codex codex-cli " + (Fault == "version" ? "1.2.30" : "1.2.3"));
                capture.WriteLine("PROBE docker Docker version 27.5.1\nPROBE pwsh PowerShell 7.5.4\nPROBE node v22.1.0\nPROBE dotnet 10.0.405");
                capture.WriteLine("PROBE net9.0 passed");
                if (Fault != "offline") capture.WriteLine("PROBE net10.0 passed");
                return 0;
            });

        public void Dispose()
        {
            _repo.Dispose();
            World.Dispose();
        }
    }
}
