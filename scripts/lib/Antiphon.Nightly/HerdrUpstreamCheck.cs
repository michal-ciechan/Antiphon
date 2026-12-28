// GitHub #255: antiphon-scripts herdr-upstream-check. The daily check of upstream herdr that only Antiphon's maintainers
// run: from a Command schedule on our own instance (#257, #256), never as a server job, so no other installation polls
// herdr. Quiet when nothing changed. Each run reads herdr's releases and the head of its default branch, and compares with
// the state it recorded last time:
//   - a new stable release: its API schema against the last recorded stable one (HerdrApiSchema.Diff), the protocol, the
//     release-note lines that suggest a break, and the real contract rows against its Windows build (HerdrContractRun);
//   - a new preview release: reported only when its schema or protocol differs from the latest stable release;
//   - new commits on the default branch (herdr's is master) that touch the API (src/api, src/protocol, the schema):
//     reported only when the schema at the new head changes something Antiphon uses, changes the protocol, or breaks a
//     client. The committed schema is current at every commit: herdr's own test generated_protocol_schema_artifact_is_current
//     (src/api/schema/tests.rs) fails when it is stale.
// The first run records a baseline. The state lives outside the checkout (a schedule runs in a scratch worktree):
// --state, else HERDR_CHECK_STATE, else the user's local application data. Human lines on stdout, then the last stdout
// line is the JSON summary a Command schedule records: {"status":"ok|changed|failed","summary":...,"links":[...],...};
// "changed" and "failed" become a Needs me item there. Exit 0 ok or changed, 1 failed (the state is left as it was),
// 2 usage. ASCII only.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Antiphon.Nightly
{
    /// <summary>GitHub #255: the check's options.</summary>
    public sealed record HerdrUpstreamOptions(string RepoRoot, string StatePath, string Upstream, string Contract, bool WhatIf)
    {
        public const string Usage = "herdr-upstream-check [--repo-root <checkout>] [--state <file>] [--upstream <owner/name>] [--contract auto|always|never] [--what-if]";

        /// <summary><c>auto</c>: run the contract rows for a new stable release; <c>always</c>: also on the baseline run.</summary>
        public static readonly string[] ContractModes = { "auto", "always", "never" };

        public static HerdrUpstreamOptions Parse(IReadOnlyList<string> args, string workingDirectory, Func<string, string> environment)
        {
            var parsed = NightlyArgs.Parse(args, new[] { "--repo-root", "--state", "--upstream", "--contract" }, new[] { "--what-if" });
            var contract = parsed.Value("--contract", "auto");
            if (!ContractModes.Contains(contract, StringComparer.Ordinal))
                throw new NightlyUsageException("--contract must be auto, always or never, not '" + contract + "'");
            var state = parsed.Value("--state") ?? environment("HERDR_CHECK_STATE") ?? DefaultStatePath(environment);
            return new HerdrUpstreamOptions(Path.GetFullPath(parsed.Value("--repo-root", workingDirectory)), state,
                parsed.Value("--upstream", GitHubHerdrUpstreamSource.DefaultRepository), contract, parsed.Switch("--what-if"));
        }

        private static string DefaultStatePath(Func<string, string> environment)
        {
            var root = environment("LOCALAPPDATA");
            if (string.IsNullOrEmpty(root))
            {
                var xdg = environment("XDG_STATE_HOME");
                root = !string.IsNullOrEmpty(xdg) ? xdg : Path.Combine(environment("HOME") ?? Path.GetTempPath(), ".local", "state");
            }

            return Path.Combine(root, "Antiphon", "herdr-upstream", "state.json");
        }
    }

    /// <summary>GitHub #255: the outcome. <see cref="Status"/> is ok, changed or failed.</summary>
    public sealed record HerdrUpstreamResult(string Status, string Summary, IReadOnlyList<string> Links, JsonArray Findings)
    {
        public int ExitCode => Status == HerdrUpstreamCheck.Failed ? 1 : 0;

        /// <summary>The one-line JSON summary, the last stdout line.</summary>
        public string ToJsonLine() => new JsonObject
        {
            ["status"] = Status,
            ["summary"] = Summary,
            ["links"] = new JsonArray(Links.Select(l => (JsonNode)JsonValue.Create(l)).ToArray()),
            ["findings"] = Findings.DeepClone(),
        }.ToJsonString();
    }

    /// <summary>GitHub #255: the check. All I/O goes through its seams; tests pass fakes and a temporary state file.</summary>
    public static class HerdrUpstreamCheck
    {
        public const string Ok = "ok";
        public const string Changed = "changed";
        public const string Failed = "failed";

        /// <summary>Paths under which a default-branch commit can change the API.</summary>
        public static readonly string[] ApiPaths = { "src/api/", "src/protocol/", HerdrApiSchema.SchemaPath };

        /// <summary>Release-note words that suggest a break worth reading about.</summary>
        private static readonly Regex BreakWords = new Regex(
            @"\b(breaking|removed?|renamed?|deprecat\w*|protocol|incompatib\w*|process[_ ]info|foreground|subscri\w*|events?_lost|replay\w*|pane\.close\w*)\b",
            RegexOptions.IgnoreCase);

        public static async Task<HerdrUpstreamResult> RunAsync(HerdrUpstreamOptions options, IHerdrUpstreamSource source, IHerdrContractRunner contract,
            Func<DateTimeOffset> clock, TextWriter output, CancellationToken ct)
        {
            HerdrUpstreamResult result;
            try
            {
                result = await CheckAsync(options, source, contract, clock, output, ct);
            }
            catch (HerdrUpstreamException e)
            {
                result = new HerdrUpstreamResult(Failed, "the herdr upstream check could not run: " + e.Message, Array.Empty<string>(), new JsonArray());
            }
            catch (IOException e)
            {
                result = new HerdrUpstreamResult(Failed, "the herdr upstream check could not read or write its state: " + e.Message, Array.Empty<string>(),
                    new JsonArray());
            }

            output.WriteLine(result.Summary);
            output.WriteLine(result.ToJsonLine());
            return result;
        }

        private static async Task<HerdrUpstreamResult> CheckAsync(HerdrUpstreamOptions options, IHerdrUpstreamSource source, IHerdrContractRunner contract,
            Func<DateTimeOffset> clock, TextWriter output, CancellationToken ct)
        {
            var used = HerdrUsedSurface.Scan(options.RepoRoot);
            var releases = await source.ReleasesAsync(ct);
            var stable = releases.Where(r => !r.Prerelease).OrderByDescending(r => r.PublishedAt).FirstOrDefault()
                ?? throw new HerdrUpstreamException(source.Repository + " has no stable release.");
            var preview = releases.Where(r => r.Prerelease && r.PublishedAt > stable.PublishedAt).OrderByDescending(r => r.PublishedAt).FirstOrDefault();
            var head = await source.DefaultHeadAsync(ct);
            var mainSha = head.Sha;
            var state = ReadState(options.StatePath);
            var findings = new JsonArray();
            var links = new List<string>();
            var lines = new List<string>();
            var stableSchema = await SchemaAsync(source, stable.Tag, ct);

            if (state is null)
            {
                var mainSchema = await SchemaAsync(source, mainSha, ct);
                var baseline = new JsonObject
                {
                    ["stable"] = Release(stable, stableSchema?.Protocol),
                    ["preview"] = preview is null ? null : Release(preview, null),
                    ["head"] = new JsonObject { ["branch"] = head.Branch, ["sha"] = mainSha, ["protocol"] = mainSchema?.Protocol },
                };
                var summary = "baseline recorded: herdr " + stable.Tag + " " + Protocol(stableSchema?.Protocol, used)
                    + (preview is null ? "" : ", preview " + preview.Tag) + ", " + head.Branch + " " + Short(mainSha) + " " + Protocol(mainSchema?.Protocol, used) + ".";
                if (options.Contract == "always")
                {
                    var run = await contract.RunAsync(stable, options.RepoRoot, ct);
                    baseline["contract"] = Contract(stable.Tag, run);
                    summary += " Contract rows on " + stable.Tag + ": " + Describe(run) + ".";
                }

                WriteState(options, baseline, clock);
                output.WriteLine("herdr upstream (" + source.Repository + "): first run.");
                return new HerdrUpstreamResult(Ok, summary, new[] { stable.Url }, findings);
            }

            var recordedStable = state["stable"]?["tag"]?.GetValue<string>();
            var recordedPreview = state["preview"]?["tag"]?.GetValue<string>();
            var recordedMain = state["head"]?["sha"]?.GetValue<string>();
            var next = (JsonObject)state.DeepClone();

            if (recordedStable != stable.Tag)
            {
                var before = recordedStable is null ? null : await SchemaAsync(source, recordedStable, ct);
                var changes = before is null || stableSchema is null ? Array.Empty<HerdrApiChange>() : HerdrApiSchema.Diff(before, stableSchema, used);
                var notes = ReleaseNoteLines(stable.Body);
                var run = options.Contract == "never" ? HerdrContractResult.NotRun("--contract never; not run") : await contract.RunAsync(stable, options.RepoRoot, ct);
                var finding = Finding("release", stable.Tag, stable.Url, before?.Protocol, stableSchema?.Protocol, changes, used);
                finding["releaseNotes"] = new JsonArray(notes.Select(n => (JsonNode)JsonValue.Create(n)).ToArray());
                finding["contract"] = Contract(stable.Tag, run);
                if (before is null || stableSchema is null)
                    finding["schema"] = "the API schema is missing at " + (before is null ? recordedStable ?? "the previous release" : stable.Tag) + "; nothing compared";
                findings.Add(finding);
                links.Add(stable.Url);
                lines.Add("herdr " + stable.Tag + " released (was " + (recordedStable ?? "none") + "): " + Protocol(stableSchema?.Protocol, used)
                    + ", " + Count(changes) + "; contract rows: " + Describe(run) + ".");
                next["stable"] = Release(stable, stableSchema?.Protocol);
                next["contract"] = Contract(stable.Tag, run);
            }

            if (preview is not null && preview.Tag != recordedPreview)
            {
                var previewSchema = await SchemaAsync(source, preview.Tag, ct);
                var changes = previewSchema is null || stableSchema is null ? Array.Empty<HerdrApiChange>() : HerdrApiSchema.Diff(stableSchema, previewSchema, used);
                if (changes.Count > 0)
                {
                    findings.Add(Finding("preview", preview.Tag, preview.Url, stableSchema?.Protocol, previewSchema?.Protocol, changes, used));
                    links.Add(preview.Url);
                    lines.Add("herdr preview " + preview.Tag + " differs from " + stable.Tag + ": " + Protocol(previewSchema?.Protocol, used) + ", " + Count(changes) + ".");
                }

                next["preview"] = Release(preview, previewSchema?.Protocol);
            }

            if (recordedMain is not null && recordedMain != mainSha)
            {
                var comparison = await source.CompareAsync(recordedMain, mainSha, ct);
                var touched = comparison.Files.Where(f => ApiPaths.Any(p => f.StartsWith(p, StringComparison.Ordinal))).ToList();
                var mainProtocol = IntOf(state["head"]?["protocol"]);
                if (touched.Count > 0)
                {
                    var before = await SchemaAsync(source, recordedMain, ct);
                    var after = await SchemaAsync(source, mainSha, ct);
                    mainProtocol = after?.Protocol ?? mainProtocol;
                    var changes = before is null || after is null ? Array.Empty<HerdrApiChange>() : HerdrApiSchema.Diff(before, after, used);
                    var worth = changes.Where(c => c.Used || c.Breaking).ToList();
                    if (worth.Count > 0)
                    {
                        var compare = "https://github.com/" + source.Repository + "/compare/" + recordedMain + "..." + mainSha;
                        var finding = Finding("branch", head.Branch + "@" + Short(mainSha), compare, before.Protocol, after.Protocol, changes, used);
                        finding["commits"] = new JsonArray(comparison.Commits.Take(10)
                            .Select(c => (JsonNode)new JsonObject { ["sha"] = Short(c.Sha), ["subject"] = c.Subject, ["url"] = c.Url }).ToArray());
                        finding["files"] = new JsonArray(touched.Take(20).Select(f => (JsonNode)JsonValue.Create(f)).ToArray());
                        findings.Add(finding);
                        links.Add(compare);
                        lines.Add("herdr " + head.Branch + " " + Short(recordedMain) + ".." + Short(mainSha) + " changes the API (unreleased): " + Protocol(after.Protocol, used)
                            + ", " + Count(changes) + ".");
                    }
                }

                next["head"] = new JsonObject { ["branch"] = head.Branch, ["sha"] = mainSha, ["protocol"] = mainProtocol };
            }

            WriteState(options, next, clock);
            if (findings.Count == 0)
                return new HerdrUpstreamResult(Ok, "herdr upstream: no change (" + stable.Tag + ", " + head.Branch + " " + Short(mainSha) + ").", Array.Empty<string>(), findings);
            // RunAsync prints the summary (these lines, joined) and then the JSON line.
            return new HerdrUpstreamResult(Changed, string.Join(" ", lines), links, findings);
        }

        /// <summary>The schema at a ref, its protocol filled from <c>src/protocol/wire.rs</c> when it has none; null when herdr has no schema there.</summary>
        private static async Task<HerdrApiSchema> SchemaAsync(IHerdrUpstreamSource source, string gitRef, CancellationToken ct)
        {
            var json = await source.FileAsync(HerdrApiSchema.SchemaPath, gitRef, ct);
            if (json is null)
                return null;
            var schema = HerdrApiSchema.Parse(json);
            if (schema.Protocol is not null)
                return schema;
            var wire = await source.FileAsync(HerdrApiSchema.WirePath, gitRef, ct);
            var protocol = HerdrApiSchema.ProtocolFromWire(wire);
            return protocol is null ? schema : HerdrApiSchema.Parse(WithProtocol(json, protocol.Value));
        }

        private static string WithProtocol(string json, int protocol)
        {
            var node = JsonNode.Parse(json).AsObject();
            node["protocol"] = protocol;
            return node.ToJsonString();
        }

        private static JsonObject Finding(string kind, string reference, string url, int? before, int? after, IReadOnlyList<HerdrApiChange> changes, HerdrUsedSurface used)
        {
            JsonArray List(IEnumerable<HerdrApiChange> items) =>
                new JsonArray(items.Select(c => (JsonNode)(c.Item + ": " + c.Detail)).ToArray());
            return new JsonObject
            {
                ["kind"] = kind,
                ["ref"] = reference,
                ["url"] = url,
                ["protocol"] = after,
                ["previousProtocol"] = before,
                ["protocolVerified"] = after is int p && used.Verified.Contains(p),
                ["usedByAntiphon"] = List(changes.Where(c => c.Used)),
                ["breaking"] = List(changes.Where(c => c.Breaking && !c.Used)),
                ["additive"] = changes.Count(c => !c.Breaking && !c.Used),
            };
        }

        private static JsonObject Release(HerdrRelease release, int? protocol) => new JsonObject
        {
            ["tag"] = release.Tag,
            ["publishedAt"] = release.PublishedAt.ToString("o"),
            ["protocol"] = protocol,
        };

        private static JsonObject Contract(string tag, HerdrContractResult run) => run.HostFailed
            ? throw new HerdrUpstreamException(run.Note)
            : new JsonObject
        {
            ["tag"] = tag,
            ["ran"] = run.Ran,
            ["passed"] = run.Passed,
            ["failed"] = run.Failed,
            ["skipped"] = run.Skipped,
            ["failedRows"] = new JsonArray(run.FailedRows.Select(r => (JsonNode)JsonValue.Create(r)).ToArray()),
            ["note"] = run.Note,
        };

        /// <summary>Release-note lines with a word that suggests a break, at most ten, each at most 200 characters.</summary>
        public static IReadOnlyList<string> ReleaseNoteLines(string body) =>
            (body ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && BreakWords.IsMatch(l))
                .Select(l => l.Length > 200 ? l.Substring(0, 200) + "..." : l).Take(10).ToList();

        private static string Protocol(int? protocol, HerdrUsedSurface used) =>
            protocol is int p
                ? "protocol " + p + (used.Verified.Contains(p) ? " (verified)" : " (not verified here; verified: " + used.VerifiedRange + ")")
                : "protocol unknown";

        private static string Count(IReadOnlyList<HerdrApiChange> changes)
        {
            var usedCount = changes.Count(c => c.Used);
            var breaking = changes.Count(c => c.Breaking && !c.Used);
            return usedCount + " change(s) to what Antiphon uses, " + breaking + " other breaking, " + (changes.Count - usedCount - breaking) + " additive";
        }

        private static string Describe(HerdrContractResult run) =>
            run.Ran ? run.Passed + " passed, " + run.Failed + " failed, " + run.Skipped + " skipped" + (run.Failed > 0 ? " (" + string.Join(", ", run.FailedRows.Take(5)) + ")" : "")
                : run.Note;

        private static int? IntOf(JsonNode node) => node is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;

        private static string Short(string sha) => string.IsNullOrEmpty(sha) ? "none" : sha.Length > 10 ? sha.Substring(0, 10) : sha;

        private static JsonObject ReadState(string path)
        {
            if (!File.Exists(path))
                return null;
            try
            {
                return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            }
            catch (JsonException e)
            {
                throw new HerdrUpstreamException("the state file " + path + " is not valid JSON (" + e.Message + "); move it aside to record a new baseline", e);
            }
        }

        private static void WriteState(HerdrUpstreamOptions options, JsonObject state, Func<DateTimeOffset> clock)
        {
            if (options.WhatIf)
                return;
            state["checkedAt"] = clock().ToString("o");
            Directory.CreateDirectory(Path.GetDirectoryName(options.StatePath));
            var temp = options.StatePath + ".tmp";
            File.WriteAllText(temp, state.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, options.StatePath, overwrite: true);
        }
    }
}
