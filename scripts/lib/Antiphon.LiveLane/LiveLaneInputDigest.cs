// The live lane's protected-input pin (CARD-1545), moved from scripts/test-live-lane-run.ps1 (ProtectedInputs,
// Get-ProtectedInputDigest, Read-Census, the sentinels and $script:PinnedInputDigest; W2 slice S21, the driver is
// deleted). These inputs are the census the paid wrapper-only manifest was commissioned against. A change to any of them
// must be a deliberate, reviewed act: the same change sets Pinned to the value printed by
//   scripts/antiphon live-lane-input-digest          (scripts\antiphon.cmd live-lane-input-digest on Windows)
// LiveLaneRunnerTests.WrapperOnlyPaidManifest checks the pin (its full-inputs case). The digest is over
// newline-normalised text, so LF and CRLF checkouts agree. The policy reader and the census are compiled, so the pin
// carries their C# sources (NightlyPolicy.cs, ExecutionPolicy.cs, DiscoveryIndex.cs, DiagnosticLog.cs, DiagScan.cs and
// NightlyCore.cs: the class-name, exclusion-index and census code) and no PowerShell. The census itself is read by the
// caller's reader (the nightly core's policy and census, bound by the CLI): this project references no nightly code.
// Plain C#, framework only. ASCII only.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Antiphon.LiveLane
{
    /// <summary>A discovery node the census read adds to the root's own discovery (the Read-Census sentinels).</summary>
    public sealed class LiveLaneSentinel
    {
        public LiveLaneSentinel(string uid, string className, string method, params string[] categories)
        {
            Uid = uid;
            ClassName = className;
            Method = method;
            Categories = categories ?? Array.Empty<string>();
        }

        public string Uid { get; }
        public string ClassName { get; }
        public string Method { get; }
        public IReadOnlyList<string> Categories { get; }
    }

    /// <summary>One census read: the policy hash, and the required and excluded uids (each sorted ordinally).</summary>
    public sealed class LiveLaneInputCensus
    {
        public LiveLaneInputCensus(string hash, IEnumerable<string> required, IEnumerable<string> excluded)
        {
            Hash = hash ?? "";
            Required = (required ?? Array.Empty<string>()).OrderBy(uid => uid, StringComparer.Ordinal).ToArray();
            Excluded = (excluded ?? Array.Empty<string>()).OrderBy(uid => uid, StringComparer.Ordinal).ToArray();
        }

        public string Hash { get; }
        public IReadOnlyList<string> Required { get; }
        public IReadOnlyList<string> Excluded { get; }

        /// <summary>The compact record {"Hash":..,"Required":[..],"Excluded":[..]}; two reads agree when these agree.</summary>
        public string ToJson()
        {
            var required = new JsonArray();
            foreach (var uid in Required) required.Add(uid);
            var excluded = new JsonArray();
            foreach (var uid in Excluded) excluded.Add(uid);
            return new JsonObject { ["Hash"] = Hash, ["Required"] = required, ["Excluded"] = excluded }.ToJsonString();
        }
    }

    /// <summary>
    /// Reads the census of a root's protected inputs (its execution policy and its probe discovery) with the reader's own
    /// compiled policy and census code, the sentinels added to the discovered nodes: the rc profile, suite antiphon, Linux.
    /// </summary>
    public delegate LiveLaneInputCensus LiveLaneCensusReader(string root, IReadOnlyList<LiveLaneSentinel> sentinels);

    /// <summary>A full check of a root's inputs: the digest against the pin and the census sentinels.</summary>
    public sealed class LiveLaneInputCheck
    {
        public string Digest { get; set; }
        public bool PinMatches { get; set; }
        public LiveLaneInputCensus Census { get; set; }
        public bool SentinelsHold { get; set; }
        public bool Ok => PinMatches && SentinelsHold;
    }

    /// <summary>The pin owner.</summary>
    public static class LiveLaneInputDigest
    {
        /// <summary>
        /// The deliberate pin. Never this commit's own blobs: a clean checkout always matches its own commit, so a change
        /// to an input is caught only against this value. Unit 62 of the 2026-11-22 remaining-ps1 plan (owner's approval of
        /// re-keying, 2026-11-26) moved it twice: f6d19136 to 214add01 when tests/test-execution-policy.json re-pinned the
        /// selection catalog (its imported-helper edge moved from the deleted lib/nightly-common.ps1 to lib/antiphon-cli.ps1),
        /// then to 4798d5a0 when NightlyCore.cs's provenance comment stopped naming the deleted nightly-core.ps1 loader. Unit 64
        /// (live-lane re-keys owner-approved) moved it from 4798d5a0 to c63422c3: tests/test-execution-policy.json lost the three
        /// Linux-only rows of LinuxServerRestartGateTests, Server2ProductionServerContractTests and C1744G1DesktopWinComposeTests,
        /// whose witnesses now run their commands in process, and its policy hash was resealed. Unit 65 moved it from 906e5c35
        /// to 214ae333: tests/test-execution-policy.json lost the Windows row of DeployServer2ApiDefaultTests (it runs the
        /// deploy-server2 command in process now) and tests/test-selection-policy.json's P-DOCKER set lost the deleted
        /// scripts/deploy-server2.ps1; both hashes were resealed. Unit 66 moved it from 214ae333 to 7276a6e6:
        /// tests/test-execution-policy.json lost the two Windows rows of VolumeRetirementHostProofTests (the retirement coordinator
        /// and the desktop origin proof run in process now, C1609Coordinator and C1609HostProof), and its policy hash was resealed.
        /// CARD-0462 moved it from 7276a6e6 to e0c39917 for the two platform-scoped Herdr scheduling exclusion records.
        /// CARD-2137 records native Windows case-alias and unavailable-volume witnesses in the execution policy.
        /// 2026-11-30 moved it from 83d6234a to 394f4fe8: the PtyDeliveryCeilingsTests Linux row names the two
        /// inbox-conhost-on-26300 profile methods, and the policy hash was resealed.
        /// CARD-1729 phase 2 moved it from 394f4fe8 to e499cc0c: Antiphon.Server.Core.Tests became a suite (required by the
        /// default, nightly and rc profiles) and a primary project, the selection catalog gained server.core, and the
        /// catalog and policy hashes were resealed.
        /// CARD-1729 phase 3 moved it from e499cc0c to cd51d6fe: Antiphon.Server.Persistence.Tests became the server-persistence
        /// suite (default, nightly and rc) and a primary project, the selection catalog gained server.persistence, and the
        /// catalog and policy hashes were resealed.
        /// CARD-1729 phase 4 moved it from cd51d6fe to 7dbb34e6: Antiphon.Tests.Scripts became the antiphon-scripts suite (default,
        /// nightly and rc) and a primary project, the selection catalog gained antiphon.scripts, P-AUTHORITY follows
        /// RcFailureHistoryTests to its new path, and the catalog and policy hashes were resealed.
        /// The CARD-2082 follow-up moved it from 7dbb34e6 to 2d789aaa: Antiphon.Tests.Invariants became the invariants suite
        /// (default, nightly and rc) and a primary project, the selection catalog gained tests.invariants, and the catalog and
        /// policy hashes were resealed.
        /// The CARD-2126 retention land moved it from 2d789aaa to 1dd281f9: the execution policy gained the C2126EvidenceRetentionTests
        /// and C1677TempSweepServerTests Linux-only rows, and the policy hash was resealed.
        /// CARD-1729 phase 5 moved it from 1dd281f9 to 9ae0eb9d: Antiphon.Server.Integrations.Tests became the server-integrations
        /// suite (default, nightly and rc) and a primary project, the selection catalog gained server.integrations, and the
        /// catalog and policy hashes were resealed.
        /// CARD-1729 phase 6 moved it from 9ae0eb9d to ca04dd7a: Antiphon.Server.Runners.Tests became the server-runners suite and
        /// Antiphon.Tests.Tui the tui suite (default, nightly and rc) and primary projects, the selection catalog gained
        /// server.runners and tests.tui and followed the moved classes' paths, and the catalog and policy hashes were resealed.
        /// The rc run e4e44164 repair (task 663d846c) added Real_claude_inbox_envelope_on_current_windows to the rc
        /// PtyPasteMarkerExperiments exclusion row; merged onto CARD-1729 phase 6 it moved the pin from ca04dd7a to 0999ec71,
        /// and the policy hash was resealed.
        /// The rc run e4e44164 unexecuted-outcome repair (task ea975365) moved it from 0999ec71 to f0e805f0: the rc profile gained
        /// method rows for the ReviewLiveGitHubTests and ClaudeCliLiveTests live-credential gates, and the policy hash was resealed.
        /// The rc run a4f7e6f8 ordinary-all-profile-1876 repair (task 8fe8cdc9) moved it from f0e805f0 to 996d0844: the Windows rc
        /// profile excludes the nine unconditional CARD-1050 native-Linux tests in three new method rows (the frozen witnessed rows
        /// are unchanged), and the policy hash was resealed.
        /// The Herdr/Codex decoupling slice 0 moved it from 996d0844 to e4334084: the rc profile excludes CodexBootPointerCanaryTests
        /// (now OptIn, as a real-Codex canary), and the policy hash was resealed.
        /// The Herdr/Codex extraction slice 1 moved it from e4334084 to 1fc9ac54: Antiphon.Herdr.Tests became the manual herdr
        /// suite (in no default, nightly or rc list) and a primary project, the six Herdr rc exclusion rows moved from suite
        /// session-runner to herdr, the selection catalog gained herdr.remainder and followed the moved classes' paths, and the
        /// catalog and policy hashes were resealed.
        /// The Herdr/Codex extraction slice 2 moved it from 1fc9ac54 to 8ef4119e: Antiphon.Agents.Codex.Tests became the manual
        /// codex suite (in no default, nightly or rc list) and a primary project, the five Codex canary rc exclusion rows moved
        /// from suite agents-pty to codex, the selection catalog gained codex.remainder and followed the moved classes' paths,
        /// the nine Codex canary gates left tests/live-lanes.json (their project is not a scanned one), and the catalog and
        /// policy hashes were resealed.
        /// The Herdr/Codex extraction slice 6 moved it from 8ef4119e to f217674c: the selection catalog gained rule
        /// P-SERVER-HERDR (src/Antiphon.Server.Herdr selects herdr.remainder and main.remainder), and the catalog and policy
        /// hashes were resealed.
        /// The Herdr/Codex extraction slice 8 moved it from f217674c to 93fe5e11: the selection catalog gained rule
        /// P-RUNNER-HERDR (src/Antiphon.SessionRunner.Herdr selects herdr.remainder and main.remainder) and P-SHARED covers
        /// src/Antiphon.SessionRunner.Abstractions and src/Antiphon.SessionRunner.Herdr, and the catalog and policy hashes
        /// were resealed.
        /// CARD-0275 adds the native Windows job cancellation exclusion and reseals the policy hash.
        /// The rc run 0d35e335 repair excludes the Linux slow evaluator from Windows rc and reseals the policy hash.
        /// The Herdr/Codex extraction slice 13 moved it from 7eed9ec2 to a3c5285e: the selection catalog gained rules
        /// P-SERVER-CODEX (src/Antiphon.Server.Codex selects codex.remainder and main.remainder) and P-AGENTS-PTY-CODEX
        /// (src/Antiphon.Agents.Pty.Codex selects the P-CODEX sets and codex.remainder), P-CODEX also lists
        /// src/Antiphon.Agents.Pty/CodexScreenSignals.cs, and the catalog and policy hashes were resealed.
        /// The rc run 64c811df repair registers the five Review test suites and reseals the policy hash.
        /// The Herdr/Codex extraction slice 15 moved it from e55edd09 to 8e96cc07: the selection catalog gained rule
        /// P-RUNNER-CODEX (src/Antiphon.SessionRunner.Codex selects codex.remainder and main.remainder) and P-SHARED covers
        /// src/Antiphon.SessionRunner.Codex, and the catalog and policy hashes were resealed.
        /// The Herdr/Codex extraction slice 13b moved it from 8e96cc07 to c560203e: P-SERVER-CODEX (src/Antiphon.Server.Codex,
        /// which now holds the moved Codex integration) also selects the provider.codex sets, e2e.remainder, server.core,
        /// server.runners and tests.tui, and the catalog and policy hashes were resealed.
        /// The Herdr/Codex extraction slice 17b moved it from c560203e to 05eff3d1: the Codex and Grok Herdr canaries moved to
        /// Antiphon.Herdr.Tests (their rc exclusion rows move to suite herdr and their selection paths and members follow), the
        /// two Herdr live-class rows become HerdrContractTests and HerdrWireContractTests, and the catalog and policy hashes
        /// were resealed.
        /// The Herdr/Codex extraction slice 18 moved it from 05eff3d1 to 6be335e4: three real-CLI Codex classes moved to
        /// Antiphon.Agents.Codex.Tests (their rc exclusion rows move to suite codex), CodexAdapterIntegrationTests and
        /// CodexComposerCanaryTests became the CodexContractTests and CodexComposerContractTests rows, provider.codex.tui-stub
        /// gained the contract files and members (tui-live lost the composer canary), and the catalog and policy hashes were
        /// resealed.
        /// The slice 18 review fixes moved it from 6be335e4 to d92b2ec8: the real-model round trip came back as
        /// CodexRealServiceAdapterTests (the former CodexAdapterIntegrationTests rc exclusion row, renamed, plus a new
        /// CodexContractTests row; selection set provider.codex.tui-live gained the class), and the catalog and policy hashes
        /// were resealed.
        /// RC 25 reseals the policy hash after excluding the six explicit CARD-2368 native companion methods from Full.
        /// RC 29 (run daa6eec6) moved it from fc387d53 to aff77e74: a Windows row names the seven evidence-carrying
        /// C2126CloneFamilySweepTests methods (RunnerTempSweep refuses an evidence policy off Linux), and the policy hash was resealed.
        /// CARD-2436 S2 moved it from aff77e74 to 500408de: the VolumeRetirementApplyGateTests Windows row names the two new
        /// native-Linux methods (Protected_targets_refuse_postgres_volumes, Accept_listed_loss_still_refuses_an_unknown_audit),
        /// and the policy hash was resealed.
        /// Group-110 round 16 moved it from 500408de to cb9676af: the new checkpoint-contracts suite (rc required suites,
        /// project, suite, watchdog and disposition rows, and the helper-host consumers) and its review fix to the
        /// disposition reason; the catalog hash and the policy hash were resealed.
        /// Group-110 round 21 moved it from cb9676af to 1729ee66: the Linux-only rc rows of ten custody and process-boundary
        /// classes moved to the checkpoint-contracts suite name that suite, and the policy hash was resealed.
        /// Smaller builds step 2 moved it from 1729ee66 to 5a51ab7b: Antiphon.Server.Review.Tests became the server-review suite
        /// (default, nightly and rc) and a primary project, the selection catalog gained server.review, and the catalog and policy
        /// hashes were resealed.
        /// Smaller builds step 3 moved it from 5a51ab7b to 254fa5a3: the server.review rule also covers src/Antiphon.Server.Review,
        /// the migrations rule src/Antiphon.Server.Migrations, and the catalog and policy hashes were resealed.
        /// CARD-2549 adds the Windows exclusions for the Linux terminal workspace release cases.
        /// CARD-2607 adds opt-in execution display names to the diagnostic reader for Impact case reconciliation.
        /// CARD-2642 adds the session-runner windows row for C2627AbandonedSlotScanTests W-2/W-3, and the policy hash was resealed.
        /// Warm checkpoint builds (2026-12-21) moved it from df510f77 to f1ac2e9a: the C2368 live-lane rows became the three
        /// standard-output witnesses, deleted confinement and ledger methods left the rc exclusions, and the policy hash was resealed.
        /// Smaller builds step 5m moved it from f1ac2e9a to 5278bea2: Review web tests became the server-reviewweb suite,
        /// and the catalog and policy hashes were resealed.
        /// Step 5t added server-held-events and updated the catalog and policy hashes.
        /// Step 5s added server-worktree-cleanup and updated the catalog and policy hashes.
        /// Step 5r added server-boot and updated the catalog and policy hashes.
        /// Step 5q added server-quotas and updated the catalog and policy hashes.
        /// Step 5p added server-distillation and updated the catalog and policy hashes.
        /// Step 5o added server-channels and updated the catalog and policy hashes.
        /// Step 5n added server-routing and updated the catalog and policy hashes (5278bea2 to afbab472).
        /// CARD-1717 excludes the eight Linux no-follow walks from Windows rc and updates the policy hash.
        /// Merging step 5s with that exclusion resealed the policy hash and this pin.
        /// Merging step 5t with that exclusion resealed the policy hash and this pin.
        /// Merging step 5w with the CARD-2549 exclusion resealed the policy hash and this pin.
        /// CARD-2682 S2 adds the C2682WarmRetentionTests Windows exclusion and reseals the policy hash and this pin.
        /// Absorbing origin/master 8df00f3555 (server-agentinstructions and server-workflows) resealed the policy hash and this pin.
        /// The Antiphon.IO.ReadThrough.Tests child row (compiled into Antiphon.Tests) reseals the policy hash and this pin.
        /// Step 5an added server-remotecontrol and resealed the policy hash and this pin.
        /// The assembly-census suite resealed the policy hash and this pin.
        /// Step 5ao added server-herdr and resealed the policy hash and this pin.
        /// The ESRCH /proc read exclusions reseal the policy hash and this pin.
        /// CARD-2759 adds the native retirement recovery probe to the Windows exclusions.
        /// CARD-2778 adds the git metadata inventory read to the Windows exclusions and reseals this pin.
        /// Moving VolumeRetirementMetadataReadTests onto the server-stack suite reseals the policy hash and this pin.
        /// CARD-2810 names where a Linux-only exclusion runs, and an until date on every other exclusion, and reseals this pin.
        /// CARD-2810 review repair: until dates are in February and March 2027 with at most fifteen rows a day, and the three Linux-only rows name platform windows. This reseals the pin.
        /// Dropping the session-runner LinuxStatLayoutTests class exclusion, while keeping its five marked methods, reseals the policy hash and this pin.
        /// CARD-0873 adds two Linux lease disposal witnesses to the Windows exclusions.
        /// TUnit 1.95.10 / MTP 2.5.3: DiagnosticLog accepts only that pair and reads its timeout records; reseals this pin.
        /// CARD-0769 adds one Windows command-row witness to the Linux exclusions.
        /// CARD-0774 adds the Unix output-pipe witness to the Windows exclusions; reseals this pin.
        /// CARD-1852 renames the three pipe-holder witnesses and adds Linux hook and shared-helper cases.
        /// CARD-2943 excludes single methods of five slot classes from Windows instead of the whole classes, and four of C2912WorkspaceRefreshTests; reseals this pin.
        /// </summary>
        public const string Pinned = "3e0f5e627a838ffe36db3fe22047b8b6fc6f7cfca7a8d2cd298b9e1b5f03893d";

        /// <summary>The policy the census reads, under a root.</summary>
        public const string PolicyPath = "tests/test-execution-policy.json";

        /// <summary>The probe discovery the census reads, under a root.</summary>
        public const string DiscoveryPath = "scripts/fixtures/nightly/c487-probe/discovery.diag";

        /// <summary>The protected inputs, in digest order (repository-relative, forward slashes).</summary>
        public static readonly IReadOnlyList<string> ProtectedInputs = new[]
        {
            "scripts/lib/Antiphon.Nightly/NightlyPolicy.cs", "scripts/lib/Antiphon.Nightly/ExecutionPolicy.cs",
            "scripts/lib/Antiphon.Nightly/DiscoveryIndex.cs", "scripts/lib/Antiphon.Nightly/DiagnosticLog.cs", "scripts/lib/Antiphon.Nightly/DiagScan.cs",
            "scripts/lib/Antiphon.Nightly/NightlyCore.cs",
            PolicyPath, DiscoveryPath
        };

        /// <summary>
        /// The census sentinels: the C680 live nudge canary and an ordinary class must be required; the live adapter
        /// round trip must be excluded. Membership in the right set, never a name anywhere in the census. Unit 60 moved
        /// the canary into tests/Antiphon.LiveClaude.Tests, which no rc suite runs; its sentinel keeps the rc policy from
        /// excluding the class by name, so a reviewer's C680 exclusion still fails the census as well as the pin.
        /// </summary>
        public static readonly IReadOnlyList<LiveLaneSentinel> Sentinels = new[]
        {
            new LiveLaneSentinel("sentinel-c680", "Antiphon.LiveClaude.Tests.ClaudeDialogWatchdogCanaryTests", "C680_LiveNudgeRefusesPermissionAndQuestionDialogs", "Integration"),
            new LiveLaneSentinel("sentinel-ordinary", "Antiphon.Tests.Ordinary", "Plain", "Unit"),
            new LiveLaneSentinel("sentinel-excluded", "Antiphon.Tests.Agents.ClaudeAdapterIntegrationTests", "RoundTrip", "Integration")
        };

        /// <summary>ConvertTo-LfText: CRLF and lone CR become LF; null is empty.</summary>
        public static string LfText(string text) => text == null ? "" : text.Replace("\r\n", "\n").Replace("\r", "\n");

        /// <summary>
        /// Get-ProtectedInputDigest: SHA-256 (lower-case hex) over each input's path, LF, its LF text and NUL, in order;
        /// "" when an input is missing under root.
        /// </summary>
        public static string Digest(string root)
        {
            var text = new StringBuilder();
            foreach (var path in ProtectedInputs)
            {
                var actual = Path.Combine(root ?? "", path);
                if (!File.Exists(actual)) return "";
                text.Append(path).Append('\n').Append(LfText(File.ReadAllText(actual))).Append('\0');
            }
            return LiveLaneValues.Sha256Hex(text.ToString());
        }

        /// <summary>Test-ProtectedInputs: the root's inputs are the pinned ones.</summary>
        public static bool MatchesPin(string root) => Digest(root) == Pinned;

        /// <summary>Test-CensusSentinels.</summary>
        public static bool SentinelsHold(LiveLaneInputCensus census)
        {
            if (census == null) return false;
            var required = census.Required;
            var excluded = census.Excluded;
            return required.Contains("sentinel-c680", StringComparer.Ordinal) && required.Contains("sentinel-ordinary", StringComparer.Ordinal)
                && excluded.Contains("sentinel-excluded", StringComparer.Ordinal) && !excluded.Contains("sentinel-c680", StringComparer.Ordinal)
                && !required.Contains("sentinel-excluded", StringComparer.Ordinal);
        }

        /// <summary>Read-Census: the root's census through the reader, with the sentinels.</summary>
        public static LiveLaneInputCensus Census(string root, LiveLaneCensusReader reader) => reader(root, Sentinels);

        /// <summary>The digest against the pin, then the census sentinels (read even when the pin differs).</summary>
        public static LiveLaneInputCheck Check(string root, LiveLaneCensusReader reader)
        {
            var digest = Digest(root);
            var census = digest.Length == 0 ? null : Census(root, reader);
            return new LiveLaneInputCheck { Digest = digest, PinMatches = digest == Pinned, Census = census, SentinelsHold = SentinelsHold(census) };
        }
    }

    /// <summary>live-lane-input-digest's flags.</summary>
    public sealed class LiveLaneInputDigestOptions
    {
        public const string Usage = "live-lane-input-digest [--root <dir>] [--check]";

        /// <summary>The checkout whose inputs are hashed (default: the CLI's own checkout).</summary>
        public string Root { get; private set; }

        /// <summary>Also compare with the pin and read the census sentinels; exit 1 when either fails.</summary>
        public bool Check { get; private set; }

        public static LiveLaneInputDigestOptions Parse(IReadOnlyList<string> arguments, string defaultRoot)
        {
            var values = LiveLaneArgs.Parse(arguments, new[] { "--root" }, new[] { "--check" });
            var root = values.Value("--root");
            if (root != null && root.Length == 0) throw new LiveLaneUsageException("missing value for --root");
            return new LiveLaneInputDigestOptions { Root = root ?? defaultRoot ?? Environment.CurrentDirectory, Check = values.Switch("--check") };
        }
    }

    /// <summary>
    /// antiphon-scripts live-lane-input-digest: the digest of the root's protected inputs on stdout, one line, as
    /// test-live-lane-run.ps1 -PrintInputDigest printed it (empty when an input is missing); exit 0. With --check it also
    /// compares the digest with LiveLaneInputDigest.Pinned and reads the census sentinels: exit 0 when both hold, 1
    /// otherwise with one stderr line saying which.
    /// </summary>
    public static class LiveLaneInputDigestCommand
    {
        public const string Name = "live-lane-input-digest";

        public static int Run(LiveLaneInputDigestOptions options, LiveLaneCensusReader reader, TextWriter output, TextWriter error)
        {
            if (!options.Check)
            {
                output.WriteLine(LiveLaneInputDigest.Digest(options.Root));
                return 0;
            }
            var check = LiveLaneInputDigest.Check(options.Root, reader);
            output.WriteLine(check.Digest);
            if (check.Ok) return 0;
            if (check.Digest.Length == 0)
                error.WriteLine("live-lane-input-digest: a protected input is missing under " + options.Root);
            else if (!check.PinMatches)
                error.WriteLine("live-lane-input-digest: " + check.Digest + " is not the pin " + LiveLaneInputDigest.Pinned
                    + "; if this census or policy input change is deliberate and reviewed, set LiveLaneInputDigest.Pinned in"
                    + " scripts/lib/Antiphon.LiveLane/LiveLaneInputDigest.cs to it");
            else
                error.WriteLine("live-lane-input-digest: the census sentinels do not hold (C680 and ordinary required, the live adapter excluded)");
            return 1;
        }
    }
}
