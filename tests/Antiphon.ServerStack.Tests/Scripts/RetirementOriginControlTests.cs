using System.IO.Abstractions;
using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Unit")]
public sealed partial class RetirementOriginControlTests
{
    private const string Origin = "https://fixture.invalid/retired.git";
    private const string Other = "https://fixture.invalid/Retired.git";
    private static readonly string Main = new string('1', 40) + "\trefs/heads/main\n";
    private static readonly string Second = new string('2', 40) + "\trefs/heads/second\n";
    private static readonly string Separate = new string('3', 40) + "\trefs/heads/separate\n";

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void C2953_Advertisement_refusal_reaches_the_operator(bool writing)
    {
        using var desktop = new Desktop();
        var bad = Second.Replace("second", "ghp_" + new string('a', 20));
        var peer = new Peer(desktop, bindings: 1) { RealGraph = writing, Advertisement = Main + bad };
        peer.Proof();
        if (!writing) peer.Control("apply");
        peer.Run();

        peer.EscapedExit.ShouldBe(2, peer.Detail);
        peer.CheckTransport(2, C1609HostProof.Site, "advertisement", peer.Detail);
        peer.Replies.Count.ShouldBe(writing ? 0 : 1);
        var message = peer.Refusal;
        message.ShouldBe("RecycleGitAuditUnknown audit check=host-ls-remote status=2 repo=repos/1 " +
            $"reason=advertisement rule=credential-like line=2 length={bad.Length - 1}");
        C1609HostProof.SafeAuditDiagnosis(message).ShouldBeTrue();
        C1609HostProof.SafeAuditDiagnosis(message + " ref=private").ShouldBeFalse();
        C1609HostProof.SafeAuditDiagnosis(message.Replace("credential-like", "private")).ShouldBeFalse();
    }

    [Test]
    public void Shared_origin_is_queried_once_even_with_another_origin_between_repositories()
    {
        var result = Coordinate([(Origin, Main), (Other, Separate), (Origin, Second)],
            (url, _) => url == Other ? Separate : Main + Second);

        result.Exit.ShouldBe(0, result.Receipt);
        result.Responses.ShouldHaveSingleItem().ShouldContain(" ready ");
        result.Queries.ShouldBe(new[] { Origin, Other });
    }

    [Test]
    public void Next_control_reads_again_and_refuses_a_ref_withdrawn_only_from_the_second_proof()
    {
        var result = Coordinate([(Origin, Main), (Origin, Second)],
            (_, query) => query == 1 ? Main + Second : Main, nextControl: true);

        result.Queries.ShouldBe(new[] { Origin, Origin });
        result.Responses.ShouldHaveSingleItem().ShouldContain(" ready ");
        result.Exit.ShouldBe(2);
        result.Receipt.ShouldContain("failure-reason=withdrawn-ref\n");
        result.Diagnosis.ShouldContain("repo=repos/2 ref=refs/heads/second");
        result.Diagnosis.ShouldEndWith("new=deleted");
    }

    [Test]
    [Arguments("repo", "proof-read")]
    [Arguments("bundle", "bundle-hash")]
    public void Reuse_still_checks_the_second_repository(string damage, string step)
    {
        var result = Coordinate([(Origin, Main), (Origin, Main)], (_, _) => Main, damage: damage);

        result.Exit.ShouldBe(2);
        result.Responses.ShouldBeEmpty();
        result.Queries.ShouldBe(new[] { Origin });
        result.Receipt.ShouldContain("failure-reason=proof\n");
        result.Receipt.ShouldContain("control-step=" + step + "\n");
    }

    [Test]
    [Timeout(10_000)]
    public void Proof_stale_late_live_read_cannot_answer_ready()
    {
        // ControlStep uses a real Stopwatch. Cross the minimum supported control window once,
        // even though the transport returns a valid advertisement.
        var result = Coordinate([(Origin, Main), (Origin, Second)], (_, _) =>
        {
            Thread.Sleep(3050);
            return Main + Second;
        }, window: "3000");

        result.Queries.ShouldBe(new[] { Origin });
        result.Exit.ShouldBe(2);
        result.Responses.ShouldBeEmpty();
        result.Receipt.ShouldContain("failure-reason=control-deadline\n");
        result.Receipt.ShouldContain("control-step=ls-remote\n");
        result.Receipt.ShouldContain("control-limit-ms=3000\n");
    }

    private const string RunnerState = "antiphon-runner-temp_runner-state";
    private const string Dind = "antiphon-runner-temp_dind-data";
    private const string RunnerTmp = "antiphon-runner-temp_runner-tmp";
    private const string Work = "antiphon-runner-temp_work";
    private const int CeilingMs = 26_000_000;

    [Test]
    public void C2614_Apply_renews_each_gate()
    {
        using var desktop = new Desktop();
        var apply = new Peer(desktop) { OnRead = purpose => { if (purpose == "apply") desktop.Advance(6000); } };
        apply.Proof(182000);
        apply.Gate("apply", 143000);
        apply.Gate(RunnerState, 276589);
        apply.Gate(Dind, 143000);
        apply.Gate(RunnerTmp, 143000);
        apply.Gate(Work, 143000);
        apply.Run();

        apply.Grants.ShouldBe(Enumerable.Repeat(600000, 6), "apply grants " + apply.Detail);
        apply.CheckSuccess(8000);
    }

