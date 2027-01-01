// CARD-0420: the production platform of the desktop session runner restart (New-RunnerRestartPlatform of the deleted
// scripts/session-runner-restart-health.ps1; unit 30 of docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md).
// The checkout's logs directory holds the desired state (session-runner.state), the PID files (session-runner.service.pid,
// session-runner.supervisor.pid) and the capture log (session-runner.log); the runner this checkout owns is its Debug
// executable, src/Antiphon.SessionRunner/bin/Debug/net9.0/Antiphon.SessionRunner.exe. HTTP goes to 127.0.0.1:17204
// (no proxy, no redirect). Files are the IFileSystem's, the wall clock and the sleep the host's, a tree stop the host's
// qualification seam (taskkill /PID /T /F), the logon task's start the host's launcher (schtasks /Run), and the process
// reads (identity, the listener's owner, the processes of a name) RunnerProcessSeams' (RunnerProcesses on this machine).
// Plain C#: no PowerShell types. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;

namespace Antiphon.Nightly
{
    /// <summary>The process reads of the restart platform: a process's identity, the listener's owner, the processes of a name.</summary>
    public sealed class RunnerProcessSeams
    {
        /// <summary>The live process with the id (its start and path), or null.</summary>
        public Func<int, RunnerProcessIdentity> Identity { get; init; } = RunnerProcesses.Identity;

        /// <summary>The ids of the running processes with the image name (without .exe).</summary>
        public Func<string, IReadOnlyList<int>> IdsByName { get; init; } = RunnerProcesses.IdsByName;

        /// <summary>The process listening on the IPv4 loopback or any-address port, or 0.</summary>
        public Func<int, int> ListeningOwner { get; init; } = RunnerProcesses.ListeningOwner;

        /// <summary>State of the runner logon task, including Running and Ready.</summary>
        public Func<string> TaskState { get; init; } = () => OperatingSystem.IsWindows() ? AppHostTasks.Read(RunnerRestartOs.TaskName).Detail : "Unknown";

        /// <summary>Read the supervising process's CPU priority class.</summary>
        public Func<int, string> Priority { get; init; } = RunnerProcesses.Priority;

        /// <summary>Stop only this exact runner instance. Its wrapper exits naturally.</summary>
        public Action<RunnerProcessIdentity> StopRunner { get; init; } = RunnerProcesses.StopRunner;
    }

    /// <summary>
    /// CARD-2436 D-6: what --kill-sessions consults before it kills. The local runner's GET /sessions says who is alive; the
    /// server's stale-admission preview for <see cref="RunnerId"/> (POST /api/session-runners/{id}/retire, dryRun) joins
    /// tasks, blocked questions and AlwaysOn. The command never applies the preview and never force-retires the runner.
    /// </summary>
    public sealed class RunnerKillSessionsGate
    {
        /// <summary>The age floor, the server's own (RunnerRetireService.MinimumSessionAge).</summary>
        public static readonly TimeSpan MinimumAge = TimeSpan.FromHours(24);

        /// <summary>The line printed when the server census could not be read and --allow-younger let the local age gate decide.</summary>
        public const string UncheckedLine =
            "Server census unreadable: --allow-younger applied the local 24-hour age gate only; idle, blocked, unpublished and AlwaysOn were not checked.";

        /// <summary>The server API base (ANTIPHON_API), without a trailing slash.</summary>
        public string ServerApi { get; init; } = OperatorApi.DefaultApi;

        /// <summary>The operator token file the preview presents.</summary>
        public string OperatorTokenFile { get; init; } = "";

        /// <summary>The desktop runner's server id.</summary>
        public string RunnerId { get; init; } = "local";

        /// <summary>--allow-younger: the preview records the exception; in a server outage it is the only bypass, and the local age gate still applies.</summary>
        public bool AllowYounger { get; init; }

        /// <summary>The server transport; null uses a 30-second HTTP transport.</summary>
        public NightlyReportHttp ServerHttp { get; init; }
    }

