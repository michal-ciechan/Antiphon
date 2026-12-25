// The release gate's publication pieces (moved from release-gate.ps1). D-8: the SHA-bound release manifest carries
// only allowlisted keys, so raw logs, credentials, hostnames and transcripts never reach the public asset. D-8/D-15:
// publication preconditions are hard refusals; the required suites and the verdict come only from the pinned authority
// and its execution ledger (ReleaseAuthority.Check), never from a report or summary. Unit 14 of
// docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md: the gate and the allowlist check answer typed records
// (their PSObject forms had no caller left once publish-release.ps1 and promote-release.ps1 became C#), so the
// publish-release and promote-release commands run them without PowerShell. ASCII only.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Antiphon.Nightly
{
    /// <summary>Test-ReleaseGatePublicationGate's answer: Ok, or the refusal reasons (each kept at its first occurrence).</summary>
    public sealed class ReleaseGatePublicationGate
    {
        /// <summary>Every precondition holds.</summary>
        public bool Ok { get; init; }

        /// <summary>The refusal reasons, in order, without repeats.</summary>
        public IReadOnlyList<string> Reasons { get; init; } = Array.Empty<string>();
    }

    /// <summary>Test-ReleaseGateManifestAllowlist's answer: Ok, or the manifest keys outside the allowlist.</summary>
    public sealed class ReleaseGateAllowlistCheck
    {
        /// <summary>Every key is allowlisted.</summary>
        public bool Ok { get; init; }

        /// <summary>The keys outside the allowlist, in manifest order.</summary>
        public IReadOnlyList<string> Extra { get; init; } = Array.Empty<string>();
    }

    public static class ReleaseGatePublication
    {
        public const int ManifestSchema = 1;
        public const string DefaultCoordinationRoot = @"C:\Antiphon\verification";

        public static readonly string[] ManifestAllowlist =
        {
            "schemaVersion", "repository", "tag", "candidateRef", "candidateId", "sha",
            "nativeRunId", "windmillJobId", "scheduleSlot", "startedAt", "completedAt",
            "policyHash", "profile", "scriptHashes", "buildHash", "bundleHash",
            "suites", "exclusions", "summaryDigest", "capabilities", "publicationAuthorityDigest",
        };

        private static readonly string[] ImpactFields =
        {
            "schemaVersion", "repository", "tag", "candidateRef", "candidateId", "sha", "nativeRunId", "startedAt", "completedAt",
            "policyHash", "profile", "coverageScope", "executedGroups", "carriedGroups", "suites", "summaryDigest", "publicationAuthorityDigest"
        };

        private static string[] Allowed(object scope) => scope is "Impact" ? ImpactFields : ManifestAllowlist;

        /// <summary>
        /// New-ReleaseGateManifest (D-8): schemaVersion, then every allowlisted key in order (null when not given). A field
        /// outside the allowlist is refused.
        /// </summary>
        public static OrderedDictionary NewManifest(IDictionary fields)
        {
            var manifest = new OrderedDictionary(StringComparer.OrdinalIgnoreCase) { { "schemaVersion", ManifestSchema } };
            var allowed = Allowed(fields?["coverageScope"]);
            foreach (var key in allowed)
            {
                if (key == "schemaVersion") continue;
                manifest[key] = fields != null && fields.Contains(key) ? fields[key] : null;
            }
            if (fields != null)
                foreach (var key in fields.Keys)
                    if (!allowed.Contains(PsValue.Str(key), StringComparer.OrdinalIgnoreCase)) throw new NightlyRefusal("manifest field " + PsValue.Str(key) + " is not allowlisted");
            return manifest;
        }

        /// <summary>Test-ReleaseGateManifestAllowlist: Ok, or the manifest's keys (a dictionary's or a record's) outside the allowlist.</summary>
        public static ReleaseGateAllowlistCheck ManifestAllowlistCheck(object manifest)
        {
            var extra = new List<string>();
            var fields = PsValue.NoteMap(manifest);
            var allowed = Allowed(fields[(object)"coverageScope"]);
            foreach (var key in fields.Keys)
                if (!allowed.Contains(PsValue.Str(key), StringComparer.OrdinalIgnoreCase)) extra.Add(PsValue.Str(key));
            return new ReleaseGateAllowlistCheck { Ok = extra.Count == 0, Extra = extra.ToArray() };
        }

        /// <summary>Get-ReleaseGateManifestDigest: SHA-256 of the manifest's canonical JSON.</summary>
        internal static RcImpactCredit OpenImpact(ReleaseGateCandidatePaths paths, string release, string candidate, string requested,
            string checkout, string repository, ReleaseGateRemote remote, ReleaseGateHost host, DateTime now, string scripts,
            ref IReadOnlyDictionary<string, object> green)
        {
            bool late = !string.IsNullOrWhiteSpace(requested);
            var stored = File.Exists(paths.GreenPath);
            if (!stored && !late) throw new NightlyRefusal("missing-evidence");
            if (stored && ReleaseGateHost.Text(green, "coverageScope") != "Impact")
            {
                if (late || green == null || green.ContainsKey("impactDigest") || ReleaseGateHost.Text(green, "selectionMode") == "Impact")
                    throw new NightlyRefusal("impact-mixed-scope");
                return null;
            }
            if (File.Exists(Path.Combine(ReleaseAuthority.Dir(paths.Root), "authority.json")) ||
                File.Exists(Path.Combine(ReleaseAuthority.Dir(paths.Root), "ledger.json"))) throw new NightlyRefusal("impact-mixed-scope");
            var id = stored ? ReleaseGateHost.Text(green, "runId") : requested;
            if (late && requested != id) throw new NightlyRefusal("impact-run-conflict");
            var proof = RcImpactCredit.Admit(release, candidate, id, checkout, repository, remote, host.Seams,
                string.IsNullOrEmpty(scripts) ? NightlyTests.ProductRoot() : Path.GetDirectoryName(Path.GetFullPath(scripts)), now, late);
            var expected = proof.Green();
            if (stored)
            {
                if (ReleaseGateHost.Text(green, "impactDigest") != proof.Digest) throw new NightlyRefusal("impact-green-digest");
                if (!JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllBytes(paths.GreenPath)), expected)) throw new NightlyRefusal("impact-green-identity");
            }
            else
            {
                using var document = JsonDocument.Parse(expected.ToJsonString());
                green = document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => AuthorityValue.FromJson(p.Value.Clone()), StringComparer.OrdinalIgnoreCase);
            }
            return proof;
        }

        internal sealed record ImpactAssets(OrderedDictionary Manifest, OrderedDictionary Summary, PublicationAuthority Publication, OrderedDictionary Inputs);

        // Compute the same public shape for a first attempt, draft recovery, and a promotion recheck.
        internal static ImpactAssets ProjectImpact(ReleaseGateCandidatePaths paths, AuthorityCheck authority,
            IReadOnlyDictionary<string, object> green, string tag, bool promotion)
        {
            var proof = authority.Impact;
            var pin = authority.Pinned.Authority;
            var summary = new OrderedDictionary
            {
                ["schemaVersion"] = 1, ["tag"] = tag, ["sha"] = proof.Sha, ["profile"] = "rc", ["policyHash"] = pin.PolicyHash,
                ["coverageScope"] = "Impact", ["executedGroups"] = proof.Executed, ["carriedGroups"] = proof.Carried, ["suites"] = authority.Suites
            };
            var summaryDigest = ManifestDigest(summary);
            var inputs = new OrderedDictionary
            {
                ["schemaVersion"] = 1, ["candidateId"] = proof.CandidateId, ["sha"] = proof.Sha, ["runId"] = proof.RunId,
                ["repository"] = pin.Repository, ["policyBlobId"] = pin.PolicyBlobId, ["policyHash"] = pin.PolicyHash,
                ["coverageScope"] = "Impact", ["impactDigest"] = proof.Digest, ["summaryDigest"] = summaryDigest
            };
            var pub = ReleaseAuthority.BindPublication(ReleaseAuthority.Dir(paths.Root), inputs, true, true);
            if (!pub.Ok) throw new NightlyRefusal(pub.Reason);
            var fields = new OrderedDictionary(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry pair in summary) fields.Add(pair.Key, pair.Value);
            fields["repository"] = pin.Repository;
            fields["candidateId"] = proof.CandidateId;
            fields["candidateRef"] = pin.CandidateRef;
            fields["nativeRunId"] = proof.RunId;
            fields["startedAt"] = ReleaseGateHost.Text(green, "startedAt");
            fields["completedAt"] = ReleaseGateHost.Text(green, "completedAt");
            fields["summaryDigest"] = summaryDigest;
            fields["publicationAuthorityDigest"] = pub.Digest;
            var manifest = NewManifest(fields);
            var journal = paths.PublishJournalPath;
            if (promotion && !ReleaseGateJournal.HasStep(journal, "published")) throw new NightlyRefusal("impact-publish-missing");
            if (File.Exists(journal))
            {
                if (!File.Exists(pub.Path)) throw new NightlyRefusal("impact-authority-missing");
                var prior = ReleaseGateHost.ReadDocument(journal);
                foreach (var (key, value) in new[] { ("candidateId", proof.CandidateId), ("repository", pin.Repository), ("sha", proof.Sha), ("tag", tag),
                    ("runId", proof.RunId), ("summaryDigest", summaryDigest), ("manifestDigest", ManifestDigest(manifest)), ("publicationAuthorityDigest", pub.Digest) })
                    if (ReleaseGateHost.Text(prior, key) != value) throw new NightlyRefusal("journal-mismatch:" + key);
                foreach (var (path, expected) in new[] { (paths.ManifestPath, manifest), (Path.Combine(paths.Root, "verification-summary.json"), summary) })
                {
                    var step = "asset:" + Path.GetFileName(path);
                    var uploaded = ReleaseGateJournal.HasStep(journal, step);
                    if (promotion && !uploaded || uploaded && ReleaseAuthority.FileDigest(path) != ReleaseGateHost.Text(prior, step + ":digest")
                        || File.Exists(path) && PlainJson.Canonical(PlainJson.Read(path)) != PlainJson.Canonical(expected))
                        throw new NightlyRefusal("impact-asset-changed:" + Path.GetFileName(path));
                }
            }
            return new ImpactAssets(manifest, summary, pub, inputs);
        }

        internal sealed record ImpactRelease(string Id, string Url, bool Draft, HashSet<string> Assets);

        // Use the recipient's release ID and SHA-256s. A draft can be missing a pending upload,
        // but a recorded upload, or either asset on a published release, must still be present.
        internal static ImpactRelease ReadImpactRelease(ReleaseGateRemote remote, string checkout, string tag,
            ReleaseGateCandidatePaths paths, bool creating = false, string justUploaded = "")
        {
            var view = remote.GitHub("release-view", new Hashtable { ["tag"] = tag, ["assets"] = true }, checkout);
            var body = view.Body;
            var id = PsValue.Prop(body, "id") as string;
            var url = PsValue.Prop(body, "url") as string;
            var journal = paths.PublishJournalPath;
            var prior = ReleaseGateHost.ReadDocument(journal);
            var published = ReleaseGateJournal.HasStep(journal, "published");
            if (view.ExitCode != 0 || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(url)
                || PsValue.Prop(body, "tagName") as string != tag || PsValue.Prop(body, "isDraft") is not bool draft
                || creating && !draft || !creating && ReleaseGateHost.Text(prior, "releaseId") != id
                || published && (draft || ReleaseGateHost.Text(prior, "releaseUrl") != url)
                || PsValue.Prop(body, "assets") is not object[] assets)
                throw new NightlyRefusal("impact-remote-release");

            var found = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in new[] { "release-manifest.json", "verification-summary.json" })
            {
                var step = "asset:" + name;
                var stored = assets.Where(a => PsValue.Prop(a, "name") as string == name).ToArray();
                var recorded = ReleaseGateJournal.HasStep(journal, step);
                if (stored.Length == 0 && draft && !recorded && name != justUploaded) continue;
                var digest = recorded ? ReleaseGateHost.Text(prior, step + ":digest")
                    : ReleaseAuthority.FileDigest(Path.Combine(paths.Root, name));
                if (stored.Length != 1 || digest.Length != 64 || PsValue.Prop(stored[0], "digest") as string != "sha256:" + digest)
                    throw new NightlyRefusal("impact-remote-asset:" + name);
                found.Add(name);
            }
            return new ImpactRelease(id, url, draft, found);
        }

        public static string ManifestDigest(object manifest) => TestPhaseRecords.Sha256Text(NightlyDocuments.CanonicalJson(manifest));

        /// <summary>Get-ReleaseGateMasterStateFiles (V-2): the four files an RC lane must leave byte-identical.</summary>
        public static string[] MasterStateFiles(string stateRoot) => new[]
        {
            ReleaseGateCredit.Join(stateRoot, "last-run.json"), ReleaseGateCredit.Join(stateRoot, "last-complete-green.json"),
            ReleaseGateCredit.Join(stateRoot, "last-monitor.json"), ReleaseGateCredit.Join(stateRoot, "interim-qualification-receipt.json"),
        };

        /// <summary>Get-ReleaseGateNativeLockPath (D-4): native-run.lock under the coordination root (default C:\Antiphon\verification).</summary>
        public static string NativeLockPath(string coordinationRoot) =>
            ReleaseGateCredit.Join(string.IsNullOrWhiteSpace(coordinationRoot) ? DefaultCoordinationRoot : coordinationRoot, "native-run.lock");

        // Sort-Object -Unique over strings: current-culture order ignoring case, one of each case-insensitive group.
        private static string SortedUnique(IEnumerable<string> values)
        {
            var compare = CultureInfo.CurrentCulture.CompareInfo;
            var list = values.ToList();
            list.Sort((a, b) => compare.Compare(a, b, CompareOptions.IgnoreCase));
            var unique = new List<string>();
            foreach (var value in list)
                if (unique.Count == 0 || compare.Compare(unique[unique.Count - 1], value, CompareOptions.IgnoreCase) != 0) unique.Add(value);
            return string.Join(",", unique);
        }

        /// <summary>
        /// Test-ReleaseGatePublicationGate (D-8/D-15). Refuses unless the green earns rc-release credit (ReleaseGateCredit.Verdict)
        /// for the candidate journal's SHA and id and the remote candidate still points there; a no-report, diagnostic or
        /// seam-driven run; no authority, or the authority's own refusals; and, when given, a policy hash or required suite
        /// set other than the pinned authority's. green and candidate are the documents as plain values (a null document is
        /// absent); a marker is true as PowerShell's [bool] reads it (any non-empty string is true). Reasons keep their first
        /// occurrence.
        /// </summary>
        public static ReleaseGatePublicationGate Gate(IReadOnlyDictionary<string, object> green, IReadOnlyDictionary<string, object> candidate,
            string remoteSha, AuthorityCheck authority, string expectedPolicyHash, IReadOnlyList<string> requiredSuites)
        {
            string Field(IReadOnlyDictionary<string, object> document, string name) =>
                document != null && document.TryGetValue(name, out var value) ? PsValue.Str(value) : "";
            bool Marker(string name) => green != null && green.TryGetValue(name, out var value) && PsValue.IsTrue(value);
            var reasons = new List<string>();
            var verdict = ReleaseGateCredit.Verdict(green, authority?.Impact);
            if (!string.Equals(verdict.CreditKind, "rc-release", StringComparison.OrdinalIgnoreCase)) reasons.Add("not-rc-complete-green");
            if (candidate == null) reasons.Add("missing-candidate-journal");
            else
            {
                var sha = Field(green, "sha");
                if (!string.Equals(Field(candidate, "sha"), sha, StringComparison.OrdinalIgnoreCase)) reasons.Add("candidate-sha-mismatch");
                if (!string.Equals(Field(candidate, "candidateId"), Field(green, "candidateId"), StringComparison.OrdinalIgnoreCase)) reasons.Add("candidate-id-mismatch");
                if (!string.IsNullOrWhiteSpace(remoteSha) && !string.Equals(remoteSha, sha, StringComparison.OrdinalIgnoreCase)) reasons.Add("remote-candidate-moved");
                if (string.IsNullOrWhiteSpace(remoteSha)) reasons.Add("remote-candidate-unresolved");
            }
            if (Marker("noReport")) reasons.Add("no-report-run");
            if (Marker("diagnostic")) reasons.Add("diagnostic-run");
            if (Marker("seamed")) reasons.Add("seam-driven-run");
            if (authority == null) reasons.Add("missing-authority");
            else
            {
                reasons.AddRange(authority.Reasons ?? new[] { "" });
                var pinned = authority.Pinned?.Authority;
                var pinnedHash = pinned?.PolicyHash ?? "";
                var pinnedSuites = (pinned?.RequiredSuites ?? new string[0]).Select(s => s ?? "").ToList();
                if (!string.IsNullOrWhiteSpace(expectedPolicyHash) && !string.Equals(pinnedHash, expectedPolicyHash, StringComparison.OrdinalIgnoreCase))
                    reasons.Add("policy-hash-mismatch");
                var wanted = (requiredSuites ?? new string[0]).Select(s => s ?? "").ToList();
                if (wanted.Count > 0 && SortedUnique(wanted) != SortedUnique(pinnedSuites)) reasons.Add("required-suites-mismatch");
            }
            var unique = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in reasons) if (seen.Add(r)) unique.Add(r);
            return new ReleaseGatePublicationGate { Ok = reasons.Count == 0, Reasons = unique.ToArray() };
        }
    }
}