    [Test]
    public void C2614_Resume_starts_fresh()
    {
        using var desktop = new Desktop();
        var first = new Peer(desktop);
        first.Proof();
        first.Gate("apply");
        first.Gate(RunnerState);
        first.Run();
        first.CheckSuccess(8000);

        desktop.Advance(CeilingMs + 1);
        desktop.World.Variables["ANTIPHON_RETIRE_CONTROL_WINDOW_MS"] = "3000";
        var resume = new Peer(desktop);
        resume.Proof(205000);
        foreach (var purpose in new[] { "apply", Dind, RunnerTmp, Work }) resume.Gate(purpose, 205000);
        resume.Run();

        resume.Replies.ShouldContain(resume.Expected[3], "resume first target " + resume.Detail);
        resume.Grants.ShouldBe(Enumerable.Repeat(600000, 5));
        resume.CheckSuccess(3000);
    }

    [Test]
    public void C2614_Late_proof_is_withheld()
    {
        using var desktop = new Desktop();
        var late = new Peer(desktop);
        late.Proof();
        late.Gate("apply");
        late.Gate(RunnerState, 600001);
        late.Run();
        late.CheckRefusal("late renewal", "network-deadline", replies: 3, exports: 3);

        var duplicate = new Peer(desktop) { DuplicateExport = true };
        duplicate.Proof();
        duplicate.Run();
        duplicate.CheckRefusal("export count", "network-deadline", replies: 0, exports: 1);

        var staged = new Peer(desktop);
        staged.Proof(599999);
        desktop.Files.AfterExchange = () => desktop.Advance(1);
        staged.Run();
        desktop.Files.AfterExchange = null;
        staged.Exchanges.ShouldHaveSingleItem()["networkMs"]!.GetValue<long>().ShouldBe(599999);
        staged.Writes.ShouldBe(0, "late write");
        staged.CheckRefusal("late write", "network-deadline", replies: 0, exports: 1);

        var stalled = new Peer(desktop) { StallWrite = true };
        stalled.Proof(599999);
        stalled.Run();
        stalled.Writes.ShouldBe(1);
        stalled.CheckRefusal("write timeout", "response-deadline", replies: 0, exports: 1);
    }

    [Test]
    public void C2614_Failed_bundle_stops_renewal()
    {
        using var desktop = new Desktop();
        var peer = new Peer(desktop) { FailBundle = true };
        peer.Proof();
        peer.Gate("apply");
        peer.Gate(RunnerState);
        peer.Run();

        desktop.FailedUpload.ShouldBe(("tiny graph", 23), peer.Detail + desktop.Session.Proof.HostProofReason);
        peer.EscapedExit.ShouldBe(2, "upload abort");
        peer.CheckPrefix("upload abort", replies: 3, exports: 3);
        var result = JsonNode.Parse(File.ReadAllText(Path.Combine(peer.ExportRoots[2], "c590-result.json")))!;
        result["accepted"]!.GetValue<bool>().ShouldBeFalse();
        result["diagnosis"]!.GetValue<string>().ShouldBe("RecycleReceiptUnavailable");
        result["exit"]!.GetValue<int>().ShouldBe(2);
        peer.CheckTransport(2, "", "", "upload abort");
    }

    [Test]
    public void C2614_Withdrawn_ref_stops_dind()
    {
        using var desktop = new Desktop();
        var peer = new Peer(desktop) { WithdrawAt = Dind };
        peer.Proof();
        peer.Gate("apply");
        peer.Gate(RunnerState);
        peer.Gate(Dind);
        peer.Run();

        peer.CheckReads();
        peer.CheckRefusal("withdrawn reply", "withdrawn-ref", replies: 6, exports: 4, site: C1609HostProof.Site);
        peer.CheckControls(8000, "withdrawn-ref");
        var refused = peer.Controls.Last();
        refused["step"]!.GetValue<string>().ShouldBe("compare");
        refused["origins"]![1]!["reason"]!.GetValue<string>().ShouldBe("withdrawn-ref");
        desktop.Session.Proof.OriginMovedDiagnosis.ShouldBe("RecycleOriginMoved reason=withdrawn-ref repo=repos/2 " +
            "ref=refs/heads/second old=2222222222222222222222222222222222222222 new=deleted");
    }

    [Test]
    public void C2614_Outer_deadline_caps_proof()
    {
        using var desktop = new Desktop();
        foreach (var left in new[] { 1000, 600000 })
        {
            var clipped = new Peer(desktop) { AfterFirstFlush = () => desktop.Advance(CeilingMs - left) };
            clipped.Proof();
            clipped.Proof(left);
            clipped.Run();
            clipped.Grants.ToArray().ShouldBe(new[] { 600000, left }, "outer grant");
            clipped.CheckRefusal("outer reply", "deadline", replies: 1, exports: 2);
        }

        var buffered = new Peer(desktop) { BufferBoth = true, AfterFirstFlush = () => desktop.Advance(CeilingMs - 0.5) };
        buffered.Proof();
        buffered.Proof();
        buffered.Run();
        buffered.Grants.Count.ShouldBe(1, "buffered dispatch");
        buffered.CheckRefusal("buffered dispatch", "deadline", replies: 1, exports: 1);

        var exiting = new Peer(desktop) { OnExit = () => desktop.Advance(CeilingMs) };
        exiting.Proof();
        exiting.Run();
        exiting.CheckRefusal("late exit", "deadline", replies: 1, exports: 1);
    }

