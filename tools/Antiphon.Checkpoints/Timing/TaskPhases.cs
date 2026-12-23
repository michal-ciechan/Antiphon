using System.Text.Json;

namespace Antiphon.Checkpoints;

// Collection only touches a small per-run buffer. File and HTTP work start after the
// authoritative report is complete and the invocation has released its last lease.
internal sealed class TaskPhases
{
    private readonly TimeProvider _time;
    private readonly TaskPhase _identity;
    private readonly Mark _start;
    private readonly List<TaskPhase> _events = [];
    private bool _truncated;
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
        internal void Built(int code)
        {
            _outcome = Outcome(code);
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
                owner.Record("build", launched, _outcome ?? result, exited, this, "unknown");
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
                    using var buffer = new MemoryStream();
                    int count = 0;
                    foreach (var phase in _events)
                    {
                        var bytes = JsonSerializer.SerializeToUtf8Bytes(phase, TaskPhase.Json);
                        if (!TaskPhaseJournal.Fits((int)buffer.Length + bytes.Length + 1 + 1024, count + 2))
                        { _truncated = true; break; }
                        buffer.Write(bytes);
                        buffer.WriteByte(10);
                        count++;
                    }
                    var marker = _identity with
                    {
                        EventId = Guid.NewGuid(), Sequence = count + 1, Phase = "terminal", StartedAt = _start.At,
                        EndedAt = end.At, DurationSeconds = _time.GetElapsedTime(_start.Tick, end.Tick).TotalSeconds,
                        AdmissionOnlySeconds = admissionOnly, Outcome = _truncated ? "truncated" : Outcome(exit),
                    };
                    var terminal = JsonSerializer.SerializeToUtf8Bytes(marker, TaskPhase.Json);
                    var journal = new TaskPhaseJournal(run, _identity.TaskId, _time);
                    await journal.WriteAsync(buffer.ToArray(), [.. terminal, 10], ct, runtime.PhaseFault);
                    var token = runtime.EnvironmentLookup("ANTIPHON_TASK_TOKEN");
                    var api = runtime.EnvironmentLookup("ANTIPHON_API");
                    if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(api))
                    { Diagnostic("local-only"); return; }
                    var endpoint = new Uri(api.TrimEnd('/') + "/api/agent-tasks/" + _identity.TaskId + "/timing");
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
                    if (!response.IsSuccessStatusCode) Diagnostic("local-only");
                }
                catch (Exception) { Diagnostic("publication-failed"); }
            }, _time, previous);
            await sink.FlushOnExitAsync();
        }
        catch (Exception) { Diagnostic("handoff-failed"); }
    }
}
