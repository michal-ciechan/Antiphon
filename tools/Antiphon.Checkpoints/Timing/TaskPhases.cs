using System.Text.Json;

namespace Antiphon.Checkpoints;

// Collection only touches a small per-run buffer. Journal and POST work start after the
// authoritative report is complete and the invocation has released its last lease.
internal sealed class TaskPhases
{
    private readonly TimeProvider _time;
    private readonly TaskPhase _identity;
    private readonly Mark _start;
    private readonly List<TaskPhase> _events = [];
    private bool _truncated;
    private Task<AssignmentRead>? _assignment;

    // Start the one assignment read at invocation entry. Only the publication worker
    // may wait for it. A live session keeps its launch environment through handoffs.
    internal static TaskPhases? Standalone(TimeProvider time, CheckpointApp.Runtime runtime, string run)
    {
        var env = runtime.EnvironmentLookup;
        var phases = Start(time, env("ANTIPHON_TASK_ID"), env("ANTIPHON_SESSION_ID"), null, "standalone", run);
        if (phases != null && !string.IsNullOrWhiteSpace(env("ANTIPHON_TASK_TOKEN")) && !string.IsNullOrWhiteSpace(env("ANTIPHON_API")))
            phases._assignment = Task.Run(ReadAsync);
        return phases;

        async Task<AssignmentRead> ReadAsync()
        {
            try
            {
                using var reader = new HttpTaskOwnerReader(env("ANTIPHON_API"), env("ANTIPHON_TASK_TOKEN"),
                    runtime.OwnerHandler, runtime.OwnerDeadline);
                return await reader.ReadAssignmentAsync(TimeSpan.FromSeconds(2), runtime.CancellationToken);
            }
            catch (Exception) { return AssignmentRead.Failed(OwnerReadFault.Transport); }
        }
    }

    internal async Task<Guid?> AssignedTaskAsync(CancellationToken ct) =>
        _assignment == null ? null : (await _assignment.WaitAsync(ct)).TaskId;
    internal readonly record struct Mark(DateTimeOffset At, long Tick);

    private TaskPhases(TimeProvider time, Guid task, Guid session, int? attempt, string producer, string run)
    {
        _time = time;
        _start = Now();
        var os = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier.Split('-')[0];
        _identity = new(task, session, attempt, producer, run, 0, Guid.Empty, "", default, null, null, "",
            Os: os switch { "win" => "windows", "osx" => "macos", "linux" => "linux", _ => "unknown" }, Runtime: Environment.Version.Major);
    }

    internal static TaskPhases? Start(TimeProvider time, string? task, string? session, int? attempt, string producer, string run)
    {
        if (!Guid.TryParse(task, out var t) || t == Guid.Empty || !Guid.TryParse(session, out var s) || s == Guid.Empty)
            return null;
        // A free-form standalone name can contain arbitrary user input. Keep the generated suffix only.
        if (!TaskPhase.Run(run)) run = run.Length > 20 ? run[^20..] : "";
        return TaskPhase.Run(run) ? new(time, t, s, attempt, producer, run) : null;
    }

    internal Mark Now() => new(_time.GetUtcNow(), _time.GetTimestamp());

    internal static string Outcome(int code) => code switch
    {
        0 => "ok", ExitCodes.Invalid => "refused", ExitCodes.Canceled => "canceled",
        ExitCodes.Timeout or ExitCodes.SlotTimeout => "timeout", _ => "failed",
    };

    internal void Record(string phase, Mark start, string outcome = "ok", Mark? end = null,
        Activity? activity = null, string? cache = null)
    {
        var finish = end ?? Now();
        lock (_events)
        {
            if (_events.Count >= TaskPhase.MaxRecords - 1) { _truncated = true; return; }
            _events.Add(_identity with
            {
                EventId = Guid.NewGuid(), Sequence = _events.Count + 1, Phase = phase, Outcome = outcome,
                StartedAt = start.At, EndedAt = finish.At, DurationSeconds = _time.GetElapsedTime(start.Tick, finish.Tick).TotalSeconds,
                RowId = activity?.Row, BuildId = activity?.Build, LeaseId = activity?.Lease,
                SourceSha = activity?.Source, ProjectKey = activity?.Project, Cache = cache,
            });
        }
    }