    [Test]
    public void C2614_Outer_deadline_caps_control()
    {
        using var desktop = new Desktop();
        var peer = new Peer(desktop, bindings: 1)
        {
            AfterFirstFlush = () => desktop.Advance(CeilingMs - 4000),
            OnRead = _ => desktop.Advance(4001)
        };
        peer.Proof();
        peer.Control("apply");
        peer.Run();

        var record = peer.Controls.ShouldHaveSingleItem();
        var origin = record["origins"]!.AsArray().ShouldHaveSingleItem()!;
        origin["limitMs"]!.GetValue<int>().ShouldBe(4000, "origin grant");
        record["outcome"]!.GetValue<string>().ShouldBe("refused", "late control");
        origin["outcome"]!.GetValue<string>().ShouldBe("passed");
        peer.CheckReads();
        peer.CheckControls(8000, "deadline");
        peer.CheckRefusal("late control", "deadline", replies: 1, exports: 1);
    }

    private static string ProofName(int repo) => C1609HostProof.Sha256($"repos/{repo}\n{Origin}");

    [Test]
    public void C2615_Shared_graph_fits_control()
    {
        using var desktop = new Desktop();
        var peer = new Peer(desktop)
        {
            RealGraph = true, HashMs = 6448, ControlClock = desktop.Clock,
            OnRead = _ => desktop.Advance(1494)
        };
        peer.Proof();
        peer.Run();

        peer.Replies.Count.ShouldBe(2, "control reply " + peer.Detail + peer.ControlLog);
        peer.Replies.ShouldBe(peer.Expected, "set digest");
        peer.CheckTransport(0, "", "", "shared graph");
        peer.CheckReads();
        peer.CheckControls(8000);
        var control = peer.Controls.Single();
        var uploads = desktop.World.Calls.Where(c => c["upload"] != null)
            .ToDictionary(c => c["args"]!.AsArray()[^1]!.GetValue<string>().Split('/')[^1], c => c["upload"]!.GetValue<string>());
        uploads.Count.ShouldBe(4, "both proof pairs");
        foreach (var repo in new[] { 1, 2 })
        {
            uploads[ProofName(repo)].ShouldContain($"repo repos/{repo}\n");
            uploads[ProofName(repo) + ".bundle"].ShouldBe("tiny graph");
        }
        peer.ExchangeHashes.Select(Path.GetFileName).ShouldBe(new[] { ProofName(1) + ".bundle" }, "writer hash only");
        peer.ControlHashes.ShouldBeEmpty("control hashes");
        peer.Exchanges.ShouldHaveSingleItem()["networkMs"]!.GetValue<long>().ShouldBe(6448);
        control["elapsedMs"]!.GetValue<long>().ShouldBe(1494);
        control["origins"]![1]!["limitMs"]!.GetValue<int>().ShouldBe(6506, "remaining window");
        foreach (var origin in control["origins"]!.AsArray())
            origin!["steps"]!.AsArray().Select(s => s!["step"]!.GetValue<string>()).ShouldContain("bundle-hash");
    }

    [Test]
    public void C2615_Changed_copy_refuses()
    {
        foreach (var change in new[] { "length", "mtime", "replacement", "proof" })
        {
            using var desktop = new Desktop();
            var peer = new Peer(desktop)
            {
                RealGraph = true, ControlClock = desktop.Clock,
                AfterProof = directory =>
                {
                    var file = Path.Combine(directory, ProofName(2)) + (change == "proof" ? "" : ".bundle");
                    var stamp = File.GetLastWriteTimeUtc(file);
                    if (change == "length")
                    {
                        AttemptChange(() =>
                        {
                            File.AppendAllText(file, "!");
                            File.SetLastWriteTimeUtc(file, stamp);
                        });
                    }
                    else if (change == "mtime")
                    {
                        AttemptChange(() =>
                        {
                            File.WriteAllText(file, "tiny edit!");
                            File.SetLastWriteTimeUtc(file, stamp.AddMinutes(-1));
                        });
                    }
                    else
                    {
                        // Allocate while the original still exists so the replacement has a different ID.
                        File.WriteAllText(file + ".new", change == "proof" ? File.ReadAllText(file) : "tiny edit!");
                        File.SetLastWriteTimeUtc(file + ".new", stamp);
                        AttemptChange(() => File.Move(file + ".new", file, overwrite: true), replacing: true);
                    }
                }
            };
            peer.Proof();
            peer.Run();

            peer.CheckCopyProtected(change, change == "proof" ? "proof-read" : "bundle-hash");
            peer.ControlHashes.ShouldBeEmpty(change + " control hashes");
        }
    }

