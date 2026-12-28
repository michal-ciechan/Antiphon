// CARD-0599 D-8/D-15, CARD-1311 and CARD-1339: publish one CalVer tag and GitHub Release for the exact tested SHA,
// `antiphon-scripts publish-release --candidate-id <id> [--impact-run <run-id>] [...]`. It replaced scripts/publish-release.ps1 (deleted with unit
// 14 of docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md, which also deleted promote-release.ps1); the release
// cut (ReleaseCut, the release-cut command) runs it in process. The cases run in process (ReleasePublishFixture and the classes that use it).
//
// It runs only on an RC complete-green. It validates the immutable candidate journal, the remote candidate SHA and - D-15 -
// the pinned authority before it writes anything: the policy blob re-read through git at the pinned SHA, the exact rc suite
// set, the frozen chunk plan and the full execution ledger (every chunk, every required expanded UID, every declared
// client/script roster entry, one intent/candidate/SHA/RunId), and the release card read back through the Antiphon API
// (GET /api/cards/{id} only) at exactly the receipt's revision with this run's correlation line in its body. Diagnostic,
// NoReport and seam-driven runs refuse. A summary or report is an output of that validation, never a source of required
// suites or success; a legacy candidate with no authority cannot publish and must be recut.
//
// The publication sequence, each transition journalled before the next begins:
//   1. reserve the tag (long-lived vYYYY.MM.DD.N-rc.K, stamp vYYYY.MM.DD.N)
//   2. create the local annotated tag at that SHA
//   3. push only that tag, never with --force
//   4. verify the peeled remote target
//   5. gh release create --verify-tag --draft --notes-file <file> (a pre-release tag also passes --prerelease)
//   6. upload release-manifest.json and the sanitized verification summary
//   7. read back tag and asset digests
//   8. publish the draft and persist the release id and URL read back from gh release view
// A retry resumes the same journal. Same tag/SHA/manifest is success or recovery; any mismatch is a hard refusal. A tag
// with no published release stays pending, not released; a readback that still reports a draft refuses (still-draft).
// Tags are never deleted or recreated. Publishing never restarts AppHost or the runner and never checks out a tag in the
// main worktree. Exit 0 published (or -WhatIf), 1 a remote write failed, 3 refused. Plain C#. ASCII only.
#nullable disable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Antiphon.Nightly
{
    /// <summary>The publish-release command's options (publish-release.ps1's parameters).</summary>
    public sealed class ReleasePublishOptions
    {
        /// <summary>The CLI's usage line.</summary>
        public const string Usage = "publish-release --candidate-id <id> [--release-root <dir>] [--checkout-root <dir>] [--repository <owner/name>]"
            + " [--expected-policy-hash <hash>] [--required-suites <a,b,...>] [--antiphon-api-url <url>] [--what-if]";

        /// <summary>The producer's release root.</summary>
        public const string DefaultReleaseRoot = @"C:\Antiphon\releases";

        /// <summary>The publication destination.</summary>
        public const string DefaultRepository = "michal-ciechan/Antiphon";

        /// <summary>The Antiphon API the release card is read back from when neither the flag nor ANTIPHON_API names one.</summary>
        public const string DefaultAntiphonApiUrl = "http://localhost:17202";

        private static readonly string[] Valued =
        {
            "--candidate-id", "--impact-run", "--release-root", "--checkout-root", "--repository", "--expected-policy-hash", "--required-suites", "--antiphon-api-url",
        };

        private static readonly string[] Switches = { "--what-if" };

        /// <summary>Holds publications.json and candidates\&lt;id&gt;.</summary>
        public string ReleaseRoot { get; set; } = DefaultReleaseRoot;

        /// <summary>The candidate to publish; blank refuses missing-candidate.</summary>
        public string CandidateId { get; set; } = "";
        public string ImpactRun { get; set; } = "";

        /// <summary>The owned release clone; blank is &lt;ReleaseRoot&gt;\checkout.</summary>
        public string CheckoutRoot { get; set; } = "";

        /// <summary>The publication destination (owner/name): it must equal the frozen authority's and the checkout's origin.</summary>
        public string Repository { get; set; } = DefaultRepository;

        /// <summary>Legacy: when given, the pinned policy hash must equal it.</summary>
        public string ExpectedPolicyHash { get; set; } = "";

        /// <summary>Legacy: when given, the pinned required suite set must equal it.</summary>
        public string[] RequiredSuites { get; set; } = Array.Empty<string>();

        /// <summary>The Antiphon API the release card is read back from; blank is DefaultAntiphonApiUrl.</summary>
        public string AntiphonApiUrl { get; set; } = "";

        /// <summary>Validate and report the proposed tag; write nothing (no reservation, no publication authority, nothing remote).</summary>
        public bool WhatIf { get; set; }

        /// <summary>The scripts directory whose pinned scripts and source trees the authority binds (ReleaseAuthority.ScriptHashes).</summary>
        public string ScriptsRoot { get; set; } = "";

        /// <summary>Explicit test mode (ANTIPHON_RELEASE_GATE_TEST_MODE exactly '1', read by the caller).</summary>
        public bool TestMode { get; set; }

        /// <summary>A PowerShell caller's seams file, for the admission only (no C# caller loads one).</summary>
        public string SeamsPath { get; set; } = "";

        /// <summary>
        /// The arguments after the command name. scriptsRoot is the checkout's scripts directory; variables reads
        /// ANTIPHON_API (the API when --antiphon-api-url is not given) and ANTIPHON_RELEASE_GATE_TEST_MODE for the caller.
        /// NightlyUsageException for a malformed line.
        /// </summary>
        public static ReleasePublishOptions Parse(IReadOnlyList<string> arguments, string scriptsRoot, Func<string, string> variables)
        {
            variables ??= _ => null;
            var flags = NightlyArgs.Parse(arguments, Valued, Switches);
            return new ReleasePublishOptions
            {
                ReleaseRoot = flags.Value("--release-root", DefaultReleaseRoot),
                ImpactRun = flags.Value("--impact-run", ""),
                CandidateId = flags.Value("--candidate-id", ""),
                CheckoutRoot = flags.Value("--checkout-root", ""),
                Repository = flags.Value("--repository", DefaultRepository),
                ExpectedPolicyHash = flags.Value("--expected-policy-hash", ""),
                RequiredSuites = flags.List("--required-suites").ToArray(),
                AntiphonApiUrl = flags.Value("--antiphon-api-url", variables("ANTIPHON_API") ?? ""),
                WhatIf = flags.Switch("--what-if"),
                ScriptsRoot = scriptsRoot ?? "",
                TestMode = ReleaseGateRemote.TestMode(variables(ReleaseGateRemote.TestModeVariable)),
            };
        }
    }

    /// <summary>One publication's answer (publish-release.ps1's -PassThru record).</summary>
    public sealed class ReleasePublishResult
    {
        private static readonly JsonSerializerOptions Relaxed = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        /// <summary>0 published or -WhatIf, 1 a remote write failed, 3 refused.</summary>
        public int ExitCode { get; set; } = 1;

        /// <summary>The refusal ('' when published): a reason token, or the gate's reasons joined with commas.</summary>
        public string Refusal { get; set; } = "";

        /// <summary>The candidate.</summary>
        public string CandidateId { get; set; } = "";

        /// <summary>The reserved (or proposed) tag.</summary>
        public string Tag { get; set; } = "";

        /// <summary>The tested SHA.</summary>
        public string Sha { get; set; } = "";

        /// <summary>The release is published.</summary>
        public bool Published { get; set; }

        /// <summary>The published release's id, as gh release view read it back.</summary>
        public string ReleaseId { get; set; } = "";

        /// <summary>The published release's URL, as gh release view read it back.</summary>
        public string ReleaseUrl { get; set; } = "";

        /// <summary>The candidate's existing reservation was reused.</summary>
        public bool Resumed { get; set; }

        /// <summary>The release manifest's digest.</summary>
        public string ManifestDigest { get; set; } = "";

        /// <summary>The command's line: candidateId, tag, sha, published, releaseId, releaseUrl, refusal, exitCode.</summary>
        public string ToJson() => new JsonObject
        {
            ["candidateId"] = CandidateId, ["tag"] = Tag, ["sha"] = Sha, ["published"] = Published, ["releaseId"] = ReleaseId,
            ["releaseUrl"] = ReleaseUrl, ["refusal"] = Refusal, ["exitCode"] = ExitCode,
        }.ToJsonString(Relaxed);
    }

    /// <summary>CARD-0599 D-8's publisher.</summary>
    public static class ReleasePublish
    {
        private const string Found = ReleaseGateRef.Found;
        private const string Absent = ReleaseGateRef.Absent;

        /// <summary>
        /// Publishes (or, with WhatIf, validates and proposes) the candidate's tag and release. The [publish-release] lines go
        /// to the host's output; the result is the command's record. A refusal raised inside (a reservation conflict, an
        /// unreadable journal, a missing seams file) refuses with exit 3 and its message.
        /// </summary>
        public static ReleasePublishResult Run(ReleasePublishOptions options, ReleaseGateHost host)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (host == null) throw new ArgumentNullException(nameof(host));
            var result = new ReleasePublishResult { CandidateId = options.CandidateId ?? "" };
            try
            {
                return Publish(options, host, result);
            }
            catch (NightlyRefusal refusal)
            {
                Line(host, "REFUSED: " + refusal.Message + ".");
                result.Published = false;
                result.Refusal = refusal.Message;
                result.ExitCode = 3;
                return result;
            }
        }

        private static void Line(ReleaseGateHost host, string message) => host.Out.WriteLine("[publish-release] " + message);

        private static bool Blank(string text) => string.IsNullOrWhiteSpace(text);

        private static bool Same(string left, string right) => string.Equals(left ?? "", right ?? "", StringComparison.OrdinalIgnoreCase);

        private static Hashtable Bag(params (string Name, object Value)[] entries)
        {
            var bag = new Hashtable(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in entries) bag[name] = value;
            return bag;
        }

        private static ReleasePublishResult Publish(ReleasePublishOptions options, ReleaseGateHost host, ReleasePublishResult result)
        {
            ReleasePublishResult Refuse(string reason, int exitCode, string line)
            {
                if (line != null) Line(host, line);
                result.Refusal = reason;
                result.ExitCode = exitCode;
                return result;
            }

            // Review bf928242: seams (fake remote, injected clock) only in explicit test mode, and never alongside a real
            // remote. Refused before anything is read.
            var admission = host.Admission(options.TestMode, options.SeamsPath);
            if (admission.Length > 0) return Refuse(admission, 3, "REFUSED: seam admission (" + admission + ").");
            var remote = host.Remote(options.TestMode);
            var journals = host.Journals();
            var apiUrl = Blank(options.AntiphonApiUrl) ? ReleasePublishOptions.DefaultAntiphonApiUrl : options.AntiphonApiUrl;
            var candidateId = options.CandidateId ?? "";
            if (Blank(candidateId)) return Refuse("missing-candidate", 3, "REFUSED: --candidate-id is required.");
            var releaseRoot = Blank(options.ReleaseRoot) ? ReleasePublishOptions.DefaultReleaseRoot : options.ReleaseRoot;
            var checkout = Blank(options.CheckoutRoot) ? Path.Combine(releaseRoot, "checkout") : options.CheckoutRoot;
            var repository = options.Repository ?? "";

            ReleaseSelectionAttempt.Component(candidateId);
            var paths = ReleaseGateCredit.CandidatePaths(releaseRoot, candidateId);
            // A missing evidence file is named. A late Impact run (--impact-run) may have no stored green yet: OpenImpact decides.
            foreach (var needed in Blank(options.ImpactRun) ? new[] { paths.GreenPath, paths.JournalPath } : new[] { paths.JournalPath })
                if (!File.Exists(needed)) return Refuse("missing-evidence", 3, "REFUSED: missing " + needed + ".");
            var green = ReleaseGateHost.ReadDocument(paths.GreenPath);
            var candidate = ReleaseGateHost.ReadDocument(paths.JournalPath);
            var attemptUtc = remote.UtcNow();
            var impact = ReleaseGatePublication.OpenImpact(paths, releaseRoot, candidateId, options.ImpactRun, checkout,
                repository, remote, host, attemptUtc, options.ScriptsRoot, ref green);
            var sha = ReleaseGateHost.Text(green, "sha");
            result.Sha = sha;
            var remoteSha = impact?.Sha ?? remote.Head(checkout, ReleaseGateHost.Text(candidate, "ref")).Sha;
            var authority = impact?.Authority() ?? ReleaseAuthority.Check(paths.Root, checkout, green, candidate, repository, attemptUtc, apiUrl, options.ScriptsRoot, host.Reader);
            var gate = ReleaseGatePublication.Gate(green, candidate, remoteSha, authority, options.ExpectedPolicyHash, options.RequiredSuites);
            if (!gate.Ok)
            {
                var reasons = string.Join(",", gate.Reasons);
                return Refuse(reasons, 3, "REFUSED: publication gate (" + reasons + ").");
            }
            var inventory = remote.TagInventory(checkout);
            if (!inventory.Ok) return Refuse("remote-tag-inventory-failed", 3, "REFUSED: remote tag inventory could not be read.");
            var pinned = authority.Pinned.Authority;
            var ledger = impact == null ? PlainJson.Read(Path.Combine(ReleaseAuthority.Dir(paths.Root), "ledger.json")) : null;
            var suites = authority.Suites.Cast<object>().ToArray();
            var exclusions = pinned.Exclusions.Select(e => (object)new OrderedDictionary
            {
                { "suite", e.Suite ?? "" }, { "class", e.Class ?? "" }, { "reason", e.Reason ?? "" }, { "owner", e.Owner ?? "" },
            }).ToArray();
            var summaryDigest = ReleaseAuthority.Sha256Text(NightlyDocuments.CanonicalJson(new OrderedDictionary
            {
                { "profile", "rc" }, { "policyHash", pinned.PolicyHash ?? "" }, { "suites", suites }, { "exclusions", exclusions },
            }));
            var publicationAuthority = impact == null ? ReleaseAuthority.Publication(paths.Root, authority.Pinned, summaryDigest, noWrite: true) : null;
            if (publicationAuthority != null && !publicationAuthority.Ok) return Refuse(publicationAuthority.Reason, 3, "REFUSED: " + publicationAuthority.Reason + ".");

            var publicationJournal = Path.Combine(releaseRoot, "publications.json");
            // A candidate without a cut time is cut now (the wall clock); a long-lived candidate's tag is dated by the
            // publisher's clock.
            var cutUtc = ReleaseGateCredit.Utc(candidate != null && candidate.TryGetValue("cutUtc", out var cut) ? cut : null) ?? host.UtcNow;
            if (ReleaseGateTags.LongLivedCandidateId(candidateId)) cutUtc = attemptUtc;
            var remoteTags = inventory.Tags.ToArray();
            // The major comes from version.json at the tested SHA, read through git; a missing or malformed file refuses
            // (version-file-missing, version-file-malformed) before anything is reserved.
            var major = ReleaseGateTags.MajorAt(checkout, sha);
            // Both paths need the proposed tag to render the complete notes before reservation.
            var reservation = journals.Proposal(publicationJournal, candidateId, sha, cutUtc, remoteTags, major);
            var tag = reservation.Tag;
            result.Tag = tag;
            result.Resumed = reservation.Reused;

            var assets = impact == null ? null : ReleaseGatePublication.ProjectImpact(paths, authority, green, tag, false);
            if (assets != null) publicationAuthority = assets.Publication;
            var capabilities = green != null && green.TryGetValue("capabilities", out var listed) && PsValue.IsTrue(listed) ? PsValue.AsArray(listed) : Array.Empty<object>();
            var manifest = assets?.Manifest ?? ReleaseGatePublication.NewManifest(new OrderedDictionary(StringComparer.OrdinalIgnoreCase)
            {
                { "repository", repository }, { "tag", tag }, { "candidateRef", ReleaseGateHost.Text(candidate, "ref") }, { "candidateId", candidateId },
                { "sha", sha }, { "nativeRunId", ReleaseGateHost.Text(green, "runId") }, { "windmillJobId", ReleaseGateHost.Text(green, "windmillJobId") },
                { "scheduleSlot", ReleaseGateHost.Text(candidate, "scheduleSlot") }, { "startedAt", ReleaseGateHost.Text(green, "startedAt") },
                { "completedAt", ReleaseGateHost.Text(green, "completedAt") }, { "policyHash", pinned.PolicyHash ?? "" }, { "profile", "rc" },
                { "scriptHashes", pinned.ScriptHashes }, { "buildHash", AuthorityValue.Str(AuthorityValue.Get(ledger, "buildHash")) },
                { "bundleHash", AuthorityValue.Str(AuthorityValue.Get(ledger, "bundleHash")) }, { "suites", suites }, { "exclusions", exclusions },
                { "summaryDigest", summaryDigest }, { "capabilities", capabilities }, { "publicationAuthorityDigest", publicationAuthority.Digest },
            });
            var allow = ReleaseGatePublication.ManifestAllowlistCheck(manifest);
            if (!allow.Ok) return Refuse("manifest-allowlist", 3, "REFUSED: manifest carries non-allowlisted fields (" + string.Join(",", allow.Extra) + ").");
            var manifestDigest = ReleaseGatePublication.ManifestDigest(manifest);
            result.ManifestDigest = manifestDigest;

            var publishJournal = paths.PublishJournalPath;
            // ProjectImpact already compared every required field, including manifestDigest.
            if (impact == null && File.Exists(publishJournal))
            {
                var prior = ReleaseGateHost.ReadDocument(publishJournal);
                foreach (var (field, value) in new[] { ("tag", tag), ("sha", sha), ("manifestDigest", manifestDigest), ("publicationAuthorityDigest", publicationAuthority.Digest) })
                {
                    var have = ReleaseGateHost.Text(prior, field);
                    if (!Blank(have) && !Same(have, value))
                        return Refuse("journal-mismatch:" + field, 3, "REFUSED: " + field + " changed since the journal (" + have + " -> " + value + ").");
                }
            }

            ReleaseGatePublication.ImpactRelease recipient = null;
            if (impact != null && ReleaseGateJournal.HasStep(publishJournal, "draft-created"))
            {
                if (!reservation.Reused) throw new NightlyRefusal("impact-reservation-missing");
                recipient = ReleaseGatePublication.ReadImpactRelease(remote, checkout, tag, paths);
            }
            // A different candidate checkout need not have the last published tag locally.
            // Compare its journalled SHA, but name the published tag in the reader's range.
            var previous = ReleaseGateJournal.PreviousPublished(reservation.Journal, candidateId);
            var previousTag = ReleaseGateJournal.Str(previous?["tag"]);
            var previousSha = ReleaseGateJournal.Str(previous?["sha"]);
            if (previous != null && (Blank(previousTag) || !ReleaseGateCredit.FullSha(previousSha)))
                throw new NightlyRefusal("release-notes-previous-invalid");
            var log = remote.Git(checkout, "log", "--no-merges", "--format=%h %s", previous == null ? sha : previousSha + ".." + sha);
            if (log.ExitCode != 0) throw new NightlyRefusal("release-notes-log-failed");
            var unrun = UnrunClassWarning.FromRelease(releaseRoot, pinned.Exclusions, new DateTimeOffset(DateTime.SpecifyKind(attemptUtc, DateTimeKind.Utc)));
            var notes = RenderNotes(manifest, previousTag, log.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), unrun);
            if (options.WhatIf)
            {
                Line(host, "WhatIf: would publish " + tag + " at " + sha);
                Line(host, $"notes characters={notes.Characters} listed={notes.Listed} omitted={notes.Omitted}");
                if (!Blank(unrun))
                    foreach (var raw in unrun.Split('\n'))
                    {
                        var text = raw.TrimEnd('\r');
                        if (text.Length > 0) Line(host, text);
                    }
                result.ExitCode = 0;
                return result;
            }

            // Full preserves its reservation if a remote tag appears after inventory.
            if (impact == null) journals.Reserve(publicationJournal, candidateId, sha, reservation);
            var selected = remote.Tag(checkout, tag);
            if (selected.Status != Absent && (selected.Status != Found || !string.Equals(selected.Sha, sha, StringComparison.Ordinal)))
                return Refuse("tag-conflict", 3, null);
            var parsedTag = ReleaseGateTags.Tag(tag);
            if (parsedTag.Prerelease)
            {
                var final = remote.Tag(checkout, ReleaseGateTags.FinalTag(parsedTag));
                if (final.Status != Absent && (final.Status != Found || !string.Equals(final.Sha, sha, StringComparison.Ordinal)))
                    return Refuse("final-tag-conflict", 3, null);
            }

            var intent = new OrderedDictionary
            {
                { "candidateId", candidateId }, { "tag", tag }, { "sha", sha }, { "manifestDigest", manifestDigest }, { "repository", repository },
                { "publicationAuthorityDigest", publicationAuthority.Digest },
            };
            if (impact != null)
            {
                intent["runId"] = impact.RunId;
                intent["summaryDigest"] = manifest["summaryDigest"];
                if (!File.Exists(paths.GreenPath)) ReleaseGateJournal.WriteAtomic(paths.GreenPath, ReleaseGateJournal.Text(impact.Green()));
                // Freeze the allocation before committing anything derived from its date or sequence.
                if (!reservation.Reused)
                {
                    journals.Reserve(publicationJournal, candidateId, sha, reservation);
                    var saved = journals.Proposal(publicationJournal, candidateId, sha, cutUtc, remoteTags, major);
                    if (!saved.Reused || saved.Tag != tag) throw new NightlyRefusal("impact-reservation-mismatch");
                }
            }
            if (publicationAuthority.PendingInputs != null)
                ReleaseAuthority.WritePublication(publicationAuthority.Path, publicationAuthority.Digest, publicationAuthority.PendingInputs);
            journals.WriteStep(publishJournal, "intent", intent);
            PlainJson.WriteAtomic(paths.ManifestPath, manifest);
            var notesPath = Path.Combine(paths.Root, "release-notes.md");
            ReleaseGateJournal.WriteAtomic(notesPath, notes.Body);
            var summaryAssetPath = Path.Combine(paths.Root, "verification-summary.json");
            PlainJson.WriteAtomic(summaryAssetPath, assets?.Summary ?? new OrderedDictionary
            {
                { "schemaVersion", 1 }, { "tag", tag }, { "sha", sha }, { "profile", "rc" }, { "policyHash", pinned.PolicyHash ?? "" },
                { "suites", manifest["suites"] }, { "exclusions", manifest["exclusions"] },
            });

            // 2/3. The local annotated tag, then a create-only push of that tag alone.
            if (!ReleaseGateJournal.HasStep(publishJournal, "tag-local"))
            {
                var made = remote.Git(checkout, "tag", "-a", tag, sha, "-m", "Antiphon " + tag);
                if (made.ExitCode != 0)
                {
                    var shown = remote.Git(checkout, "rev-list", "-n", "1", tag);
                    if (shown.ExitCode != 0 || !Same((shown.Output ?? "").Trim(), sha))
                        return Refuse("tag-local-failed", 1, "REFUSED: local tag creation failed and no matching tag exists.");
                }
                journals.WriteStep(publishJournal, "tag-local", null);
            }
            if (!ReleaseGateJournal.HasStep(publishJournal, "tag-pushed"))
            {
                var push = remote.PushExactTag(checkout, tag);
                if (push.ExitCode != 0)
                {
                    // Re-read remote state after an ambiguous response before any further write.
                    var peek = remote.Tag(checkout, tag);
                    if (peek.Status != Found || !Same(peek.Sha, sha))
                        return Refuse("tag-push-failed", 1, "REFUSED: tag push failed and the remote tag does not hold the tested sha.");
                }
                journals.WriteStep(publishJournal, "tag-pushed", null);
            }

            // 4. The peeled remote target agrees with the tested sha.
            var verify = remote.Tag(checkout, tag);
            if (verify.Status != Found || !Same(verify.Sha, sha))
                return Refuse("tag-peel-mismatch", 3, "REFUSED: remote tag peels to " + verify.Sha + ", expected " + sha + ".");

            // 5. The draft release.
            if (!ReleaseGateJournal.HasStep(publishJournal, "draft-created"))
            {
                var create = Bag(("tag", tag), ("notesFile", notesPath));
                if (parsedTag.Ok && parsedTag.Prerelease) create["prerelease"] = true;
                var created = remote.GitHub("release-create", create, checkout);
                if (impact != null)
                    recipient = ReleaseGatePublication.ReadImpactRelease(remote, checkout, tag, paths, creating: true);
                else if (created.ExitCode != 0 && remote.GitHub("release-view", Bag(("tag", tag)), checkout).ExitCode != 0)
                    return Refuse("draft-create-failed", 1, "REFUSED: draft creation failed and no release exists for the tag.");
                journals.WriteStep(publishJournal, "draft-created", recipient == null ? null : Bag(("releaseId", recipient.Id)));
            }

            // 6/7. The assets, each journalled and read back by digest.
            foreach (var asset in new[] { paths.ManifestPath, summaryAssetPath })
            {
                var name = Path.GetFileName(asset);
                var step = "asset:" + name;
                if (ReleaseGateJournal.HasStep(publishJournal, step)) continue;
                if (recipient == null || !recipient.Assets.Contains(name))
                {
                    var upload = Bag(("tag", tag), ("asset", asset));
                    if (impact != null) upload["createOnly"] = true;
                    if (remote.GitHub("release-upload", upload, checkout).ExitCode != 0)
                        return Refuse("asset-upload-failed:" + name, 1, "REFUSED: asset upload failed (" + name + "); release stays a draft.");
                    if (impact != null)
                        recipient = ReleaseGatePublication.ReadImpactRelease(remote, checkout, tag, paths, justUploaded: name);
                }
                journals.WriteStep(publishJournal, step, new OrderedDictionary { { step + ":digest", ReleaseAuthority.FileSha256(asset) } });
            }

            // 8. Publish the draft, then persist the final identity.
            var releaseId = "";
            var releaseUrl = "";
            var stillDraft = false;
            if (impact != null)
            {
                if (recipient.Draft)
                {
                    var publish = remote.GitHub("release-publish", Bag(("tag", tag)), checkout);
                    recipient = ReleaseGatePublication.ReadImpactRelease(remote, checkout, tag, paths);
                    if (recipient.Draft && publish.ExitCode != 0)
                        return Refuse("publish-failed", 1, "REFUSED: publish failed; the draft remains pending, not released.");
                }
                releaseId = recipient.Id;
                releaseUrl = recipient.Url;
                stillDraft = recipient.Draft;
            }
            else
            {
                if (remote.GitHub("release-publish", Bag(("tag", tag)), checkout).ExitCode != 0)
                {
                    var view = remote.GitHub("release-view", Bag(("tag", tag)), checkout);
                    var isDraft = true;
                    if (view.ExitCode == 0 && view.Body != null) isDraft = PsValue.IsTrue(PsValue.Prop(view.Body, "isDraft"));
                    if (isDraft) return Refuse("publish-failed", 1, "REFUSED: publish failed; the draft remains pending, not released.");
                }
                var readback = remote.GitHub("release-view", Bag(("tag", tag)), checkout);
                if (readback.ExitCode == 0 && readback.Body != null)
                {
                    releaseId = PsValue.Str(PsValue.Prop(readback.Body, "id"));
                    releaseUrl = PsValue.Str(PsValue.Prop(readback.Body, "url"));
                    stillDraft = PsValue.IsTrue(PsValue.Prop(readback.Body, "isDraft"));
                }
            }
            if (stillDraft) return Refuse("still-draft", 1, "REFUSED: readback still reports a draft.");
            journals.WriteStep(publishJournal, "published", new OrderedDictionary
            {
                { "releaseId", releaseId }, { "releaseUrl", releaseUrl }, { "publishedAt", host.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
            });
            journals.MarkPublished(publicationJournal, candidateId, releaseId, releaseUrl);

            result.Published = true;
            result.ReleaseId = releaseId;
            result.ReleaseUrl = releaseUrl;
            result.ExitCode = 0;
            Line(host, "published " + tag + " for " + sha);
            return result;
        }

        /// <summary>
        /// Get-ReleaseGateNotesBody: the release notes name the commits since the prior published tag, test counts, profile
        /// and exclusions, evidence identities and the previous release; the first release says there is no earlier
        /// release. Raw logs, credentials, hostnames and transcripts never appear here.
        /// </summary>
        public static string NotesBody(IDictionary manifest, string previousTag, IEnumerable<string> commits, string unrunWarning = null) =>
            RenderNotes(manifest, previousTag, (commits ?? Array.Empty<string>()).Where(c => !Blank(c)).ToArray(), unrunWarning).Body;

        // GitHub limits the release body to 125,000 characters. Count Unicode code points,
        // including line endings, and keep 5,000 characters in reserve.
        private const int NotesLimit = 120_000;

        private static (string Body, int Characters, int Listed, int Omitted) RenderNotes(
            IDictionary manifest, string previousTag, string[] rows, string unrunWarning = null)
        {
            string M(string name) => PsValue.Str(manifest?[name]);
            var sb = new StringBuilder();
            sb.AppendLine("Release " + M("tag"));
            sb.AppendLine("");
            sb.AppendLine("Tested SHA: " + M("sha"));
            sb.AppendLine("Candidate: " + M("candidateId") + " (" + M("candidateRef") + ")");
            sb.AppendLine("Profile: " + M("profile") + "   policy hash: " + M("policyHash"));
            sb.AppendLine("Native run: " + M("nativeRunId"));
            if (M("coverageScope") == "Impact")
                sb.AppendLine("Impact executed groups " + M("executedGroups") + ", carried groups " + M("carriedGroups"));
            sb.AppendLine("");
            sb.AppendLine(Blank(previousTag) ? "Previous release: none - there is no earlier release." : "Previous release: " + previousTag);
            sb.AppendLine("");
            sb.AppendLine("Suites");
            foreach (var row in PsValue.AsArray(manifest?["suites"]))
            {
                if (row == null) continue;
                string R(string name) => PsValue.Str(PsValue.Prop(row, name));
                if (M("coverageScope") == "Impact")
                {
                    sb.AppendLine("- " + R("id") + " executed groups " + R("executedGroups") + ", carried groups " + R("carriedGroups")
                        + (R("id") is "client" or "scripts" ? ", process passed" : ", passed " + R("passed") + ", tolerated skips " + R("toleratedSkips")));
                    continue;
                }
                sb.AppendLine("- " + R("id") + ": discovered " + R("discovered") + ", required " + R("required") + ", executed " + R("executed") + ", passed "
                    + R("passed") + ", failed " + R("failed") + ", skipped " + R("skipped") + ", excluded " + R("excluded"));
            }
            sb.AppendLine("");
            sb.AppendLine("Exclusions");
            var anyExclusion = false;
            foreach (var row in PsValue.AsArray(manifest?["exclusions"]))
            {
                if (row == null) continue;
                anyExclusion = true;
                sb.AppendLine("- " + PsValue.Str(PsValue.Prop(row, "class")) + ": " + PsValue.Str(PsValue.Prop(row, "reason")) + " (owner " + PsValue.Str(PsValue.Prop(row, "owner")) + ")");
            }
            if (!anyExclusion) sb.AppendLine("- none");
            sb.AppendLine("");
            // Advisory only. The whole warning stays when it fits before Commits and the longest commit footer.
            // When it does not, the first line stays if that line fits. Publication still proceeds.
            var range = Blank(previousTag) ? M("sha") : previousTag + ".." + M("sha");
            if (!Blank(unrunWarning))
            {
                var warning = unrunWarning.EndsWith("\n", StringComparison.Ordinal) ? unrunWarning : unrunWarning + Environment.NewLine;
                var reserveCount = rows.Length;
                var footerReserve = reserveCount == 0
                    ? "- none recorded" + Environment.NewLine
                    : "- and " + reserveCount + " more commit" + (reserveCount == 1 ? "" : "s") + " (" + range + ")" + Environment.NewLine;
                var reserved = ("Commits" + Environment.NewLine + footerReserve).EnumerateRunes().Count();
                var used = sb.ToString().EnumerateRunes().Count();
                if (used + warning.EnumerateRunes().Count() + reserved < NotesLimit)
                    sb.Append(warning);
                else
                {
                    var lineEnd = warning.IndexOf('\n');
                    var line = lineEnd < 0 ? warning : warning.Substring(0, lineEnd + 1);
                    if (used + line.EnumerateRunes().Count() + reserved < NotesLimit)
                        sb.Append(line);
                }
            }
            sb.AppendLine("Commits");
            if (rows.Length == 0) sb.AppendLine("- none recorded");
            var remaining = NotesLimit - sb.ToString().EnumerateRunes().Count();
            if (remaining < 0) throw new NightlyRefusal("release-notes-too-long");

            // Git supplies newest first. Keep whole lines and only make room for a
            // range footer if the complete list would overflow.
            int RowSize(string row) => "- ".Length + row.EnumerateRunes().Count() + Environment.NewLine.Length;
            var listed = 0;
            foreach (var row in rows)
            {
                var size = RowSize(row);
                if (size > remaining) break;
                remaining -= size;
                listed++;
            }
            var footer = "";
            while (listed < rows.Length)
            {
                var omitted = rows.Length - listed;
                footer = $"- and {omitted} more commit{(omitted == 1 ? "" : "s")} ({range})" + Environment.NewLine;
                var size = footer.EnumerateRunes().Count();
                if (size <= remaining)
                {
                    remaining -= size;
                    break;
                }
                if (listed == 0) throw new NightlyRefusal("release-notes-too-long");
                remaining += RowSize(rows[--listed]);
            }
            for (var i = 0; i < listed; i++) sb.Append("- ").AppendLine(rows[i]);
            sb.Append(footer);
            return (sb.ToString(), NotesLimit - remaining, listed, rows.Length - listed);
        }
    }
}
