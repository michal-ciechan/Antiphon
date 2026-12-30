using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

internal sealed class C1008HostFixture : IDisposable
{
    internal const string PreviousSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    internal const string PreviousSha12 = "bbbbbbbbbbbb";
    // generation.imageId is the session-runner image. state-init runs the server image.
    internal static readonly string SessionImage = "sha256:" + new string('a', 64);
    internal static readonly string ServerImage = "sha256:" + new string('c', 64);

    internal static void RequireNativeLinux()
    {
        NativeLinuxGate.Require("CARD-1050: C1008 host contracts require native Linux (bash, flock and POSIX filesystem semantics); Windows PowerShell wrapper contracts run separately.");
    }

    // This checkout is fixed for the run. Only immutable input is shared, never a transformed copy.
    internal static string RemoteScript => SharedDataSources.GetOrCreate(SharedType.PerTestSession,
        typeof(C1008HostFixture), "c590-remote", () => File.ReadAllText(Path.Combine(DockerStackDocuments.RepoRoot, "scripts/c590-remote.sh")));

    internal string Root { get; }
    internal JsonObject Docker { get; }
    internal JsonObject Statuses { get; }
    internal string StatePath => Path.Combine(Root, "docker.json");
    internal string[] Removed => JsonNode.Parse(File.ReadAllText(StatePath))!["removed"]!.AsArray()
        .Select(x => x!.GetValue<string>()).ToArray();
    internal string[][] Trace => File.Exists(Path.Combine(Root, "docker-trace.jsonl"))
        ? File.ReadAllLines(Path.Combine(Root, "docker-trace.jsonl"))
            .Select(x => JsonNode.Parse(x)!.AsArray().Select(y => y!.GetValue<string>()).ToArray()).ToArray() : [];
    internal void ReloadDocker()
    {
        var persisted = JsonNode.Parse(File.ReadAllText(StatePath))!.AsObject();
        Docker.Clear();
        foreach (var (key, value) in persisted) Docker[key] = value?.DeepClone();
    }
    internal JsonObject Vectors { get; }
    internal JsonObject TaskScopes { get; } = new();
    internal JsonObject TaskDetails { get; } = new();
    internal JsonObject HttpFaults { get; } = new();
    internal bool FastDockerReads { get; init; }
    internal bool ExerciseHttpClassifier { get; set; }

    internal C1008HostFixture(bool main = true, string? root = null)
    {
        using var setupPhase = TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "seed");
        Root = root ?? Directory.CreateTempSubdirectory("c1008-host-").FullName;
        Directory.CreateDirectory(Root);
        Vectors = JsonNode.Parse(File.ReadAllText(Path.Combine(DockerStackDocuments.RepoRoot,
            "scripts/fixtures/c1008-recycle-cases.json")))!.AsObject();
        TaskScopes["aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa1"] = Vectors["emptyTasks"]!.DeepClone();
        Statuses = new JsonObject
        {
            ["server2"] = Vectors[main ? "mainDrained" : "mainAccepting"]!.DeepClone(),
            ["server2-temp"] = Vectors[main ? "tempAccepting" : "tempRetiredAbsent"]!.DeepClone()
        };
        var volumes = new JsonObject();
        var models = C1008ComposeSeed.Shared.CloneInto(Root);
        foreach (var project in new[] { "antiphon-runner", "antiphon-runner-temp" })
        {
            var model = new JsonObject();
            foreach (var role in new[] { "work", "runner-tmp", "dind-data", "runner-state" })
            {
                var name = project + "_" + role;
                volumes[name] = Volume(name, new JsonObject
                { ["com.docker.compose.project"] = project, ["com.docker.compose.volume"] = role });
                model[role] = new JsonObject { ["name"] = name };
            }
            foreach (var (role, key) in new[] { ("nuget-packages", "runner-nuget-packages"),
                         ("nuget-scratch", "runner-nuget-scratch"), ("npm-content", "runner-npm-content") })
            {
                var name = "antiphon-runner-cache-" + role;
                if (!volumes.ContainsKey(name)) volumes[name] = Volume(name, new JsonObject
                { ["io.antiphon.owner"] = "server2-runner", ["io.antiphon.cache-schema"] = "1", ["io.antiphon.cache-role"] = role });
                model[key] = new JsonObject { ["name"] = name, ["external"] = true };
            }
        }
        foreach (var name in new[] { "antiphon-runner_work-extra", "schoolrevision-staging", "openclaw-state" })
            volumes[name] = Volume(name, new JsonObject());
        Docker = new JsonObject { ["volumes"] = volumes, ["models"] = models,
            ["containers"] = new JsonArray(), ["removed"] = new JsonArray(), ["fault"] = "" };
        var containers = Docker["containers"]!.AsArray();
        if (main)
        {
            containers.Add(Container('1', "antiphon-runner", "session-runner", true, previousGeneration: true, "work", "runner-tmp", "dind-data", "runner-state",
                "cache-nuget-packages", "cache-nuget-scratch", "cache-npm-content"));
            containers.Add(Container('2', "antiphon-runner", "state-init", false, previousGeneration: true, "work", "runner-state"));
            Statuses["server2"]!["buildVersion"] = PreviousSha;
        }
        else Statuses["server2-temp"]!["buildVersion"] = PreviousSha;
        containers.Add(Container('3', "antiphon-runner", "build-slots", true));

