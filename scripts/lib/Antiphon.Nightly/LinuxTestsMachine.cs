// CARD-2810: test-linux on the real machine: its checks, git, the one build, the listings and the test hosts. Every child
// is a phase of the shared build slot runner (BuildSlot, LinuxBuildSlotProcessOwner), as test-server's are: when the phase
// ends or this command dies, no process of the phase is left. Plain C#. ASCII only.
#nullable disable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Antiphon.Nightly
{
    public sealed class LinuxTestsMachine : ILinuxTestsMachine
    {
        private static readonly TimeSpan BuildLimit = TimeSpan.FromMinutes(60);
        private static readonly TimeSpan ListLimit = TimeSpan.FromMinutes(5);
        private const double SlotWaitMinutes = 240;

        private readonly string _checkout;
        private readonly ExecutionPolicy _policy;
        private readonly BuildSlotRunner _runner;
        private readonly TextWriter _slotLines;
        private readonly bool _hangupIgnored;
        private readonly CancellationToken _cancellation;
        private readonly Func<LinuxSlotHolder> _holder;

        /// <summary>
        /// hangupIgnored: HangupIgnored of this process's status, read before the command registered its own handler.
        /// cancellation: the runner's own. holder: LinuxSlotHolder.Start, or a test's.
        /// </summary>
        public LinuxTestsMachine(string checkout, ExecutionPolicy policy, BuildSlotRunner runner, TextWriter slotLines, bool hangupIgnored,
            CancellationToken cancellation, Func<LinuxSlotHolder> holder)
        {
            _cancellation = cancellation;
            _holder = holder;
            _checkout = checkout;
            _policy = policy;
            _runner = runner;
            _slotLines = slotLines;
            _hangupIgnored = hangupIgnored;
        }

        public string HostId => Environment.MachineName;

        public IReadOnlyList<string> Missing(bool docker)
        {
            if (!OperatingSystem.IsLinux()) return new[] { "this host is not Linux; the tests it runs exist for Linux only" };
            var missing = new List<string>();
            var user = GetEffectiveUserId();
            if (user == 0)
                missing.Add("it runs as root (uid 0). Several tests skip or pass without testing as root, because root ignores file permissions. Start it as a normal user"
                    + (docker ? " that may use the Docker socket" : ""));
            if (_hangupIgnored)
                missing.Add("SIGHUP is ignored in this shell (nohup does that), the test hosts would inherit it and a stop test fails. Use setsid instead of nohup");
            var refused = docker ? DockerRefusal(Environment.GetEnvironmentVariable("DOCKER_HOST")) : null;
            if (refused != null)
                missing.Add("no access to Docker as user " + Environment.UserName + " (uid " + user + "): " + refused
                    + ". The database tests need it: add the user to the group that owns the socket, or set DOCKER_HOST. --no-docker runs without this check; tests that need Docker are then red");
            return missing;
        }

        /// <summary>True when /proc/self/status text says that signal 1 is ignored.</summary>
        public static bool HangupIgnored(string status)
        {
            var line = (status ?? "").Split('\n').FirstOrDefault(text => text.StartsWith("SigIgn:", StringComparison.Ordinal));
            return line != null && ulong.TryParse(line.Substring(7).Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var ignored) && (ignored & 1) != 0;
        }

        // Asks the Docker API for its ping; null when it answers, else what is wrong with which address.
        private static string DockerRefusal(string host)
        {
            var address = string.IsNullOrWhiteSpace(host) ? "unix:///var/run/docker.sock" : host.Trim();
            try
            {
                using var handler = new SocketsHttpHandler { UseProxy = false };
                var uri = new Uri(address.Replace("tcp://", "http://", StringComparison.Ordinal));
                if (uri.Scheme == "unix")
                {
                    var path = uri.AbsolutePath;
                    if (!File.Exists(path)) return path + " does not exist";
                    handler.ConnectCallback = async (_, token) =>
                    {
                        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                        try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), token).ConfigureAwait(false); }
                        catch { socket.Dispose(); throw; }
                        return new NetworkStream(socket, ownsSocket: true);
                    };
                    uri = new Uri("http://docker/");
                }
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(uri, "/_ping"));
                using var answer = client.Send(request);
                return answer.IsSuccessStatusCode ? null : address + " answered http " + (int)answer.StatusCode;
            }
            catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException || e is UriFormatException || e is SocketException || e is NotSupportedException)
            {
                return address + ": " + (e.InnerException ?? e).Message;
            }
        }

        public string Head() => Git("rev-parse", "HEAD").Trim();

        public IReadOnlyList<string> Changes() =>
            Git("status", "--porcelain", "--untracked-files=all").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Substring(Math.Min(3, line.Length))).ToArray();

        private string Git(params string[] arguments)
        {
            try
            {
                var result = EvidencePolicy.NativeGit(_checkout, arguments);
                if (result.ExitCode == 0) return Encoding.UTF8.GetString(result.Bytes);
                throw new NightlyRefusal("git " + string.Join(" ", arguments) + " ended with exit code " + result.ExitCode + " in " + _checkout);
            }
            catch (Exception e) when (e is not NightlyRefusal) { throw new NightlyRefusal("git " + string.Join(" ", arguments) + ": " + e.Message); }
        }

        public int Build(string log, bool noSlot) => Phase("build", new[] { "dotnet", "build", "Antiphon.sln", "--nologo" }, log, BuildLimit, noSlot, null, null);

        /// <summary>A listing takes no build slot: it compiles nothing and runs no test.</summary>
        public object[] List(PolicySuite suite, string folder)
        {
            var log = Path.Combine(folder, LinuxTestsFolder.OutputName);
            var diagnostics = Path.Combine(folder, LinuxTestsFolder.DiagnosticsName);
            Directory.CreateDirectory(diagnostics);
            var command = Host(suite.Assembly).Concat(new[] { "--list-tests", "--progress", "off", "--no-ansi", "--diagnostic", "--diagnostic-output-directory", diagnostics });
            var exit = Phase("list " + suite.Assembly, command, log, ListLimit, noSlot: true, HostEnvironment(suite.Id), null);
            if (Stopped(exit)) return Array.Empty<object>();
            if (exit == TestHostExit.Abnormal) throw new NightlyRefusal(suite.Assembly + " list: " + TestHostExit.FromLog(exit, log));
            var found = exit == 0 ? NightlyDiagnosticLog.Latest(diagnostics) : null;
            if (found == null) throw new NightlyRefusal("the tests of " + suite.Assembly + " could not be listed (exit code " + exit + "): see " + log);
            return PsValue.AsArray(PsValue.Prop(NightlyDiagnosticLog.Read(found, "discovery"), "Nodes"));
        }

        public LinuxTestsMarkers Markers(PolicySuite suite) => LinuxTestsMarkers.Read(AssemblyFile(suite.Assembly));

        public LinuxGroupRun Run(LinuxTestGroup group, string folder, bool noSlot)
        {
            var command = Host(group.Assembly).Concat(NightlyTestsPlan.NativeExecutionArguments(Path.Combine(folder, LinuxTestsFolder.TrxName),
                Path.Combine(folder, LinuxTestsFolder.DiagnosticsName), group.Classes, group.ExactFilter, group.GroupFilter, group.MethodFilter));
            Directory.CreateDirectory(Path.Combine(folder, LinuxTestsFolder.DiagnosticsName));
            Stopwatch clock = null;
            var exit = Phase(group.Id + " " + group.Assembly, command, Path.Combine(folder, LinuxTestsFolder.OutputName), TimeSpan.FromSeconds(group.LimitSeconds), noSlot, HostEnvironment(group.Suite),
                () => clock = Stopwatch.StartNew());
            var seconds = clock?.Elapsed.TotalSeconds ?? 0;
            if (Stopped(exit)) return new LinuxGroupRun(LinuxGroupEnd.Interrupted, null, seconds);
            if (clock == null && exit == BuildSlot.SlotTimeout) return new LinuxGroupRun(LinuxGroupEnd.NoSlot, null, 0);
            return exit == BuildSlot.TimedOut && seconds >= group.LimitSeconds ? new LinuxGroupRun(LinuxGroupEnd.OutOfTime, null, seconds) : new LinuxGroupRun(LinuxGroupEnd.Ended, exit, seconds);
        }

        // A host can end with these numbers by itself (130: it was sent SIGINT). Only this command's own stop interrupts a run.
        private bool Stopped(int exit) => exit == BuildSlot.Interrupted && _cancellation.IsCancellationRequested;

        // "dotnet" by name gives the phase a temporary directory of its own (BuildSlotPlatform.LeaseTemp).
        private IEnumerable<string> Host(string assembly) =>
            new[] { "dotnet", "exec", AssemblyFile(assembly) };

        private string AssemblyFile(string assembly) => Path.Combine(_checkout, "tests", assembly, "bin", "Debug", "net9.0", assembly + ".dll");

        // The rc's safe environment, without headed tests. Ryuk removes the test databases of a host that is killed.
        private Dictionary<string, string> HostEnvironment(string suite)
        {
            var environment = NightlyPolicy.SafeChildEnvironment(_policy, suite, new Hashtable()).Cast<DictionaryEntry>()
                .ToDictionary(pair => (string)pair.Key, pair => (string)pair.Value, StringComparer.Ordinal);
            environment["ANTIPHON_CODEX_HEADED_TESTS"] = null;
            environment["ANTIPHON_TEST_PG_RYUK"] = "on";
            return environment;
        }

        private int Phase(string what, IEnumerable<string> command, string log, TimeSpan limit, bool noSlot, IReadOnlyDictionary<string, string> environment, Action starting)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(log));
            using var holder = noSlot ? null : _holder();
            return _runner(new BuildSlotOptions
            {
                Label = LinuxTestsOptions.Name + " " + what, WaitMinutes = SlotWaitMinutes, NoSlot = noSlot, HolderPid = holder?.Pid, WorkingDirectory = _checkout,
                Command = command.ToArray(), Environment = environment, ConfirmPhaseCleanup = true, OutputFile = log, Timeout = limit, Starting = starting,
            }, new SlotLines(_slotLines, what));
        }

        // Several phases write at once, so each line says whose it is. "Skipped" is said once by the run.
        private sealed class SlotLines : TextWriter
        {
            private readonly TextWriter _inner;
            private readonly string _what;

            internal SlotLines(TextWriter inner, string what)
            {
                _inner = inner;
                _what = what;
            }

            public override Encoding Encoding => _inner.Encoding;

            public override void WriteLine(string value)
            {
                if (value == null || !value.StartsWith("BUILD SLOT skipped", StringComparison.Ordinal)) _inner.WriteLine(_what + ": " + value);
            }
        }

        [DllImport("libc", EntryPoint = "geteuid")]
        private static extern uint GetEffectiveUserId();
    }
}
