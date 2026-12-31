// CARD-2607. One read-only admission for settlement, explicit late credit, publication and promotion.
// The attempt owns immutable inputs. Green and publication records are derived from them, never inputs to replay.
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.IO.Hashing;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Antiphon.Nightly;

internal sealed class RcImpactCredit
{
    private readonly string _release, _checkout, _repository;
    private readonly ReleaseGateRemote _remote;
    private readonly ReleaseGateSeams _io;
    private readonly DateTime _now;
    private readonly List<string> _evidence = new();
    private readonly SortedSet<string> _outside = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private string _line;
    private Run _run;
    private JsonObject _facts;

    private RcImpactCredit(string release, string checkout, string repository, ReleaseGateRemote remote, ReleaseGateSeams io, DateTime now)
    {
        _release = release;
        _checkout = checkout;
        _repository = repository;
        _remote = remote;
        _io = io;
        _now = now;
    }

    internal string Digest { get; private set; }
    internal int Executed => _run.Scheduled.Count;
    internal int Carried => _run.Carried.Count;
    internal string RunId => _run.Id;
    /// <summary>Selected classes no rc suite runs, as "class | project | the pinned policy's reason", over the whole chain of runs.</summary>
    internal string[] OutsideRc => _outside.ToArray();
    internal string Sha => _run.Sha;
    internal string CandidateId => _run.Candidate;
    internal bool Matches(string candidate, string sha, string run, string scope) =>
        candidate == CandidateId && sha == Sha && run == RunId && scope == "Impact";

    internal JsonObject Green()
    {
        var green = _facts.DeepClone().AsObject();
        green["gateCredit"] = true;
        green["creditKind"] = "rc-release";
        green["impactDigest"] = Digest;
        green["selectedOutsideRc"] = new JsonArray(OutsideRc.Select(v => (JsonNode)v).ToArray());
        return green;
    }

    internal AuthorityCheck Authority()
    {
        var policy = _run.Policy;
        return new AuthorityCheck
        {
            Ok = true, Impact = this, Pinned = new PinnedAuthority
            {
                Ok = true, Policy = policy, Digest = Digest,
                Authority = new AuthorityRecord
                {
                    CandidateId = CandidateId, CandidateRef = _line, Sha = Sha, Repository = _repository,
                    PolicyBlobId = _run.Blob, PolicyHash = policy.PolicyHash, RequiredSuites = policy.RequiredSuites, Exclusions = policy.Exclusions
                }
            },
            Suites = policy.RequiredSuites.Select(s => new OrderedDictionary
            {
                ["id"] = s, ["executedGroups"] = _run.Scheduled.Count(k => k.Suite == s),
                ["carriedGroups"] = _run.Carried.Keys.Count(k => k.Suite == s),
                ["passed"] = _run.Passes.GetValueOrDefault(s), ["toleratedSkips"] = _run.Skips.GetValueOrDefault(s),
                ["processPassed"] = s is "client" or "scripts"
            }).ToArray()
        };
    }

