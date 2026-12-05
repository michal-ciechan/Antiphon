using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.TestSupport;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Antiphon.E2E.Fixtures;

/// <summary>Real Program/runner/queue/native FakeGrok. The parent owns resources across child server death.</summary>
public sealed partial class LandDeliveryFixture : IAsyncDisposable
{
    // ConPtyRedistributable stages win-x64 only and the fixture stages fakegrok.exe; a Linux variant is unbuilt.
    private const string NativeWindowsReason = "CARD-0588: the C467 land-delivery fixture drives the native fakegrok.exe through the shipped Windows ConPTY pair.";
    public string Root { get; } = Path.Combine(AntiphonAppFixture.FindRepositoryRoot(), ".antiphon", "acceptance", "card-0467", Guid.NewGuid().ToString("N"));
    private readonly string _suffix = "";
    private readonly bool _shared;
    private readonly string? _inheritedHangfire;
    public LandDeliveryFixture()
    {
        // Program reads this while registering services, before WAF's late configuration.
        // C467LandDelivery serializes these fixtures; children inherit the same owned setting.
        _inheritedHangfire = Environment.GetEnvironmentVariable("Hangfire__ServerEnabled");
        Environment.SetEnvironmentVariable("Hangfire__ServerEnabled", "false");
    }
    internal LandDeliveryFixture(LandDeliveryFixture owner)
    { Root = owner.Root; _app = owner._app; _suffix = "-second"; _shared = true; }
    public string Repository => Path.Combine(Root, "repo" + _suffix);
    public string Source => Path.Combine(Root, "trees", "source" + _suffix);
    public string Remote => Path.Combine(Root, "remote" + _suffix + ".git");
    private string CallerDirectory => Path.Combine(Root, "caller" + _suffix);
    public Guid TaskId { get; } = Guid.NewGuid();
    public IServiceProvider Services => _app.Services;
    public Guid CallerId { get; private set; }
    public string SourceSha { get; private set; } = "";
    public TimeSpan InterruptedAttemptAge { get; private set; }
    private string _token = "";
    private AntiphonAppFixture _app = null!;
    private HttpClient _http = null!;
    private Process? _child;
    private Task<string>? _childOut, _childError;
    private string _connection = "";
    private string _address = "";
    private bool _hostSuspended;
    private bool _useShortInterruptedAttemptGuard;

