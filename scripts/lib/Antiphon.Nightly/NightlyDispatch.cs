// W2-nightly S13: the dispatch (plan 2026-11-21-w2-nightly-port-slices.md, slice S13), moved from nightly-dispatch.ps1:
// New-NightlyDispatchSchedule (Schedule, over the compiled DispatchSchedule.Build), Write-NightlyDispatchSchedule
// (WriteSchedule), the coordinator (Coordinate, once Invoke-NightlyDispatchCoordinator) and the prepared schedule (RunPrepared,
// once Invoke-NightlyPreparedSchedule). Get-NightlyPreviousRunKind and Resolve-NightlyPreviousRunOrder are
// DispatchSchedule.PreviousRunKind and DispatchSchedule.PreviousRunOrder, called directly.
//
// Diagnostic scheduling only: canonical chunks remain the planner's own objects. With no nonempty history (and no previous
// run) the coordinator keeps the lazy per-suite sequence: prepare a suite, run its chunks, complete it, then the next. With
// one it prepares every suite first (the barrier), then runs one global schedule. Suites are prepared, run and completed
// through NightlyDispatchSteps (NightlySuiteRunner's in a run); the schedule and its file are this class's. A failure is
// thrown after the run state it reached. Plain C#: no PowerShell types; records are read through PsValue. ASCII only.
#nullable disable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Collections.Specialized;
using System.IO;
using System.Text;

namespace Antiphon.Nightly
{
    /// <summary>
    /// How the dispatch prepares, runs and completes suites: NightlySuiteRunner.Steps() in a run; a test or a fixture may
    /// give its own (a prepared suite is any record with an id and chunks).
    /// </summary>
    public sealed class NightlyDispatchSteps
    {
        /// <summary>(suite id, the dispatch needs discovery) -> the prepared suite, or null when the suite does not run.</summary>
        public Func<string, bool, object> Prepare { get; set; }

        /// <summary>(prepared suite, chunk): runs one chunk; a failure is thrown.</summary>
        public Action<object, object> RunChunk { get; set; }

        /// <summary>(prepared suite): after its last chunk.</summary>
        public Action<object> Complete { get; set; }
    }

    public static class NightlyDispatch
    {
        internal const string InvariantPrefixWriteFailed = "repository-invariant-prefix-write-failed";

        /// <summary>
        /// New-NightlyDispatchSchedule: the canonical rows of the prepared suites, the prior failures first (or the previous
        /// run's order), as DispatchSchedule.Build makes them; its refusal is thrown.
        /// </summary>
        public static object Schedule(object[] preparedSuites, object[] priorityMembers, string historyDigest, object[] unresolved, bool preparationComplete,
            string runId, string attempt, object previousRun, string candidateSha, DateTime nowUtc, string historyFallbackReason)
        {
            var build = DispatchSchedule.Build(preparedSuites ?? new object[0], priorityMembers ?? new object[0], historyDigest ?? "", unresolved ?? new object[0],
                preparationComplete, runId ?? "", attempt ?? "", previousRun, candidateSha ?? "", nowUtc, historyFallbackReason ?? "");
            if (!string.IsNullOrEmpty(build.Error)) throw new NightlyRefusal(build.Error);
            return build.Schedule;
        }

        /// <summary>New-NightlyDispatchSchedule -PreparedSuites alone: the canonical order, complete, no history.</summary>
        public static object Schedule(object[] preparedSuites) =>
            Schedule(preparedSuites, null, "", null, true, "", "", null, "", DateTime.UtcNow, "");

        /// <summary>
        /// Write-NightlyDispatchSchedule: dispatch-schedule.json in the directory, the schedule's header and each entry's
        /// suite, chunk, canonicalOrdinal, dispatchOrdinal and priorFailure (ConvertTo-Json's indented layout, no byte-order
        /// mark, written beside and moved into place). A failure is thrown.
        /// </summary>
        public static void WriteSchedule(object schedule, string directory) =>
            WriteSchedule(schedule, directory, requireDurableWrite: false);

