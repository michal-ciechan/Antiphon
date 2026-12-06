using System;
using System.Globalization;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Antiphon.Tests.Scripts")]

namespace Antiphon.Nightly
{
    internal enum RestartEvidenceStatus
    {
        Absent, Complete, Passed, Failed, Running, Torn, Unreadable, Ambiguous, Contradictory,
    }

    internal readonly record struct RestartObservation(
        RestartEvidenceStatus Status, string RunId = null, string Reason = null,
        DateTimeOffset? StartedAt = null, DateTimeOffset? EndedAt = null)
    {
        public static DateTimeOffset? Time(string value) =>
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
                ? time.ToUniversalTime() : null;

        public static RestartObservation FromSeed(object seed, object row, bool failedMethod)
        {
            if (row == null) return default;
            var runId = PsValue.Str(PsValue.Prop(seed, "sourceRunId"));
            var verdict = PsValue.Str(PsValue.Prop(row, "restartVerdict"));
            if (failedMethod || verdict == "failed")
                return new RestartObservation(RestartEvidenceStatus.Failed, runId,
                    EndedAt: Time(PsValue.Str(PsValue.Prop(row, "restartFailureAtUtc")))
                        ?? Time(PsValue.Str(PsValue.Prop(seed, "createdAtUtc"))));
            if (verdict.Length != 0)
                return new RestartObservation(RestartEvidenceStatus.Contradictory, runId, verdict);
            var unfinished = PsValue.Str(PsValue.Prop(row, "unfinishedReason"));
            if (unfinished.Contains("unreadable", StringComparison.Ordinal)
                || unfinished.Contains("changed", StringComparison.Ordinal)
                || unfinished.Contains("identity", StringComparison.Ordinal))
                return new RestartObservation(RestartEvidenceStatus.Unreadable, runId, unfinished);
            return new RestartObservation(PsValue.IsTrue(PsValue.Prop(row, "completed")) ? RestartEvidenceStatus.Passed
                : PsValue.IsTrue(PsValue.Prop(row, "started")) ? RestartEvidenceStatus.Torn : RestartEvidenceStatus.Absent, runId,
                EndedAt: Time(PsValue.Str(PsValue.Prop(row, "lastRunAtUtc"))));
        }
    }

    internal enum RestartDecisionKind { Unrun, Passed, Failed, Refused }

    internal readonly record struct RestartDecision(RestartDecisionKind Kind, string Reason = null, DateTimeOffset? FailedAt = null);

    internal readonly record struct ChunkEvidence(string RunId, RestartObservation Trx, RestartObservation PrimaryTiming,
        RestartObservation SiblingTiming, RestartObservation Summary, RestartObservation Seed, bool MembershipAgrees = true)
    {
        public static ChunkEvidence Gather(string runId, object seed, object seedRow, bool failedMethod,
            ChunkEvidence directory = default, RestartObservation summary = default, bool membershipAgrees = true) =>
            directory with
            {
                RunId = runId, Seed = RestartObservation.FromSeed(seed, seedRow, failedMethod),
                Summary = summary, MembershipAgrees = membershipAgrees,
            };

        // Evidence in precedence order                       Decision
        // Two different complete run identities             refuse the plan
        // A terminal failure with no proven later success   failed (including a failure beside unreadable input)
        // Unreadable, ambiguous or contradictory evidence  unrun, with reason (blocks carry)
        // Bound complete green TRX or completed seed         eligible for pass credit
        // Only absent, torn or older running evidence        unrun (eligible for existing carry)
        // Impact and carry are applied after this table. A green TRX alone cannot supersede a process failure:
        // a closed summary must confirm pass, and matching terminal timing must bracket the later green TRX.
        public RestartDecision Reduce()
        {
            ReadOnlySpan<RestartObservation> observations = [Trx, PrimaryTiming, SiblingTiming, Summary, Seed];
            var bound = RunId;
            foreach (var observation in observations)
            {
                if (string.IsNullOrEmpty(observation.RunId)) continue;
                if (!string.IsNullOrEmpty(bound) && !string.Equals(bound, observation.RunId, StringComparison.Ordinal))
                    return new RestartDecision(RestartDecisionKind.Refused, "seed-run-mismatch");
                bound = observation.RunId;
            }

            var successfulStart = Summary.Status == RestartEvidenceStatus.Passed && Trx.Status == RestartEvidenceStatus.Passed
                ? Later(ConfirmedStart(PrimaryTiming), ConfirmedStart(SiblingTiming)) : null;
            var failed = false;
            var unknownFailureTime = false;
            DateTimeOffset? failedAt = null;
            foreach (var observation in observations)
            {
                if (observation.Status != RestartEvidenceStatus.Failed || successfulStart > observation.EndedAt) continue;
                failed = true;
                unknownFailureTime |= !observation.EndedAt.HasValue;
                failedAt = Later(failedAt, observation.EndedAt);
            }
            if (failed) return new RestartDecision(RestartDecisionKind.Failed, FailedAt: unknownFailureTime ? null : failedAt);

            foreach (var observation in observations)
                if (observation.Status is RestartEvidenceStatus.Unreadable or RestartEvidenceStatus.Ambiguous or RestartEvidenceStatus.Contradictory)
                    return new RestartDecision(RestartDecisionKind.Unrun, observation.Reason ?? "terminal-evidence-unreadable");
            if (!MembershipAgrees) return new RestartDecision(RestartDecisionKind.Unrun, "terminal-plan-membership");
            if (IsNewerRunning(PrimaryTiming) || IsNewerRunning(SiblingTiming))
                return new RestartDecision(RestartDecisionKind.Unrun, "terminal-timing-running");
            if (Trx.Status == RestartEvidenceStatus.Passed || Seed.Status == RestartEvidenceStatus.Passed)
                return new RestartDecision(RestartDecisionKind.Passed);
            return new RestartDecision(RestartDecisionKind.Unrun);
        }

        private DateTimeOffset? ConfirmedStart(RestartObservation timing) =>
            timing.Status == RestartEvidenceStatus.Passed
            && timing.StartedAt <= Trx.StartedAt && Trx.StartedAt <= Trx.EndedAt
            && Trx.EndedAt <= timing.EndedAt && timing.EndedAt <= Summary.EndedAt
            && timing.StartedAt < timing.EndedAt ? timing.StartedAt : null;

        private bool IsNewerRunning(RestartObservation timing) =>
            timing.Status == RestartEvidenceStatus.Running && timing.StartedAt > (Trx.EndedAt ?? Seed.EndedAt);

        private static DateTimeOffset? Later(DateTimeOffset? a, DateTimeOffset? b) => a == null || b > a ? b : a;
    }
}
