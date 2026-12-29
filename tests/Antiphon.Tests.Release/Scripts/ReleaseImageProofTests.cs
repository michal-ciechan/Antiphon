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
        foreach (var path in new[] { "Dockerfile", "docker/session-runner-grok", ".dockerignore", "global.json",
            "client", "src", "server", "scripts/lib/Shared.cs", "docker/stack/init-state.sh", "docker/git-minimum-version.sh" })
            paths.ContainsKey(path).ShouldBeTrue(path);
        Launch(docker.World, docker.Pin, "Full").Refusal.ShouldBe("selection-reached");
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

        void Reseal()
        {
            record["digest"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(proof.ToJsonString())));
            File.WriteAllText(docker.PathOfProof, record.ToJsonString());
        }
        proof["checks"]!.AsObject().Remove("net9.0");
        Reseal();
        Launch(docker.World, docker.Pin, "Impact").Refusal.ShouldBe("release-image-proof-check-missing:net9.0");
        proof["images"]!.AsArray().RemoveAt(2);
        Reseal();
        Launch(docker.World, docker.Pin, "Impact").Refusal.ShouldBe("release-image-proof-images-incomplete");
    }

    [Test]
    [Arguments("build", "build-runtime:exit-9")]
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
        docker.Tags.Count.ShouldBe(failure == "build" ? 2 : failure == "label" ? 1 : 4);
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

    // Real git archive and ls-tree. Set up the commit graph in process, stage only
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
        public string Archived { get; private set; } = "";
        public List<string> ExtraFiles { get; } = [];

        public DockerFixture()
        {
            _repo = new Repository(Repository.Init(World.Clone));
            _repo.Config.Set("core.autocrlf", false);
            foreach (var path in new[] { "Dockerfile", ".dockerignore", "server/Program.cs", "src/app.cs", "client/index.html",
                "scripts/lib/Shared.cs", "scripts/lib/tool/Cli.cs", "docker/stack/init-state.sh", "docker/git-minimum-version.sh" })
                Put(path, "pinned");
            Put("global.json", "{}");
            Put(Runner, "ARG GIT_VERSION=2.47.3\nARG CODEX_VERSION=1.2.3\nARG GROK_VERSION=1.0.41\nARG CLAUDE_CODE_VERSION=2.1.0\nARG JQ_VERSION=1.7.1\n");
            LibGit2Sharp.Commands.Stage(_repo, "*");
            Pin = Commit("docs/release.md", "old instructions");
            Put("src/app.cs", "dirty");
            Put("src/untracked", "untracked");
            World.RealGit = (dir, args) => args.Contains("ls-tree") || args.Contains("archive")
                ? NightlyNativeGit.Run(dir, args) : World.Git.Run(dir, args);
            World.Behaviour = launch =>
            {
                var args = launch.Arguments;
                Commands.Add([launch.FileName, .. args]);
                if (args[3] == "rm")
                {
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
                    if (Tags.Count == 0)
                    {
                        Archived = File.ReadAllText(Path.Combine(slot.WorkingDirectory, "src/app.cs"));
                        foreach (var file in new[] { "src/untracked", "docs/release.md", "scripts/lib/tool/Cli.cs", ".git/config" })
                            if (File.Exists(Path.Combine(slot.WorkingDirectory, file))) ExtraFiles.Add(file);
                    }
                    Tags.Add(Option(slot.Command, "--tag"));
                    return Fault == "build" && Tags.Count == 2 ? 9 : 0;
                }
                if (slot.Command[3] != "run") return 1;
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