    public async Task InitializeAsync(bool busy = false, string cut = "none", bool dispatch = false,
        string completionForm = "raw", bool useShortInterruptedAttemptGuard = false)
    {
        NativeWindowsGate.Require(NativeWindowsReason);
        _useShortInterruptedAttemptGuard = useShortInterruptedAttemptGuard;
        ConPtyRedistributable.TryLocate(out _, out var why).ShouldBeTrue(why);
        File.Exists(Path.Combine(AppContext.BaseDirectory, "fakegrok", "fakegrok.exe")).ShouldBeTrue("native FakeGrok must be staged");
        Directory.CreateDirectory(Repository);
        Directory.CreateDirectory(CallerDirectory);
        if (dispatch) await File.WriteAllTextAsync(Path.Combine(Root, "dispatch-task.txt"), TaskId.ToString("N"));
        await GitAsync(Repository, "init", "-b", "master");
        await GitAsync(Repository, "config", "core.longpaths", "true");
        await GitAsync(Root, "init", "--bare", Remote);
        await GitAsync(Remote, "config", "core.longpaths", "true");
        await File.WriteAllTextAsync(Path.Combine(Repository, ".gitignore"), ".antiphon/\nbin/\nobj/\n");
        await File.WriteAllTextAsync(Path.Combine(Repository, "Owned.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup></Project>");
        await File.WriteAllTextAsync(Path.Combine(Repository, "Seed.cs"), "public class Seed {}\n");
        await GitAsync(Repository, "add", ".");
        await GitAsync(Repository, "commit", "-m", "owned seed");
        await GitAsync(Repository, "remote", "add", "origin", Remote);
        await GitAsync(Repository, "push", "-u", "origin", "master");
        await GitAsync(Repository, "worktree", "add", "-b", "c467-source", Source);
        await File.WriteAllTextAsync(Path.Combine(Source, "Feature.cs"), "public class Feature {}\n");
        await GitAsync(Source, "add", ".");
        await GitAsync(Source, "commit", "-m", "owned feature");
        SourceSha = (await GitAsync(Source, "rev-parse", "HEAD")).Trim();
        await GitAsync(Source, "push", "origin", "HEAD:refs/heads/c467-source");
        if (!_shared)
        {
            _app = new AntiphonAppFixture {
                LandDelivery = new(Root, cut, completionForm, useShortInterruptedAttemptGuard),
                UsePrebuiltFrontend = true,
                DiagnosticsDirectory = Path.Combine(Root, "server-logs")
            };
            await _app.InitializeAsync();
        }
        _app.EnsureSessionRunnerReachable();
        AssertNoMaintenanceServer(_app.Services);
        new Uri(_app.OwnedRunnerUrl).Port.ShouldNotBe(17204);
        _connection = _app.OwnedDatabase;
        _address = _app.BaseAddress;
        _http = new HttpClient { BaseAddress = new Uri(_address) };
        var settings = _app.Services.GetRequiredService<IOptions<DelegationSettings>>().Value;
        settings.ApiBaseUrl = _address;
        if (_shared)
            settings.AllowedRoots = [.. settings.AllowedRoots, Repository, Source];
        else
            settings.AllowedRoots.ShouldBe(new[] { Repository, Source });
        var verification = _app.Services.GetRequiredService<IOptions<SupervisionSettings>>().Value.DeliveryVerification;
        verification.Enabled.ShouldBeTrue(); verification.TranscriptConfirmEnabled.ShouldBeTrue();
        InterruptedAttemptAge = TimeSpan.FromSeconds(Math.Max(0, verification.TranscriptConfirmTimeoutSeconds)
            + Math.Max(0, verification.PostFailureConfirmGraceSeconds)
            + Math.Max(0, verification.UnobservableBaselineConfirmClockToleranceSeconds));
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.AgentTuiProfiles.ExecuteUpdateAsync(s => s.SetProperty(p => p.IsDefault, false));
            var agent = new Agent { Id = Guid.NewGuid(), Name = "C467 owned caller", Slug = "c467-" + Guid.NewGuid().ToString("N"),
                Kind = AgentKind.Grok, WorkingDirectory = CallerDirectory, AlwaysOn = false, AutoCompactEnabled = false,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            db.Agents.Add(agent);
            await db.SaveChangesAsync();
            var started = await scope.ServiceProvider.GetRequiredService<AgentControlService>().StartAsync(agent.Id,
                new(Prompt: busy ? "[c467-busy] hold this owned turn" : "C467 caller ready", IgnoreSubscriptionQuota: true), CancellationToken.None);
            CallerId = Guid.Parse(started.PersistentSessionId!);
        }
        await UntilAsync(async () => {
            await using var db = CreateContext();
            if (!await db.AgentSessions.AnyAsync(s => s.Id == CallerId && s.InteractiveLaunchCompletedAt != null)) return false;
            return busy ? await db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == CallerId && t.Kind == TranscriptKinds.UserPrompt)
                && File.Exists(Path.Combine(Root, "caller-busy.held"))
                : await db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == CallerId && t.Kind == TranscriptKinds.TurnEnd)
                    && !await SessionMessageQueueService.IsWorkingAsync(db, CallerId, CancellationToken.None);
        }, "native caller ready", 120);
        await using (var db = CreateContext())
        {
            var (token, hash) = AgentTaskService.NewToken(); _token = token;
            var session = await db.AgentSessions.SingleAsync(s => s.Id == CallerId);
            session.DelegationTokenHash = hash;
            if (!dispatch) db.AgentTasks.Add(new AgentTask { Id = TaskId, RootTaskId = TaskId, Title = "C467 real Land delivery", Goal = "owned fixture",
                Role = AgentTaskRole.Code, Kind = AgentTaskKind.Worker, Workspace = WorkspaceMode.Worktree, Status = AgentTaskStatus.Succeeded,
                WorkingDirectory = Source, RepoPath = Repository, WorktreePath = Source, WorktreeBranch = "c467-source",
                ReplyTo = AgentTaskReplyTo.Session, ParentSessionId = CallerId, CreatedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        await File.WriteAllTextAsync(Path.Combine(Root, "identities" + _suffix + ".json"), JsonSerializer.Serialize(new {
            taskId = TaskId, callerId = CallerId, sourceSha = SourceSha, serverMvid = typeof(Program).Assembly.ManifestModule.ModuleVersionId,
            runner = _app.OwnedRunnerUrl, runnerDirectory = _app.OwnedRunnerDirectory, server = _address,
            fakeHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "fakegrok", "fakegrok.dll")))) }));
        using var runnerIdentity = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_app.OwnedRunnerDirectory, "runner.json")));
        using var ownedRunner = Process.GetProcessById(runnerIdentity.RootElement.GetProperty("Pid").GetInt32());
        string.Equals(Path.GetFullPath(ownedRunner.MainModule!.FileName), Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Antiphon.SessionRunner.exe")),
            StringComparison.OrdinalIgnoreCase).ShouldBeTrue();
        await File.WriteAllTextAsync(Path.Combine(Root, "loaded-runner" + _suffix + ".json"), JsonSerializer.Serialize(new {
            pid = ownedRunner.Id, started = ownedRunner.StartTime.ToUniversalTime(), binary = ownedRunner.MainModule.FileName,
            sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Antiphon.SessionRunner.dll")))) }));
    }

    public AppDbContext CreateContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(_connection).Options);
    public async Task<AttentionDto> AttentionAsync()
    {
        var result = await _http.GetFromJsonAsync<AttentionDto>("/api/attention", new JsonSerializerOptions(JsonSerializerDefaults.Web) {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } });
        await File.WriteAllTextAsync(Path.Combine(Root, $"attention-{Guid.NewGuid():N}.json"), JsonSerializer.Serialize(result));
        return result!;
    }
    public int PublicationMutationCount()
        => Directory.GetFiles(Root, "protocol-git-*.json").Count(path => {
            using var data = JsonDocument.Parse(File.ReadAllText(path));
            var args = data.RootElement.GetProperty("arguments").EnumerateArray().Select(a => a.GetString()).ToArray();
            return args[0] == "push" || args.Contains("remove");
        });

    public async Task<Guid> RequestAsync(bool initial = true, string? expectedSha = null, Guid? reviewEvidenceId = null)
    {
        // The delegate command in process (it replaced scripts/delegate.ps1 in unit 28 of the 2026-11-22 plan).
        var args = new List<string> { "land", TaskId.ToString(), "--expected-source-sha", expectedSha ?? SourceSha };
        if (reviewEvidenceId is Guid evidence) args.AddRange(["--review-evidence-id", evidence.ToString("D")]);
        var (exitCode, output, stderr) = await DelegateCommand.RunAsync(_address, _token, null, [.. args]).WaitAsync(TimeSpan.FromSeconds(60));
        exitCode.ShouldBe(0, stderr);
        await File.WriteAllTextAsync(Path.Combine(Root, "script-acceptance.txt"), output);
        output.ShouldContain("Publication pending");
        await using var db = CreateContext();
        var request = await db.AgentTaskLandRequests.OrderByDescending(r => r.RequestedAt).FirstAsync(r => r.TaskId == TaskId);
        output.ShouldContain(request.Id.ToString());
        using var acceptance = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(Root, "http-202.json")));
        acceptance.RootElement.GetProperty("requestId").GetGuid().ShouldBe(request.Id);
        if (initial) (await db.AgentTaskLandings.CountAsync(o => o.TaskId == TaskId)).ShouldBe(0, "execution gate must hold until acceptance is observed");
        return request.Id;
    }
    public Task ReleaseExecutionAsync() => File.WriteAllTextAsync(Path.Combine(Root, "execute.release"), "release");
    public Task ReleaseBusyAsync() => File.WriteAllTextAsync(Path.Combine(Root, "caller-busy.release"), "release");
    public Task AdvanceLandClockAsync(int seconds) => File.WriteAllTextAsync(Path.Combine(Root, "land-clock-seconds.txt"), seconds.ToString());
    public Task ReleaseBoundaryAsync(string boundary) => File.WriteAllTextAsync(Path.Combine(Root, boundary + ".release"), "release");

    public async Task<string> StatusAsync()
    {
        var (exitCode, text, error) = await DelegateCommand.RunAsync(_address, _token, null, "status", TaskId.ToString()).WaitAsync(TimeSpan.FromSeconds(60));
        exitCode.ShouldBe(0, error);
        await File.AppendAllTextAsync(Path.Combine(Root, "status-polls.txt"), text + "\n");
        return text;
    }

    public async Task<AgentTaskLandNotification> ReceiptAsync(LandNotificationKind kind = LandNotificationKind.Outcome,
        Guid? requestId = null, Guid? notificationId = null, int seconds = 60)
    {
        AgentTaskLandNotification? result = null;
        try
        {
        await UntilProtocolAsync(async () => {
            await using var db = CreateContext();
            result = await db.AgentTaskLandNotifications.AsNoTracking().FirstOrDefaultAsync(n => n.TaskId == TaskId && n.Kind == kind && n.ConfirmedAt != null && (requestId == null || n.RequestId == requestId)
                && (notificationId == null || n.Id == notificationId));
            return result is not null;
        }, "complete native Land receipt", seconds);
        }
        catch (TimeoutException ex)
        {
            throw await ReceiptTimeoutAsync(ex, kind, requestId, notificationId);
        }
        await using var observer = CreateContext();
        var row = await observer.SessionQueuedMessages.SingleAsync(m => m.Id == result!.QueueMessageId);
        var prompt = await observer.TranscriptEntries.SingleAsync(p => p.AgentSessionId == CallerId && p.Sequence == result!.ConfirmingPromptSequence);
        prompt.Kind.ShouldBe(TranscriptKinds.UserPrompt);
        row.Body.ShouldBe(result!.Body);
        PromptSubmissionMatch.IsConfirmedBy(result.Body, prompt.Text!).ShouldBeTrue();
        PromptSubmissionMatch.IsCompleteIn(result.Body, prompt.Text!).ShouldBeTrue();
        if (row.LastDeliveryBaselineSequence is long floor) prompt.Sequence.ShouldBeGreaterThan(floor);
        else (prompt.Timestamp >= row.LastDeliveryStartedAt).ShouldBeTrue();
        await SnapshotAsync();
        return result!;
    }

    public async Task AssertRemoteAsync()
    {
        await GitAsync(Remote, "merge-base", "--is-ancestor", SourceSha, "refs/heads/master");
        await File.WriteAllTextAsync(Path.Combine(Root, "remote-containment.txt"), $"{SourceSha} refs/heads/master exit=0");
    }
    public async Task AssertOnePromptAsync(AgentTaskLandNotification note)
    {
        var scans = Directory.GetFiles(Root, "notification-scan-*.observation.json").Length;
        await UntilAsync(() => Task.FromResult(Directory.GetFiles(Root, "notification-scan-*.observation.json").Length >= scans + 2),
            "two additional completed notification scans");
        await using var db = CreateContext();
        var prompts = await db.TranscriptEntries.Where(p => p.AgentSessionId == CallerId && p.Kind == TranscriptKinds.UserPrompt && p.Text != null).ToListAsync();
        var header = note.Body.Split('\n')[0];
        prompts.Count(p => p.Text!.Contains(header)).ShouldBe(1);
        var native = (await ReadNativeLinesAsync()).Count(line => NativeUserText(line)?.Contains(header) == true);
        native.ShouldBe(1);
    }

    internal async Task<string[]> ReadNativeLinesAsync()
    {
        var paths = Directory.EnumerateFiles(Path.Combine(Root, "native"), "updates.jsonl", SearchOption.AllDirectories);
        var files = await Task.WhenAll(paths.Select(path => LiveFixtureText.ReadCompleteLinesWithRetryAsync(path)));
        return files.SelectMany(lines => lines).ToArray();
    }

    // The native log escapes non-ASCII (a Review header's "·" is ·), so match the decoded text.
    private static string? NativeUserText(string line)
    {
        if (!line.Contains("user_message_chunk", StringComparison.Ordinal)) return null;
        using var record = JsonDocument.Parse(line);
        var update = record.RootElement.GetProperty("params").GetProperty("update");
        return update.GetProperty("sessionUpdate").GetString() == "user_message_chunk"
            ? update.GetProperty("content").GetProperty("text").GetString()
            : null;
    }

    public sealed record EarlyRecoveryScan(Guid SessionId, Guid MessageId, int Attempts,
        DateTime AttemptStartedAt, DateTime ScanAt);

    public async Task UseChildAsync(string cut, EarlyRecoveryScan? earlyRecovery = null)
    {
        if (!_hostSuspended) { await _app.SuspendLandHostAsync(); _hostSuspended = true; }
        if (_child is not null) await KillChildAsync();
        var ready = Path.Combine(Root, "child-" + Guid.NewGuid().ToString("N") + ".json");
        // Use this assembly's .NET/ASP.NET runtime graph. PowerShell's runtime cannot load the real Kestrel host.
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { typeof(LandDeliveryFixture).Assembly.Location, "--treenode-filter", "/*/*/AgentTaskLandDeliveryE2ETests/C467_V22*" }) start.ArgumentList.Add(arg);
        start.Environment["ANTIPHON_C467_CONNECTION"] = _connection;
        start.Environment["ANTIPHON_C467_CHILD"] = JsonSerializer.Serialize(new[] {
            Root, _app.OwnedRunnerUrl, cut, ready, _useShortInterruptedAttemptGuard.ToString(),
            JsonSerializer.Serialize(earlyRecovery)
        });
        using (Antiphon.Tests.TestHelpers.TestTrace.ChunkSpan("LandDeliveryFixture owned child launch"))
            _child = Process.Start(start)!;
        _childOut = _child.StandardOutput.ReadToEndAsync(); _childError = _child.StandardError.ReadToEndAsync();
        await UntilAsync(() => Task.FromResult(File.Exists(ready) || _child.HasExited), "owned child startup", 120);
        _child.HasExited.ShouldBeFalse(_child.HasExited ? await _childError : "");
        using var identity = JsonDocument.Parse(await LiveFixtureText.ReadWithRetryAsync(ready));
        identity.RootElement.GetProperty("pid").GetInt32().ShouldBe(_child.Id);
        identity.RootElement.GetProperty("mvid").GetGuid().ShouldBe(typeof(Program).Assembly.ManifestModule.ModuleVersionId);
        _address = identity.RootElement.GetProperty("address").GetString()!;
        _http.Dispose(); _http = new HttpClient { BaseAddress = new Uri(_address) };
    }

    public static async Task RunChildAsync(string root, string runner, string cut, string ready,
        bool useShortInterruptedAttemptGuard, EarlyRecoveryScan? earlyRecovery)
    {
        var connection = Environment.GetEnvironmentVariable("ANTIPHON_C467_CONNECTION") ?? throw new InvalidOperationException("Missing owned database");
        var clock = earlyRecovery is null ? null : new LandDeliveryOptions.RecoveryClock(earlyRecovery.ScanAt);
        var factory = new AntiphonAppFixture.KestrelWebApplicationFactory(null, connection, false, root,
            Path.Combine(root, "child-logs"), runner,
            land: new(root, cut, UseShortInterruptedAttemptGuard: useShortInterruptedAttemptGuard, QueueClock: clock));
        try { factory.CreateClient(); } catch when (factory.KestrelHost is not null) { }
        var host = factory.KestrelHost ?? throw new InvalidOperationException("No real child host");
        AssertNoMaintenanceServer(host.Services);
        var address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var settings = host.Services.GetRequiredService<IOptions<DelegationSettings>>().Value;
        settings.ApiBaseUrl = address;
        settings.AllowedRoots.ShouldBe(new[] { Path.Combine(root, "repo"), Path.Combine(root, "trees", "source") });
        if (earlyRecovery is { } scan)
        {
            var queue = host.Services.GetRequiredService<SessionMessageQueueService>();
            await queue.FlushStrandedQueuesAsync(CancellationToken.None);
            await queue.FlushIfIdleAsync(scan.SessionId, CancellationToken.None);
            await using var scope = host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == scan.MessageId);
            row.Status.ShouldBe(QueuedMessageStatus.Sent);
            row.DeliveryVerdict.ShouldBeNull();
            row.DeliveryAttempts.ShouldBe(scan.Attempts);
            row.LastDeliveryStartedAt.ShouldBe(scan.AttemptStartedAt);
            (await db.AgentIncidents.AnyAsync(i => i.SessionId == scan.SessionId
                && i.FailureReason == "input-delivery-unknown" && i.CreatedAt >= scan.AttemptStartedAt))
                .ShouldBeFalse("a recovery scan one second before eligibility must not classify the attempt");
            await File.WriteAllTextAsync(Path.Combine(root, "early-recovery-scan.json"), JsonSerializer.Serialize(scan));
            clock!.Resume();
        }
        Antiphon.Tests.TestHelpers.TestTrace.FlushLocal();
        await File.WriteAllTextAsync(ready + ".tmp", JsonSerializer.Serialize(new { address, pid = Environment.ProcessId, mvid = typeof(Program).Assembly.ManifestModule.ModuleVersionId }));
        File.Move(ready + ".tmp", ready);
        await Task.Delay(Timeout.Infinite);
    }

    public async Task KillChildAsync()
    {
        if (_child is null) return;
        if (!_child.HasExited) _child.Kill(entireProcessTree: false);
        using (Antiphon.Tests.TestHelpers.TestTrace.ChunkSpan("LandDeliveryFixture owned child wait"))
            await _child.WaitForExitAsync();
        await File.WriteAllTextAsync(Path.Combine(Root, "child-" + _child.Id + ".stdout.log"), await _childOut!);
        await File.WriteAllTextAsync(Path.Combine(Root, "child-" + _child.Id + ".stderr.log"), await _childError!);
        _child.Dispose(); _child = null;
    }

    public async Task SnapshotAsync()
    {
        await using var db = CreateContext();
        await File.WriteAllTextAsync(Path.Combine(Root, "delivery-evidence.json"), JsonSerializer.Serialize(new {
            requests = await db.AgentTaskLandRequests.AsNoTracking().Where(r => r.TaskId == TaskId).ToListAsync(),
            operations = await db.AgentTaskLandings.AsNoTracking().Where(o => o.TaskId == TaskId).ToListAsync(),
            events = await db.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == TaskId).Select(e => new { e.Id, e.Type, e.LandRequestId, e.LandingOperationId, e.At }).ToListAsync(),
            notifications = await db.AgentTaskLandNotifications.AsNoTracking().Where(n => n.TaskId == TaskId).ToListAsync(),
            intents = await db.AgentTaskDispatchWarningIntents.AsNoTracking().Where(i => i.TaskId == TaskId).ToListAsync(),
            queue = await db.SessionQueuedMessages.AsNoTracking().Where(m => m.SourceTaskId == TaskId).ToListAsync(),
            prompts = await db.TranscriptEntries.AsNoTracking().Where(p => p.AgentSessionId == CallerId && p.Kind == TranscriptKinds.UserPrompt).ToListAsync(),
            review = await CaptureReviewDeliveryStateAsync(db) }));
        File.Copy(Path.Combine(Root, "delivery-evidence.json"), Path.Combine(Root, $"delivery-evidence-{TaskId:N}-{Guid.NewGuid():N}.json"));
    }
    public async Task ArrangeOutcomeAsync(string outcome)
    {
        if (outcome == "already-present") await GitAsync(Source, "push", "origin", "HEAD:refs/heads/master");
        if (outcome is "residue-cleanup" or "retained-evidence")
        {
            // Ordinary .antiphon spill is retained evidence. Deliverables remain protected
            // and exercise the residue/retry contract without overriding cleanup policy.
            var directory = outcome == "residue-cleanup"
                ? Path.Combine(Source, ".antiphon", "deliverables") : Path.Combine(Source, ".antiphon");
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(Path.Combine(directory, "valuable.txt"), "owned user residue");
        }
        if (outcome == "preoperation-refusal")
        {
            await using var db = CreateContext();
            await db.AgentTasks.Where(t => t.Id == TaskId).ExecuteUpdateAsync(s => s.SetProperty(t => t.WorktreeBranch, (string?)null));
        }
        if (outcome == "execution-exception")
        {
            var notARepo = Path.Combine(Path.GetTempPath(), "antiphon-c498-not-a-repo-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(notARepo);
            await using var db = CreateContext();
            await db.AgentTasks.Where(t => t.Id == TaskId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RepoPath, notARepo));
        }
        if (outcome == "operation-refusal")
            await File.WriteAllTextAsync(Path.Combine(Remote, "hooks", "pre-receive"), "#!/bin/sh\nexit 1\n");
        if (outcome == "conflict")
        {
            await File.WriteAllTextAsync(Path.Combine(Source, "Seed.cs"), "public class Seed { public int Source; }\n");
            await GitAsync(Source, "add", "."); await GitAsync(Source, "commit", "-m", "source conflict");
            SourceSha = (await GitAsync(Source, "rev-parse", "HEAD")).Trim();
            await GitAsync(Source, "push", "origin", "HEAD:refs/heads/c467-source");
            await File.WriteAllTextAsync(Path.Combine(Repository, "Seed.cs"), "public class Seed { public int Target; }\n");
            await GitAsync(Repository, "add", "."); await GitAsync(Repository, "commit", "-m", "target conflict");
            await GitAsync(Repository, "push", "origin", "master");
        }
    }
    public static Task UntilAsync(Func<Task<bool>> predicate, string evidence, int seconds = 60,
        Func<long>? progress = null, int capSeconds = 600, TimeProvider? clock = null)
        => ProgressAwareWait.UntilAsync(predicate, evidence, seconds, progress, capSeconds, clock);

    // Committed protocol Git and land-verifier records (LandVerifierEvidence): the verifier's build runs no protocol Git.
    public long ProtocolProgress() => Directory.GetFiles(Root, "protocol-git-*.json").LongLength
        + Directory.GetFiles(Root, "protocol-verify-*.json").LongLength;

    /// <summary>
    /// C459 busy-caller gate. Completed protocol-git records renew the 60 s quiet window, up to the
    /// 600 s cap. A land that stops emitting them still fails one quiet window later, and the
    /// timeout names the recipient hold, the last Git record and a safe log tail.
    /// </summary>
    public async Task WaitForBusyCallerQueuedOutcomeAsync(Func<Task<bool>>? queued = null, int quietSeconds = 60,
        TimeProvider? clock = null, Func<CancellationToken, Task<string>>? producerState = null)
    {
        queued ??= QueuedOutcomeAsync;
        try
        {
            await UntilProtocolAsync(queued, "busy caller has queued outcome", quietSeconds, clock);
        }
        catch (TimeoutException ex)
        {
            throw await ReceiptTimeoutAsync(ex, LandNotificationKind.Outcome, null, null, producerState, "queued-outcome");
        }
    }

    private async Task<bool> QueuedOutcomeAsync()
    {
        await using var db = CreateContext();
        return await db.AgentTaskLandNotifications.AnyAsync(n =>
            n.TaskId == TaskId && n.Kind == LandNotificationKind.Outcome && n.QueueMessageId != null);
    }

    public async Task UntilProtocolAsync(Func<Task<bool>> predicate, string evidence, int quietSeconds = 60,
        TimeProvider? clock = null)
    {
        var started = DateTime.UtcNow;
        var before = ProtocolProgress();
        var outcome = "satisfied";
        try { await UntilAsync(predicate, evidence, quietSeconds, ProtocolProgress, clock: clock); }
        catch (TimeoutException) { outcome = "timeout"; throw; }
        finally
        {
            var elapsed = (DateTime.UtcNow - started).TotalSeconds;
            await File.WriteAllTextAsync(Path.Combine(Root, $"wait-{Guid.NewGuid():N}.json"), JsonSerializer.Serialize(new {
                evidence, outcome, quietSeconds, elapsedSeconds = elapsed, protocolGitBefore = before,
                protocolGitAfter = ProtocolProgress(), renewed = elapsed > quietSeconds }));
        }
    }
    private async Task<string> GitAsync(string cwd, params string[] args)
    {
        using var span = Antiphon.Tests.TestHelpers.TestTrace.ChunkSpan("LandDeliveryFixture git process and wait");
        var start = new ProcessStartInfo("git") { WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-c", "user.name=C467", "-c", "user.email=c467@example.invalid" }.Concat(args)) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await File.AppendAllTextAsync(Path.Combine(Root, "git-trace.txt"), $"{cwd}: {string.Join(' ', args)} exit={process.ExitCode}\n");
        process.ExitCode.ShouldBe(0, await error);
        return await output;
    }
    public async ValueTask DisposeAsync()
    {
        try
        {
            try { if (!string.IsNullOrEmpty(_connection)) await SnapshotAsync(); }
            catch (Exception ex) { await File.WriteAllTextAsync(Path.Combine(Root, "snapshot-failure.txt"), ex.GetType().Name + ": " + ex.Message); }
            await KillChildAsync();
            if (_app is not null && !_shared) await _app.DisposeAsync();
            _http?.Dispose();
        }
        finally
        {
            if (!_shared) Environment.SetEnvironmentVariable("Hangfire__ServerEnabled", _inheritedHangfire);
        }
        // Evidence, owned repository and native input records are intentionally retained.
    }

    private static void AssertNoMaintenanceServer(IServiceProvider services) =>
        services.GetServices<IHostedService>().ShouldNotContain(s =>
            (s.GetType().Namespace ?? "").StartsWith("Hangfire", StringComparison.Ordinal));
}