    internal Activity Begin(string? row, string? build, string? project, SourceObservation source, Mark? scan = null) =>
        new(this, row, build, project, source, scan);

    internal sealed class Activity(TaskPhases owner, string? row, string? build, string? project, SourceObservation source, Mark? scan)
    {
        internal string? Row { get; } = TaskPhase.Row(row) ? row : null;
        internal string? Build { get; } = build == null ? null : CheckpointBuildObservation.ProjectDigest(build);
        internal string? Project { get; } = project == null ? null : CheckpointBuildObservation.ProjectDigest(project);
        internal string? Source { get; } = source is { DirtyFiles: 0, Commit.Length: 40 or 64 } && source.Commit.All(Uri.IsHexDigit)
            ? source.Commit : null;
        internal Guid? Lease { get; private set; }
        private readonly Mark _begin = scan ?? owner.Now();
        private Mark _wait;
        private Mark? _grant, _launch, _exit;
        private string? _outcome;
        private string _cache = "unknown";
        internal void Waiting() => _wait = owner.Now();
        internal void Granted(SlotLease lease)
        {
            var now = owner.Now();
            if (Guid.TryParse(lease.LeaseId, out var id)) Lease = id;
            if (Row == null || owner._identity.Producer == "standalone")
                owner.Record("scan", _begin, end: _wait, activity: this);
            owner.Record("slot-wait", _wait, Outcome(lease.ExitCode), now, this);
            if (lease.ExitCode == 0) _grant = now;
        }
        internal void Launched() => _launch = owner.Now();
        internal void Exited() => _exit = owner.Now();
        internal void Released()
        {
            if (_grant is Mark start && Lease != null)
                owner.Record("hold", start, activity: this);
        }
        internal void Built(DriverResult result)
        {
            _outcome = Outcome(result.TimedOut ? ExitCodes.Timeout : result.ExitCode);
            _cache = Cache(false, result.VerifiedWarm, result.CleanBuild);
            if (_launch.HasValue && !_exit.HasValue) Exited();
        }
        internal void FinishBuild(string? outcome = null)
        {
            if (_grant is not Mark grant) return;
            var end = owner.Now();
            var result = outcome ?? _outcome ?? "canceled";
            owner.Record("preflight", grant, _launch == null ? result : "ok", _launch ?? end, this);
            if (_launch is Mark launched)
            {
                var exited = _exit ?? end;
                owner.Record("build", launched, _outcome ?? result, exited, this, _cache);
                if (_exit.HasValue) owner.Record("verification", exited, result, end, this);
            }
            owner.Record("producer", _begin, result, end, this);
        }

        // The current native build supplies no clean-build or cache restoration evidence.
        internal static string Cache(bool reused, bool? verifiedWarm = null, bool clean = false) =>
            reused ? "row-reuse" : verifiedWarm == true ? "verified-warm"
            : clean ? verifiedWarm == false ? "cold-fallback" : "cold" : "unknown";

        internal void Host(Mark start, Mark end, int exit, PhaseTimings? split, bool verifiedReuse)
        {
            owner.Record("test-host", start, Outcome(exit), end, this, Cache(verifiedReuse));
            if (split is not { StartupSeconds: double first, TestsWallSeconds: double cases, TeardownSeconds: double tail }) return;
            Mark Offset(double seconds) => new(start.At.AddSeconds(seconds),
                start.Tick + (long)(owner._time.TimestampFrequency * seconds));
            var from = Offset(first);
            var to = Offset(first + cases);
            owner.Record("startup", start, end: from, activity: this);
            owner.Record("cases", from, Outcome(exit), to, this);
            owner.Record("teardown", to, end: Offset(first + cases + tail), activity: this);
        }
    }