    /// <summary>The production IRunnerRestartPlatform: this machine, for the checkout at root.</summary>
    public sealed class RunnerRestartOs : IRunnerRestartPlatform
    {
        /// <summary>The canonical session runner port.</summary>
        public const int RunnerPort = 17204;

        /// <summary>The logon task the install-autostart command registers.</summary>
        public const string TaskName = "Antiphon Session Runner";

        private static readonly Regex Digits = new Regex(@"^\d+$", RegexOptions.CultureInvariant);

        private readonly NightlyHost _host;
        private readonly Stopwatch _clock;
        private readonly string _logDir;
        private readonly string _expectedExe;
        private readonly Regex _supervisorCommand;
        private readonly Regex _appHostCommand;
        private int _independentLauncherPid;
        private readonly int _port;
        private readonly RunnerProcessSeams _processes;
        private readonly RunnerKillSessionsGate _killGate;

        /// <summary>
        /// The platform of the checkout at root. commandClock is the command's monotonic clock, started at command entry
        /// (CommandOrigin 0). port replaces 17204 (tests); processes replaces this machine's process reads (tests); killGate is
        /// what --kill-sessions consults (default: the server at ANTIPHON_API's default, no operator token file).
        /// </summary>
        public RunnerRestartOs(string root, NightlyHost host, IFileSystem files, Stopwatch commandClock, int port = RunnerPort, RunnerProcessSeams processes = null,
            RunnerKillSessionsGate killGate = null)
        {
            _killGate = killGate ?? new RunnerKillSessionsGate();
            if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("the checkout root is required", nameof(root));
            _host = host ?? throw new ArgumentNullException(nameof(host));
            Files = files ?? throw new ArgumentNullException(nameof(files));
            _clock = commandClock ?? Stopwatch.StartNew();
            _port = port;
            _processes = processes ?? new RunnerProcessSeams();
            _logDir = Files.Path.Combine(root, "logs");
            var cache = Files.Path.GetFullPath(Files.Path.Combine(root, "bin-launcher", "antiphon-scripts"));
            _expectedExe = Files.Path.GetFullPath(Files.Path.Combine(root, "src", "Antiphon.SessionRunner", "bin", "Debug", "net9.0", "Antiphon.SessionRunner.exe"));
            LogPath = Files.Path.Combine(_logDir, "session-runner.log");

            // run-daemon.ps1 forwards AppHost's arguments to the cached CLI. Both must use our state file
            // for the cooperative stop. Only the task's autostart command can prove a replacement.
            const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
            const string arg = @"(?:""[^""]*""|[^\s""]+)";
            string PathArg(string path) => @"""?" + Regex.Escape(Files.Path.GetFullPath(path)) + @"""?";
            var state = PathArg(Files.Path.Combine(_logDir, "session-runner.state"));
            var exe = PathArg(_expectedExe);
            var daemon = @"run-daemon --name session-runner --work-dir " + arg + " --exe " + exe
                + " --exe-args " + arg + " --log-file " + arg + " --service-pid-file " + arg + " --state-file " + state
                + " --build-project-dir " + arg + @" --log-max-mb \d+ --log-retain-days \d+ --log-retain-count \d+";
            _supervisorCommand = new Regex(@"\A" + arg + @"\s+exec\s+""?" + Regex.Escape(cache)
                + @"[\\/][0-9a-f]{24}[\\/]Antiphon\.Scripts\.dll""?\s+(?:autostart-session-runner|(?<daemon>" + daemon
                + @"))\s+--supervisor-pid\s+(?<pid>[0-9]+)\s*\z", options);
            _appHostCommand = new Regex(@"\A" + arg + " -NonInteractive -NoProfile -File " + PathArg(Files.Path.Combine(root, "scripts", "run-daemon.ps1"))
                + @" -Name ""?session-runner""? -WorkDir " + arg + " -Exe " + exe + " -ExeArgs " + arg + " -LogFile " + arg
                + " -ServicePidFile " + arg + " -StateFile " + state + " -BuildProjectDir " + arg + @"\s*\z", options);
        }

