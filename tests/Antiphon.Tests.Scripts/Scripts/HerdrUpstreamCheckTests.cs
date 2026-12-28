using System.Diagnostics;
using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// GitHub #255: the daily herdr upstream check (antiphon-scripts herdr-upstream-check) in process, on a fake GitHub source, a
/// fake contract runner, small synthetic API schemas, and a temporary checkout holding a fake herdr client. The first run
/// records a baseline; a run with nothing new is quiet; a new release reports its schema diff, protocol, release-note lines and
/// contract rows; a preview or default-branch change is reported only when it matters; a failure leaves the state alone. Nothing
/// reaches GitHub, downloads herdr or starts a process.
/// </summary>
[Category("Unit")]
public sealed class HerdrUpstreamCheckTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 6, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task A_crashed_contract_host_fails_the_check_without_advancing_the_release()
    {
        using var world = new World();
        world.Source.Release("v0.9.5", Now.AddDays(-60), Schema(22, ["ping"], []));
        world.Source.Main("aaaa1111", Schema(22, ["ping"], []));
        await world.RunAsync();
        var baseline = File.ReadAllText(world.StatePath);
        world.Source.Release("v0.10.0", Now.AddDays(-1), Schema(23, ["ping"], []));
        world.Contract.Result = ProcessHerdrContractRunner.ParseRun("succeeded: 5\nlast contract line", 7);

        var (result, _) = await world.RunAsync();

        result.ExitCode.ShouldBe(1);
        result.Status.ShouldBe(HerdrUpstreamCheck.Failed);
        result.Summary.ShouldContain("the test host ended abnormally");
        result.Summary.ShouldContain("last contract line");
        File.ReadAllText(world.StatePath).ShouldBe(baseline);
    }

    [Test]
    [Arguments(3)]
    [Arguments(7)]
    [Arguments(10)]
    [Arguments(15)]
    public void Contract_counts_do_not_override_a_failed_host(int code)
    {
        var parsed = ProcessHerdrContractRunner.ParseRun("succeeded: 5\nfailed: 0\nlast contract line", code);

        parsed.Ran.ShouldBeFalse();
        parsed.Note.ShouldContain("exit " + code);
        if (code == 7)
        {
            parsed.Note.ShouldContain("the test host ended abnormally");
            parsed.Note.ShouldContain("last contract line");
        }
    }

    [Test]
    public async Task The_first_run_records_a_baseline_and_says_whether_its_protocol_is_verified()
    {
        using var world = new World();
        world.Source.Release("v0.9.5", Now.AddDays(-60), Schema(22, ["ping", "pane.process_info", "pane.close"], ["pane_closed"]));
        world.Source.Main("aaaa1111", Schema(22, ["ping", "pane.process_info", "pane.close"], ["pane_closed"]));

        var (result, json) = await world.RunAsync();

        result.Status.ShouldBe(HerdrUpstreamCheck.Ok);
        result.Summary.ShouldContain("baseline recorded: herdr v0.9.5 protocol 22 (verified)");
        world.Contract.Calls.ShouldBeEmpty("auto runs the contract rows for a new release, not the baseline");
        var state = world.State();
        (state["stable"]!["tag"]!.GetValue<string>(), state["head"]!["sha"]!.GetValue<string>()).ShouldBe(("v0.9.5", "aaaa1111"));
        json["status"]!.GetValue<string>().ShouldBe("ok");
    }

    [Test]
    public async Task A_run_with_nothing_new_is_quiet()
    {
        using var world = new World();
        world.Source.Release("v0.9.5", Now.AddDays(-60), Schema(22, ["ping"], []));
        world.Source.Main("aaaa1111", Schema(22, ["ping"], []));
        await world.RunAsync();

        var (result, json) = await world.RunAsync();

        result.Status.ShouldBe(HerdrUpstreamCheck.Ok);
        result.Summary.ShouldBe("herdr upstream: no change (v0.9.5, master aaaa1111).");
        json["findings"]!.AsArray().ShouldBeEmpty();
        result.ExitCode.ShouldBe(0);
    }

    [Test]
    public async Task A_new_release_reports_its_protocol_what_it_breaks_for_antiphon_its_notes_and_the_contract_rows()
    {
        using var world = new World();
        world.Source.Release("v0.9.5", Now.AddDays(-60), Schema(22, ["ping", "pane.process_info", "pane.legacy"], ["pane_closed"],
            fields: ("success_response", "PaneProcessInfo", [("foreground_processes", "array", true), ("tty", "string", false)])));
        world.Source.Main("aaaa1111", Schema(22, ["ping"], []));
        await world.RunAsync();

        world.Source.Release("v0.10.0", Now.AddDays(-1), Schema(23, ["ping", "pane.legacy", "pane.processes"], ["pane_closed", "pane_hidden"],
                fields: ("success_response", "PaneProcessInfo", [("foreground_processes", "array", false), ("cwd", "string", false)])),
            body: "## Changes\n- Removed pane.process_info; use pane.processes\n- Faster rendering\n- Protocol bumped to 23");
        world.Contract.Result = new HerdrContractResult(true, 14, 2, 0, ["Pane_process_info_has_the_shape_production_reads(real)", "Named_tab_placement(real)"],
            "contract rows failed");

        var (result, json) = await world.RunAsync();

        result.Status.ShouldBe(HerdrUpstreamCheck.Changed);
        result.Summary.ShouldContain("herdr v0.10.0 released (was v0.9.5): protocol 23 (not verified here; verified: 20-22)");
        result.Summary.ShouldContain("contract rows: 14 passed, 2 failed, 0 skipped (Pane_process_info_has_the_shape_production_reads(real)");
        world.Contract.Calls.ShouldBe(["v0.10.0"]);
        var finding = json["findings"]!.AsArray().Single()!.AsObject();
        (finding["kind"]!.GetValue<string>(), finding["protocol"]!.GetValue<int>(), finding["previousProtocol"]!.GetValue<int>(),
            finding["protocolVerified"]!.GetValue<bool>()).ShouldBe(("release", 23, 22, false));
        var used = finding["usedByAntiphon"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        used.ShouldContain("protocol: 22 -> 23");
        used.ShouldContain("pane.process_info: method removed");
        used.ShouldContain(u => u.StartsWith("success_response/PaneProcessInfo.foreground_processes: array required -> array"),
            "a response field Antiphon reads is no longer required");
        finding["breaking"]!.AsArray().Select(n => n!.GetValue<string>()).ShouldContain(b => b.StartsWith("success_response/PaneProcessInfo.tty: field removed"));
        finding["additive"]!.GetValue<int>().ShouldBe(3, "pane.processes, pane_hidden and cwd");
        finding["releaseNotes"]!.AsArray().Select(n => n!.GetValue<string>())
            .ShouldBe(["- Removed pane.process_info; use pane.processes", "- Protocol bumped to 23"]);
        finding["contract"]!["failed"]!.GetValue<int>().ShouldBe(2);
        result.Links.ShouldBe(["https://github.example/herdr/releases/tag/v0.10.0"]);
        world.State()["stable"]!["tag"]!.GetValue<string>().ShouldBe("v0.10.0");

        (await world.RunAsync()).Result.Status.ShouldBe(HerdrUpstreamCheck.Ok, "a release is reported once");
    }

    [Test]
    public async Task A_preview_is_reported_only_when_it_differs_from_the_stable_release()
    {
        using var world = new World();
        world.Source.Release("v0.9.5", Now.AddDays(-60), Schema(22, ["ping"], []));
        world.Source.Main("aaaa1111", Schema(22, ["ping"], []));
        await world.RunAsync();

        world.Source.Release("preview-1", Now.AddDays(-5), Schema(22, ["ping"], []), prerelease: true);
        (await world.RunAsync()).Result.Status.ShouldBe(HerdrUpstreamCheck.Ok, "the same API as the stable release");
        world.State()["preview"]!["tag"]!.GetValue<string>().ShouldBe("preview-1");

        world.Source.Release("preview-2", Now.AddDays(-2), Schema(23, ["ping"], []), prerelease: true);
        var (result, json) = await world.RunAsync();
        result.Status.ShouldBe(HerdrUpstreamCheck.Changed);
        result.Summary.ShouldContain("herdr preview preview-2 differs from v0.9.5: protocol 23");
        json["findings"]!.AsArray().Single()!["kind"]!.GetValue<string>().ShouldBe("preview");
        world.Contract.Calls.ShouldBeEmpty("previews never run the contract rows");
    }

    [Test]
    public async Task Default_branch_commits_are_reported_only_when_they_change_what_antiphon_uses_or_break_a_client()
    {
        using var world = new World();
        world.Source.Release("v0.9.5", Now.AddDays(-60), Schema(22, ["ping", "pane.close"], []));
        world.Source.Main("aaaa1111", Schema(22, ["ping", "pane.close"], []));
        await world.RunAsync();

        // Commits outside the API: recorded, not reported.
        world.Source.Main("bbbb2222", Schema(22, ["ping", "pane.close"], []), files: ["src/ui/render.rs"]);
        (await world.RunAsync()).Result.Status.ShouldBe(HerdrUpstreamCheck.Ok);
        world.State()["head"]!["sha"]!.GetValue<string>().ShouldBe("bbbb2222");

        // An additive API change: recorded, not reported.
        world.Source.Main("cccc3333", Schema(22, ["ping", "pane.close", "pane.blink"], []), files: ["src/api/schema/panes.rs"]);
        (await world.RunAsync()).Result.Status.ShouldBe(HerdrUpstreamCheck.Ok);

        // A method Antiphon calls is removed: a heads-up with the commits, before any release.
        world.Source.Main("dddd4444", Schema(22, ["ping", "pane.blink"], []), files: ["src/api/schema/panes.rs", HerdrApiSchema.SchemaPath]);
        var (result, json) = await world.RunAsync();
        result.Status.ShouldBe(HerdrUpstreamCheck.Changed);
        result.Summary.ShouldContain("herdr master cccc3333..dddd4444 changes the API (unreleased)");
        var finding = json["findings"]!.AsArray().Single()!.AsObject();
        finding["usedByAntiphon"]!.AsArray().Select(n => n!.GetValue<string>()).ShouldBe(["pane.close: method removed"]);
        finding["commits"]!.AsArray().Single()!["sha"]!.GetValue<string>().ShouldBe("dddd4444");
        result.Links.ShouldBe(["https://github.com/herdr-test/herdr/compare/cccc3333...dddd4444"]);
    }

    [Test]
    public async Task A_failure_reports_failed_and_leaves_the_state_alone_and_what_if_writes_nothing()
    {
        using var world = new World();
        world.Source.Release("v0.9.5", Now.AddDays(-60), Schema(22, ["ping"], []));
        world.Source.Main("aaaa1111", Schema(22, ["ping"], []));
        await world.RunAsync();
        var before = File.ReadAllText(world.StatePath);

        world.Source.Fail = new HerdrUpstreamException("GitHub answered 403 for repos/herdr-test/herdr/releases (rate limited? set GH_TOKEN to raise the limit)");
        var (result, json) = await world.RunAsync();
        result.Status.ShouldBe(HerdrUpstreamCheck.Failed);
        result.ExitCode.ShouldBe(1);
        json["summary"]!.GetValue<string>().ShouldContain("could not run: GitHub answered 403");
        File.ReadAllText(world.StatePath).ShouldBe(before);

        world.Source.Fail = null;
        world.Source.Release("v0.9.6", Now.AddDays(-1), Schema(22, ["ping"], []));
        (await world.RunAsync(whatIf: true)).Result.Status.ShouldBe(HerdrUpstreamCheck.Changed);
        File.ReadAllText(world.StatePath).ShouldBe(before, "--what-if reports without recording");
    }

    [Test]
    public void The_schema_diff_marks_what_breaks_a_client()
    {
        var before = HerdrApiSchema.Parse(Schema(22, ["a.get"], ["x_done"],
            fields: ("request", "GetParams", [("id", "string", false), ("mode", "string", false)]),
            values: ("event", "Status", ["idle", "busy"])));
        var after = HerdrApiSchema.Parse(Schema(22, ["a.get"], ["x_done"],
            fields: ("request", "GetParams", [("id", "string", true), ("depth", "integer", true)]),
            values: ("event", "Status", ["idle", "working"])));

        var changes = HerdrApiSchema.Diff(before, after, HerdrUsedSurface.Of(["a.get"], ["x_done"], ["id"], [20]));

        changes.Single(c => c.Item == "request/GetParams.id").ShouldSatisfyAllConditions(
            c => c.Breaking.ShouldBeTrue("a request field newly required"), c => c.Used.ShouldBeTrue());
        changes.Single(c => c.Item == "request/GetParams.depth").Breaking.ShouldBeTrue("a new required request field");
        changes.Single(c => c.Item == "request/GetParams.mode").Kind.ShouldBe("field-removed");
        changes.Single(c => c.Item == "event/Status=busy").ShouldSatisfyAllConditions(c => c.Kind.ShouldBe("value-removed"), c => c.Breaking.ShouldBeTrue());
        changes.Single(c => c.Item == "event/Status=working").Breaking.ShouldBeFalse();
        changes.First().Used.ShouldBeTrue("what Antiphon uses comes first");
        HerdrApiSchema.ProtocolFromWire("pub const PROTOCOL_VERSION: u32 = 22;\n").ShouldBe(22);
    }

    [Test]
    public void The_contract_host_uses_the_downloaded_candidate_even_with_an_inherited_matrix_pin()
    {
        const string pin = "ANTIPHON_HERDR_TEST_VERSION";
        var candidate = Path.Combine("verified", "0.9.5", "herdr.exe");
        foreach (var inherited in new[] { "0.9.4", "", null })
        {
            var start = new ProcessStartInfo("dotnet");
            if (inherited is null)
                start.Environment.Remove(pin);
            else
                start.Environment[pin] = inherited;
            start.Environment.ContainsKey(pin).ShouldBe(inherited is not null);
            start.Environment["ANTIPHON_HERDR_EXE"] = "installed.exe";
            start.Environment["ANTIPHON_HEADED_TESTS"] = "0";

            ProcessHerdrContractRunner.ConfigureCandidate(start, candidate);

            start.Environment["ANTIPHON_HERDR_EXE"].ShouldBe(candidate);
            start.Environment["ANTIPHON_HEADED_TESTS"].ShouldBe("1");
            start.Environment.ContainsKey(pin).ShouldBeFalse();
        }
    }

    [Test]
    public void The_used_surface_is_read_from_the_client_source_and_downloads_are_checked_against_their_digest()
    {
        using var world = new World();
        var used = HerdrUsedSurface.Scan(world.Root);
        used.Methods.ShouldContain("pane.process_info");
        used.Events.ShouldContain("pane_closed");
        used.Fields.ShouldContain("foreground_processes");
        used.Verified.ShouldBe([20, 21, 22]);
        HerdrUsedSurface.VerifiedProtocols("public const int OldestVerified = 20;").ShouldBeEmpty("both ends are needed");
        Should.Throw<HerdrUpstreamException>(() => HerdrUsedSurface.Scan(Path.Combine(world.Root, "nowhere"))).Message.ShouldContain("--repo-root");

        var bytes = "herdr"u8.ToArray();
        var digest = "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        ProcessHerdrContractRunner.VerifyDigest(bytes, digest).ShouldBeNull();
        ProcessHerdrContractRunner.VerifyDigest("other"u8.ToArray(), digest)!.ShouldStartWith("SHA-256 mismatch");
        ProcessHerdrContractRunner.VerifyDigest(bytes, null)!.ShouldContain("no SHA-256 digest");
        var parsed = ProcessHerdrContractRunner.ParseRun("failed Row_one(real) (1s 2ms)\n  total: 16\n  failed: 1\n  succeeded: 14\n  skipped: 1\n", 2);
        (parsed.Ran, parsed.Passed, parsed.Failed, parsed.Skipped).ShouldBe((true, 14, 1, 1));
        parsed.FailedRows.ShouldBe(["Row_one(real)"]);
    }

    private static string Schema(int protocol, string[] methods, string[] events,
        (string Section, string Type, (string Name, string Type, bool Required)[] Fields)? fields = null,
        (string Section, string Type, string[] Values)? values = null)
    {
        var request = new JsonObject
        {
            ["oneOf"] = new JsonArray(methods.Select(m => (JsonNode)new JsonObject
            {
                ["properties"] = new JsonObject { ["method"] = new JsonObject { ["const"] = m, ["type"] = "string" } },
            }).ToArray()),
            ["$defs"] = new JsonObject(),
        };
        var sections = new JsonObject
        {
            ["request"] = request,
            ["success_response"] = new JsonObject { ["$defs"] = new JsonObject() },
            ["event"] = new JsonObject
            {
                ["$defs"] = new JsonObject { ["EventKind"] = new JsonObject { ["enum"] = new JsonArray(events.Select(e => (JsonNode)e).ToArray()) } },
            },
        };
        if (fields is { } f)
        {
            var props = new JsonObject();
            foreach (var p in f.Fields)
                props[p.Name] = new JsonObject { ["type"] = p.Type };
            sections[f.Section]!["$defs"]![f.Type] = new JsonObject
            {
                ["properties"] = props,
                ["required"] = new JsonArray(f.Fields.Where(p => p.Required).Select(p => (JsonNode)p.Name).ToArray()),
            };
        }

        if (values is { } v)
            sections[v.Section]!["$defs"]![v.Type] = new JsonObject { ["enum"] = new JsonArray(v.Values.Select(x => (JsonNode)x).ToArray()) };
        return new JsonObject { ["protocol"] = protocol, ["schemas"] = sections }.ToJsonString();
    }

    private sealed class World : IDisposable
    {
        public World()
        {
            Root = Path.Combine(Path.GetTempPath(), "herdr-upstream-" + Guid.NewGuid().ToString("N")[..8]);
            var client = Path.Combine(Root, "src", "Antiphon.SessionRunner.Herdr");
            Directory.CreateDirectory(client);
            File.WriteAllText(Path.Combine(client, "HerdrClient.cs"),
                "var a = \"pane.process_info\"; var b = \"pane.close\"; var e = \"pane_closed\"; [JsonPropertyName(\"foreground_processes\")] int X;");
            File.WriteAllText(Path.Combine(client, "HerdrProtocols.cs"),
                "public const int V082 = 20;\npublic const int V09 = 22;\npublic const int OldestVerified = V082;\npublic const int NewestVerified = V09;");
            StatePath = Path.Combine(Root, "state", "herdr.json");
        }

        public string Root { get; }

        public string StatePath { get; }

        public FakeSource Source { get; } = new();

        public FakeContract Contract { get; } = new();

        public JsonObject State() => JsonNode.Parse(File.ReadAllText(StatePath))!.AsObject();

        public async Task<(HerdrUpstreamResult Result, JsonObject Json)> RunAsync(bool whatIf = false)
        {
            var output = new StringWriter();
            var result = await HerdrUpstreamCheck.RunAsync(new HerdrUpstreamOptions(Root, StatePath, Source.Repository, "auto", whatIf), Source, Contract,
                () => Now, output, CancellationToken.None);
            var last = output.ToString().TrimEnd().Split('\n').Last();
            return (result, JsonNode.Parse(last)!.AsObject());
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class FakeSource : IHerdrUpstreamSource
    {
        private readonly List<HerdrRelease> _releases = [];
        private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string[]> _changed = new(StringComparer.Ordinal);
        private string _head = "";

        public string Repository => "herdr-test/herdr";

        public HerdrUpstreamException? Fail { get; set; }

        public void Release(string tag, DateTimeOffset at, string schema, string body = "", bool prerelease = false)
        {
            _releases.Add(new HerdrRelease(tag, prerelease, at, body, "https://github.example/herdr/releases/tag/" + tag,
                [new HerdrReleaseAsset("herdr-windows-x86_64.zip", "sha256:" + new string('a', 64), "https://github.example/" + tag + ".zip")]));
            _files[HerdrApiSchema.SchemaPath + "@" + tag] = schema;
        }

        public void Main(string sha, string schema, string[]? files = null)
        {
            _head = sha;
            _files[HerdrApiSchema.SchemaPath + "@" + sha] = schema;
            _changed[sha] = files ?? [];
        }

        public Task<IReadOnlyList<HerdrRelease>> ReleasesAsync(CancellationToken ct) =>
            Fail is { } e ? throw e : Task.FromResult<IReadOnlyList<HerdrRelease>>(_releases.OrderByDescending(r => r.PublishedAt).ToList());

        public Task<string> FileAsync(string path, string gitRef, CancellationToken ct) =>
            Task.FromResult(_files.TryGetValue(path + "@" + gitRef, out var text) ? text : null!);

        public Task<HerdrHead> DefaultHeadAsync(CancellationToken ct) => Task.FromResult(new HerdrHead("master", _head));

        public Task<HerdrComparison> CompareAsync(string baseSha, string headSha, CancellationToken ct) =>
            Task.FromResult(new HerdrComparison([new HerdrCommit(headSha, "change at " + headSha, "https://github.example/commit/" + headSha)],
                _changed.TryGetValue(headSha, out var files) ? files : []));
    }

    private sealed class FakeContract : IHerdrContractRunner
    {
        public List<string> Calls { get; } = [];

        public HerdrContractResult Result { get; set; } = new(true, 16, 0, 0, [], "contract rows passed");

        public Task<HerdrContractResult> RunAsync(HerdrRelease release, string repoRoot, CancellationToken ct)
        {
            Calls.Add(release.Tag);
            return Task.FromResult(Result);
        }
    }
}