    internal async Task PublishAsync(string run, int exit, double? admissionOnly, CheckpointApp.Runtime runtime)
    {
        var sink = runtime.PhasePublication;
        void Diagnostic(string code)
        {
            try { (runtime.Output ?? Console.Error).WriteLine("TASK TIMING coverage=unknown reason=" + code); }
            catch (Exception) { }
        }
        try
        {
            // S0 has first claim on the shared quota lock. Do not wait twice for a stalled sink.
            var previous = runtime.BuildObservationPublication;
            await previous.FlushOnExitAsync();
            if (!previous.Completion.IsCompleted) { Diagnostic("publication-timeout"); return; }
            sink.Queue(async ct =>
            {
                try
                {
                    var end = Now();
                    var identity = _identity;
                    if (identity.Producer == "standalone")
                    {
                        var assignment = _assignment == null ? default : await _assignment.WaitAsync(ct);
                        // The launch task can be the previous occupant of this session.
                        identity = identity with { TaskId = assignment.TaskId ?? Guid.Empty, Attempt = assignment.Attempt };
                    }
                    using var buffer = new MemoryStream();
                    int count = 0;
                    foreach (var phase in _events)
                    {
                        var bytes = JsonSerializer.SerializeToUtf8Bytes(phase with { TaskId = identity.TaskId, Attempt = identity.Attempt }, TaskPhase.Json);
                        if (!TaskPhaseJournal.Fits((int)buffer.Length + bytes.Length + 1 + 1024, count + 2))
                        { _truncated = true; break; }
                        buffer.Write(bytes);
                        buffer.WriteByte(10);
                        count++;
                    }
                    var marker = identity with
                    {
                        EventId = Guid.NewGuid(), Sequence = count + 1, Phase = "terminal", StartedAt = _start.At,
                        EndedAt = end.At, DurationSeconds = _time.GetElapsedTime(_start.Tick, end.Tick).TotalSeconds,
                        AdmissionOnlySeconds = admissionOnly, Outcome = _truncated ? "truncated" : Outcome(exit),
                    };
                    var terminal = JsonSerializer.SerializeToUtf8Bytes(marker, TaskPhase.Json);
                    var journal = new TaskPhaseJournal(Path.Combine(Path.GetDirectoryName(run)!, identity.RunId!), identity.TaskId, _time);
                    await journal.WriteAsync(buffer.ToArray(), [.. terminal, 10], ct, runtime.PhaseFault);
                    var token = runtime.EnvironmentLookup("ANTIPHON_TASK_TOKEN");
                    var api = runtime.EnvironmentLookup("ANTIPHON_API");
                    if (identity.Attempt == null) { Diagnostic("unverified-local-only"); return; }
                    if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(api))
                    { Diagnostic("local-only"); return; }
                    var endpoint = new Uri(api.TrimEnd('/') + "/api/agent-tasks/" + identity.TaskId + "/timing");
                    if (endpoint.Scheme is not ("http" or "https")) return;
                    buffer.Write(terminal);
                    buffer.WriteByte(10);
                    var body = buffer.ToArray();
                    var handler = runtime.PhaseHandler ?? runtime.OwnerHandler;
                    using var client = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }, handler == null);
                    using var message = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(body) };
                    message.Headers.Add("X-Antiphon-Task-Token", token);
                    message.Headers.Add("X-Timing-Digest", TaskPhase.Digest(body));
                    using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (response.IsSuccessStatusCode) journal.Acknowledge();
                    else Diagnostic("local-only");
                }
                catch (Exception) { Diagnostic("publication-failed"); }
            }, _time, previous);
            await sink.FlushOnExitAsync();
        }
        catch (Exception) { Diagnostic("handoff-failed"); }
    }
}