        Directory.CreateDirectory(Path.Combine(Root, "work"));
        Directory.CreateDirectory(Path.Combine(Root, "server/cache"));
        // Protected current runtime, deliberately independent of stack.env and
        // historical cleanup images. The production installer writes this shape.
        File.WriteAllText(Path.Combine(Root, "server/audit-current.json"),
            "{\"image\":\"" + SessionImage + "\",\"policyVersion\":1,\"protocol\":2,\"schema\":1}");
        File.WriteAllText(Path.Combine(Root, "server/retirement-origins.json"),
            "{\"projects\":{\"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa1\":{\"origins\":[\"" +
            VolumeRetirementFixture.OriginUrl + "\"]}},\"schema\":1}");
        File.WriteAllText(Path.Combine(Root, "main.env"), "SOURCE_REVISION=" + PreviousSha + "\n");
        File.WriteAllText(Path.Combine(Root, "temp.env"), "RUNNER_GROK_STORE_DIR=" + Root + "/grok\nSOURCE_REVISION=" + PreviousSha + "\n");
    }

    private JsonObject Volume(string name, JsonObject labels)
    {
        var mount = Path.Combine(Root, "volumes", name, "_data");
        Directory.CreateDirectory(mount);
        File.WriteAllText(Path.Combine(mount, "sentinel"), "sentinel:" + name + ":old\n");
        return new JsonObject { ["Name"] = name, ["Driver"] = "local", ["Options"] = new JsonObject(),
            ["CreatedAt"] = "2026-10-03T09:00:00Z", ["Mountpoint"] = mount, ["Labels"] = labels };
    }

    private static string VolumeName(string project, string role) => role.StartsWith("cache-", StringComparison.Ordinal)
        ? "antiphon-runner-" + role : project + "_" + role;
    private static string Destination(string role) => role switch
    {
        "work" => "/work", "runner-tmp" => "/tmp", "dind-data" => "/var/lib/docker", "runner-state" => "/state",
        "cache-nuget-packages" => "/home/app/.nuget/packages", "cache-nuget-scratch" => "/var/cache/antiphon/nuget-scratch",
        "cache-npm-content" => "/home/app/.npm/_cacache", _ => "/unknown"
    };
    internal JsonObject Container(char id, string project, string service, bool running, params string[] roles)
        => Container(id, project, service, running, false, roles);

    internal JsonObject Container(char id, string project, string service, bool running, bool previousGeneration, params string[] roles)
    {
        var mounts = new JsonArray();
        var hostConfig = new JsonObject { ["Tmpfs"] = new JsonObject(), ["Mounts"] = new JsonArray() };
        if (service is "state-init" or "session-runner" or "build-slots")
        {
            var model = Docker["models"]![previousGeneration ? project + "@" + PreviousSha12 : project]!;
            foreach (var m in model["services"]![service]!["volumes"]?.AsArray() ?? new JsonArray())
            {
                var volume = m!["type"]!.GetValue<string>() == "volume";
                var name = volume ? model["volumes"]![m["source"]!.GetValue<string>()]!["name"]!.GetValue<string>() : null;
                mounts.Add(new JsonObject { ["Type"] = volume ? "volume" : "bind", ["Name"] = name,
                    ["Source"] = volume ? Docker["volumes"]![name!]!["Mountpoint"]!.DeepClone() : m["source"]!.DeepClone(),
                    ["Destination"] = m["target"]!.DeepClone(), ["RW"] = !(m["read_only"]?.GetValue<bool>() ?? false) });
            }
            foreach (var secret in model["services"]![service]!["secrets"]?.AsArray() ?? new JsonArray())
            {
                var source = secret!["source"]!.GetValue<string>();
                var target = secret["target"]!.GetValue<string>();
                mounts.Add(new JsonObject { ["Type"] = "bind", ["Source"] = model["secrets"]![source]!["file"]!.DeepClone(),
                    ["Destination"] = target.StartsWith('/') ? target : "/run/secrets/" + target, ["RW"] = false });
            }
            if (service == "session-runner") hostConfig["Tmpfs"] = new JsonObject { ["/run/antiphon"] = "" };
        }
        else foreach (var role in roles) mounts.Add(new JsonObject { ["Type"] = "volume", ["Name"] = VolumeName(project, role),
            ["Source"] = Path.Combine(Root, "volumes", VolumeName(project, role), "_data"), ["Destination"] = Destination(role), ["RW"] = true });
        var image = service == "state-init" ? ServerImage : SessionImage;
        return new JsonObject { ["Id"] = new string(id, 64), ["Image"] = image,
            ["State"] = new JsonObject { ["Running"] = running, ["Status"] = running ? "running" : "exited" },
            ["Config"] = new JsonObject { ["Labels"] = new JsonObject { ["com.docker.compose.project"] = project,
                ["com.docker.compose.service"] = service } }, ["Mounts"] = mounts, ["HostConfig"] = hostConfig };
    }

    internal static JsonObject LoadComposeV218(string root)
    {
        var text = File.ReadAllText(Path.Combine(DockerStackDocuments.RepoRoot,
            // The root lands inside JSON strings: a Windows root's backslashes must be escaped or the parse throws
            // (rc run 7f01f9b0: the RepositoryInvariant row runs this on Windows too).
            "scripts/fixtures/c1105-compose-v218-config.json")).Replace("/inert/c1105", root.Replace("\\", "\\\\"), StringComparison.Ordinal);
        return JsonNode.Parse(text)!.AsObject();
    }

    // A normal recycle asks for the volume list and identity over forty times. Read the
    // current file for every query, including after removal or recreation. Keep the Node
    // model for fault injection, mutations, and any other argv. Names outside the literal
    // alphabet also go through Node so the JSONL trace always contains the original argv.
    private string DockerReads()
    {
        if (!FastDockerReads || Docker["fault"]!.GetValue<string>() is
            "volume-ls-error" or "volume-inspect-error" or "generation-after-stop")
            return """docker() { c1008_fixture_docker "$@"; }""";

        // ps can inject attachments and inspect can write diagnostics. Delegate all
        // container requests in those scenarios, even if the initial inventory looks normal.
        var plain = Docker["fault"]!.GetValue<string>() == "" && Docker["dockerStderr"] is null;
        return $$"""
        docker() {
            if [[ $# == 3 && $1 == volume && $2 == ls && $3 == -q ]]; then
                printf '%s\n' '["volume","ls","-q"]' >> "$C1008_FIXTURE_ROOT/docker-trace.jsonl"
                jq -r '.volumes | keys_unsorted | join("\n")' "$C1008_FIXTURE_ROOT/docker.json"
            elif [[ $# == 3 && $1 == volume && $2 == inspect && $3 =~ ^[a-zA-Z0-9_.-]+$ ]]; then
                printf '["volume","inspect","%s"]\n' "$3" >> "$C1008_FIXTURE_ROOT/docker-trace.jsonl"
                jq -cj --arg name "$3" '
                    if .volumes[$name] then [.volumes[$name]]
                    else "No such volume\n" | halt_error(1) end' "$C1008_FIXTURE_ROOT/docker.json"
            elif [[ {{(plain ? 1 : 0)}} == 1 && $# == 3 && $1 == ps && $2 == -aq && $3 == --no-trunc ]]; then
                printf '%s\n' '["ps","-aq","--no-trunc"]' >> "$C1008_FIXTURE_ROOT/docker-trace.jsonl"
                jq -r '.containers[].Id' "$C1008_FIXTURE_ROOT/docker.json"
            elif [[ {{(plain ? 1 : 0)}} == 1 && $# == 2 && $1 == inspect && $2 =~ ^[0-9a-f]{64}$ ]]; then
                printf '["inspect","%s"]\n' "$2" >> "$C1008_FIXTURE_ROOT/docker-trace.jsonl"
                jq -cj --arg id "$2" '
                    [first(.containers[] | select(.Id == $id or .Name == $id))]
                    | if length == 1 then . else "Error: No such object: \($id)\n" | halt_error(1) end' "$C1008_FIXTURE_ROOT/docker.json"
            else
                c1008_fixture_docker "$@"
            fi
        }
        """;
    }

    internal async Task<(int Exit, string Output)> Run(string hostCase = "deploy-parent", string extra = "", bool dryRun = false,
        Func<string, string>? sourceTransform = null, Func<string, Task<string?>>? control = null)
    {
        using var runPhase = TestTiming.BeginPhase(TestPhaseKind.OurCode, "run");
        // GNU timeout execs by name rather than calling the shell function below.
        // Keep its real deadline and put the owned fake CLI on the child PATH.
        // This also prevents an unprobed apply from reaching the worker daemon.
        var dockerBin = Path.Combine(Root, "docker-cli");
        Directory.CreateDirectory(dockerBin);
        var dockerCli = Path.Combine(dockerBin, "docker");
        // CARD-1984 B-1: created by a child, so no write handle of this process can meet its exec.
        await FixtureExecutable.WriteAsync(dockerCli, "#!/bin/sh\nexec bash " +
            VolumeRetirementFixture.Quote(Path.Combine(DockerStackDocuments.RepoRoot, "scripts/fixtures/c1008-fake-docker.sh")) + " \"$@\"\n");
        File.WriteAllText(StatePath, Docker.ToJsonString());
        File.WriteAllText(Path.Combine(Root, "statuses.json"), Statuses.ToJsonString());
        File.WriteAllText(Path.Combine(Root, "tasks.json"), new JsonObject
            { ["scopes"] = TaskScopes.DeepClone(), ["details"] = TaskDetails.DeepClone(), ["faults"] = HttpFaults.DeepClone() }.ToJsonString());
        var runnerCompose = Path.Combine(DockerStackDocuments.RepoRoot, "docker-compose.server2-runner.yml");
        var tempCompose = Path.Combine(DockerStackDocuments.RepoRoot, "docker-compose.server2-runner.temp.yml");
        var source = RemoteScript;
        // A caller-local defect witness may transform only this fixture's disposable copy.
        if (sourceTransform is not null) source = sourceTransform(source);
        var injection = $$"""
            C1008_FIXTURE_ROOT='{{Root}}'; export C1008_FIXTURE_ROOT
            C1609_CONTENT_AUDIT_FILE='{{DockerStackDocuments.RepoRoot}}/scripts/c1008-content-audit.sh'; export C1609_CONTENT_AUDIT_FILE
            C1609_VOLUME_METADATA_FILE='{{DockerStackDocuments.RepoRoot}}/scripts/c1008-volume-metadata.sh'; export C1609_VOLUME_METADATA_FILE
            C1609_RETIREMENT_FILE='{{DockerStackDocuments.RepoRoot}}/scripts/c1008-retirement.sh'; export C1609_RETIREMENT_FILE
            SERVER2_ROOT='{{Root}}/server'; ROOT='{{Root}}'; EVIDENCE_ROOT='{{Root}}/evidence'; CASE_DIR="$EVIDENCE_ROOT/$CASE"
            SERVER2_ENV='{{Root}}/main.env'; SERVER2_TEMP_ENV='{{Root}}/temp.env'; mkdir -p "$CASE_DIR"
            DEPLOY_KEY='{{Root}}/deploy-key'; PHONE_HOME_SECRET='{{Root}}/phone-home'
            CLAUDE_OAUTH_TOKEN_PATH='{{Root}}/claude-token'; GIT_IDENTITY_PATH='{{Root}}/gitconfig'; CODEX_HOME_PATH='{{Root}}/codex'; RUNNER_GROK_STORE_DIR='{{Root}}/grok'
            GITHUB_TOKEN_DIR_PATH='{{Root}}/github-token'
            RUNNER_GIT_USER_NAME=Fixture; RUNNER_GIT_USER_EMAIL=fixture@example.invalid
            C1008_OPERATION=c100800000000000000000000000000000001; C1008_CONTEXT={{(hostCase == "retire-temp-containers" ? "''" : "default")}}; C1008_PROJECT_ID=aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa1
            C994_VERSION=1; C994_OPERATION=c99400000000000000000000000000000001; C994_PROJECT=antiphon-runner-temp
            C994_PROJECT_ID=aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa1; C994_RETIRED_AT=2026-10-03T09:30:00Z; C994_DRY_RUN={{(dryRun ? "1" : "0")}}
            C1008_DRY_RUN={{(dryRun && hostCase != "retire-temp-containers" ? "1" : "0")}}; C590_TEMP_RETIRED_AT=2026-10-03T09:30:00Z
            c1008_fixture_docker() { bash '{{DockerStackDocuments.RepoRoot}}/scripts/fixtures/c1008-fake-docker.sh' "$@"; }
            {{DockerReads()}}
            SERVER2_COMPOSE='{{Root}}/target-compose.yml'
            SERVER2_TEMP_COMPOSE='{{Root}}/target-compose.temp.yml'
            cp -f -- '{{runnerCompose}}' "$SERVER2_COMPOSE"
            cp -f -- '{{tempCompose}}' "$SERVER2_TEMP_COMPOSE"
            C1008_COMPOSE_SOURCE_BODY="$(declare -f c1008_compose_source 2>/dev/null || true)"
            c1008_compose_source() { mkdir -p -- "$2" || return 2; cp -f -- "$SERVER2_COMPOSE" "$2/docker-compose.server2-runner.yml" || return 2; cp -f -- "$SERVER2_TEMP_COMPOSE" "$2/docker-compose.server2-runner.temp.yml" || return 2; }
            compose_host() { docker compose -p "$HOST_PROJECT" "$@"; }
            compose_temp() { docker compose -p "$TEMP_PROJECT" "$@"; }
            detect_lane() { LANE=host; }
            ensure_dirs() { printf 'MUTATION ensure_dirs\n'; }
            ensure_checkout() { printf 'MUTATION ensure_checkout\n'; }
            ensure_runner_boot_files() { printf 'MUTATION boot_files\n'; }
            retire_c590_leftovers() { :; }
            broker_sha12() { echo aaaaaaaaaaaa; }
            build_server2_images() { write_result true '' 0; }
            C1008_CACHE_LOCK_SOURCE_BODY="$(declare -f c849_lock)"
            c849_lock() { :; }
            c849_budget_gate() { :; }
            c849_status_body() { jq -ec --arg runner "$1" '.[$runner]' '{{Root}}/statuses.json'; }
            C1087_REAL_HTTP={{(ExerciseHttpClassifier ? "1" : "0")}}
            source '{{DockerStackDocuments.RepoRoot}}/scripts/fixtures/c1087-host-http.sh'
            C1008_LAND_WAIT_SECONDS=1; C1008_LAND_POLL_SECONDS=1
            sudo() { [ "$1" = -n ] && shift; if [ "$1" = install ]; then mkdir -p "${@: -1}"; elif [ "$1" = df ]; then printf 'Filesystem 1024-blocks Used Available Capacity Mounted on\nfixture 99999999 1 25000000 1%% /fixture\n'; else "$@"; fi; }
            {{extra}}
            if [ "${C1609_FIXTURE_APPLY_GATE:-on}" = off ]; then unset ANTIPHON_VOLUME_RETIREMENT_APPLY
            elif [ -z "${ANTIPHON_VOLUME_RETIREMENT_APPLY:-}" ]; then export ANTIPHON_VOLUME_RETIREMENT_APPLY="enabled-${C1008_OPERATION}"; fi
            """;
        source = InsertSetupAtEntry(source, injection);
        var script = Path.Combine(Root, "remote.sh");
        File.WriteAllText(script, source);
        var psi = new ProcessStartInfo("bash") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = control is not null };
        psi.Environment["PATH"] = dockerBin + ":" + Environment.GetEnvironmentVariable("PATH");
        psi.ArgumentList.Add(script);
        psi.Environment["C590_CASE"] = hostCase;
        psi.Environment["C590_SHA"] = new string('a', 40);
        psi.Environment["C590_RUN"] = "c1008fixture";
        psi.Environment["C590_REEXEC"] = "1";
        psi.Environment["C604_SERVER_ORIGIN"] = "http://127.0.0.1:1";
        using var processPhase = TestTiming.BeginProcess("bash", psi.ArgumentList.Count, "cli");
        using var proc = Process.Start(psi)!;
        // CARD-1130. A deploy-parent Run measures 22-30s and exceeds 30s at load 19-23
        // (method wall 47s idle, 53s at that load). 120s still cancels a hang inside the row timeout.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        async Task<string> Pump()
        {
            if (control is null) return await proc.StandardOutput.ReadToEndAsync(deadline.Token);
            var output = new System.Text.StringBuilder();
            while (await proc.StandardOutput.ReadLineAsync(deadline.Token) is { } line)
            {
                output.AppendLine(line);
                var response = await control(line);
                if (response is not null)
                {
                    await proc.StandardInput.WriteLineAsync(response.AsMemory(), deadline.Token);
                    await proc.StandardInput.FlushAsync(deadline.Token);
                }
            }
            return output.ToString();
        }
        var stdout = Pump(); var stderr = proc.StandardError.ReadToEndAsync(deadline.Token);
        try { await Task.WhenAll(proc.WaitForExitAsync(deadline.Token), stdout); }
        catch
        {
            try
            {
                var command = Trace.LastOrDefault()?.FirstOrDefault();
                var safeCommand = command is "info" or "version" or "volume" or "run" or "ps" or "inspect" or "image" or "container" or "create" or "start" or "stop" or "rm" or "exec" or "logs" or "cp" or "build" or "pull" or "tag" ? command : "other";
                var previewAudit = File.Exists(Path.Combine(Root, "evidence", hostCase, "preview-audit.out"));
                var applyAudit = File.Exists(Path.Combine(Root, "evidence", hostCase, "apply-audit.out"));
                Console.Error.WriteLine($"C1008_FIXTURE_CHILD_LIMIT kind=host canceled={deadline.IsCancellationRequested} childExited={proc.HasExited} stdoutDone={stdout.IsCompleted} stderrDone={stderr.IsCompleted} lastDocker={safeCommand} previewAudit={previewAudit} applyAudit={applyAudit}");
            }
            catch { /* Diagnostics must not replace the original failure. */ }
            if (!proc.HasExited) { proc.Kill(true); await proc.WaitForExitAsync(); }
            throw;
        }
        return (proc.ExitCode, await stdout + await stderr);
    }

    /// <summary>
    /// CARD-1665. The setup runs once, before the top-level EXIT trap the script arms at its
    /// main entry. Functions (the temp content audit among them) arm their own indented EXIT
    /// traps mid-run; setup inserted there would re-run and re-wrap renamed functions. Exactly
    /// one column-0 trap is required (CARD-1673): none, or a second, fails loudly with the count
    /// instead of putting the setup inside a function or beside the wrong trap.
    /// </summary>
    internal static string InsertSetupAtEntry(string source, string injection)
    {
        var entry = Regex.Matches(source, @"^trap 'ec=\$\?;", RegexOptions.Multiline);
        if (entry.Count != 1)
            throw new InvalidOperationException("C1008HostFixture: expected one top-level trap 'ec=$?; line, found " + entry.Count);
        return source.Insert(entry[0].Index, injection + "\n");
    }

    public void Dispose()
    {
        using var teardownPhase = TestTiming.BeginPhase(TestPhaseKind.FixtureTeardown, "delete-tree");
        ReadOnlyDirectory.Delete(Root);
    }
}
