using System.Net;
using System.Text;
using System.Text.Json;
using Antiphon.Nightly;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-1960 W-A4, W-A5. The <c>release</c> verb of the workspace-slots command (Antiphon.Nightly.WorkspaceSlots, which replaced
/// scripts/workspace-slots.ps1 in unit 21 of the 2026-11-22 plan), run in process on its production HTTP transport against a
/// stub API: it posts the disposition, reason and requester to the quarantine release route with the operator token (never
/// printed), maps the runner's outcome to the exit code, and refuses usage errors with exit 2 before any request. The cold reset
/// runs on a recording transport.
/// </summary>
[Category("Integration")]
public sealed class C1960WorkspaceSlotsScriptTests
{
    private const string DirId = "0123456789ab";

    [Test]
    [Arguments("release", "missing")]
    [Arguments("release", "empty")]
    [Arguments("release", "whitespace")]
    [Arguments("cold-reset", "missing")]
    [Arguments("cold-reset", "empty")]
    [Arguments("cold-reset", "whitespace")]
    public async Task Token_file_errors_exit_2_before_any_request(string verb, string shape)
    {
        using var server = new StubApi((200, "{}"));
        using var token = new TokenFile();
        if (shape == "missing")
            File.Delete(token.Path);
        else
            File.WriteAllText(token.Path, shape == "empty" ? "" : " \r\n\t ");
        File.Exists(token.Path).ShouldBe(shape != "missing");
        if (shape != "missing")
            File.ReadAllText(token.Path).ShouldBe(shape == "empty" ? "" : " \r\n\t ");

        string[] args = verb == "release"
            ? [verb, "--runner", "fixture-runner", "--dir-id", DirId, "--disposition", "Pushed", "--reason", "published"]
            : [verb, "--runner", "fixture-runner", "--slot", "ws-01", "--reason", "stale output"];
        var run = await RunAsync(server, token, args);

        run.ExitCode.ShouldBe(2, run.Output);
        server.Requests.ShouldBe(0, "an unavailable credential must stop before contacting the API");
        run.Output.ShouldContain(shape == "missing"
            ? "Operator token file not found at " + token.Path
            : "Operator token file at " + token.Path + " is empty.");
        run.Output.ShouldNotContain(token.Value, Case.Insensitive);
    }

    [Test]
    [Arguments("removed", 0)]
    [Arguments("refused", 1)]
    [Arguments("removal_failed", 1)]
    [Arguments("http-409", 1)]
    public async Task Release_posts_body_and_maps_outcomes(string answer, int exitCode)
    {
        // W-A4. Exit 0 only when the runner removed the directory.
        using var server = new StubApi(answer == "http-409"
            ? (409, """{"error":"workspace_slot_quarantine_conflict","detail":"not open"}""")
            : (200, JsonSerializer.Serialize(new
            {
                dirId = DirId,
                outcome = answer,
                detail = answer == "removed" ? null : "dirty: ?? work.txt",
            })));
        using var token = new TokenFile();
        var run = await RunAsync(server, token, "release", "--runner", "server2", "--dir-id", DirId,
            "--disposition", "acceptloss", "--reason", "diff kept", "--requester", "orchestrator");

        run.ExitCode.ShouldBe(exitCode, run.Output);
        server.Requests.ShouldBe(1, run.Output);
        server.LastMethod.ShouldBe("POST");
        server.LastPath.ShouldBe("/api/session-runners/server2/workspace-slots/quarantine/" + DirId + "/release");
        server.LastOperatorToken.ShouldBe(token.Value);
        var body = server.LastBody.ShouldNotBeNull().RootElement;
        body.GetProperty("disposition").GetString().ShouldBe("AcceptLoss", "the canonical spelling is sent");
        body.GetProperty("reason").GetString().ShouldBe("diff kept");
        body.GetProperty("requester").GetString().ShouldBe("orchestrator");
        if (answer == "http-409")
            run.Output.ShouldContain("runner=server2 dir=" + DirId + " failed");
        else
            run.Output.ShouldContain("runner=server2 dir=" + DirId + " outcome=" + answer);
        if (answer is "refused" or "removal_failed")
            run.Output.ShouldContain("dirty: ?? work.txt");
        run.Output.ShouldNotContain(token.Value, Case.Insensitive);
    }

    [Test]
    [Arguments("all-runners")]
    [Arguments("slot")]
    [Arguments("missing-dirid")]
    public async Task Release_usage_errors_exit_2_and_file_is_ascii(string shape)
    {
        // W-A5. A usage error exits 2 and sends nothing. The source stays ASCII (scripts/lib is ASCII-only).
        using var server = new StubApi((200, """{"dirId":"0123456789ab","outcome":"removed"}"""));
        using var token = new TokenFile();
        string[] args = shape switch
        {
            "all-runners" => ["release", "--all-runners", "--dir-id", DirId, "--disposition", "Pushed", "--reason", "published"],
            "slot" => ["release", "--runner", "server2", "--slot", "ws-01", "--dir-id", DirId, "--disposition", "Pushed", "--reason", "published"],
            _ => ["release", "--runner", "server2", "--disposition", "Pushed", "--reason", "published"],
        };
        var run = await RunAsync(server, token, args);

        run.ExitCode.ShouldBe(2, run.Output);
        run.Output.ShouldContain("workspace_slots_target:");
        server.Requests.ShouldBe(0, "a usage error sends nothing");
        run.Output.ShouldNotContain(token.Value, Case.Insensitive);
        var bytes = File.ReadAllBytes(SourcePath);
        var firstNonAscii = Array.FindIndex(bytes, static b => b > 127);
        firstNonAscii.ShouldBe(-1, $"WorkspaceSlots.cs has a non-ASCII byte at offset {firstNonAscii}");
    }

    // Every form that names not exactly one slot of one runner is refused before a token is read.
    [Test]
    [Arguments("--all-runners")]
    [Arguments("--all-runners --slot ws-01")]
    [Arguments("--runner server2")]
    [Arguments("--runner server2 --all-runners --slot ws-01")]
    [Arguments("--runner server2,desktop --slot ws-01")]
    [Arguments("--runner * --slot ws-01")]
    [Arguments("--slot ws-01")]
    [Arguments("--runner server2 --slot all")]
    [Arguments("--runner server2 --slot *")]
    [Arguments("--runner server2 --slot ws-01,ws-02")]
    [Arguments("--runner server2 --slot ws-01,ws-01")]
    public void Cold_reset_without_one_runner_and_one_slot_is_refused(string target)
    {
        var refusal = Should.Throw<NightlyUsageException>(() => WorkspaceSlotsOptions.Parse(
            ["cold-reset", .. target.Split(' '), "--reason", "rc qualification"], null, null, "unused", null));

        refusal.Message.ShouldContain("workspace_slots_target:");
        refusal.Message.ShouldContain("exactly one slot: --runner <id> --slot <ws-NN>");
        refusal.Message.ShouldContain("delegate create --cold-workspace");
    }

    [Test]
    public void Cold_reset_sends_the_named_slot_and_prints_its_outcome()
    {
        var run = RunColdReset("server2", "4242");

        run.Exit.ShouldBe(0, run.Output);
        run.Output.ShouldBe("""
            runner=server2 request=r-1
              ws-03 cold_reset
            runner=server2 quarantined=0 open=unknown

            """.Replace("\r\n", "\n"));
        run.Http.Calls.Select(call => call.Method + " " + call.Path).ShouldBe([
            "POST /api/session-runners/server2/workspace-slots/cold-reset",
            "GET /api/session-runners"]);
        run.Http.Calls.ShouldAllBe(call => call.Headers["X-Antiphon-Operator-Token"] == run.Token);
        using var body = JsonDocument.Parse(run.Http.Calls[0].Body!);
        body.RootElement.GetProperty("all").GetBoolean().ShouldBeFalse();
        body.RootElement.GetProperty("slots").EnumerateArray().Select(slot => slot.GetString()).ShouldBe(["ws-03"]);
        body.RootElement.GetProperty("requester").GetString().ShouldBe("task 4242");
    }

    // The command answers for the slot it was given: an unknown slot, no answer or an answer for another slot is a failure.
    [Test]
    [Arguments("""{"slotId":"ws-03","outcome":"pending"}""", 0)]
    [Arguments("""{"slotId":"ws-03","outcome":"duplicate"}""", 0)]
    [Arguments("""{"slotId":"ws-03","outcome":"unknown"}""", 1)]
    [Arguments("""{"slotId":"ws-03","outcome":"quarantined"}""", 1)]
    [Arguments("""{"slotId":"ws-01","outcome":"cold_reset"}""", 1)]
    [Arguments("", 1)]
    public void Cold_reset_exits_0_only_when_the_named_slot_was_accepted(string answer, int exit)
    {
        var run = RunColdReset("server2", null, answer);

        run.Exit.ShouldBe(exit, run.Output);
    }

    [Test]
    public void Cold_reset_of_a_retired_runner_reports_the_failure()
    {
        var run = RunColdReset("former", null);

        run.Http.Calls.Select(call => call.Method + " " + call.Path).ShouldBe(["POST /api/session-runners/former/workspace-slots/cold-reset"]);
        run.Exit.ShouldBe(1, run.Output);
        run.Output.ShouldContain("runner=former failed: HTTP 503");
        run.Output.ShouldContain("phone_home_unavailable");
        using var body = JsonDocument.Parse(run.Http.Calls[0].Body!);
        body.RootElement.GetProperty("requester").GetString().ShouldBe("workspace-slots.ps1", "the default requester is the script's label");
    }

    private static (int Exit, string Output, RecordingOperatorHttp Http, string Token) RunColdReset(string runner, string? taskId,
        string answer = """{"slotId":"ws-03","outcome":"cold_reset"}""")
    {
        using var token = new TokenFile();
        var http = new RecordingOperatorHttp(call => call.Method == "GET"
            ? new(200, """[{"runnerId":"server2","features":["workspaceSlotV1"]}]""")
            : call.Path.Contains("/former/", StringComparison.Ordinal)
                ? new(503, """{"code":"phone_home_unavailable"}""")
                : new(200, """{"requestId":"r-1","slots":[""" + answer + "]}"));
        var output = new StringWriter();
        var options = WorkspaceSlotsOptions.Parse(["cold-reset", "--runner", runner, "--slot", "ws-03", "--reason", "stale output"], null, null, token.Path, taskId);
        var exit = WorkspaceSlots.Run(options, NightlyHost.Production(output, output), new System.IO.Abstractions.FileSystem(), http.Transport);
        return (exit, output.ToString().Replace("\r\n", "\n"), http, token.Value);
    }

    private static string SourcePath => Path.Combine(DockerStackDocuments.RepoRoot, "scripts", "lib", "Antiphon.Nightly", "WorkspaceSlots.cs");

    // The command as the CLI runs it: ANTIPHON_API the stub, the token file, no task token or task id; a usage error is exit 2.
    private static async Task<(int ExitCode, string Output)> RunAsync(StubApi server, TokenFile token, params string[] args)
    {
        var output = new StringWriter();
        try
        {
            var options = WorkspaceSlotsOptions.Parse(args, server.BaseUrl.TrimEnd('/'), "", token.Path, "");
            var exit = await Task.Run(() => WorkspaceSlots.Run(options, NightlyHost.Production(output, output), new System.IO.Abstractions.FileSystem(),
                NightlyReport.HttpTransport(timeout: TimeSpan.FromSeconds(50))));
            return (exit, output.ToString());
        }
        catch (NightlyUsageException e)
        {
            return (2, output + e.Message);
        }
    }

    private sealed class TokenFile : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("c1960-operator-").FullName;

        public TokenFile()
        {
            Path = System.IO.Path.Combine(_directory, "operator-token");
            File.WriteAllText(Path, Value + "\n");
        }

        public string Path { get; }
        public string Value { get; } = Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant();

        public void Dispose()
        {
            try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class StubApi : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _pump;
        private readonly (int Status, string Json) _answer;

        public StubApi((int Status, string Json) answer)
        {
            _answer = answer;
            BaseUrl = EphemeralHttpListener.BindLoopback(out _listener);
            _pump = Task.Run(PumpAsync);
        }

        public string BaseUrl { get; }
        public int Requests { get; private set; }
        public string? LastMethod { get; private set; }
        public string? LastPath { get; private set; }
        public string? LastOperatorToken { get; private set; }
        public JsonDocument? LastBody { get; private set; }

        private async Task PumpAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception) { return; }

                Requests++;
                LastMethod = context.Request.HttpMethod;
                LastPath = context.Request.Url?.AbsolutePath;
                LastOperatorToken = context.Request.Headers["X-Antiphon-Operator-Token"];
                using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
                {
                    var raw = await reader.ReadToEndAsync();
                    if (!string.IsNullOrWhiteSpace(raw))
                        LastBody = JsonDocument.Parse(raw);
                }

                var payload = Encoding.UTF8.GetBytes(_answer.Json);
                context.Response.StatusCode = _answer.Status;
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(payload);
                context.Response.Close();
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch (Exception) { }
            try { _pump.Wait(TimeSpan.FromSeconds(5)); } catch (Exception) { }
            _listener.Close();
            LastBody?.Dispose();
            _cts.Dispose();
        }
    }
}