        private static void WriteSchedule(object schedule, string directory, bool requireDurableWrite)
        {
            var document = new OrderedDictionary(StringComparer.OrdinalIgnoreCase);
            foreach (var field in new[] { "format", "runId", "attempt", "historyDigest", "canonicalPlanDigest", "preparationComplete", "unresolved" })
                document[field] = PsValue.Prop(schedule, field);
            foreach (var field in new[] { "historyFallbackReason", "orderingReason", "lanes", "invariantPrefix", "impact" })
                if (PsOps.HasName(schedule, field)) document[field] = PsValue.Prop(schedule, field);
            var entries = new List<object>();
            foreach (var entry in Each(PsValue.Prop(schedule, "entries")))
            {
                var row = new OrderedDictionary(StringComparer.OrdinalIgnoreCase);
                foreach (var field in new[] { "suite", "chunk", "canonicalOrdinal", "dispatchOrdinal", "priorFailure" }) row[field] = PsValue.Prop(entry, field);
                if (NightlyTestsPlan.IsInvariantChunk(PsValue.Prop(entry, "ChunkRef"))) row["phase"] = "repository-invariant";
                entries.Add(row);
            }
            document["entries"] = entries.ToArray();
            var path = Path.Combine(directory ?? "", "dispatch-schedule.json");
            var text = JsonText(document);
            WriteAtomic(path, text, requireDurableWrite);
            if (requireDurableWrite && File.ReadAllText(path, Encoding.UTF8) != text)
                throw new InvalidDataException("Completed dispatch schedule differs on read-back.");
        }

        /// <summary>
        /// Invoke-NightlyDispatchCoordinator over the selected suites. Priority members, unresolved rows, a nonempty
        /// history or a previous run make it a barrier (prepare all, then one schedule); otherwise each suite is prepared,
        /// run and completed in turn. Diagnostic schedule write failures warn and leave a marker. Ordinary dispatch
        /// stops when invariant prefix completion cannot be published. Preparation stops once the prerequisites fail.
        /// </summary>
        public static void Coordinate(NightlyRunState state, NightlyDispatchSteps steps, object[] suites, object[] priorityMembers, object[] unresolved,
            string historyDigest, object history, object previousRun, string fallbackReason)
        {
            if (state == null) throw new ArgumentNullException(nameof(state));
            if (steps == null) throw new ArgumentNullException(nameof(steps));
            priorityMembers = priorityMembers ?? new object[0];
            unresolved = unresolved ?? new object[0];
            var prepared = new List<object>();
            var barrier = priorityMembers.Length > 0 || unresolved.Length > 0;
            // @($history.members).Count: a missing list counts one, as @($null) does.
            if (PsValue.IsTrue(history) && (PsValue.AsArray(PsValue.Prop(history, "members")).Length > 0 || PsValue.AsArray(PsValue.Prop(history, "unresolved")).Length > 0)) barrier = true;
            if (PsValue.IsTrue(previousRun)) barrier = true;
            var needsDiscovery = barrier || state.RequiresInvariantPrefix;
            var selectedSuites = suites ?? Array.Empty<object>();
            var finishedPrefix = new HashSet<(string Suite, string Chunk)>();
            foreach (var suiteValue in selectedSuites)
            {
                var suiteId = PsValue.Str(suiteValue);
                object suite;
                try
                {
                    if (!state.NpmOk || state.LintBlocksPipeline || !state.DotnetOk)
                    {
                        if (state.RequiresInvariantPrefix) throw new NightlyRefusal("dispatch-preparation-blocked:" + suiteId);
                        break;
                    }
                    suite = steps.Prepare(suiteId, needsDiscovery);
                    if (suite == null && needsDiscovery)
                        throw new NightlyRefusal("dispatch-preparation-incomplete:" + suiteId);
                }
                catch (Exception ex)
                {
                    if (needsDiscovery) PartialSchedule(state, prepared, priorityMembers, unresolved, historyDigest);
                    if (state.RequiresInvariantPrefix)
                        RecordIncompletePrefix(state, (suiteId, "discovery-pending"), ex.Message, finishedPrefix, selectedSuites);
                    throw;
                }
                if (suite == null) continue;
                prepared.Add(suite);
                if (barrier) continue;
                if (state.RequiresInvariantPrefix)
                {
                    var prefix = Each(PsValue.Prop(suite, "chunks")).Where(NightlyTestsPlan.IsInvariantChunk).ToArray();
                    if (prefix.Length == 0) continue;
                    state.DispatchSchedule = Schedule(prepared.ToArray(), null, "", null, false, state.InvocationId, state.Attempt,
                        null, state.Sha, state.UtcNow, fallbackReason);
                    WriteBestEffort(state, state.DispatchSchedule);
                    foreach (var chunk in prefix)
                        RunInvariantChunk(state, steps, suite, chunk, finishedPrefix, selectedSuites);
                    continue;
                }
                try
                {
                    state.DispatchSchedule = Schedule(prepared.ToArray(), null, "", null, false, state.InvocationId, state.Attempt, null, "", DateTime.UtcNow, fallbackReason);
                    WriteBestEffort(state, state.DispatchSchedule);
                }
                catch (Exception ex) { WriteFailed(state, ex); }
                foreach (var chunk in PsValue.AsArray(PsValue.Prop(suite, "chunks"))) steps.RunChunk(suite, chunk);
                steps.Complete(suite);
            }
            if (!barrier && !state.RequiresInvariantPrefix)
            {
                try
                {
                    state.DispatchSchedule = Schedule(prepared.ToArray(), null, "", null, true, state.InvocationId, state.Attempt, null, "", DateTime.UtcNow, fallbackReason);
                    WriteBestEffort(state, state.DispatchSchedule);
                }
                catch (Exception ex) { WriteFailed(state, ex); }
                return;
            }
            if (PsValue.IsTrue(history))
            {
                var resolved = PriorFailureHistory.Resolve(history, prepared.ToArray(), "Full", null, null);
                foreach (var warning in PsValue.AsArray(PsValue.Prop(resolved, "warnings"))) state.Warn(PsValue.Str(warning));
                priorityMembers = Each(PsValue.Prop(resolved, "members"));
                unresolved = Each(PsValue.Prop(resolved, "unresolved"));
            }
            var schedule = Schedule(prepared.ToArray(), priorityMembers, historyDigest, unresolved, true, state.InvocationId, state.Attempt, previousRun, state.Sha,
                state.UtcNow, fallbackReason);
            state.DispatchSchedule = schedule;
            WriteBestEffort(state, schedule);
            RunPrepared(state, steps, schedule, finishedPrefix, selectedSuites);
        }

