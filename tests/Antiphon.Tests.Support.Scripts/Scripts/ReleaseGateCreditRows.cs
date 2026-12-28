using System.Collections;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;

namespace Antiphon.Tests.Scripts;

/// <summary>The rows of Test-C599_CreditVerdicts and Test-C599_ReportLane. ReleaseGateRunTests and ReleaseGateActivationTests check them.</summary>
internal static class ReleaseGateCreditRows
{
    private const string CandidateRef = "release/rc-20260923T083000Z";
    private const string CandidateId = "rc-20260923T083000Z";

    // New-C599State: a run state as the run core writes it (a PowerShell-read map: names ignore case), green by default.
    private static Hashtable State(string profile = "nightly", string trigger = "scheduled", string reference = "master", int exitCode = 0, string sha = "",
        string expectedSha = "", string candidate = "", string runId = "run-1", string policyHash = "hash-1") => new(StringComparer.OrdinalIgnoreCase)
    {
        ["runId"] = runId, ["policyHash"] = policyHash, ["profile"] = profile, ["trigger"] = trigger, ["ref"] = reference, ["coverageComplete"] = true,
        ["testsPassed"] = true, ["reportDelivered"] = true, ["exitCode"] = exitCode, ["sha"] = sha, ["expectedSha"] = expectedSha, ["candidateId"] = candidate,
    };

    // The production credit verdict over the state's plain values (ReleaseGateCredit.Verdict, the run core's decision): the
    // credit kind ("" for none) and the reasons. Unit 15 removed its PowerShell-shaped twin (CreditVerdict) and the
    // complete-green predicate over it (NightlyRunParts.CompleteGreenPredicate), whose last caller was the deleted driver.
    private static (string Kind, string Reasons) Verdict(Hashtable state)
    {
        var verdict = ReleaseGateCredit.Verdict(Plain(state));
        return (verdict.CreditKind ?? "", string.Join(";", verdict.Reasons ?? []));
    }

    // Test-NightlyCompleteGreenPredicate's question asked of that decision: does the state earn the named credit kind (master
    // when none is named)? A missing state earns nothing.
    private static bool Earns(Hashtable? state, string kind)
    {
        var verdict = ReleaseGateCredit.Verdict(state == null ? null! : Plain(state));
        return verdict.Ok && verdict.CreditKind == (string.IsNullOrWhiteSpace(kind) ? "master-scheduled" : kind.Trim().ToLowerInvariant());
    }