        /// <inheritdoc />
        public IFileSystem Files { get; }

        /// <inheritdoc />
        public string LogPath { get; }

        /// <summary>This checkout's runner executable.</summary>
        public string ExpectedExecutable => _expectedExe;

        /// <inheritdoc />
        public double? CommandOrigin => 0;

        /// <inheritdoc />
        public double Now() => _clock.Elapsed.TotalMilliseconds;

        /// <inheritdoc />
        public string Utc() => _host.UtcNow.ToString("o", CultureInfo.InvariantCulture);

        /// <inheritdoc />
        public void Sleep(double milliseconds) => _host.Sleep(TimeSpan.FromMilliseconds(Math.Ceiling(milliseconds)));

        /// <inheritdoc />
        public RunnerProbeResult Probe(double budgetMilliseconds)
        {
            try
            {
                using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
                using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
                using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Max(1, budgetMilliseconds)));
                using var response = client.GetAsync(Url("/health"), HttpCompletionOption.ResponseHeadersRead, deadline.Token).GetAwaiter().GetResult();
                var status = (int)response.StatusCode;
                return new RunnerProbeResult(status, "http-" + status.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception e) when (IsTransport(e))
            {
                return new RunnerProbeResult(0, "transport-error-or-timeout");
            }
        }

        /// <inheritdoc />
        public JsonNode ProbeBuild()
        {
            try
            {
                using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
                using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 65536 };
                using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(1000));
                using var response = client.GetAsync(Url("/capabilities"), HttpCompletionOption.ResponseContentRead, deadline.Token).GetAwaiter().GetResult();
                if ((int)response.StatusCode != 200) return null;
                return JsonNode.Parse(response.Content.ReadAsStringAsync(deadline.Token).GetAwaiter().GetResult());
            }
            catch (Exception e) when (IsTransport(e) || e is JsonException)
            {
                return null;
            }
        }

        /// <inheritdoc />
        public RunnerProcessIdentity Identity()
        {
            var owner = _processes.ListeningOwner(_port);
            return owner > 0 ? _processes.Identity(owner) : null;
        }

        /// <inheritdoc />
        public bool Verify(RunnerProcessIdentity identity) =>
            identity != null && string.Equals(identity.Path, _expectedExe, StringComparison.OrdinalIgnoreCase)
            && string.Equals(_processes.Identity(identity.Pid)?.StartTimeUtc, identity.StartTimeUtc, StringComparison.OrdinalIgnoreCase);

        /// <inheritdoc />
        public RunnerCensus Census() => new RunnerCensus(ReadPid("session-runner.supervisor.pid"), ReadPid("session-runner.service.pid"));

        /// <inheritdoc />
        public RunnerCensus Supervision(RunnerProcessIdentity runner)
        {
            var recorded = Census();
            var admission = runner == null;
            var ready = false;
            if (admission)
            {
                _independentLauncherPid = 0;
                var state = _processes.TaskState();
                ready = state == "State=Ready";
                var owner = _processes.ListeningOwner(_port);
                runner = owner > 0 ? _processes.Identity(owner) : null;
                if (owner > 0 && !Verify(runner)) throw new InvalidOperationException("Runner listener ownership is unconfirmed.");
                if (ready && runner == null && recorded.Supervisor == null) return new RunnerCensus(null, null);
                if ((!ready && state != "State=Running") || runner == null) throw new InvalidOperationException("Cannot establish task and runner ownership.");
            }

            // Ready describes only the logon task. A listener left by registration may have lost
            // its parent, but a live cmd -> dotnet chain still needs the full supervisor proof.
            var mayBeOrphan = ready && recorded.Supervisor == null;
            var wrapper = Parent(runner, mayBeOrphan);
            var supervisor = Image(wrapper, "cmd.exe") ? Parent(wrapper, mayBeOrphan) : null;
            if (mayBeOrphan && !Image(supervisor, "dotnet.exe")) return new RunnerCensus(null, null, runner);

            // The service cmd.exe is a direct child of the supervising CLI. The PID file names the
            // PowerShell launcher, not that CLI. Never search by substring or use a PID file as a kill target.
            if (!Image(supervisor, "dotnet.exe") || (recorded.Wrapper != null && recorded.Wrapper.Pid != wrapper.Pid))
                throw new InvalidOperationException("The listener has no matching runner wrapper and supervisor.");
            var command = _supervisorCommand.Match(_host.Qualification.CommandLine(supervisor.Pid) ?? "");
            var daemon = command.Groups["daemon"].Success;
            if (!command.Success || (!admission && daemon) || !int.TryParse(command.Groups["pid"].Value, out var launcherPid))
                throw new InvalidOperationException("Cannot prove the supervisor command for this checkout.");
            // The cached CLI can forward once to a fresh build. Unit 61's .cmd adds one cmd.exe
            // between the CLI and PowerShell. The older .ps1 launcher starts dotnet directly.
            var launcher = Parent(supervisor);
            if (Image(launcher, "dotnet.exe")) launcher = Parent(launcher);
            if (Image(launcher, "cmd.exe")) launcher = Parent(launcher);
            if ((!Image(launcher, "pwsh.exe") && !Image(launcher, "powershell.exe")) || launcher.Pid != launcherPid)
                throw new InvalidOperationException("Cannot prove the supervisor's launcher.");
            if (recorded.Supervisor != null && recorded.Supervisor.Pid != launcherPid)
            {
                // Dashboard Restart can record a second launcher while the task still owns the listener.
                if (!admission || daemon || ready || !Image(recorded.Supervisor, "pwsh.exe")
                    || !_appHostCommand.IsMatch(_host.Qualification.CommandLine(recorded.Supervisor.Pid) ?? ""))
                    throw new InvalidOperationException("Cannot prove the recorded AppHost launcher.");
                _independentLauncherPid = recorded.Supervisor.Pid;
            }
            else if (daemon || ready) _independentLauncherPid = launcherPid;
            return new RunnerCensus(supervisor with { Priority = _processes.Priority(supervisor.Pid) }, wrapper, runner);
        }

        private static bool Image(RunnerProcessIdentity process, string name) =>
            string.Equals(Path.GetFileName(process?.Path), name, StringComparison.OrdinalIgnoreCase);

        private RunnerProcessIdentity Parent(RunnerProcessIdentity child, bool allowExited = false)
        {
            var link = _host.Processes.Parent(child.Pid);
            var parent = link.Id > 0 ? _processes.Identity(link.Id) : null;
            if (allowExited && link.Id > 0 && parent == null && !_host.Processes.IsAlive(link.Id)) return null;
            if (string.IsNullOrEmpty(parent?.Path) || !RunnerRestart.TryUtc(parent.StartTimeUtc, out var start) || start != link.StartTimeUtc
                || !RunnerRestart.TryUtc(child.StartTimeUtc, out var childStart) || start > childStart)
                throw new InvalidOperationException("Supervisor ancestry is unavailable or a parent PID was reused.");
            return parent;
        }

        /// <inheritdoc />
        public RunnerProcessIdentity Process(int pid) => _processes.Identity(pid);

        /// <inheritdoc />
        public void Control(string operation, RunnerProcessIdentity identity)
        {
            switch (operation)
            {
                case RunnerRestartOperations.WriteState:
                    WriteState("running");
                    break;
                case RunnerRestartOperations.StopService:
                    if (identity != null)
                    {
                        RequireRunner(identity);
                        _processes.StopRunner(identity);
                        break;
                    }
                    // The cmd wrapper exits with the runner. Its PID file may already name a different process.
                    foreach (var pid in _processes.IdsByName("Antiphon.SessionRunner"))
                    {
                        var owned = _processes.Identity(pid);
                        if (owned != null && string.Equals(owned.Path, _expectedExe, StringComparison.OrdinalIgnoreCase)) Stop(owned);
                    }
                    break;
                case RunnerRestartOperations.StopSupervisor:
                    StopForRefresh(identity);
                    break;
                case RunnerRestartOperations.DeletePids:
                    foreach (var name in new[] { "session-runner.service.pid", "session-runner.supervisor.pid" })
                    {
                        try { Files.File.Delete(Files.Path.Combine(_logDir, name)); }
                        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { /* Remove-Item -ErrorAction SilentlyContinue */ }
                    }
                    break;
                case RunnerRestartOperations.StartTask:
                    // The task's process is born at the task priority (production tasks: WindowsStartPriority.ProductionTaskPriority).
                    var run = _host.Launch(new NightlyLaunch("schtasks.exe", new[] { "/Run", "/TN", TaskName }, "", CaptureOutput: true));
                    if (run.ExitCode != 0)
                    {
                        var detail = (run.LogText ?? "").Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? "";
                        throw new InvalidOperationException("schtasks /Run /TN \"" + TaskName + "\" exited " + run.ExitCode.ToString(CultureInfo.InvariantCulture)
                            + (detail.Length > 0 ? ": " + detail : ""));
                    }
                    break;
                case RunnerRestartOperations.KillSessions:
                    AdmitKillSessions();
                    if (!KillAll()) _host.Out.WriteLine("kill-all endpoint unavailable; checking detached pty-host stragglers.");
                    foreach (var pid in _processes.IdsByName("Antiphon.PtyHost")) Stop(_processes.Identity(pid));
                    break;
                default:
                    throw new InvalidOperationException("Unknown control operation " + operation);
            }
        }

        private void WriteState(string state)
        {
            Files.Directory.CreateDirectory(_logDir);
            Files.File.WriteAllText(Files.Path.Combine(_logDir, "session-runner.state"), state + Environment.NewLine, new UTF8Encoding(false));
        }

        private void RequireRunner(RunnerProcessIdentity runner)
        {
            if (!string.Equals(runner?.Path, _expectedExe, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Process identity changed before stop");
        }

        private void StopForRefresh(RunnerProcessIdentity runner)
        {
            RequireRunner(runner);
            // DaemonSupervisor exits on "stopped" after its cmd wrapper exits. Do not taskkill the
            // launcher or its tree. Wait for Task Scheduler to accept a new instance (IgnoreNew).
            WriteState("stopped");
            try
            {
                _processes.StopRunner(runner);
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    if (!_host.Processes.IsAlive(_independentLauncherPid) && _processes.TaskState() == "State=Ready") return;
                    Sleep(100);
                }
                throw new InvalidOperationException("The runner was stopped but the launcher has not exited or the task is not Ready. No second start was requested.");
            }
            finally { WriteState("running"); }
        }

        // CARD-2436 D-6: refuses (throws, so no kill-all and no pty-host stop) unless the local list is read and every listed
        // session passes the server's stale admission. inventoryAvailable other than true is the unread-server refusal.
        // Kill-all runs only when every local id is on the preview with a null refusal. A server outage refuses unless
        // --allow-younger, which then applies the local age gate only and says what was not checked.
        private void AdmitKillSessions()
        {
            var listed = ListLocalSessions();
            var now = _host.UtcNow;
            var young = listed.Where(session => now - session.StartedAtUtc < RunnerKillSessionsGate.MinimumAge).ToList();
            var server = PreviewKillSessions(out var unread);
            if (server != null && !InventoryIsAvailable(server))
            {
                unread = "inventoryAvailable is not true";
                server = null;
            }
            if (server == null)
            {
                if (!_killGate.AllowYounger)
                    throw new InvalidOperationException("--kill-sessions refused: the server census could not be read (" + unread + "). Nothing was killed.");
                if (young.Count > 0)
                    throw new InvalidOperationException("--kill-sessions refused: session " + string.Join(",", young.Select(s => s.SessionId))
                        + " is under 24 hours old and the server census could not be read. Nothing was killed.");
                _host.Out.WriteLine(RunnerKillSessionsGate.UncheckedLine);
                return;
            }
            if (young.Count > 0 && !_killGate.AllowYounger)
                throw new InvalidOperationException("--kill-sessions refused: session " + string.Join(",", young.Select(s => s.SessionId))
                    + " is under 24 hours old. Nothing was killed.");
            if (server["admitted"]?.GetValue<bool>() != true)
            {
                var refusals = (server["refusals"] as JsonArray)?.Select(node => node?.GetValue<string>()).Where(text => !string.IsNullOrEmpty(text)) ?? Enumerable.Empty<string>();
                throw new InvalidOperationException("--kill-sessions refused by the server census: " + string.Join("; ", refusals) + ". Nothing was killed.");
            }
            foreach (var session in listed)
            {
                if (!PreviewListsAdmitted(server, session.SessionId))
                    throw new InvalidOperationException("--kill-sessions refused: session " + session.SessionId
                        + " was not listed by the server preview with a null refusal. Nothing was killed.");
            }
            _host.Out.WriteLine("kill-sessions admitted by server preview " + (server["operationId"]?.GetValue<string>() ?? "?") + " for " + listed.Count.ToString(CultureInfo.InvariantCulture) + " live session(s).");
        }

        // True only for a JSON true. Missing, false, null, or any other shape is an unread census.
        private static bool InventoryIsAvailable(JsonNode server)
        {
            var node = server["inventoryAvailable"];
            return node is JsonValue value && value.GetValueKind() == JsonValueKind.True;
        }

        // A local id is admitted only when the preview lists it and every matching entry has a null refusal.
        private static bool PreviewListsAdmitted(JsonNode server, string sessionId)
        {
            if (server["sessions"] is not JsonArray sessions)
                return false;
            var listed = false;
            foreach (var node in sessions)
            {
                if (!string.Equals(SessionIdText(node == null ? null : node["sessionId"]), sessionId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!RefusalIsNull(node == null ? null : node["refusal"]))
                    return false;
                listed = true;
            }
            return listed;
        }

        private static string SessionIdText(JsonNode node)
        {
            if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
                return "";
            return value.GetValue<string>();
        }

        private static bool RefusalIsNull(JsonNode refusal)
        {
            return refusal == null || (refusal is JsonValue value && value.GetValueKind() == JsonValueKind.Null);
        }

        private sealed record LocalSession(string SessionId, DateTime StartedAtUtc);

        // GET /sessions on the local runner (15 s): the non-exited sessions with their start. Unreadable refuses.
        private List<LocalSession> ListLocalSessions()
        {
            string text;
            try
            {
                using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
                using var response = client.GetAsync(Url("/sessions")).GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException("--kill-sessions refused: the runner session list answered HTTP " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture) + ". Nothing was killed.");
                text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            }
            catch (Exception e) when (IsTransport(e) && !(e is InvalidOperationException && e.Message.StartsWith("--kill-sessions", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("--kill-sessions refused: the runner session list could not be read (" + e.Message + "). Nothing was killed.");
            }
            try
            {
                var sessions = new List<LocalSession>();
                foreach (var node in JsonNode.Parse(text) as JsonArray ?? throw new JsonException("not an array"))
                {
                    var status = node?["status"]?.GetValue<string>();
                    if (string.Equals(status, "Exited", StringComparison.Ordinal)) continue;
                    var id = node?["sessionId"]?.GetValue<string>() ?? throw new JsonException("a session has no sessionId");
                    var started = node["startedAt"]?.GetValue<DateTime>() ?? throw new JsonException("session " + id + " has no startedAt");
                    sessions.Add(new LocalSession(id, started.Kind == DateTimeKind.Local ? started.ToUniversalTime() : DateTime.SpecifyKind(started, DateTimeKind.Utc)));
                }
                return sessions;
            }
            catch (Exception e) when (e is JsonException || e is FormatException || e is InvalidOperationException)
            {
                throw new InvalidOperationException("--kill-sessions refused: the runner session list is not readable (" + e.Message + "). Nothing was killed.");
            }
        }

        // The server's stale-admission preview; null with the reason when the server cannot be read (no token, transport, 5xx).
        // A 4xx answer is a refusal, not an outage.
        private JsonNode PreviewKillSessions(out string unread)
        {
            unread = null;
            var token = OperatorApi.ReadToken(Files, _killGate.OperatorTokenFile, out var refusal);
            if (token == null)
            {
                unread = refusal;
                return null;
            }
            var runner = Uri.EscapeDataString(_killGate.RunnerId);
            var body = new JsonObject
            {
                ["reason"] = "restart-session-runner --kill-sessions",
                ["confirmRunnerId"] = _killGate.RunnerId,
                ["dryRun"] = true,
                ["allowYounger"] = _killGate.AllowYounger,
                ["admission"] = "stale",
                ["requester"] = "restart-session-runner",
            };
            var headers = new Dictionary<string, string>(StringComparer.Ordinal) { [OperatorApi.OperatorTokenHeader] = token };
            NightlyReportHttpResponse answer;
            try
            {
                var http = _killGate.ServerHttp ?? NightlyReport.HttpTransport(timeout: TimeSpan.FromSeconds(30));
                answer = http("POST", OperatorApi.Base(_killGate.ServerApi) + "/api/session-runners/" + runner + "/retire", headers, OperatorApi.Json(body));
            }
            catch (Exception e)
            {
                unread = e.Message;
                return null;
            }
            if (answer == null || answer.Status == 0 || answer.Status >= 500)
            {
                unread = OperatorApi.Failure(answer);
                return null;
            }
            if (answer.Status != 200)
                throw new InvalidOperationException("--kill-sessions refused by the server: " + OperatorApi.Failure(answer) + ". Nothing was killed.");
            try
            {
                return JsonNode.Parse(answer.Body ?? "") ?? throw new JsonException("empty preview");
            }
            catch (JsonException e)
            {
                throw new InvalidOperationException("--kill-sessions refused: the server preview is not readable (" + e.Message + "). Nothing was killed.");
            }
        }

        // POST /sessions/kill-all (15 s); false when it failed or answered anything but 2xx.
        private bool KillAll()
        {
            try
            {
                using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
                using var response = client.PostAsync(Url("/sessions/kill-all"), null).GetAwaiter().GetResult();
                return response.IsSuccessStatusCode;
            }
            catch (Exception e) when (IsTransport(e))
            {
                return false;
            }
        }

        // Stops the identified process's tree when it is still the same process; a changed identity refuses.
        private void Stop(RunnerProcessIdentity identity)
        {
            if (identity == null) return;
            var now = _processes.Identity(identity.Pid);
            if (now == null) return;
            if (!string.Equals(now.StartTimeUtc, identity.StartTimeUtc, StringComparison.OrdinalIgnoreCase) || !string.Equals(now.Path, identity.Path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Process identity changed before stop");
            var tree = _host.Qualification ?? throw new InvalidOperationException("this host binds no tree stop");
            var stopped = tree.StopTree(identity.Pid);
            if (!stopped.Ok && _processes.Identity(identity.Pid) != null) throw new InvalidOperationException("taskkill failed (" + stopped.Reason + ")");
        }

        // An unreadable or malformed PID is unknown ownership, not an absent supervisor: the restart fails before any control.
        // An absent file or logs directory is no PID (a fresh checkout need not have logs). This read creates nothing.
        private RunnerProcessIdentity ReadPid(string name)
        {
            string text;
            try
            {
                text = Files.File.ReadAllText(Files.Path.Combine(_logDir, name)).Trim();
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            if (!Digits.IsMatch(text) || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0)
                throw new InvalidOperationException("Invalid PID file: " + name);
            return _processes.Identity(pid);
        }

        private string Url(string path) => "http://127.0.0.1:" + _port.ToString(CultureInfo.InvariantCulture) + path;

        private static bool IsTransport(Exception e) =>
            e is HttpRequestException || e is OperationCanceledException || e is IOException || e is SocketException || e is InvalidOperationException;
    }

    /// <summary>This machine's process reads (Get-RunnerProcessIdentity and AntiphonRestartTcpOwner of the deleted script).</summary>
    public static class RunnerProcesses
    {
        private const int QueryLimited = 0x1000;
        private const uint StillActive = 259;

        /// <summary>The CPU priority class reported by Windows.</summary>
        public static string Priority(int pid)
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return process.PriorityClass.ToString();
        }

        /// <summary>Bind the start check and the single-process stop to one handle, even if the PID is recycled.</summary>
        public static void StopRunner(RunnerProcessIdentity runner)
        {
            using var process = System.Diagnostics.Process.GetProcessById(runner.Pid);
            _ = process.SafeHandle;
            if (process.StartTime.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture) != runner.StartTimeUtc)
                throw new InvalidOperationException("Process identity changed before stop");
            process.Kill(entireProcessTree: false);
            if (!process.WaitForExit(10000)) throw new InvalidOperationException("Runner did not exit.");
        }

        /// <summary>
        /// The live process with the id: its start (round-trip UTC) and its image path (null when unreadable); null when
        /// there is no such process or its start cannot be read.
        /// </summary>
        public static RunnerProcessIdentity Identity(int pid)
        {
            if (pid <= 0) return null;
            if (!OperatingSystem.IsWindows()) return PortableIdentity(pid);
            var handle = OpenProcess(QueryLimited, false, pid);
            if (handle == IntPtr.Zero) return null;
            try
            {
                if (!GetExitCodeProcess(handle, out var code) || code != StillActive) return null;
                if (!GetProcessTimes(handle, out var creation, out _, out _, out _) || creation <= 0) return null;
                var start = DateTime.FromFileTimeUtc(creation).ToString("o", CultureInfo.InvariantCulture);
                var name = new StringBuilder(32768);
                var size = name.Capacity;
                var path = QueryFullProcessImageNameW(handle, 0, name, ref size) ? name.ToString(0, size) : null;
                return new RunnerProcessIdentity(pid, start, path);
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        /// <summary>The ids of the running processes with the image name (without .exe).</summary>
        public static IReadOnlyList<int> IdsByName(string name)
        {
            var ids = new List<int>();
            foreach (var process in System.Diagnostics.Process.GetProcessesByName(name))
                using (process) ids.Add(process.Id);
            return ids;
        }

        /// <summary>
        /// The owner of the IPv4 listener on the port bound to any address or 127.0.0.1 (GetExtendedTcpTable, owner-pid
        /// listeners), or 0. Windows only (0 elsewhere): a lookup without the slow CIM enumeration of Get-NetTCPConnection.
        /// </summary>
        public static int ListeningOwner(int port)
        {
            if (!OperatingSystem.IsWindows()) return 0;
            var size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 3, 0);
            if (size <= 0) return 0;
            var table = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(table, ref size, false, 2, 3, 0) != 0) return 0;
                var count = Marshal.ReadInt32(table);
                for (var i = 0; i < count; i++)
                {
                    var offset = 4 + i * 24;
                    var localPort = (Marshal.ReadByte(table, offset + 8) << 8) | Marshal.ReadByte(table, offset + 9);
                    var address = Marshal.ReadInt32(table, offset + 4);
                    if (Marshal.ReadInt32(table, offset) == 2 && localPort == port && (address == 0 || address == 16777343)) return Marshal.ReadInt32(table, offset + 20);
                }
                return 0;
            }
            finally
            {
                Marshal.FreeHGlobal(table);
            }
        }

        private static RunnerProcessIdentity PortableIdentity(int pid)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                var start = process.StartTime.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
                string path = null;
                try { path = process.MainModule?.FileName; }
                catch (Exception e) when (e is Win32Exception || e is InvalidOperationException || e is NotSupportedException) { }
                return new RunnerProcessIdentity(pid, start, path);
            }
            catch (Exception e) when (e is ArgumentException || e is InvalidOperationException || e is Win32Exception || e is NotSupportedException)
            {
                return null;
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(int access, bool inherit, int processId);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr process, out uint code);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, StringBuilder name, ref int size);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("iphlpapi.dll", SetLastError = true)] private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int family, int tableClass, uint reserved);
    }
}