    internal static string SourceDigest(string checkout) => ReleaseAuthority.Sha256Text(
        NightlyDocuments.CanonicalJson(ReleaseAuthority.ScriptHashes(Path.Combine(checkout, "scripts"))));

    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new NightlyRefusal(reason);
    }
    private static string S(JsonNode doc, string key) => doc?[key] is JsonValue v && v.TryGetValue<string>(out var text) ? text : "";
    private static bool Is(JsonNode doc, string key, bool expected) =>
        doc?[key] is JsonValue v && v.TryGetValue<bool>(out var flag) && flag == expected;
    private static int Number(JsonNode doc, string key) => doc?[key] is JsonValue v && v.TryGetValue<int>(out var n) ? n : -1;
    private static JsonArray Rows(JsonNode doc, string key) => doc?[key] as JsonArray ?? throw new NightlyRefusal("impact-missing:" + key);
    private static string[] Strings(JsonNode doc, string key) => Rows(doc, key).Select(v => v.GetValue<string>()).ToArray();
    private static string Value(object doc, string key) => PsValue.Str(PsValue.Prop(doc, key));
    private static string Line(string value)
    {
        if (value.StartsWith("origin/", StringComparison.Ordinal)) value = value.Substring(7);
        return value.StartsWith("refs/heads/", StringComparison.Ordinal) ? value.Substring(11) : value;
    }
    private string PathIn(string root, string file) =>
        ReleaseSelectionAttempt.AssertPath(Path.Combine(root, file), root, _checkout);
    private string FileIn(string root, string file, string reason)
    {
        var path = PathIn(root, file);
        Require(File.Exists(path), reason);
        _evidence.Add(file + "=" + NightlyPaths.FileSha256(path));
        return path;
    }
    private JsonObject Read(string root, string file, string reason) =>
        JsonNode.Parse(File.ReadAllBytes(FileIn(root, file, reason))) as JsonObject ?? throw new NightlyRefusal(reason);
    private string Git(params string[] args)
    {
        var answer = _remote.Git(_checkout, args);
        Require(answer.ExitCode == 0, "impact-git:" + args[0]);
        return (answer.Output ?? "").Trim();
    }

    internal static RcImpactCredit Admit(string release, string candidate, string run, string checkout, string repository,
        ReleaseGateRemote remote, ReleaseGateSeams io, string tools, DateTime now, bool explicitRun = false)
    {
        var proof = new RcImpactCredit(release, checkout, repository, remote, io, now);
        try
        {
            proof.Check(candidate, run, tools, explicitRun);
            return proof;
        }
        catch (NightlyRefusal) { throw; }
        catch (Exception e) when (e is not OutOfMemoryException) { throw new NightlyRefusal("impact-evidence-invalid:" + e.GetType().Name); }
    }

    private void Check(string candidate, string run, string tools, bool explicitRun)
    {
        ReleaseSelectionAttempt.Component(candidate);
        ReleaseSelectionAttempt.Component(run);
        var root = ReleaseGateCredit.CandidateRoot(_release, candidate);
        JsonObject journal;
        try
        {
            journal = Read(root, "candidate.json", "missing-evidence");
            var dir = PathIn(root, Path.Combine("attempts", run));
            _facts = Read(dir, "impact-run.json", "impact-run-missing");
        }
        catch (NightlyRefusal refused)
        {
            throw new NightlyRefusal(RefusalLines.WithUnknown([refused.Message]));
        }
        var sha = S(_facts, "sha");
        _line = Line(S(_facts, "ref"));
        // A failure here stops before the file walk. Report independent failures first, then recorded reasons.
        var early = CollectEarly(candidate, run, _repository, journal, _facts);
        if (early != null) throw new NightlyRefusal(early);
        var start = ReleaseGateCredit.Utc(S(_facts, "startedAt"));
        var end = ReleaseGateCredit.Utc(S(_facts, "completedAt"));
        Require(start != null && end >= start && end <= _now.AddSeconds(120), "impact-time");
        Require(_repository.Length > 0 && ReleaseAuthority.RepositoryName(Git("remote", "get-url", "origin")) == _repository, "impact-origin");
        Require(Git("rev-parse", "HEAD") == sha && Git("status", "--porcelain", "--untracked-files=no").Length == 0, "impact-checkout");
        var live = _remote.Head(_checkout, _line);
        Require(live.Status == ReleaseGateRef.Found, "remote-candidate-unresolved");
        Require(live.Sha == sha, "remote-candidate-moved");
        var source = SourceDigest(_checkout);
        _evidence.Add(source);
        var legacy = _facts["selectionAttemptDigest"] == null;
        if (legacy) Require(explicitRun || File.Exists(PathIn(root, "complete-green.json")), "impact-legacy-explicit");
        else Require(S(_facts, "sourceDigest") == source && S(_facts, "repository") == _repository, "impact-source");
        _run = Load(sha, run, true, legacy);
        Require(_run.Policy.PolicyHash == S(_facts, "policyHash"), "policy-hash-mismatch");
        Linux(PathIn(root, "linux"), tools);
        Digest = ReleaseAuthority.Sha256Text(string.Join("\n", _evidence));
    }

    /// <summary>
    /// Independent checks that used to stop at the first refusal. Null when all of them pass, so admission continues
    /// unchanged. Otherwise show a bounded list in check order and mark later reasons unknown.
    /// </summary>
    internal static string CollectEarly(string candidate, string run, string repository, JsonObject journal, JsonObject facts)
    {
        var found = new List<string>();
        void Note(bool ok, string reason)
        {
            if (!ok) found.Add(reason);
        }
        var sha = S(facts, "sha");
        var line = Line(S(facts, "ref"));
        Note(ReleaseGateCredit.FullSha(sha) && ReleaseGateCredit.RcLine(line) && ReleaseGateCredit.Candidate(line, sha).CandidateId == candidate
            && S(facts, "candidateId") == candidate && S(facts, "runId") == run && S(facts, "expectedSha") == sha, "impact-run-identity");
        Note(S(journal, "candidateId") == candidate && S(journal, "sha") == sha && Line(S(journal, "ref")) == line
            && Number(journal, "schemaVersion") == 1 && Line(S(journal, "sourceRef")) == line
            && Is(journal, "pushed", false) && ReleaseAuthority.RepositoryName(S(journal, "remoteUrl")) == repository, "impact-journal-pin");
        Note(S(facts, "phase") == "final" && S(facts, "profile") == "rc" && S(facts, "trigger") == "rc"
            && S(facts, "selectionMode") == "Impact" && S(facts, "coverageScope") == "Impact" && S(facts, "platform") == "windows"
            && S(facts, "requestedSelectionMode") is "" or "Impact", "impact-scope");
        foreach (var key in new[] { "diagnostic", "seamed", "noReport", "partial" })
            Note(!facts.ContainsKey(key) || Is(facts, key, false), "impact-" + key);
        foreach (var key in new[] { "coverageComplete", "testsPassed", "reportDelivered", "succeeded" })
            Note(Is(facts, key, true), "impact-flag:" + key);
        foreach (var key in new[] { "testExit", "reportExit", "exitCode" })
            Note(Number(facts, key) == 0, "impact-exit:" + key);
        return found.Count == 0 ? null : RefusalLines.WithUnknown(found, facts);
    }

    private readonly record struct Key(string Suite, string Chunk);
    private sealed record Group(string[] Classes, string[] Uids, string[] Methods, bool Invariant = false)
    {
        internal string Cases { get; } = RcImpactSelection.CaseDigest(Uids);
    }
    private sealed class Run
    {
        internal string Id, Sha, Candidate, Dir, Log, Timing, Attempt, Blob, Carry, SeedDigest = "";
        internal JsonObject Summary, Selection, Schedule;
        internal bool Stopped;
        internal AuthorityPolicy Policy;
        internal IReadOnlyDictionary<string, string> Inputs;
        internal RcSkipEntry[] Roster;
        internal RcImpactPlan Plan, Range;
        internal object Seed;
        internal Run Prior;
        internal readonly Dictionary<Key, Group> Groups = new();
        internal readonly Dictionary<string, Dictionary<string, object>> Nodes = new();
        internal readonly HashSet<Key> Selected = new();
        internal readonly Dictionary<string, HashSet<string>> Discovered = new();
        internal readonly HashSet<(string Project, string Class)> Elsewhere = new();
        internal readonly HashSet<string> Missing = new(StringComparer.Ordinal);
        internal readonly HashSet<Key> Scheduled = new();
        internal readonly Dictionary<(string Suite, string Cases), RcRestartChunk> Carried = new();
        internal readonly Dictionary<string, int> Passes = new(), Skips = new();
        internal readonly Dictionary<Key, JsonNode> Results = new();
    }

    // Planning uses the same retained attempts, ancestry, skips and original terminal evidence as admission.
    internal static QualificationRestart.PassProof ProvenPasses(string checkout, string release, string log, object seed) =>
        ProvenPasses(checkout, release, log, seed, null);

    internal static QualificationRestart.PassProof ProvenPasses(string checkout, string release, string log, object seed, ReleaseGateSeams io)
    {
        var dir = new DirectoryInfo(log);
        var candidate = Value(seed, "sourceCandidateId");
        ReleaseSelectionAttempt.Component(candidate);
        if (string.IsNullOrEmpty(release))
        {
            // <release>/candidates/<candidate>/logs/<run>
            var candidates = dir.Parent?.Parent?.Parent;
            if (candidates?.Name != "candidates" || candidates.Parent == null) return null;
            release = candidates.Parent.FullName;
        }
        var proof = new RcImpactCredit(release, checkout, ReleasePublishOptions.DefaultRepository,
            new ReleaseGateRemote(io?.Git, null, null), io, DateTime.UtcNow);
        var run = proof.Load(Value(seed, "sourceSha"), Value(seed, "sourceRunId"), false, candidate: candidate);
        Require(Path.TrimEndingDirectorySeparator(dir.FullName) == run.Log, "impact-carry-source");
        return proof.Passes(run);
    }

    private QualificationRestart.PassProof Passes(Run run) =>
        new(run.Prior?.Id, run.Carried, (suite, chunk, digest) =>
        {
            var key = new Key(suite, chunk);
            Require(run.Groups.TryGetValue(key, out var group) && group.Cases == digest, "impact-carry-membership");
            Require(run.Plan == null || run.Scheduled.Contains(key), "impact-carry-origin");
            Verdict(run, key, true);
        });

    private Run Load(string sha, string id, bool current, bool legacy = false, string candidate = null)
    {
        ReleaseSelectionAttempt.Component(id);
        Require(_seen.Add(sha + "/" + id), "impact-source-cycle");
        candidate ??= ReleaseGateCredit.Candidate(_line, sha).CandidateId;
        var root = ReleaseGateCredit.CandidateRoot(_release, candidate);
        var dir = PathIn(root, Path.Combine("attempts", id));
        var a = Read(dir, "selection-attempt.json", "impact-attempt-missing");
        if (_line == null)
        {
            _line = Line(S(a, "candidateRef"));
            Require(ReleaseGateCredit.RcLine(_line) && candidate == ReleaseGateCredit.Candidate(_line, sha).CandidateId, "impact-source-line");
        }
        var selection = Read(dir, "selection.json", "impact-selection-missing");
        Require(S(a, "format") == ReleaseSelectionAttempt.AttemptFormat && S(selection, "format") == ReleaseSelectionAttempt.SelectionFormat
            && S(a, "candidateSha") == sha && S(selection, "candidateSha") == sha && S(a, "candidateId") == candidate
            && S(a, "runId") == id && Number(a, "attempt") > 0 && S(a, "profile") == "rc", "impact-attempt-identity");
        Require(Line(S(a, "candidateRef")) == _line, "impact-source-line");
        Require(S(a, "repository") == _repository, "impact-repository");
        var mode = S(a, "requestedMode");
        var effective = legacy ? "Full" : mode;
        Require((mode == "Impact" || !current && mode == "Full") && S(selection, "requestedMode") == mode &&
            S(a, "effectiveMode") == effective && S(selection, "effectiveMode") == effective && S(a, "coverageScope") == effective
            && S(selection, "coverageScope") == effective && Is(selection, "executionEvidence", false), "impact-attempt-scope");
        Require(S(a, "selectionDigest") == NightlyPaths.FileSha256(PathIn(dir, "selection.json"))
            && S(a, "baselineSha") == S(selection, "baselineSha"), "impact-selection-digest");
        var blob = _io?.PolicyBlob?.Invoke(sha) ?? ReleaseAuthority.ReadPinnedBlob(_checkout, sha);
        var policy = ReleaseAuthority.PolicyFromBytes(blob.Bytes);
        Require(S(a["contract"], "policyHash") == policy.PolicyHash && ReleaseAuthority.GitBlobId(blob.Bytes) == blob.BlobId, "policy-hash-mismatch");
        _evidence.Add(sha + ":" + blob.BlobId + ":" + policy.PolicyHash);
        var timing = S(a, "timingRoot");
        var logs = Path.GetDirectoryName(timing);
        Require(!string.IsNullOrEmpty(logs) && Path.GetFileName(timing) == "timing-" + id, "impact-timing-root");
        string log;
        if (current)
        {
            log = S(_facts, "logDir");
            Require((legacy || S(_facts, "logRoot") == logs && S(_facts, "timingRoot") == timing)
                && Path.GetDirectoryName(log) == logs && S(_facts, "summaryPath") == Path.Combine(log, "summary.json"), "impact-log-root");
        }
        else
        {
            // NightlyRunParts.RunDirectoryName. The sibling timing-<id> ends alike and holds the phase summary.
            var matches = Directory.GetDirectories(logs, "*-" + id.Substring(0, Math.Min(8, id.Length)))
                .Where(d => Regex.IsMatch(Path.GetFileName(d), "^[0-9]{4}-[0-9]{2}-[0-9]{2}-[0-9]{4}-" + Regex.Escape(id.Substring(0, Math.Min(8, id.Length))) + @"\z"))
                .Where(d => File.Exists(Path.Combine(d, "summary.json")) || File.Exists(Path.Combine(d, "owner.json"))).ToArray();
            Require(matches.Length == 1, "impact-log-ambiguous");
            log = matches[0];
        }
        ReleaseSelectionAttempt.AssertPath(log, logs, _checkout);
        var run = new Run { Id = id, Sha = sha, Candidate = candidate, Dir = dir, Timing = timing, Log = log,
            Attempt = Number(a, "attempt").ToString(CultureInfo.InvariantCulture), Selection = selection, Policy = policy, Blob = blob.BlobId };
        run.Stopped = !current && !File.Exists(PathIn(log, "summary.json"));
        var summary = run.Summary = Read(log, run.Stopped ? "owner.json" : "summary.json", "impact-summary-missing");
        if (run.Stopped) Require(S(summary, "candidateId") == candidate && S(summary, "attempt") == run.Attempt, "impact-stopped-owner");
        foreach (var key in new[] { "seamed", "diagnostic", "partial", "noReport" })
            Require(!summary.ContainsKey(key) || Is(summary, key, false), "impact-summary-" + key);
        Require(S(summary, "runId") == id && S(summary, "sha") == sha && S(summary, "expectedSha") == sha && Line(S(summary, "gitRef")) == _line
            && S(summary, "timingRoot") == timing && S(summary, "logDir") == log && S(summary, "profile") == "rc" && S(summary, "trigger") == "rc"
            && S(summary, "platform") == "windows" && S(summary, "coverageScope") == mode, "impact-summary-identity");
        Require(S(summary, "policyHash") == policy.PolicyHash && Strings(summary, "requiredSuites").SequenceEqual(policy.RequiredSuites)
            && Strings(summary, "selectedSuites").SequenceEqual(policy.RequiredSuites), "impact-suite-universe");
        var digest = NightlyPaths.FileSha256(PathIn(dir, "selection-attempt.json"));
        if (mode == "Impact" && !legacy)
        {
            Require(S(summary, "candidateId") == candidate && S(summary, "selectionAttemptDigest") == digest &&
                S(summary, "attempt") == run.Attempt && S(summary, "impactDigest") == S(selection, "impactDigest"), "impact-summary-binding");
            if (current) Require(S(_facts, "selectionAttemptDigest") == digest && Number(_facts, "attempt") == Number(a, "attempt"), "impact-attempt-digest");
        }
        if (current)
        {
            foreach (var flag in new[] { "coverageComplete", "testsPassed", "succeeded" })
                Require(Is(summary, flag, true), "impact-summary-flag:" + flag);
            Require(!summary.ContainsKey("reportDelivered") || Is(summary, "reportDelivered", true), "impact-summary-report");
            Require(Rows(summary, "reasons").Count == 0, "impact-summary-partial");
        }
        run.Inputs = _io?.SelectorInputs?.Invoke(sha) ?? PinnedInputs(_checkout, sha, mode == "Impact");
        run.Roster = Rows(JsonNode.Parse(run.Inputs["tests/expected-platform-skips.json"]), "entries")
            .Select(e => new RcSkipEntry(S(e, "test"), S(e, "platform"), S(e, "reasonPrefix"), S(e, "reasonClass"))).ToArray();
        if (mode == "Impact") Replay(run, legacy);
        Plan(run);
        if (mode == "Impact") Dispatch(run, current);
        if (current && !legacy)
        {
            Require(S(_facts, "summaryDigest") == NightlyPaths.FileSha256(PathIn(log, "summary.json")), "impact-summary-digest");
            Require(S(_facts, "scheduleDigest") == NightlyPaths.FileSha256(PathIn(log, "dispatch-schedule.json")), "impact-schedule-digest");
        }
        return run;
    }

    // Read the census, project names and selector tables from the pin, including for historical
    // runs. Chunk the batch so a long history never requires a second worktree or a preview write.
    internal static Dictionary<string, string> PinnedInputs(string checkout, string sha, bool impact)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var paths = new List<string> { "tests/expected-platform-skips.json" };
        if (impact)
        {
            paths.AddRange(new[] { "tests/impacted-classes.json", "tests/derived-impact-index.json", "tests/test-selection-policy.json", TestSelection.PolicyPath });
            var tree = TestSelectionGit.Run(checkout, new[] { "ls-tree", "-r", "-z", "--name-only", sha, "--", "tests" });
            paths.AddRange(tree.Stdout.Split('\0').Where(p => p.EndsWith(".cs", StringComparison.Ordinal) || p.EndsWith(".csproj", StringComparison.Ordinal)));
        }
        foreach (var batch in paths.Chunk(300))
        {
            Require(!batch.Any(p => p.Contains('\n') || p.Contains('\r')), "impact-input-path");
            var read = ReleaseAuthority.GitWithInput(checkout, string.Concat(batch.Select(p => sha + ":" + p + "\n")), "cat-file", "--batch");
            Require(read.ExitCode == 0, "impact-inputs");
            var offset = 0;
            foreach (var path in batch)
            {
                var end = Array.IndexOf(read.Bytes, (byte)'\n', offset);
                Require(end > offset, "impact-inputs");
                var header = Encoding.ASCII.GetString(read.Bytes, offset, end - offset).Split(' ');
                Require(header.Length == 3 && header[1] == "blob", "impact-inputs");
                var size = int.Parse(header[2], CultureInfo.InvariantCulture);
                files.Add(path, Encoding.UTF8.GetString(read.Bytes, end + 1, size).TrimStart('\uFEFF'));
                offset = end + 2 + size;
            }
        }
        return files;
    }

    private void Replay(Run r, bool legacy)
    {
        var path = FileIn(r.Dir, QualificationRestart.SelectionFile, "impact-plan-missing");
        var doc = JsonNode.Parse(File.ReadAllBytes(path));
        var restart = S(doc, "mode") == "restart";
        var old = restart ? S(doc, "oldSha") : S(r.Selection, "baselineSha");
        Require(ReleaseGateCredit.FullSha(old) && old != r.Sha && _remote.Git(_checkout, "merge-base", "--is-ancestor", old, r.Sha).ExitCode == 0,
            "impact-ancestry");
        Require(legacy || S(r.Selection, "kind") == S(doc, "mode") && S(r.Selection, "impactDigest") == NightlyPaths.FileSha256(path), "impact-plan-digest");
        r.Range = ReplayRange(doc, _checkout, old, r.Sha, r.Inputs, _io?.Git);
        if (!restart)
        {
            Require(!legacy && r.Selection["seedDigest"] == null && r.Selection["carryDigest"] == null, "impact-range-replay");
            r.Plan = r.Range;
            return;
        }

        var source = S(doc, "sourceRunId");
        var candidate = ReleaseGateCredit.Candidate(_line, old).CandidateId;
        var seedPath = FileIn(r.Dir, QualificationRestart.SeedFile, "impact-seed-missing");
        r.SeedDigest = NightlyPaths.FileSha256(seedPath);
        r.Carry = FileIn(r.Dir, QualificationRestart.CarryFile, "impact-carry-missing");
        if (legacy)
        {
            var launch = Read(r.Dir, "launch-record.json", "impact-legacy-launch");
            var args = Strings(launch, "nightlyArguments");
            string Arg(string key) => Array.IndexOf(args, key) is var i && i >= 0 && i + 1 < args.Length ? args[i + 1] : "";
            Require(S(launch, "expectedSha") == r.Sha && Arg("-RunId") == r.Id && Arg("-SelectionMode") == "Impact"
                && Arg("-ExpectedSha") == r.Sha && Line(Arg("-Ref")) == _line && Arg("-SeedSourceCandidateId") == candidate
                && Arg("-PriorFailuresDigest") == r.SeedDigest && args.Contains("-AcceptCrossCandidateSeed")
                && Path.GetFileName(Arg("-ImpactSelectionPath")) == QualificationRestart.SelectionFile
                && Path.GetFileName(Arg("-PriorFailuresPath")) == QualificationRestart.SeedFile
                && !NightlyPaths.HasReparseAncestor(Arg("-ImpactSelectionPath")) && !NightlyPaths.HasReparseAncestor(Arg("-PriorFailuresPath"))
                && File.ReadAllBytes(Arg("-ImpactSelectionPath")).SequenceEqual(File.ReadAllBytes(path))
                && File.ReadAllBytes(Arg("-PriorFailuresPath")).SequenceEqual(File.ReadAllBytes(seedPath)), "impact-legacy-launch");
        }
        else Require(S(r.Selection, "sourceRunId") == source && S(r.Selection, "oldSha") == old && S(r.Selection, "sourceCandidateId") == candidate
            && S(r.Selection, "seedDigest") == r.SeedDigest && S(r.Selection, "carryDigest") == NightlyPaths.FileSha256(r.Carry), "impact-seed-binding");

        r.Plan = RcImpactSelection.FromDocument(doc.AsObject());
        Restart(r, old, source, seedPath, path);
    }

    internal static RcImpactPlan ReplayRange(JsonNode doc, string checkout, string old, string sha,
        IReadOnlyDictionary<string, string> inputs, NightlyGit git, List<string> reasons = null)
    {
        var expected = JsonNode.Parse(QualificationRestart.Impacted(checkout, old, sha, inputs, git));
        var range = RcImpactSelection.FromDocument(expected.AsObject());
        Require(JsonNode.DeepEquals(doc["ownership"], expected["ownership"]),
            $"impact-ownership-version: expected {expected["ownership"]}, got {doc["ownership"]}");
        if (S(doc, "mode") != "restart" && !JsonNode.DeepEquals(doc, expected))
        {
            if (reasons == null) throw new NightlyRefusal("impact-range-replay");
            reasons.Add("impact-range-replay");
            var supplied = Rows(doc, "classes").Select(e => (S(e, "project"), S(e, "class")));
            foreach (var (project, name) in range.Entries.Select(e => (e.Project, e.Class)).Except(supplied))
                reasons.Add("impact-missing-booking: " + project + "/" + name);
        }
        return range;
    }

    private void Restart(Run r, string old, string source, string seedPath, string path, List<string> reasons = null)
    {
        var seed = r.Seed = StoppedSeedFiles.Read(seedPath, r.SeedDigest);
        Require(Value(seed, "sourceSha") == old && Value(seed, "sourceRunId") == source &&
            Value(seed, "sourceCandidateId") == ReleaseGateCredit.Candidate(_line, old).CandidateId, "impact-seed-identity");
        var prior = r.Prior = Load(old, source, false);
        // The planner read each group's cases from the stopped run's planned manifests, the same ones Plan(prior) verified.
        var cases = prior.Groups.ToDictionary(g => g.Key.Suite + "/" + g.Key.Chunk, g => g.Value.Cases, StringComparer.Ordinal);
        var rendered = QualificationRestart.Replay(seed, r.Range, Passes(prior), r.Plan.Restart, old, r.Sha, cases);
        Check(File.ReadAllBytes(path).SequenceEqual(Encoding.UTF8.GetBytes(rendered.Selection)), "impact-plan-replay");
        Check(File.ReadAllBytes(r.Carry).SequenceEqual(Encoding.UTF8.GetBytes(rendered.Carry)), "impact-carry-replay");

        void Check(bool ok, string reason)
        {
            if (reasons == null) Require(ok, reason);
            else if (!ok) reasons.Add(reason);
        }
    }

    internal static void ReplayRestart(string checkout, string release, string line, string path, string seed, string digest,
        RcImpactPlan range, RcImpactPlan supplied, string old, string sha, string source, ReleaseGateSeams io, List<string> reasons)
    {
        Require(!string.IsNullOrEmpty(line) && !string.IsNullOrEmpty(release), "impact-restart-requires-ref-and-release-root");
        var proof = new RcImpactCredit(release, checkout, ReleasePublishOptions.DefaultRepository,
            new ReleaseGateRemote(io?.Git, null, null), io, DateTime.UtcNow) { _line = Line(line) };
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        seed ??= Path.Combine(dir, QualificationRestart.SeedFile);
        var run = new Run { Sha = sha, Range = range, Plan = supplied, SeedDigest = digest ?? NightlyPaths.FileSha256(seed),
            Carry = Path.Combine(dir, QualificationRestart.CarryFile) };
        proof.Restart(run, old, source, seed, path, reasons);
        if (!SeedMatches(run.Prior, seed)) reasons.Add("impact-source-evidence");
    }

    private static bool SeedMatches(Run prior, string path)
    {
        var payload = StoppedSeedFiles.ReplayPayload(prior.Log, prior.Timing, prior.Id, prior.Candidate, prior.Sha);
        return S(JsonNode.Parse(File.ReadAllBytes(path)), "payload") == payload;
    }

    private void Plan(Run r)
    {
        foreach (var suite in r.Policy.RequiredSuites)
        {
            if (suite is "client" or "scripts")
            {
                r.Groups.Add(new Key(suite, "all"), new Group([], [], []));
                continue;
            }
            var manifest = Read(r.Timing, "groups-planned-" + suite + ".json", "impact-plan-suite");
            Require(S(manifest, "suite") == suite && S(manifest, "runId") == r.Id && S(manifest, "attempt") == r.Attempt
                && S(manifest, "sourceDigest") == r.Sha && S(manifest, "policyDigest") == r.Policy.PolicyHash
                && Is(manifest, "requiredPartitionExact", true), "impact-plan-identity");
            var discovery = NightlyDiagnosticLog.ReadDiscovery(FileIn(r.Log, suite + "-profile.discovery.json", "impact-discovery"));
            var assembly = S(manifest, "assemblyDigest");
            Require(Regex.IsMatch(assembly, "^[a-f0-9]{64}$") && assembly == Value(discovery, "AssemblyHash"), "impact-plan-assembly");
            var exclusions = NightlyPolicy.ProfileExclusions(r.Policy.Object, "rc", suite, "windows");
            var nodes = PsValue.AsArray(PsValue.Prop(discovery, "Nodes"));
            var census = NightlyCensus.Census(nodes, exclusions, true);
            Require(PsValue.IsTrue(PsValue.Prop(census, "Ok")), "impact-discovery-census");
            r.Discovered[suite] = nodes.Select(n => RcImpactSelection.SimpleName(Value(n, "ClassName"))).ToHashSet(StringComparer.Ordinal);
            var selected = SelectedClasses(r, suite);
            var required = nodes.Where(n => !NightlyCensus.Excluded(n, exclusions, true)).ToDictionary(n => Value(n, "Uid"), StringComparer.Ordinal);
            r.Nodes[suite] = new Dictionary<string, object>(required, StringComparer.Ordinal);
            foreach (var group in Rows(manifest, "groups"))
            {
                var key = new Key(suite, S(group, "chunk"));
                ReleaseSelectionAttempt.Component(key.Chunk);
                var ids = Strings(group, "plannedTestIds");
                var methods = new List<string>();
                var classes = Strings(group, "classes");
                var found = new HashSet<string>(StringComparer.Ordinal);
                foreach (var uid in ids)
                {
                    Require(required.Remove(uid, out var node), "impact-plan-roster");
                    var cls = NightlyCensus.BareClassIdentity(Value(node, "ClassName"));
                    found.Add(cls);
                    methods.Add(cls + "." + Value(node, "Method"));
                }
                Require(ids.Length > 0 && (classes.Length == 0 || found.SetEquals(classes)), "impact-plan-members");
                if (RcImpactSelectedClass.Holds(selected, found))
                    r.Selected.Add(key);
                var invariant = key.Chunk.StartsWith("invariant-", StringComparison.Ordinal);
                Require(found.All(c => NightlyTestsPlan.IsInvariantClass(c) == invariant)
                    && ids.All(uid => NightlyTestsPlan.RepositoryInvariantNode(r.Nodes[suite][uid]) == invariant), "impact-invariant-group");
                Require(r.Groups.TryAdd(key, new Group(classes, ids.Order(StringComparer.Ordinal).ToArray(),
                    methods.Order(StringComparer.Ordinal).ToArray(), invariant)), "impact-plan-duplicate");
            }
            Require(required.Count == 0, "impact-plan-roster");
        }
        if (r.Stopped)
        {
            foreach (var row in StoppedExecution(r))
            {
                Require(S(row, "runId") == r.Id && S(row, "attempt") == r.Attempt, "impact-stopped-identity");
                var key = new Key(S(row, "suite"), S(row, "chunk"));
                Require(r.Groups.ContainsKey(key), "impact-stopped-result");
                Require(r.Results.TryAdd(key, row), "impact-stopped-duplicate");
            }
            return;
        }
        foreach (var row in Rows(r.Summary, "suites"))
            Require(r.Results.TryAdd(new Key(S(row, "id"), S(row, "chunk")), row), "impact-duplicate-result");
    }

    // The flat projection replaces earlier observations of a chunk. Only the journal
    // can prove uniqueness. Never open a recovery writer during admission or preview.
    private IEnumerable<JsonNode> StoppedExecution(Run r)
    {
        const string reason = "impact-stopped-execution";
        var journal = TestPhaseJournal.JournalRoot(r.Timing);
        var pointer = Read(journal, "current.json", reason);
        var generation = S(pointer, "generation");
        Require(S(pointer, "timingRoot") == r.Timing && Guid.TryParseExact(generation, "N", out _), reason);
        var dir = PathIn(journal, generation);
        var meta = Read(dir, "metadata.json", reason);
        Require(S(pointer, "metadataDigest") == NightlyPaths.FileSha256(PathIn(dir, "metadata.json"))
            && S(meta, "generation") == generation && S(meta, "runId") == r.Id && S(meta, "attempt") == r.Attempt
            && S(meta, "source") == r.Sha && Is(meta, "unresolved", false)
            && S(meta, "seedDigest") == "" && S(meta, "parentGeneration") == "", reason);
        // ReadGenerationPrefix stops at the first missing sequence, even if later records exist.
        var observations = 0;
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            var name = Path.GetFileName(file);
            PathIn(dir, name);
            if (name is not ("metadata.json" or "seal.json")) observations++;
        }
        var prefix = TestPhaseJournal.ReadGenerationPrefix(dir);
        Require(!prefix.Corrupt && observations > 0 && prefix.Records.Count == observations, reason);
        // A hard stop may precede projection. If the writer recorded a final sequence,
        // a shorter journal is missing a tail even when the remaining files are contiguous.
        var statePath = PathIn(r.Timing, "groups-executed.state.json");
        var sealedGeneration = File.Exists(PathIn(dir, "seal.json"));
        if (sealedGeneration || File.Exists(statePath) || File.Exists(PathIn(r.Timing, "groups-executed.json")))
        {
            var state = Read(r.Timing, "groups-executed.state.json", reason);
            Require(S(state, "generation") == generation && S(state, "root") == r.Timing && Is(state, "publicationComplete", true)
                && Is(state, "unresolved", false) && Number(state, "sequence") == prefix.LastSequence, reason);
            if (sealedGeneration)
            {
                var seal = Read(dir, "seal.json", reason);
                Require(S(seal, "generation") == generation && Number(seal, "sequence") == prefix.LastSequence
                    && S(seal, "stateDigest") == NightlyPaths.FileSha256(statePath), reason);
            }
        }
        foreach (TestPhaseJournalRecord record in prefix.Records)
        {
            Require(record.Kind == "chunk" && record.HeaderRun == r.Id && record.HeaderAttempt == r.Attempt, reason);
            var row = JsonNode.Parse(record.FreshJson);
            Require(record.FreshSuite == record.SettledSuite && record.FreshChunk == record.SettledChunk
                && S(row, "suite") == record.FreshSuite && S(row, "chunk") == record.FreshChunk
                && JsonNode.DeepEquals(row, JsonNode.Parse(record.SettledJson)), reason);
            _evidence.Add("stopped-chunk=" + ReleaseAuthority.Sha256Text(record.FreshJson));
            yield return row;
        }
    }

    // Reconcile presence before applying Windows exclusions. Only the eligible nodes
    // enter the group roster, so a wholly excluded class owes no dispatch.
    private static HashSet<string> SelectedClasses(Run r, string suite)
    {
        if (r.Range == null) return new HashSet<string>(StringComparer.Ordinal);
        var project = RcImpactSelection.ProjectDirectory(r.Policy.Object.Suites[suite].Project);
        var selected = RcImpactSelectedClass.Required(r.Range, project);
        foreach (var name in selected.Except(r.Discovered[suite]).ToArray())
        {
            r.Missing.Add(name);
            foreach (var owner in RcImpactSelectedClass.Owners(r.Inputs, project, name)) r.Elsewhere.Add((owner, name));
            selected.Remove(name);
        }
        return selected;
    }

    // A class really declared in another project is owed there: its suite discovers it and runs every group holding it.
    // A first cut never dispatches such a class, and its restart runs the group as one that never ran. So a prior run
    // hands on what it did not schedule, and the admitted run may leave nothing. What a suite discovered outranks the
    // parse: every suite that discovered a missing name owes it, and text alone or a project outside the rc lets a name
    // through only when no suite discovered it.
    private void Elsewhere(Run r, bool current)
    {
        // With real project ownership, a child can be booked directly. Still require the pinned disposition.
        if (r.Range.DeclaredOwners)
            foreach (var entry in RcImpactSelectedClass.WithoutSuite(r.Policy.Object, r.Range))
                r.Elsewhere.Add((entry.Project, entry.Class));
        if (r.Prior != null) r.Elsewhere.UnionWith(r.Prior.Elsewhere);
        foreach (var name in r.Missing)
            foreach (var suite in r.Discovered.Keys.Where(s => r.Discovered[s].Contains(name)))
                r.Elsewhere.Add((RcImpactSelection.ProjectDirectory(r.Policy.Object.Suites[suite].Project), name));
        foreach (var (project, name) in r.Elsewhere.ToArray())
        {
            var suites = r.Discovered.Keys.Where(s => string.Equals(project,
                RcImpactSelection.ProjectDirectory(r.Policy.Object.Suites[s].Project), StringComparison.OrdinalIgnoreCase)).ToArray();
            if (suites.Length == 0)
            {
                var reason = RcImpactSelectedClass.OutsideReason(r.Policy.Object, project);
                if (!r.Discovered.Values.Any(d => d.Contains(name))) _outside.Add(name + " | " + project + " | " + reason);
            }
            else
            {
                Require(suites.Any(s => r.Discovered[s].Contains(name)), RcImpactSelectedClass.Undiscovered);
                if (!r.Groups.Where(g => suites.Contains(g.Key.Suite) && g.Value.Uids.Any(uid =>
                    RcImpactSelection.SimpleName(Value(r.Nodes[g.Key.Suite][uid], "ClassName")) == name)).All(g => r.Scheduled.Contains(g.Key))) continue;
            }
            r.Elsewhere.Remove((project, name));
        }
        Require(!current || r.Elsewhere.Count == 0, RcImpactSelectedClass.OwnerUndispatched);
    }

    // TRX preserves valid surrogate pairs and escapes XML-forbidden units, including lone surrogates.
    internal static string TrxText(string display)
    {
        var text = new StringBuilder(display.Length);
        for (var i = 0; i < display.Length; i++)
        {
            var c = display[i];
            if (XmlConvert.IsXmlChar(c)) text.Append(c);
            else if (char.IsSurrogatePair(display, i)) text.Append(c).Append(display[++i]);
            else text.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
        }
        return text.ToString();
    }

    private void Dispatch(Run r, bool current)
    {
        var schedule = r.Schedule = Read(r.Log, "dispatch-schedule.json", "impact-schedule-missing");
        Require(S(schedule, "format") == "antiphon-nightly-dispatch-v1" && S(schedule, "runId") == r.Id && S(schedule, "attempt") == r.Attempt
            && Is(schedule, "preparationComplete", true), "impact-schedule-identity");
        var fallback = S(schedule, "historyFallbackReason");
        Require(S(schedule, "historyDigest") == r.SeedDigest && (fallback == "" || r.Prior == null && fallback == "history-not-requested")
            && Rows(schedule, "unresolved").Count == 0,
            "impact-schedule-history");

        var prepared = r.Policy.RequiredSuites.Select(s => (object)new PlainObject(("id", s), ("project", r.Policy.Object.Suites[s].Project),
            ("nodes", r.Nodes.GetValueOrDefault(s)?.Values.ToArray() ?? []),
            ("chunks", r.Groups.Where(p => p.Key.Suite == s).Select(p => (object)new PlainObject(("id", p.Key.Chunk),
                ("nodes", p.Value.Uids.Select(uid => r.Nodes[s][uid]).ToArray()),
                ("classes", p.Value.Classes), ("repositoryInvariant", p.Value.Invariant))).ToArray()))).ToArray();
        var expected = NightlyDispatch.ImpactSchedule(prepared, r.Plan, [], [], r.SeedDigest, r.Seed, "", r.Id, r.Attempt, r.Sha, _now, _ => { }, out _);
        Require(PsValue.AsArray(PsValue.Prop(expected, "unresolved")).Length == 0, "impact-unresolved");
        var entries = Rows(schedule, "entries");
        var owed = PsValue.AsArray(PsValue.Prop(expected, "entries"));
        Require(entries.Count == owed.Length, "impact-obligation");
        for (var i = 0; i < owed.Length; i++)
        {
            var entry = entries[i];
            var key = new Key(Value(owed[i], "suite"), Value(owed[i], "chunk"));
            Require(S(entry, "suite") == key.Suite && S(entry, "chunk") == key.Chunk && Number(entry, "dispatchOrdinal") == i
                && Number(entry, "canonicalOrdinal") == (int)PsValue.Prop(owed[i], "canonicalOrdinal")
                && Is(entry, "priorFailure", PsValue.IsTrue(PsValue.Prop(owed[i], "priorFailure"))), "impact-schedule-order");
            Require(S(entry, "phase") == (r.Groups[key].Invariant ? "repository-invariant" : ""), "impact-invariant-phase");
            r.Scheduled.Add(key);
            if (current) Verdict(r, key, false);
        }
        Require(r.Selected.IsSubsetOf(r.Scheduled), RcImpactSelectedClass.BookedUndispatched);
        Elsewhere(r, current);
        var prefixCount = r.Scheduled.Count(k => r.Groups[k].Invariant);
        if (prefixCount > 0 || schedule["invariantPrefix"] != null)
            Require(Is(schedule["invariantPrefix"], "complete", true)
                && Number(schedule["invariantPrefix"], "executedGroups") == prefixCount, "impact-invariant-prefix");
        Require(r.Results.Keys.All(r.Scheduled.Contains), "impact-unscheduled-result");
        if (r.Prior != null)
        {
            var carry = r.Plan.Restart.Skip.ToDictionary(c => (c.Suite, c.Cases));
            var origins = r.Prior.Groups.Where(p => p.Value.Cases.Length > 0)
                .ToDictionary(p => (p.Key.Suite, p.Value.Cases), p => p.Key);
            foreach (var pair in r.Groups)
            {
                if (r.Scheduled.Contains(pair.Key)) continue;
                var key = (pair.Key.Suite, pair.Value.Cases);
                Require(origins.TryGetValue(key, out var origin) && r.Prior.Groups[origin].Uids.SequenceEqual(pair.Value.Uids)
                    && r.Prior.Groups[origin].Methods.SequenceEqual(pair.Value.Methods), "impact-carry-membership");
                var passSha = r.Prior.Sha;
                if (r.Prior.Carried.TryGetValue(key, out var inherited)) passSha = inherited.PassedSha;
                // Restart replay already proved the origin verdict for every fresh skip.
                Require(carry.TryGetValue(key, out var skip) && skip.Chunk == origin.Chunk && skip.PassedSha == passSha, "impact-carry-identity");
                r.Carried.Add(key, skip);
            }
            // Report the specific carried-case failure before the aggregate seed mismatch.
            Require(SeedMatches(r.Prior, PathIn(r.Dir, QualificationRestart.SeedFile)), "impact-source-evidence");
        }
    }

    // MTP 2.5.3 TrxReportEngine.GuidFromString uses XXH128 over UTF-16LE, as in MergeInvariantCases.
    internal static Guid TrxId(string uid) => new(XxHash128.Hash(Encoding.Unicode.GetBytes(uid)));

    private void Verdict(Run r, Key key, bool origin)
    {
        Require(r.Results.TryGetValue(key, out var row), "impact-result-missing");
        var stem = key.Suite + "-" + key.Chunk;
        var exit = Number(row, "exitCode");
        if (r.Stopped)
            // The persistent writer observes cumulative flags *before* this verdict.
            // Only the chunk's own exit, TRX and terminal nodes can establish its pass.
            Require(Is(row, "manufacturedPassed", false) && Is(row, "trxMissing", false)
                && S(row, "trx") == stem + ".trx", "impact-stopped-verdict");
        else
            Require(Is(row, "timedOut", false) && Is(row, "skipped", false) && S(row, "result") == "pass" &&
                (!row.AsObject().ContainsKey("coverageComplete") || Is(row, "coverageComplete", true)), "impact-result-failed");
        var log = FileIn(r.Log, stem + "-tests.log", "impact-log-missing");
        var started = ReleaseGateCredit.RequiredUtc(S(r.Summary, "startedAt"));
        Require((r.Stopped || S(row, "log") == log) && NightlyChunkVerdict.Freshness(log, r.Log, started, r.Id).Ok, "impact-log-stale");
        if (key.Suite is "client" or "scripts")
        {
            Require(exit == 0, "impact-process-exit");
            if (key.Suite == "client")
            {
                var json = Read(r.Log, stem + ".json", "impact-client-missing");
                Require(NightlyChunkVerdict.Freshness(PathIn(r.Log, stem + ".json"), r.Log, started, "").Ok, "impact-client-stale");
                Require(Is(json, "success", true) && Number(json, "numFailedTests") == 0 && Number(json, "numPassedTests") > 0, "impact-client-failed");
            }
            return;
        }
        var path = FileIn(r.Log, stem + ".trx", origin ? "impact-origin-trx" : "impact-native-trx");
        Require(NightlyChunkVerdict.Freshness(path, r.Log, started, "").Ok, "impact-trx-stale");
        if (r.Stopped) Require(S(row, "trxDigest") == NightlyPaths.FileSha256(path), "impact-stopped-digest");
        var verdict = RcChunkOutcome.Read(exit, false, path, r.Roster, "windows");
        Require(verdict.Outcome == "Passed", origin ? "impact-origin-verdict" : "impact-native-verdict:" + verdict.Reason.Split(':')[0]);
        var actual = NightlyTrx.ReadIdentities(path);
        Require(actual.Select(v => v.Identity).Order(StringComparer.Ordinal).SequenceEqual(r.Groups[key].Methods), "impact-native-identity");
        var group = r.Groups[key];
        if (group.Invariant && !r.Stopped)
            Require(Is(row, "coverageComplete", true) && Strings(row, "observedInvariantUids").Order(StringComparer.Ordinal)
                .SequenceEqual(group.Uids), "impact-invariant-uids");
        var folder = PathIn(r.Log, stem + "-execution");
        var diagnostic = NightlyDiagnosticLog.Latest(folder);
        Require(!string.IsNullOrEmpty(diagnostic), "impact-execution-missing");
        diagnostic = FileIn(folder, Path.GetFileName(diagnostic), "impact-execution-missing");
        Require(NightlyChunkVerdict.Freshness(diagnostic, r.Log, started, "").Ok, "impact-execution-stale");
        var terminal = PsValue.AsArray(PsValue.Prop(NightlyDiagnosticLog.Read(diagnostic, "execution", includeDisplayName: true), "Nodes"));
        Require(terminal.Select(n => Value(n, "Uid")).Order(StringComparer.Ordinal).SequenceEqual(group.Uids), "impact-terminal-uid");
        // XML names can collide. Consume each already unique TRX row once, even for identical displays.
        var results = actual.ToDictionary(t => t.TestId, StringComparer.OrdinalIgnoreCase);
        foreach (var node in terminal)
        {
            var uid = Value(node, "Uid");
            var expected = r.Nodes[key.Suite][uid];
            var cls = NightlyCensus.BareClassIdentity(Value(node, "ClassName"));
            var method = Value(node, "Method");
            Require(cls == NightlyCensus.BareClassIdentity(Value(expected, "ClassName")) && method == Value(expected, "Method"), "impact-terminal-identity");
            var display = TrxText(Value(node, "DisplayName"));
            Require(results.Remove(TrxId(uid).ToString("D"), out var result) && result.Identity == cls + "." + method
                && !string.IsNullOrWhiteSpace(display) && result.Display == display, "impact-terminal-case");
            Require(NightlyClassNames.NormalizedOutcome(Value(node, "Outcome")) ==
                (result.Outcome == "NotExecuted" ? "Skipped" : result.Outcome), "impact-terminal-outcome");
        }
        Require(results.Count == 0, "impact-terminal-case");
        // Only current-format Impact summaries always have the pair. Stopped runs
        // commit the TRX digest in the journal. Full and legacy sources retain their shape.
        if (row["executionDiagnostic"] != null || row["executionDiagnosticDigest"] != null ||
            !r.Stopped && (S(r.Selection, "effectiveMode") == "Impact" || row["trxDigest"] != null))
            Require(S(row, "executionDiagnostic") == diagnostic && S(row, "executionDiagnosticDigest") == RcChunkReceipt.FileDigest(diagnostic)
                && S(row, "trxDigest") == RcChunkReceipt.FileDigest(path), "impact-execution-digest");
        var passes = actual.Count(v => v.Outcome == "Passed");
        r.Passes[key.Suite] = r.Passes.GetValueOrDefault(key.Suite) + passes;
        r.Skips[key.Suite] = r.Skips.GetValueOrDefault(key.Suite) + actual.Length - passes;
    }

    private static string Case(string cls, string method, string display)
    {
        var suffix = display.StartsWith(method + "(", StringComparison.Ordinal) ? display.Substring(method.Length) : "";
        return cls.Split('.').Last() + "." + method + Regex.Replace(suffix, "[\\s\u0022]", "").Replace("True", "true").Replace("False", "false");
    }

    /// <summary>The Antiphon.Tests companion cases, one row each; the cut's Linux lane runs the same rows (CARD-2691).</summary>
    // 2026-12-21: checkpoint builds use the standard bin/obj, so the artifacts-fallback and intermediate-cache witnesses retired.
    internal static readonly IReadOnlyList<string> AntiphonTestsCompanion = new[] { "CheckpointOutputReleasesAndReusesSlot",
            "ReferenceFolderIsATrackedLinuxDefault", "TrackedReferenceFolderReachesSdk" }
        .Select(name => "C2368CheckpointSlotLayoutTests.C2368_" + name).Append("HealthEndpointTests.C495_VersionAdvertisesLandV2").ToArray();

    private IEnumerable<string> Companion(string project)
    {
        if (project == "Antiphon.Tests")
        {
            foreach (var name in AntiphonTestsCompanion) yield return name;
            yield break;
        }
        yield return "C0824WorkspaceSlotCustodyTests.C0824_UnpushedTipQuarantines";
        yield return "C0824WorkspaceSlotCustodyTests.C0824_UnpushedReflogOnlyCommitQuarantines";
        yield return "C0824WorkspaceSlotProcessScanTests.C0824_CwdHolderDefersThenQuarantines";
        foreach (var name in new[] { "C0824WorkspaceSlotResetTests", "C0824WorkspaceSlotRehomeTests" })
        {
            var source = _run.Inputs["tests/" + project + "/" + name + ".cs"];
            var tree = CSharpSyntaxTree.ParseText(source).GetRoot();
            var tests = tree.DescendantNodes().OfType<ClassDeclarationSyntax>().Single(t => t.Identifier.Text == name)
                .Members.OfType<MethodDeclarationSyntax>();
            foreach (var test in tests)
            {
                var attributes = test.AttributeLists.SelectMany(list => list.Attributes).ToArray();
                if (!attributes.Any(a => a.Name.ToString() == "Test")) continue;
                var method = test.Identifier.Text;
                foreach (var args in attributes.Where(a => a.Name.ToString() == "Arguments").Select(a => a.ArgumentList.ToString()).DefaultIfEmpty(""))
                    yield return Case(name, method, method + args);
            }
        }
    }

    private const string WorkspaceFilter = "/*/*/(C0824WorkspaceSlotResetTests*)|(C0824WorkspaceSlotRehomeTests*)/*";

    internal static string CompanionFilter(string name) =>
        name.StartsWith("C0824WorkspaceSlotResetTests.", StringComparison.Ordinal) ||
        name.StartsWith("C0824WorkspaceSlotRehomeTests.", StringComparison.Ordinal)
            ? WorkspaceFilter : "/*/*/" + name.Replace('.', '/');

    private void LinuxResult(string pack, JsonNode report, JsonNode row, string project, string[] expected, HashSet<Guid> executions)
    {
        var id = S(row, "id");
        var filter = S(row, "filter");
        var line = S(row, "line");
        // Linux absolute paths in the original receipt remain strings on the Windows coordinator.
        // Resolve only the corresponding relative name inside the retained pack.
        var evidence = S(report, "evidence");
        var runId = S(report, "runId");
        ReleaseSelectionAttempt.Component(runId);
        var suffix = "/rows/" + id + "/run.trx";
        Require(evidence.StartsWith("/", StringComparison.Ordinal) && evidence.EndsWith("/" + runId + "/report.md", StringComparison.Ordinal)
            && S(row, "trx") == evidence[..^"/report.md".Length] + suffix
            && line.StartsWith("CHECKPOINT " + id + " ", StringComparison.Ordinal)
            && line.Contains(" filter=" + filter + " executed=", StringComparison.Ordinal)
            && line.Contains(" trx=" + S(row, "trx") + " slot=", StringComparison.Ordinal), "impact-linux-binding");
        var file = PathIn(pack, Path.Combine("rows", id, "run.trx"));
        Require(File.Exists(file), "impact-linux-trx");
        var bytes = File.ReadAllBytes(file);
        var digest = ReleaseAuthority.Sha256(bytes);
        Require(line.EndsWith(" trxSha256=" + digest, StringComparison.Ordinal), "impact-linux-binding");
        _evidence.Add(project + suffix + "=" + digest);

        var doc = new XmlDocument { XmlResolver = null };
        using (var reader = XmlReader.Create(new MemoryStream(bytes), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit }))
            doc.Load(reader);
        var times = doc.DocumentElement?.SelectSingleNode("./*[local-name()='Times']") as XmlElement;
        var start = ReleaseGateCredit.Utc(times?.GetAttribute("start"));
        var end = ReleaseGateCredit.Utc(times?.GetAttribute("finish"));
        Require(start >= ReleaseGateCredit.Utc(S(report, "startedAt")) && end >= start
            && end <= ReleaseGateCredit.Utc(S(report, "endedAt")), "impact-linux-binding");
        var count = Number(row, "passed");
        var counters = doc.DocumentElement?.SelectSingleNode("./*[local-name()='ResultSummary']/*[local-name()='Counters']") as XmlElement;
        var summary = NightlyTrx.RunSummary(doc);
        var identities = NightlyTrx.Identities(doc);
        Require(summary.Present && summary.Outcome == "Completed" && summary.Total == count && summary.Executed == count
            && summary.Passed == count && summary.NotExecuted == 0 && counters?.GetAttribute("failed") == "0"
            && identities.Error.Length == 0 && identities.Rows.Length == count && identities.Rows.All(c => c.Outcome == "Passed"),
            "impact-linux-trx");
        var results = doc.SelectNodes("/*[local-name()='TestRun']/*[local-name()='Results']/*[local-name()='UnitTestResult']");
        Require(results.Count == count, "impact-linux-trx");
        foreach (XmlElement result in results)
            Require(Guid.TryParse(result.GetAttribute("executionId"), out var execution) && execution != Guid.Empty
                && executions.Add(execution), "impact-linux-binding");
        var actual = new List<string>();
        foreach (var test in identities.Rows)
        {
            var name = Case(test.ClassName, test.MethodName, test.Display);
            var ns = project == "Antiphon.Tests" ? name.StartsWith("HealthEndpointTests.", StringComparison.Ordinal)
                ? ".Application" : ".Infrastructure" : "";
            Require(test.ClassName == project + ns + "." + name.Split('.')[0] && (test.Display == test.MethodName ||
                test.Display.StartsWith(test.MethodName + "(", StringComparison.Ordinal) && test.Display.EndsWith(')')), "impact-linux-census");
            actual.Add(name);
        }
        Require(actual.Order(StringComparer.Ordinal).SequenceEqual(expected), "impact-linux-census");
    }

    private void Linux(string root, string tools)
    {
        var holder = Read(root, "holder.json", "impact-linux-probe");
        Require(S(holder, "sha") == Sha && S(holder, "path") == "/usr/local/lib/antiphon-workspace-holder-probe"
            && Regex.IsMatch(S(holder, "sha256"), "^[a-f0-9]{64}$"), "impact-linux-probe");
        var executions = new HashSet<Guid>();
        foreach (var project in new[] { "Antiphon.Tests", "Antiphon.SessionRunner.Tests" })
        {
            var folder = PathIn(root, project);
            var expected = Companion(project).Order(StringComparer.Ordinal).ToArray();
            var discovery = Read(folder, "discovery.json", "impact-linux-discovery");
            Require(S(discovery, "sha") == Sha && Strings(discovery, "cases").Order(StringComparer.Ordinal).SequenceEqual(expected), "impact-linux-discovery");
            var filters = expected.GroupBy(CompanionFilter).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
            var packs = Directory.GetDirectories(folder);
            Require(packs.Length == 1, "impact-linux-report");
            var pack = packs[0];
            var report = Read(pack, "report.json", "impact-linux-report");
            var path = PathIn(pack, "report.json");
            string[] command = { "validate", "--evidence", path, "--expected-source-sha", Sha, "--verify-pack" };
            Require(_io?.ValidatePack?.Invoke(command) ?? CheckpointTool.ValidatePack(tools, command), "impact-linux-validation");
            Require(S(report, "commit") == Sha && S(report, "verdict") == "GREEN" && Number(report, "exitCode") == 0
                && Regex.IsMatch(S(report["host"], "os"), @"\b(Linux|Ubuntu|Debian|Fedora|Alpine)\b", RegexOptions.IgnoreCase), "impact-linux-host");
            void Strict(JsonNode item)
            {
                var source = item["source"];
                Require(S(source, "sourceMode") == "strict" && S(source, "state") == "clean" && S(source, "buildSource") == "verified"
                    && S(source?["start"], "commit") == Sha && S(source?["end"], "commit") == Sha, "impact-linux-source");
            }
            Strict(report);
            var builds = Rows(report, "builds").Where(b => S(b, "state") != "unused").ToArray();
            Require(builds.Length == 1, "impact-linux-build");
            var build = builds[0];
            Strict(build);
            Require(S(build, "project").Replace('\\', '/').TrimEnd('/') == "tests/" + project && S(build, "state") == "ok"
                && S(build, "id").Length > 0, "impact-linux-build");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in Rows(report, "rows"))
            {
                Strict(row);
                var id = S(row, "id");
                ReleaseSelectionAttempt.Component(id);
                Require(S(row, "build") == S(build, "id") && row["command"] == null, "impact-linux-build");
                Require(ids.Add(id) && Number(row, "reruns") == 0 && Number(row, "passed") > 0
                    && Number(row, "executed") == Number(row, "passed") && Number(row, "failed") == 0
                    && Number(row, "skipped") == 0 && Number(row, "exitCode") == 0 && S(row, "state") == "green", "impact-linux-row");
                Require(filters.Remove(S(row, "filter"), out var cases), "impact-linux-filter");
                LinuxResult(pack, report, row, project, cases, executions);
            }
            Require(filters.Count == 0, "impact-linux-rows");
        }
    }
}
