// CARD-2753. Read-only projection before launch. No result, receipt or publication is created.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace Antiphon.Nightly;

public static class QualificationReplay
{
    public const string Command = "qualification-replay-impact";
    public const string Usage = Command + " (--selection <uncapped.json> --baseline-sha <sha> | --plan <restart-selection.json> --ref <rc-line> --release-root <dir>) [--repo <dir>] [--expected-source-sha <sha>]";

    public static int Run(string[] args, TextWriter output)
    {
        var flags = NightlyArgs.Parse(args, ["--selection", "--plan", "--baseline-sha", "--ref", "--release-root", "--repo", "--expected-source-sha"], []);
        if (flags.Has("--plan") == flags.Has("--selection")) throw new NightlyUsageException(Usage);
        var repo = Path.GetFullPath(flags.Value("--repo", Directory.GetCurrentDirectory()));
        var sha = flags.Value("--expected-source-sha") ?? NightlyNativeGit.Run(repo, ["rev-parse", "HEAD"]).Output.Trim();
        return Check(output, repo, sha, flags.Required(flags.Has("--plan") ? "--plan" : "--selection"),
            flags.Value("--baseline-sha"), flags.Value("--ref"), flags.Value("--release-root"));
    }

    internal static int Check(TextWriter output, string repo, string sha, string path, string baseline, string line, string release,
        string seed = null, string digest = null, ReleaseGateSeams seams = null)
    {
        var reasons = new List<string>();
        try
        {
            var selector = new RcImpactSelectionFile(path);
            var doc = JsonNode.Parse(selector.Read());
            if (doc is not JsonObject || doc["mode"]?.ToString() is not ("release-uncapped" or "restart")
                || doc["ok"]?.GetValue<bool>() != true || doc["classes"] is not JsonArray)
                throw new NightlyRefusal(RcImpactSelection.SelectionInvalid);
            var supplied = RcImpactSelection.FromDocument(doc.AsObject());
            var restart = doc["mode"].ToString() == "restart";
            if (restart != (supplied.Restart != null)) throw new NightlyRefusal(RcImpactSelection.SelectionInvalid);
            var old = restart ? doc["oldSha"]?.ToString() : baseline;
            NightlyGit git = seams?.Git ?? NightlyNativeGit.Run;
            if (!ReleaseGateCredit.FullSha(old) || !ReleaseGateCredit.FullSha(sha) || old == sha ||
                git(repo, ["merge-base", "--is-ancestor", old, sha]).ExitCode != 0) throw new NightlyRefusal("impact-ancestry");
            var inputs = seams?.SelectorInputs?.Invoke(sha) ?? RcImpactCredit.PinnedInputs(repo, sha, true);
            var policy = ReleaseAuthority.PolicyFromBytes((seams?.PolicyBlob?.Invoke(sha) ?? ReleaseAuthority.ReadPinnedBlob(repo, sha)).Bytes);
            var range = RcImpactCredit.ReplayRange(doc, repo, old, sha, inputs, seams?.Git, reasons);
            if (!range.DeclaredOwners) reasons.Add("impact-index-missing-test-projects");
            if (restart)
            {
                if (doc["newSha"]?.ToString() != sha) reasons.Add("impact-seed-identity");
                RcImpactCredit.ReplayRestart(repo, release, line, path, seed, digest, range, supplied, old, sha,
                    doc["sourceRunId"]?.ToString(), seams, reasons);
            }
            foreach (var project in RcImpactSelectedClass.WithoutSuite(policy.Object, range).Select(e => e.Project).Distinct())
            {
                try { RcImpactSelectedClass.OutsideReason(policy.Object, project); }
                catch (NightlyRefusal e) { reasons.Add(e.Message + ": " + project); }
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { reasons.Add(e.Message); }
        output.WriteLine(reasons.Count == 0 ? "ACCEPTED" : "REFUSED");
        foreach (var reason in reasons) output.WriteLine(reason);
        return reasons.Count == 0 ? 0 : 1;
    }
}