    private static Dictionary<string, object> Plain(Hashtable state) =>
        state.Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => e.Value!, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Test-C599_CreditVerdicts' rows (also ReleaseGateActivationTests.C599_MasterDueBoundary): one invalid field at a time
    /// against a valid control, per credit kind, on the production credit verdict and complete-green predicate.
    /// </summary>
    internal static NightlyCaseRows CreditVerdictRows()
    {
        var rows = new NightlyCaseRows();
        var shaB = new string('b', 40);
        var shaC = new string('c', 40);
        var master = State();
        var v = Verdict(master);
        rows.Check(v.Kind == "master-scheduled", "C599 CreditVerdicts control master green earns master credit", v.Reasons);
        rows.Check(Earns(master, ""), "C599 CreditVerdicts predicate default asks the master question");
        rows.Check(!Earns(master, "rc-release"), "C599 CreditVerdicts master green never earns release credit");

        var rc = State("rc", "rc", CandidateRef, sha: shaB, expectedSha: shaB, candidate: CandidateId);
        var vr = Verdict(rc);
        rows.Check(vr.Kind == "rc-release", "C599 CreditVerdicts control rc green earns release credit", vr.Reasons);
        rows.Check(!Earns(rc, "master-scheduled"), "C599 CreditVerdicts rc green never earns master credit");

        foreach (var field in new[] { "coverageComplete", "testsPassed", "reportDelivered" })
        {
            var bad = State();
            bad[field] = false;
            rows.Check(Verdict(bad).Kind == "", "C599 CreditVerdicts " + field + " false earns nothing");
            var text = State();
            text[field] = "true";
            var sv = Verdict(text);
            rows.Check(sv.Kind == "", "C599 CreditVerdicts " + field + " as the STRING \"true\" earns nothing", sv.Reasons);
            rows.Check(sv.Reasons.Contains("not-true-boolean:" + field, StringComparison.Ordinal), "C599 CreditVerdicts " + field + " string is named as not-true-boolean", sv.Reasons);
        }

        rows.Check(Verdict(State(exitCode: 1)).Kind == "", "C599 CreditVerdicts non-zero exit earns nothing");
        var noExit = State();
        noExit["exitCode"] = null;
        rows.Check(Verdict(noExit).Kind == "", "C599 CreditVerdicts missing exitCode earns nothing");
        rows.Check(Verdict(State(runId: "")).Kind == "", "C599 CreditVerdicts missing runId earns nothing");
        rows.Check(Verdict(State(policyHash: "")).Kind == "", "C599 CreditVerdicts missing policyHash earns nothing");

        var mismatch = Verdict(State("rc", "rc", CandidateRef, sha: shaB, expectedSha: shaC, candidate: CandidateId));
        rows.Check(mismatch.Kind == "" && mismatch.Reasons.Contains("rc-sha-mismatch", StringComparison.Ordinal), "C599 CreditVerdicts rc sha mismatch earns nothing", mismatch.Reasons);
        rows.Check(Verdict(State("rc", "rc", CandidateRef, sha: "bbbbbbb", expectedSha: "bbbbbbb", candidate: CandidateId)).Kind == "", "C599 CreditVerdicts rc short sha earns nothing");
        rows.Check(Verdict(State("rc", "rc", CandidateRef, sha: shaB, expectedSha: shaB, candidate: "")).Kind == "", "C599 CreditVerdicts rc without a candidate id earns nothing");
        rows.Check(Verdict(State("rc", "rc", CandidateRef, sha: shaB, expectedSha: "", candidate: CandidateId)).Kind == "",
            "C599 CreditVerdicts rc without a pinned expectedSha earns nothing");

        rows.Check(!Earns(master, "invented-kind"), "C599 CreditVerdicts an invented credit kind earns nothing");
        rows.Check(!Earns(null, "master-scheduled"), "C599 CreditVerdicts a null state earns nothing");
        return rows;
    }

    /// <summary>
    /// Test-C599_ReportLane's rows (also ReleaseGateActivationTests.C599_CompletionHandoffs), R-4: an RC incident identity can
    /// never be the master nightly incident. CARD-1340: private roots; the production Windows defaults stay in the producers.
    /// </summary>
    internal static NightlyCaseRows ReportLaneRows()
    {
        var rows = new NightlyCaseRows();
        using var fx = NightlyFixture.Create("c599-report-lane");
        var state = fx.PathOf("state");
        var release = fx.PathOf("releases");
        // The credit store (ReleaseGateCredit.CreditStore, StatePaths' plain twin that NightlyRun writes green through).
        var rcGreen = ReleaseGateCredit.CreditStore("rc-release", state, release, CandidateId).GreenPath;
        var masterGreen = ReleaseGateCredit.CreditStore("master-scheduled", state, "", "").GreenPath;
        rows.Check(rcGreen != masterGreen, "C599 ReportLane the two lanes write different green files", rcGreen + " vs " + masterGreen);
        rows.Check(masterGreen == Path.Combine(state, "last-complete-green.json"), "C599 ReportLane master green path is unchanged", masterGreen);
        rows.Check(rcGreen == Path.Combine(release, "candidates", CandidateId, "complete-green.json"), "C599 ReportLane rc green lands under its candidate root", rcGreen);
        var missing = "";
        try { ReleaseGateCredit.CreditStore("rc-release", "x", "", ""); }
        catch (Exception e) { missing = e.Message; }
        rows.Check(missing.Contains("candidate id", StringComparison.OrdinalIgnoreCase), "C599 ReportLane rc credit without a candidate id throws", missing);
        var rcKind = Verdict(State("rc", "rc", CandidateRef, sha: new string('b', 40), expectedSha: new string('b', 40), candidate: CandidateId)).Kind;
        rows.Check(rcKind != Verdict(State()).Kind, "C599 ReportLane the two lanes never share a credit kind", rcKind);
        return rows;
    }
}