    [Test]
    public void C2615_Renewal_replaces_bindings()
    {
        using var desktop = new Desktop();
        var initialCopy = "";
        var peer = new Peer(desktop)
        {
            ControlClock = desktop.Clock,
            AfterProof = _ =>
            {
                // The renewed proof has been published. Its predecessor must already be released.
                using var released = File.OpenHandle(initialCopy, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
        };
        peer.Gate("apply");
        initialCopy = peer.BundlePaths.Last();
        peer.Proof(graph: "fresh");
        peer.Control(RunnerState);
        peer.Control(Dind, stale: true);
        peer.Run();

        peer.CheckRefusal("stale digest", "control-binding", replies: 4, exports: 2);
        peer.CheckReads(2);
        peer.Controls.Select(c => c["outcome"]!.GetValue<string>()).ShouldBe(new[] { "passed", "passed" });
        peer.ExchangeHashes.Order().ShouldBe(peer.BundlePaths.Order(), "each independent file");
        peer.ControlHashes.ShouldBeEmpty("renewed control hashes");

        var missing = new Peer(desktop)
        {
            ControlClock = desktop.Clock,
            AfterProof = dir => AttemptChange(() => File.Delete(Path.Combine(dir, ProofName(2) + ".bundle")))
        };
        missing.Proof();
        missing.Proof(graph: "fresh");
        missing.Control(RunnerState);
        missing.Run();
        missing.CheckCopyProtected("missing renewed copy", "bundle-hash");
        missing.ControlHashes.ShouldBeEmpty("no fallback");

        var incomplete = new Peer(desktop)
        {
            ControlClock = desktop.Clock,
            AfterProof = dir =>
            {
                var list = Directory.GetDirectories(Path.GetDirectoryName(dir)!, "inventory-*").Single();
                var file = Path.Combine(list, "private-origins.txt");
                File.WriteAllText(file, File.ReadLines(file).First() + "\n");
            }
        };
        incomplete.Gate("apply");
        incomplete.Run();
        incomplete.Replies.ShouldBe(incomplete.Expected.Take(1), "incomplete inventory");
        incomplete.CheckReads(0);
        incomplete.CheckTransport(2, C1609Coordinator.Site, "proof", "incomplete inventory");
    }

    [Test]
    public void C2615_Late_live_read_refuses()
    {
        using var desktop = new Desktop();
        var peer = new Peer(desktop, bindings: 1)
        {
            ControlClock = desktop.Clock, OnRead = _ => desktop.Advance(8001)
        };
        peer.Gate("apply");
        peer.Run();

        peer.CheckReads();
        peer.CheckRefusal("late read", "control-deadline", replies: 1, exports: 1, site: C1609HostProof.Site);
        peer.CheckControls(8000, "control-deadline");
        var control = peer.Controls.Single();
        control["step"]!.GetValue<string>().ShouldBe("ls-remote", "late step");
        control["elapsedMs"]!.GetValue<long>().ShouldBe(8001);
        control["origins"]![0]!["elapsedMs"]!.GetValue<long>().ShouldBe(8001);
    }

    private sealed class ExchangeFiles : FileSystem
    {
        public Action? AfterExchange { get; set; }
        public Action<string>? OnBundleHash { get; set; }
        public override IFile File => new ObservedFile(this);

        private sealed class ObservedFile(ExchangeFiles files) : FileWrapper(files)
        {
            public override FileSystemStream OpenRead(string path)
            {
                if (path.EndsWith(".bundle", StringComparison.Ordinal)) files.OnBundleHash?.Invoke(path);
                return base.OpenRead(path);
            }

            public override void AppendAllText(string path, string? contents)
            {
                base.AppendAllText(path, contents);
                if (System.IO.Path.GetFileName(path) == "coordinator-exchanges.jsonl") files.AfterExchange?.Invoke();
            }
        }
    }

    private sealed class Desktop : IC1609Processes, IDisposable
    {
        public C590BridgeWorld World { get; } = new();
        public FakeTimeProvider Clock { get; } = new();
        public ExchangeFiles Files { get; } = new();
        public C590Bridge.Session Session { get; }
        public bool AllowUpload { get; set; }
        public (string Bytes, int Exit)? FailedUpload { get; private set; }

        public Desktop()
        {
            Session = new C590Bridge.Session(World.Checkout, World.Host(new StringWriter(), new StringWriter()), Files,
                new C590BridgeSeams { World = World, Processes = this }, false);
        }

        public void Advance(double ms) => Clock.Advance(TimeSpan.FromMilliseconds(ms));

        public C1609ProcessResult Run(C1609ProcessCall call)
        {
            var result = World.Run(call);
            if (!AllowUpload && FailedUpload == null && call.FileName == "scp" && call.Arguments[^1].Contains(":/", StringComparison.Ordinal)
                && call.Arguments[^1].EndsWith(".bundle", StringComparison.Ordinal))
            {
                result = new C1609ProcessResult(23, "");
                FailedUpload = (File.ReadAllText(call.Arguments[^2]), result.ExitCode);
            }
            return result;
        }

        public void Dispose() => World.Dispose();
    }

    // A single-commit graph behind the real inventory, renewal, proof writer and SCP path.
    private static C1609ProcessResult GraphGit(C1609ProcessCall call)
    {
        var args = call.Arguments;
        var tip = Main[..40];
        if (args.Contains("ls-remote")) return new(0, Main);
        if (args.Contains("unbundle") || args.Contains("show-ref")) return new(0, Main.Replace('\t', ' '));
        if (args.Contains("cat-file")) return new(0, tip + " commit\n");
        if (args.Contains("--count")) return new(0, "0\n");
        if (args.Contains("--parents")) File.WriteAllText(call.OutputFile, tip + "\n");
        if (args.Contains("bundle") && args.Contains("create")) File.WriteAllText(args[^2], "tiny graph");
        return new(0, "");
    }

    // Prepare the peer's expected lines independently, including the prior digest for a
    // pipelined renewal. Normally each flush releases exactly one more request.
    private sealed class Peer(Desktop desktop, int bindings = 2, string prefix = "") : StringWriter, IC1609Duplex
    {
        private const string Project = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        private const string Operation = VolumeRetirementFixture.Operation;
        private readonly string _phase = Guid.NewGuid().ToString("N");
        private readonly string _root = Directory.CreateDirectory(Path.Combine(desktop.World.Root, prefix + Guid.NewGuid().ToString("N"))).FullName;
        private readonly C590BridgeWorld.QueueReader _output = new();
        private readonly C590BridgeWorld.QueueReader _error = new();
        private readonly List<string> _requests = [];
        private readonly List<(string Nonce, string Purpose)> _controls = [];
        private readonly List<(string Nonce, string Url)> _reads = [];
        private readonly List<(string Nonce, string Digest, int Ms, string[] Exports)> _proofs = [];
        private readonly List<(string Phase, string Prior, string Objects, bool Cover, bool Coordinated)> _calls = [];
        private readonly List<(string Phase, string Prior, string Objects, bool Cover, bool Coordinated)> _expectedCalls = [];
        private string _previous = "";
        private string _digest = "none";
        private string _objects = C1609HostProof.Sha256("");
        private int? _exit;
        private string _receipt = "";
        private bool _closed;
        private Action? _graphReady;

        public List<string> ExportRoots { get; } = [];
        public List<string> ExchangeHashes { get; } = [];
        public List<string> ControlHashes { get; } = [];
        public List<string> BundlePaths { get; } = [];
        public bool RealGraph { get; init; }
        public string? Advertisement { get; init; }
        public string Refusal => JsonNode.Parse(File.ReadAllText(Path.Combine(_root, "c590-result.json")))!["diagnosis"]!.GetValue<string>();
        public int HashMs { get; init; }
        public TimeProvider? ControlClock { get; init; }
        public Action<string>? AfterProof { get; init; }
        public List<int> Grants { get; } = [];
        public List<string> Expected { get; } = [];
        public List<string> Replies { get; } = [];
        public int Writes { get; private set; }
        public int? EscapedExit { get; private set; }
        public string Detail => _receipt + string.Join("\n", Replies);
        public string ControlLog => File.Exists(Path.Combine(_root, "coordinator-controls.jsonl"))
            ? File.ReadAllText(Path.Combine(_root, "coordinator-controls.jsonl")) : "";
        public JsonNode[] Exchanges => Records("coordinator-exchanges.jsonl");
        public JsonNode[] Controls => Records("coordinator-controls.jsonl");
        public Action? AfterFirstFlush { get; init; }
        public Action? OnExit { get; init; }
        public Action<string>? OnRead { get; init; }
        public string? WithdrawAt { get; init; }
        public string? ProofLimit { get; init; }
        public bool Rewind { get; init; }
        public List<string[]> Patterns { get; } = [];
        public bool FailBundle { get; init; }
        public bool DuplicateExport { get; init; }
        public bool StallWrite { get; init; }
        public bool BufferBoth { get; init; }

        private JsonNode[] Records(string name) =>
            File.ReadLines(Path.Combine(_root, name)).Select(line => JsonNode.Parse(line)!).ToArray();

        public void Gate(string purpose, int ms = 0)
        {
            Proof(ms);
            Control(purpose);
        }

        public void Control(string purpose, bool stale = false)
        {
            var nonce = Guid.NewGuid().ToString("N");
            _controls.Add((nonce, purpose));
            var fields = $"{nonce} {purpose} {(stale ? _proofs[0].Digest : _digest)} {_objects}";
            _requests.Add("C1609_CONTROL_REQUEST " + fields);
            Expected.Add("C1609_CONTROL_RESPONSE " + fields);
        }

        private static string SetDigest(string directory)
        {
            var rows = Directory.GetFiles(directory).Where(path => Path.GetFileName(path) != "host-proof.log")
                .Select(path => Path.GetFileName(path) + " " + C1609HostProof.Sha256(File.ReadAllText(path)) + "\n");
            return C1609HostProof.Sha256(string.Concat(rows.Order(StringComparer.Ordinal)));
        }

        public void Proof(int ms = 0, string graph = "graph")
        {
            var renew = _proofs.Count > 0;
            var kind = renew ? "renew" : "initial";
            var exchange = Guid.NewGuid().ToString("N");
            var nonce = Guid.NewGuid().ToString("N");
            var name = $"c1008-proof-{Operation}-1700000000-{nonce}";
            var root = Path.Combine(_root, "exchange-" + exchange);
            var upload = RealGraph || FailBundle && _proofs.Count == 2;
            var list = Directory.CreateDirectory(upload ? desktop.World.Remote : Path.Combine(root, "inventory-" + _phase)).FullName;
            var repos = Enumerable.Range(1, bindings).Select(i => $"repos/{i}").ToArray();
            var hash = C1609HostProof.Sha256(Origin);
            var names = repos.Select(repo => C1609HostProof.Sha256(repo + "\n" + Origin)).ToArray();
            var refs = repos.Select((_, i) => i == 0 || FailBundle ? Main : Second).ToArray();
            var origins = string.Concat(repos.Select((repo, i) =>
                $"C1008_PRIVATE_ORIGIN repo={repo} origin={Origin} originHash={hash} proofName={names[i]}\n"));
            var inventory = C1609HostProof.Sha256(origins);
            var required = renew ? string.Concat(repos.Select((repo, i) =>
                $"C1609_PROVED_OBJECT repo={repo} object={refs[i][..40]} type=commit\n")) : "";
            File.WriteAllText(Path.Combine(list, "private-origins.txt"), origins);
            File.WriteAllText(Path.Combine(list, "published-objects.txt"), required);
            File.WriteAllText(Path.Combine(list, "trusted-origins.json"),
                new JsonObject { ["schema"] = 1, ["projectId"] = Project, ["origins"] = new JsonArray(Origin) }.ToJsonString());
            _objects = C1609HostProof.Sha256(required);
            _expectedCalls.Add((_phase, _previous, _objects, renew, true));
            _requests.Add($"C1609_PROOF_REQUEST {exchange} {_phase} {kind} {_digest} {_objects}");
            if (upload)
            {
                File.WriteAllText(Path.Combine(list, "c590-result.json"), """{"accepted":true,"diagnosis":"","exit":0}""");
                desktop.World.Rules([new JsonObject { ["name"] = "scp", ["copyFrom"] = list }]);
                _proofs.Add((exchange, "", ms, []));
                // The real writer chooses its own nonce. Read the staged set independently
                // of the wire digest before releasing the control request.
                if (RealGraph) _graphReady = () =>
                {
                    _previous = Directory.GetDirectories(root, "c1008-proof-*").Single();
                    var leaf = Path.GetFileName(_previous);
                    var parts = leaf.Split('-');
                    _digest = SetDigest(_previous);
                    Expected.Add($"C1609_PROOF_RESPONSE {exchange} {leaf} {parts[^2]} {parts[^1]} {inventory} {_digest} none {_objects}");
                    Control("apply");
                };
                return;
            }

            var directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            for (var i = 0; i < bindings; i++)
            {
                var file = Path.Combine(directory, names[i]);
                var bundle = graph + " for " + repos[i];
                BundlePaths.Add(file + ".bundle");
                File.WriteAllText(file + ".bundle", bundle);
                File.WriteAllText(file, $"c1008-host-proof 2\noperation {Operation}\norigin {hash}\nrepo {repos[i]}\n" +
                    $"created 1700000000\nnonce {nonce}\ninventory {inventory}\nbundle {C1609HostProof.Sha256(bundle)}\n" +
                    $"advertisement {C1609HostProof.Sha256(refs[i])}\ncount 1\ncompleted 1700000000\n{refs[i]}");
            }
            var digest = SetDigest(directory);
            Expected.Add($"C1609_PROOF_RESPONSE {exchange} {name} 1700000000 {nonce} {inventory} {digest} {_digest} {_objects}");
            _proofs.Add((exchange, digest, ms, [$"export C1008_HOST_PROOF='{name}'", "export C1008_OPERATION_STARTED='1700000000'",
                $"export C1609_PROOF_NONCE='{nonce}'", $"export C1609_PROOF_INVENTORY='{inventory}'"]));
            _previous = directory;
            _digest = digest;
        }

        public void Run()
        {
            var world = desktop.World;
            world.CoordinatorProcess = this;
            desktop.AllowUpload = RealGraph;
            desktop.Files.OnBundleHash = path =>
            {
                var proof = _requests[Replies.Count].StartsWith("C1609_PROOF_REQUEST ", StringComparison.Ordinal);
                (proof ? ExchangeHashes : ControlHashes).Add(path);
                if (HashMs > 0) desktop.Advance(HashMs);
            };
            world.Git = call =>
            {
                var fields = _requests[Replies.Count].Split(' ');
                if (Advertisement != null && call.Arguments.Contains(RealGraph ? "show-ref" : "ls-remote"))
                    return new(0, RealGraph ? Advertisement.Replace('\t', ' ') : Advertisement);
                if (RealGraph && fields[0] == "C1609_PROOF_REQUEST") return GraphGit(call);
                if (Rewind && !call.Arguments.Contains("ls-remote"))
                {
                    if (call.Arguments.Contains("unbundle")) return new(0, Second.Replace('\t', ' '));
                    if (call.Arguments.Contains("show-ref")) return new(0, Main.Replace("main", "second").Replace('\t', ' '));
                    if (call.Arguments.Contains("--count")) return new(0, "1\n");
                    return new(0, "");
                }
                Patterns.Add(call.Arguments.SkipWhile(a => a != "ls-remote").Skip(2).ToArray());
                _reads.Add((fields[1], call.Arguments.SkipWhile(a => a != "ls-remote").Skip(1).First()));
                OnRead?.Invoke(fields[2]);
                if (fields[2] != WithdrawAt) return new(0, Main + Second);
                return new(0, Rewind ? Main + Main.Replace("main", "second") : Main);
            };
            desktop.Session.ProofExports = RealGraph ? null : (root, run, op, remote, project, coordinated, grant, previous, objects, cover, phase) =>
            {
                ExportRoots.Add(root);
                if (ProofLimit != null) throw new C1609Refusal(ProofLimit);
                Grants.Add(grant);
                _calls.Add((phase, previous, objects, cover, coordinated));
                var proof = _proofs[_calls.Count - 1];
                desktop.Advance(proof.Ms);
                if (FailBundle && _calls.Count == 3)
                {
                    world.Git = GraphGit;
                    return desktop.Session.RetireProofExports(root, run, op, remote, project, coordinated, grant, previous, objects, cover, phase);
                }
                return DuplicateExport ? [.. proof.Exports, proof.Exports[0]] : proof.Exports;
            };
            _output.Write((BufferBoth ? string.Join("\n", _requests) : _requests[0]) + "\n");
            var receipt = Path.Combine(_root, "remote-output.txt");
            try
            {
                _exit = desktop.Session.Coordinate("true", _root, "run", Operation, Project, receipt, desktop.Clock,
                    () => throw new InvalidOperationException("Unexpected poll with synchronous pipes"), ControlClock);
            }
            catch (C590Exit e) { EscapedExit = e.Code; }
            _receipt = File.ReadAllText(receipt);
        }

        public TextReader Stdout => _output;
        public TextReader Stderr => _error;
        public TextWriter Stdin => this;
        public bool HasExited { get; private set; }
        public int ExitCode => 0;
        public bool WaitForExit(int milliseconds)
        {
            OnExit?.Invoke();
            return HasExited;
        }

        public void Kill()
        {
            _output.Complete();
            _error.Complete();
            HasExited = true;
        }

        public override void Close()
        {
            _closed = true;
            Kill();
            base.Close();
        }

        public override Task WriteLineAsync(string? value)
        {
            Writes++;
            if (StallWrite) return new TaskCompletionSource().Task;
            Replies.Add(value!);
            return Task.CompletedTask;
        }

        public override void Flush()
        {
            if (Replies.Count == 1) _graphReady?.Invoke();
            if (AfterProof != null && Replies[^1].StartsWith("C1609_PROOF_RESPONSE " + _proofs[^1].Nonce + " ", StringComparison.Ordinal))
                AfterProof(_previous);
            if (Replies.Count == 1) AfterFirstFlush?.Invoke();
            if (Replies.Count == _requests.Count) Kill();
            else if (!BufferBoth) _output.Write(_requests[Replies.Count] + "\n");
        }

        public void CheckTransport(int code, string site, string reason, string label)
        {
            var lines = _receipt.Split('\n');
            lines.Take(4).ShouldBe(new[] { $"transport-exit={code}", "failure-line=0",
                "failure-script=" + site, "failure-reason=" + reason }, label);
            _closed.ShouldBeTrue(label);
        }

        public void CheckPrefix(string label, int replies, int exports)
        {
            Replies.ShouldBe(Expected.Take(replies), label + " " + Detail);
            ExportRoots.ShouldBe(_proofs.Take(exports).Select(p => Path.Combine(_root, "exchange-" + p.Nonce)), label);
            _calls.ShouldBe(_expectedCalls.Take(exports), label);
        }

        public void CheckRefusal(string label, string reason, int replies, int exports, string site = C1609Coordinator.Site)
        {
            CheckPrefix(label, replies, exports);
            _exit.ShouldBe(2, label);
            CheckTransport(2, site, reason, label);
        }

        public void CheckReads(int? count = null) =>
            _reads.ShouldBe(_controls.Take(count ?? _controls.Count).Select(c => (c.Nonce, Origin)), "fresh reads " + Detail);

        public void CheckCopyProtected(string label, string step)
        {
            if (OperatingSystem.IsWindows())
            {
                // The sharing violation left the original intact. Require its full control response.
                Replies.ShouldBe(Expected, label);
                _exit.ShouldBe(0, label);
                CheckTransport(0, "", "", label);
                CheckReads();
                CheckControls(8000);
                return;
            }
            Replies.ShouldBe(Expected.Take(_proofs.Count), label + " no control reply " + Detail);
            _exit.ShouldBe(2, label);
            CheckTransport(2, C1609HostProof.Site, "proof", label);
            _receipt.ShouldContain("control-step=" + step + "\n");
            CheckReads();
            CheckControls(8000, "proof");
            var control = Controls.Single();
            control["step"]!.GetValue<string>().ShouldBe(step, label);
            control["origins"]![0]!["outcome"]!.GetValue<string>().ShouldBe("passed", label);
            control["origins"]![1]!["reason"]!.GetValue<string>().ShouldBe("proof", label);
        }

        public void CheckControls(int window, string lastReason = "")
        {
            var controls = Controls;
            controls.Select(c => c["limitMs"]!.GetValue<int>()).ShouldBe(Enumerable.Repeat(window, _controls.Count), "configured window");
            for (var i = 0; i < controls.Length; i++)
            {
                var row = controls[i];
                var reason = i == controls.Length - 1 ? lastReason : "";
                row["nonce"]!.GetValue<string>().ShouldBe(_controls[i].Nonce);
                row["purpose"]!.GetValue<string>().ShouldBe(_controls[i].Purpose);
                row["outcome"]!.GetValue<string>().ShouldBe(reason == "" ? "passed" : "refused");
                row["reason"]!.GetValue<string>().ShouldBe(reason);
                var origins = row["origins"]!.AsArray();
                origins.Count.ShouldBe(bindings);
                foreach (var origin in origins)
                {
                    origin!["limitMs"]!.GetValue<int>().ShouldBeInRange(1, window);
                    if (reason == "") origin["outcome"]!.GetValue<string>().ShouldBe("passed");
                }
            }
        }

        public void CheckSuccess(int window)
        {
            CheckPrefix("proof chain", _requests.Count, _proofs.Count);
            _exit.ShouldBe(0, Detail);
            CheckTransport(0, "", "", "proof chain");
            var records = Exchanges;
            records.Length.ShouldBe(_proofs.Count);
            for (var i = 0; i < records.Length; i++)
            {
                var row = records[i];
                var proof = _proofs[i];
                row["nonce"]!.GetValue<string>().ShouldBe(proof.Nonce, "proof chain");
                row["kind"]!.GetValue<string>().ShouldBe(i == 0 ? "initial" : "renew");
                row["networkMs"]!.GetValue<int>().ShouldBe(proof.Ms);
                row["proofDigest"]!.GetValue<string>().ShouldBe(proof.Digest, "proof chain");
                row["objectsDigest"]!.GetValue<string>().ShouldBe(_expectedCalls[i].Objects);
            }
            CheckReads();
            CheckControls(window);
        }
    }

    private sealed record Result(int Exit, string Receipt, string Diagnosis, List<string> Queries, string[] Responses);

    // Script only the remote peer, staged proof inputs and live Git transport. The coordinator
    // binds the real proof set digest, checks each file and decides which controls to answer.
    private static Result Coordinate((string Origin, string Expected)[] rows, Func<string, int, string> advertise,
        bool nextControl = false, string? damage = null, string? window = null)
    {
        const string operation = "c100800000000000000000000000000000001";
        const string project = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        var phase = new string('b', 32);
        var inventory = new string('c', 64);
        var nonce = new string('d', 32);
        using var world = new C590BridgeWorld();
        if (window != null) world.Variables["ANTIPHON_RETIRE_CONTROL_WINDOW_MS"] = window;
        var controls = "C1609_CONTROL_REQUEST " + new string('1', 32) + " ready {7} {9}";
        if (nextControl) controls += "\nC1609_CONTROL_REQUEST " + new string('2', 32) + " audit {7} {9}";
        var protocol = new JsonArray(
            new JsonObject { ["out"] = "C1609_PROOF_REQUEST " + new string('a', 32) + " " + phase + " initial none " + inventory },
            new JsonObject { ["read"] = true },
            new JsonObject { ["outFields"] = controls },
            new JsonObject { ["read"] = true });
        if (nextControl) protocol.Add(new JsonObject { ["read"] = true });
        world.Rules([new JsonObject { ["name"] = "ssh", ["protocol"] = protocol }]);
        var queries = new List<string>();
        world.Git = call =>
        {
            var args = call.Arguments.SkipWhile(arg => arg != "ls-remote").ToArray();
            queries.Add(args[1]);
            return new C1609ProcessResult(0, advertise(args[1], queries.Count));
        };

        using var output = new StringWriter();
        using var error = new StringWriter();
        var session = new C590Bridge.Session(world.Checkout, world.Host(output, error), new FileSystem(),
            new C590BridgeSeams { World = world, Processes = world }, false)
        {
            ProofExports = (root, _, _, _, _, _, _, _, _, _, _) =>
            {
                var dir = Directory.CreateDirectory(Path.Combine(root, "proof")).FullName;
                var list = Directory.CreateDirectory(Path.Combine(root, "inventory-" + phase)).FullName;
                var origins = new List<string>();
                for (var i = 0; i < rows.Length; i++)
                {
                    var (url, expected) = rows[i];
                    var repo = "repos/" + (i + 1);
                    var hash = C1609HostProof.Sha256(url);
                    var name = C1609HostProof.Sha256(repo + "\n" + url);
                    origins.Add($"C1008_PRIVATE_ORIGIN repo={repo} origin={url} originHash={hash} proofName={name}");
                    var file = Path.Combine(dir, name);
                    var bundle = "graph for " + repo;
                    File.WriteAllText(file + ".bundle", i == 1 && damage == "bundle" ? "damaged" : bundle);
                    if (i == 1 && damage == "repo") repo = "repos/1";
                    File.WriteAllText(file, $"c1008-host-proof 2\noperation {operation}\norigin {hash}\nrepo {repo}\n" +
                        $"created 1700000000\nnonce {nonce}\ninventory {inventory}\nbundle {C1609HostProof.Sha256(bundle)}\n" +
                        $"advertisement {C1609HostProof.Sha256(expected)}\ncount 1\ncompleted 1700000000\n{expected}");
                }
                File.WriteAllLines(Path.Combine(list, "private-origins.txt"), origins);
                File.WriteAllText(Path.Combine(list, "trusted-origins.json"),
                    new JsonObject { ["schema"] = 1, ["projectId"] = project, ["origins"] = new JsonArray(Origin, Other) }.ToJsonString());
                return ["export C1008_HOST_PROOF='proof'", "export C1008_OPERATION_STARTED='1700000000'",
                    $"export C1609_PROOF_NONCE='{nonce}'", $"export C1609_PROOF_INVENTORY='{inventory}'"];
            },
        };
        var receipt = Path.Combine(world.Root, "remote-output.txt");
        var exit = session.Coordinate("true", world.Root, "run", operation, project, receipt);
        var answers = world.Calls.Single(c => c["end"] != null)["responses"]!.AsArray()
            .Select(r => r!.GetValue<string>()).Where(r => r.StartsWith("C1609_CONTROL_RESPONSE ", StringComparison.Ordinal)).ToArray();
        return new Result(exit, File.ReadAllText(receipt), session.Proof.OriginMovedDiagnosis, queries, answers);
    }
}