        /// <summary>
        /// Coordinate for a PowerShell caller: the failure is returned (null when there was none) for the caller to throw as
        /// its own, so the run records the message the dot-sourced coordinator's error carried (a failure already wrapped
        /// by PowerShell keeps its one wrapper; nothing is added at this boundary).
        /// </summary>
        public static Exception CoordinateOrFailure(NightlyRunState state, NightlyDispatchSteps steps, object[] suites, object[] priorityMembers, object[] unresolved,
            string historyDigest, object history, object previousRun, string fallbackReason)
        {
            try
            {
                Coordinate(state, steps, suites, priorityMembers, unresolved, historyDigest, history, previousRun, fallbackReason);
                return null;
            }
            catch (Exception ex) { return ex; }
        }

        /// <summary>
        /// Invoke-NightlyPreparedSchedule: a complete schedule whose entries are exactly the prepared suites' chunks, each
        /// once and bound to its own suite and chunk, runs in its order; a suite completes after its last entry. The
        /// caller keeps the run verdict and custody.
        /// </summary>
        public static void RunPrepared(NightlyRunState state, NightlyDispatchSteps steps, object schedule) =>
            RunPrepared(state, steps, schedule, new HashSet<(string Suite, string Chunk)>(), Array.Empty<object>());

        private static void RunPrepared(NightlyRunState state, NightlyDispatchSteps steps, object schedule,
            HashSet<(string Suite, string Chunk)> finishedPrefix, object[] selectedSuites)
        {
            if (steps == null) throw new ArgumentNullException(nameof(steps));
            if (!PsValue.IsTrue(PsValue.Prop(schedule, "preparationComplete"))) throw new NightlyRefusal("dispatch-preparation-incomplete");
            var expected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var suite in Each(PsValue.Prop(schedule, "PreparedSuites")))
                foreach (var chunk in Each(PsValue.Prop(suite, "chunks")))
                    expected.Add(PsValue.Str(PsValue.Prop(suite, "id")) + "\0" + PsValue.Str(PsValue.Prop(chunk, "id")));
            var entries = Each(PsValue.Prop(schedule, "entries"));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var prefixRemaining = entries.Count(entry => NightlyTestsPlan.IsInvariantChunk(PsValue.Prop(entry, "ChunkRef")));
            foreach (var entry in entries)
            {
                var suiteId = PsValue.Prop(entry, "suite");
                var chunkId = PsValue.Prop(entry, "chunk");
                if (!seen.Add(PsValue.Str(suiteId) + "\0" + PsValue.Str(chunkId))
                    || PsOps.Ne(PsValue.Prop(PsValue.Prop(entry, "ChunkRef"), "id"), chunkId, false)
                    || PsOps.Ne(PsValue.Prop(PsValue.Prop(entry, "SuiteState"), "id"), suiteId, false))
                    throw new NightlyRefusal("dispatch-not-permutation");
            }
            if (!seen.SetEquals(expected)) throw new NightlyRefusal("dispatch-not-permutation");
            // @{}: suite keys compare as PowerShell's hashtable compares them.
            var remaining = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                var key = PsValue.Str(PsValue.Prop(entry, "suite"));
                remaining[key] = remaining.TryGetValue(key, out var count) ? count + 1 : 1;
            }
            foreach (var entry in entries)
            {
                var suite = PsValue.Prop(entry, "SuiteState");
                var chunk = PsValue.Prop(entry, "ChunkRef");
                if (NightlyTestsPlan.IsInvariantChunk(chunk))
                {
                    if (!finishedPrefix.Contains(Identity(suite, chunk)))
                        RunInvariantChunk(state, steps, suite, chunk, finishedPrefix, selectedSuites);
                    if (--prefixRemaining == 0)
                    {
                        PsValue.AddMemberForce(schedule, "invariantPrefix", PsValue.Record(("complete", true),
                            ("executedGroups", finishedPrefix.Count)));
                        try { WriteSchedule(schedule, state.LogRoot, requireDurableWrite: true); }
                        catch (Exception ex)
                        {
                            state.Warn(InvariantPrefixWriteFailed + ": " + ex.Message);
                            RecordIncompletePrefix(state, Identity(suite, chunk), ex.Message, finishedPrefix, selectedSuites);
                            throw new NightlyRefusal(InvariantPrefixWriteFailed);
                        }
                    }
                }
                else steps.RunChunk(suite, chunk);
                var key = PsValue.Str(PsValue.Prop(entry, "suite"));
                remaining[key]--;
                if (remaining[key] == 0) steps.Complete(suite);
            }
        }

        private static (string Suite, string Chunk) Identity(object suite, object chunk) =>
            (PsValue.Str(PsValue.Prop(suite, "id")), PsValue.Str(PsValue.Prop(chunk, "id")));

        /// <summary>
        /// Task 4996c6f8, the Impact executor (-SelectionMode Impact). Every selected suite is prepared with discovery (one that
        /// does not run is skipped); a history resolves its prior failures against the whole suites. Each suite is then narrowed to its prior-failure chunks and the chunks of the selected classes
        /// (RcImpactSelection.SelectChunks: a Whole plan keeps every chunk); a suite left with none does not run. One schedule
        /// over the narrowed suites (prior failures first, then canonical order; dispatch-schedule.json, with an impact
        /// record) runs through RunPrepared. A narrowed suite is marked complete without the whole-suite union check (its
        /// subset is the expected coverage); a suite that runs every chunk completes as in a Full run. The run stays
        /// qualification-only: its state is marked coverageScope Impact, no gate credit (RcImpactSelection.Mark).
        /// </summary>
        public static void RunImpact(NightlyRunState state, NightlyDispatchSteps steps, object[] suites, RcImpactPlan plan, object[] priorityMembers,
            object[] unresolved, string historyDigest, object history, string fallbackReason)
        {
            if (state == null) throw new ArgumentNullException(nameof(state));
            if (steps == null) throw new ArgumentNullException(nameof(steps));
            if (plan == null) throw new NightlyRefusal(RcImpactSelection.SelectionRequired);
            if (!state.NpmOk || state.LintBlocksPipeline || !state.DotnetOk) throw new NightlyRefusal("impact-preparation-blocked");
            var selectedSuites = suites ?? Array.Empty<object>();
            // A suite that does not run (its Prepare added its own row) is skipped, as the lazy Full dispatch skips it.
            var prepared = selectedSuites.Select(PsValue.Str).Select(id => steps.Prepare(id, true)).Where(suite => suite != null).ToArray();
            if (plan.DeclaredOwners)
            {
                var missing = new List<string>();
                foreach (var suite in prepared)
                {
                    var project = RcImpactSelection.ProjectDirectory(SuiteProject(suite));
                    var discovered = Each(PsValue.Prop(suite, "nodes")).Select(n => RcImpactSelection.SimpleName(PsValue.Str(PsValue.Prop(n, "ClassName"))));
                    foreach (var name in RcImpactSelectedClass.Required(plan, project).Except(discovered))
                        missing.Add(project + "/" + name);
                }
                if (missing.Count != 0) throw new NightlyRefusal(RcImpactSelectedClass.Undiscovered + ": " + string.Join(", ", missing));
            }
            var schedule = ImpactSchedule(prepared, plan, priorityMembers, unresolved, historyDigest, history, fallbackReason,
                state.InvocationId, state.Attempt, state.Sha, state.UtcNow, state.Warn, out var origin);
            state.DispatchSchedule = schedule;
            WriteBestEffort(state, schedule);
            (object Suite, bool Whole) Origin(object view) => origin.TryGetValue(view, out var known) ? known : throw new NightlyRefusal("impact-suite-unbound");
            RunPrepared(state, new NightlyDispatchSteps
            {
                Prepare = steps.Prepare,
                RunChunk = (view, chunk) => steps.RunChunk(Origin(view).Suite, chunk),
                Complete = view =>
                {
                    var (suite, whole) = Origin(view);
                    if (whole) steps.Complete(suite);
                    else if (PsValue.BaseObject(suite) is NightlyPreparedSuite subset) subset.Completed = true;
                },
            }, schedule, new HashSet<(string Suite, string Chunk)>(), selectedSuites);
        }

        // Admission replays the exact failed-first mapping and narrowing without running a chunk.
        internal static object ImpactSchedule(object[] prepared, RcImpactPlan plan, object[] priorityMembers, object[] unresolved,
            string historyDigest, object history, string fallbackReason, string runId, string attempt, string sha, DateTime now,
            Action<string> warn, out Dictionary<object, (object Suite, bool Whole)> origin)
        {
            priorityMembers = priorityMembers ?? new object[0];
            unresolved = unresolved ?? new object[0];
            if (PsValue.IsTrue(history))
            {
                var resolved = PriorFailureHistory.Resolve(history, prepared, "Full", null, null);
                foreach (var warning in PsValue.AsArray(PsValue.Prop(resolved, "warnings"))) warn(PsValue.Str(warning));
                priorityMembers = Each(PsValue.Prop(resolved, "members"));
                unresolved = Each(PsValue.Prop(resolved, "unresolved"));
            }
            var narrowed = new List<object>();
            origin = new Dictionary<object, (object Suite, bool Whole)>(ReferenceEqualityComparer.Instance);
            foreach (var suite in prepared)
            {
                var id = PsValue.Str(PsValue.Prop(suite, "id"));
                var prior = new HashSet<string>(priorityMembers.Where(m => string.Equals(PsValue.Str(PsValue.Prop(m, "suite")), id, StringComparison.OrdinalIgnoreCase))
                    .SelectMany(m => Each(PsValue.Prop(m, "chunks")).Select(PsValue.Str)), StringComparer.Ordinal);
                var all = Each(PsValue.Prop(suite, "chunks"));
                if (plan.Restart != null)
                {
                    // A harness timeout or command failure has no failed test method to map.
                    var failures = plan.Restart.Run.Where(row => row.Suite == id && row.Failed).ToArray();
                    var ids = failures.Select(row => row.Chunk).ToHashSet(StringComparer.Ordinal);
                    var classes = failures.SelectMany(row => row.Classes).Select(RcImpactSelection.SimpleName).ToHashSet(StringComparer.Ordinal);
                    var failed = all.Where(chunk => ids.Contains(PsValue.Str(PsValue.Prop(chunk, "id")))
                        || Each(PsValue.Prop(chunk, "classes")).Any(cls => classes.Contains(RcImpactSelection.SimpleName(PsValue.Str(cls)))))
                        .Select(chunk => PsValue.Str(PsValue.Prop(chunk, "id"))).Where(prior.Add).ToArray();
                    if (failed.Length > 0) priorityMembers = priorityMembers.Append(PsValue.Record(("suite", id), ("chunks", failed))).ToArray();
                }
                var chosen = RcImpactSelection.SelectChunks(plan, SuiteProject(suite), all, prior, id, suite);
                if (chosen.Length == 0) continue;
                var view = PsValue.Record(("id", id), ("chunks", chosen));
                narrowed.Add(view);
                origin[view] = (suite, chosen.Length == all.Length);
            }
            if (narrowed.Count == 0) warn("impact-selection-empty: no chunk of the selected suites holds a selected class or a prior failure");
            var schedule = Schedule(narrowed.ToArray(), priorityMembers, historyDigest, unresolved, true, runId, attempt, null, sha,
                now, fallbackReason);
            PsValue.AddMemberForce(schedule, "impact", PsValue.Record(("whole", plan.Whole), ("incompleteReasons", plan.IncompleteReasons),
                ("classes", plan.Classes.Length), ("suites", narrowed.Select(v => PsValue.Prop(v, "id")).ToArray())));
            return schedule;
        }

        // The suite's test project: a prepared suite's policy row, else the record's own project.
        private static string SuiteProject(object suite) => PsValue.BaseObject(suite) is NightlyPreparedSuite prepared
            ? PsValue.Str(PsValue.Prop(prepared.State.Suite, "project")) : PsValue.Str(PsValue.Prop(suite, "project"));

        internal static RcIncrementalExecution RunIncremental(NightlyRunState state, NightlySuiteRunner runner,
            string[] selectedSuites, NightlyRunOptions binding)
        {
            if (!state.NpmOk || state.LintBlocksPipeline || !state.DotnetOk)
                throw new NightlyRefusal("incremental-preparation-blocked");
            var suites = selectedSuites.Select(id => runner.Prepare(id, true)
                ?? throw new NightlyRefusal("incremental-preparation-incomplete:" + id)).ToArray();
            var plan = suites.SelectMany(suite => suite.Chunks.Select(chunk =>
                (Suite: suite, Chunk: chunk, Planned: IncrementalChunk(state, suite, chunk)))).ToArray();
            var byId = plan.ToDictionary(entry => entry.Planned.Id, StringComparer.Ordinal);
            state.DispatchSchedule = Schedule(suites, null, "", null, true, state.InvocationId, state.Attempt,
                null, state.Sha, state.UtcNow, "");
            WriteBestEffort(state, state.DispatchSchedule);

            var execution = RcIncrementalCut.Execute(binding, plan.Select(entry => entry.Planned).ToArray(),
                state.LogRoot, planned =>
                {
                    var entry = byId[planned.Id];
                    var before = state.SuiteResults.Count;
                    var seal = runner.RunChunkWithSeal(entry.Suite, entry.Chunk);
                    if (state.SuiteResults.Count != before + 1 || !(state.SuiteResults[before] is IDictionary row))
                        throw new NightlyRefusal("incremental-launch-no-row:" + planned.Id);
                    var receipt = CopyRow(row);
                    receipt["chunk"] = planned.Id;
                    if (seal != null)
                    {
                        receipt["launchId"] = seal.LaunchId;
                        receipt["launchTrxDigest"] = seal.TrxDigest;
                    }
                    return receipt;
                }, state.Platform, deferFullFallback: true);
            if (execution.Receipts.Count > 0)
            {
                // A carried or resumed chunk contributes its sealed receipt to the summary. Keep the
                // current schedule's suite/chunk key separate from the ledger's qualified identity.
                state.SuiteResults = execution.Receipts.Select(receipt =>
                {
                    var entry = byId[PsValue.Str(receipt["chunk"])];
                    var row = CopyRow(receipt);
                    row.Remove("launchId");
                    row.Remove("launchTrxDigest");
                    row["id"] = entry.Suite.Id;
                    row["chunk"] = PsValue.Prop(entry.Chunk, "id");
                    return (object)row;
                }).ToList();
            }
            return execution;
        }

        private static OrderedDictionary CopyRow(IDictionary row)
        {
            var copy = new OrderedDictionary(StringComparer.Ordinal);
            foreach (DictionaryEntry field in row) copy[field.Key] = field.Value;
            return copy;
        }

        private static RcPlannedChunk IncrementalChunk(NightlyRunState state, NightlyPreparedSuite suite, object chunk)
        {
            var plan = new RcPlannedChunk
            {
                Id = suite.Id + "/" + PsValue.Str(PsValue.Prop(chunk, "id")),
                Project = PsValue.Str(PsValue.Prop(suite.State.Suite, "project")),
                RepositoryInvariant = NightlyTestsPlan.IsInvariantChunk(chunk),
            };
            if (!suite.State.IsNative) return plan; // No case evidence is available for a carry.
            plan.Suite = suite.Id;
            var classes = Each(PsValue.Prop(chunk, "classes")).Select(PsValue.Str).ToArray();
            var nodes = Each(PsValue.Prop(chunk, "nodes"));
            if (nodes.Length == 0) nodes = suite.State.DiscoveryNodes;
            var members = RcChunkReceipt.RosterFromNodes(Path.GetFileNameWithoutExtension(suite.State.Host.AssemblyPath),
                nodes.Where(node => !NightlyCensus.Excluded(node, suite.State.ProfileExclusions, state.ProfileAware)).ToArray(), classes);
            plan.Classes = members.Select(member => member.Class).Distinct(StringComparer.Ordinal).ToArray();
            plan.Cases = members.Select(member => member.CaseKey).ToArray();
            plan.ContentDigest = RcChunkReceipt.ContentDigest(suite.Id, "native", members)
                ?? throw new NightlyRefusal("incremental-chunk-membership:" + plan.Id);
            return plan;
        }

        private static void RunInvariantChunk(NightlyRunState state, NightlyDispatchSteps steps, object suite, object chunk,
            HashSet<(string Suite, string Chunk)> finished, object[] selectedSuites)
        {
            var id = Identity(suite, chunk);
            var before = state.SuiteResults.Count;
            var observed = Array.Empty<string>();
            try
            {
                steps.RunChunk(suite, chunk);
                if (state.SuiteResults.Count != before + 1)
                    throw new NightlyRefusal("repository-invariant-missing-result:" + id.Suite + "/" + id.Chunk);
                var result = state.SuiteResults[before];
                if (PsValue.Str(PsValue.Prop(result, "id")) == id.Suite && PsValue.Str(PsValue.Prop(result, "chunk")) == id.Chunk)
                    observed = InvariantUids(result, "observedInvariantUids");
                var planned = InvariantUids(chunk, "plannedInvariantUids");
                if (PsValue.Str(PsValue.Prop(result, "result")) != "pass" || !PsValue.IsTrue(PsValue.Prop(result, "coverageComplete"))
                    || planned.Length == 0 || !planned.SequenceEqual(observed, StringComparer.Ordinal))
                    throw new NightlyRefusal("repository-invariant-failed:" + id.Suite + "/" + id.Chunk);
                finished.Add(id);
            }
            catch (Exception ex)
            {
                RecordIncompletePrefix(state, id, ex.Message, finished, selectedSuites, observed);
                throw;
            }
        }

        private static void RecordIncompletePrefix(NightlyRunState state, (string Suite, string Chunk) id, string detail,
            HashSet<(string Suite, string Chunk)> finished, object[] selectedSuites, string[] observed = null)
        {
            state.TestsPassed = false;
            state.CoverageComplete = false;
            state.OverallFailed = true;
            state.Reasons.Add("repository-invariant-prefix-incomplete:" + id.Suite + "/" + id.Chunk);
            if (state.DispatchSchedule == null) return;
            var prepared = Each(PsValue.Prop(state.DispatchSchedule, "PreparedSuites"))
                .Select(s => PsValue.Str(PsValue.Prop(s, "id"))).ToHashSet(StringComparer.Ordinal);
            var outstanding = Each(PsValue.Prop(state.DispatchSchedule, "entries"))
                .Select(entry => (Key: (Suite: PsValue.Str(PsValue.Prop(entry, "suite")), Chunk: PsValue.Str(PsValue.Prop(entry, "chunk"))),
                    Chunk: PsValue.Prop(entry, "ChunkRef")))
                .Where(entry => !finished.Contains(entry.Key))
                .Select(entry =>
                {
                    var row = PsValue.Record(("suite", entry.Key.Suite), ("chunk", entry.Key.Chunk));
                    if (NightlyTestsPlan.IsInvariantChunk(entry.Chunk))
                    {
                        var project = PsValue.Str(PsValue.Prop(entry.Chunk, "invariantProject"));
                        var alreadyObserved = entry.Key == id ? observed ?? Array.Empty<string>() : Array.Empty<string>();
                        var missing = InvariantUids(entry.Chunk, "plannedInvariantUids")
                            .Except(alreadyObserved, StringComparer.Ordinal).Select(uid => project + "/" + uid).ToArray();
                        PsValue.AddMemberForce(row, "missingUids", missing);
                    }
                    return row;
                })
                .Concat(selectedSuites.Select(PsValue.Str).Where(s => !prepared.Contains(s))
                    .Select(s => PsValue.Record(("suite", s), ("chunk", "discovery-pending")))).ToArray();
            PsValue.AddMemberForce(state.DispatchSchedule, "invariantPrefix",
                PsValue.Record(("complete", false), ("suite", id.Suite), ("chunk", id.Chunk), ("detail", detail), ("outstanding", outstanding)));
            WriteBestEffort(state, state.DispatchSchedule);
        }

        private static string[] InvariantUids(object record, string field) =>
            Each(PsValue.Prop(record, field)).Select(PsValue.Str).Order(StringComparer.Ordinal).ToArray();

        // ---- helpers ---------------------------------------------------------------------------------------------

        // The barrier's incomplete schedule when preparation stopped, written best effort.
        private static void PartialSchedule(NightlyRunState state, List<object> prepared, object[] priorityMembers, object[] unresolved, string historyDigest)
        {
            state.DispatchSchedule = Schedule(prepared.ToArray(), priorityMembers, historyDigest, unresolved, false, state.InvocationId, state.Attempt, null, "",
                DateTime.UtcNow, "");
            WriteBestEffort(state, state.DispatchSchedule);
        }

        // Write-NightlyDispatchSchedule -BestEffort: a failure is a warning and the marker.
        private static void WriteBestEffort(NightlyRunState state, object schedule)
        {
            try { WriteSchedule(schedule, state.LogRoot); }
            catch (Exception ex) { WriteFailed(state, ex); }
        }

        private static void WriteFailed(NightlyRunState state, Exception ex)
        {
            state.Warn("dispatch-schedule-write-failed: " + ex.Message);
            state.FailureMarker(state.LogRoot, "dispatch-schedule-write-failed");
        }

        // foreach ($x in $value): nothing for null, the elements of a list, else the value itself.
        private static object[] Each(object value) => value == null ? new object[0] : PsValue.AsArray(value);

        /// <summary>ConvertTo-Json's indented text of the document: two-space indents, the platform's line ends, no final newline.</summary>
        internal static string JsonText(object document)
        {
            var text = NightlyJson.IndentedText(document, 12);
            if (text == null) throw new InvalidDataException("dispatch-schedule-unwritable-value");
            return text;
        }

        // Write-NightlyAtomicJson: the directory, then UTF-8 without a byte-order mark to a temporary file beside the
        // target, which replaces it (its .bak removed) or moves into place. The temporary file never stays behind.
        private static void WriteAtomic(string path, string text, bool requireDurableWrite)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory) && !File.Exists(directory)) Directory.CreateDirectory(directory);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var backup = path + ".bak";
            try
            {
                if (requireDurableWrite)
                {
                    var bytes = Encoding.UTF8.GetBytes(text);
                    using var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                }
                else File.WriteAllText(temporary, text, new UTF8Encoding(false));
                if (File.Exists(path) || Directory.Exists(path))
                {
                    File.Replace(temporary, path, backup);
                    try { if (File.Exists(backup)) File.Delete(backup); }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
                }
                else
                {
                    File.Move(temporary, path);
                }
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    try { File.Delete(temporary); }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
                }
            }
        }
    }
}
