using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Antiphon.Tests.Review;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using Rig = Antiphon.Tests.Application.RemoteWorkspacePreparerFixture.Rig;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-1677 S2 CP-9. The server half of the /tmp sweep against the scripted phone-home peer (shared Postgres,
/// isolated schema): <c>TempSweep:Enabled=false</c> sends nothing, an enabled sweep defaults to DryRun and its
/// reply becomes Lane RunnerTemp rows, and <c>claude-scratch</c> is sent off by default (V-51, V-51b, V-51c).
/// The settings start from the shipped type defaults; only the retention runner list is set. Review 12ba9a25 D-2(c):
/// a runner without tempSweepV1 gets no sweep, Execute is sent only outside the preview route, and
/// <c>RunnerWorktreeRetention:Enabled=false</c> sends nothing.
/// </summary>
[Category("Integration")]
[Timeout(45_000)]
public sealed class C1677TempSweepServerTests
{
    private sealed class World : IAsyncDisposable
    {
        public Rig Rig { get; private init; } = null!;
        public RunnerWorktreeRetentionSettings Settings { get; private init; } = null!;
        public PhoneHomeTempSweepResponse Reply { get; set; } = new(TempSweepModes.DryRun, [], []);

        public static async Task<World> StartAsync(bool tempSweepV1 = true, bool evidenceRetentionV1 = false,
            RunnerWorktreeRetentionSettings? bound = null, bool debugEvidence = false)
        {
            var settings = bound ?? new RunnerWorktreeRetentionSettings();
            settings.PauseBetweenSeconds = 0;
            var features = new List<string> { RunnerCapabilityFeatures.WorkspaceRetentionV1 };
            if (tempSweepV1)
            {
                features.Add(RunnerCapabilityFeatures.TempSweepV1);
                features.Add(RunnerCapabilityFeatures.TempSweepAuthorityV1);
            }
            if (evidenceRetentionV1)
                features.Add(RunnerCapabilityFeatures.EvidenceRetentionV1);
            if (debugEvidence)
                features.Add(RunnerCapabilityFeatures.DebugEvidenceRetentionV1);
            var rig = await Rig.StartAsync(
                capabilities: new("InboxConhost", "inbox", "test", false,
                    Features: features,
                    VerificationCustodyBackend: null),
                runnerSettings: debugEvidence ? runner => runner.Limits = new PhoneHomeLimits(MaxInFlightRequests: 1) : null,
                configure: services =>
                {
                    services.AddSingleton<IOptionsMonitor<RunnerWorktreeRetentionSettings>>(new Monitor(settings));
                    services.AddSingleton<RunnerWorktreeRetentionTicks>();
                    services.AddScoped<Antiphon.Server.Application.Interfaces.IRunnerWorktreeRetentionStore, Antiphon.Server.Infrastructure.Data.RunnerWorktreeRetentionStore>();
                    services.AddScoped<RunnerWorktreeRetentionService>();
                });
            settings.Runners = [rig.RunnerId];
            var world = new World { Rig = rig, Settings = settings };
            rig.Peer.Reply = world.Answer;
            return world;
        }

        private PhoneHomeFrame? Answer(PhoneHomeFrame frame)
        {
            if (frame.Kind != PhoneHomeFrameKind.Request)
                return null;
            return frame.Operation switch
            {
                PhoneHomeOperation.WorkspaceRetentionInventory => Result(frame, new PhoneHomeWorkspaceRetentionInventoryResponse([], true)),
                PhoneHomeOperation.TempSweep => Result(frame, Reply),
                _ => null,
            };
        }

        public static PhoneHomeFrame Result(PhoneHomeFrame request, object payload) =>
            new(PhoneHomeFrameKind.Result, request.Epoch, request.RequestId, request.Operation,
                JsonSerializer.SerializeToElement(payload, PhoneHomeFraming.Json));

        public async Task TickAsync(string? previewRunner = null, CancellationToken ct = default)
        {
            (await RawTickAsync(previewRunner, ct)).ShouldHaveSingleItem().RunnerId.ShouldBe(Rig.RunnerId);
        }

        public async Task<IReadOnlyList<RunnerWorktreeRetentionService.TickResult>> RawTickAsync(
            string? previewRunner = null, CancellationToken ct = default)
        {
            using var scope = Rig.Provider.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<RunnerWorktreeRetentionService>().RunTickAsync(ct, previewRunner);
        }

        public int Requests() => Rig.Peer.Incoming.ToArray().Count(f => f.Kind == PhoneHomeFrameKind.Request);

        public List<PhoneHomeTempSweepRequest> Sweeps() =>
            Rig.Peer.Incoming.ToArray()
                .Where(f => f.Kind == PhoneHomeFrameKind.Request && f.Operation == PhoneHomeOperation.TempSweep)
                .Select(f => f.Payload!.Value.Deserialize<PhoneHomeTempSweepRequest>(PhoneHomeFraming.Json)!)
                .ToList();

        public int Inventories() =>
            Rig.Peer.Incoming.ToArray().Count(f => f.Kind == PhoneHomeFrameKind.Request
                && f.Operation == PhoneHomeOperation.WorkspaceRetentionInventory);

        public async Task<List<WorktreeResidueRunCandidate>> TempRowsAsync()
        {
            await using var db = Rig.NewDb();
            return await db.WorktreeResidueRunCandidates.AsNoTracking()
                .Where(r => r.Lane == RunnerWorktreeRetentionService.LaneTemp)
                .OrderBy(r => r.Path).ToListAsync();
        }

        public ValueTask DisposeAsync() => Rig.DisposeAsync();
    }

    private sealed class Monitor(RunnerWorktreeRetentionSettings value) : IOptionsMonitor<RunnerWorktreeRetentionSettings>
    {
        public RunnerWorktreeRetentionSettings CurrentValue => value;
        public RunnerWorktreeRetentionSettings Get(string? name) => value;
        public IDisposable? OnChange(Action<RunnerWorktreeRetentionSettings, string?> listener) => null;
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Debug_census_http_uses_machine_and_operator_credentials(bool githubSignIn, CancellationToken ct)
    {
        const string runner = "debug-census-fixture";
        var secret = Guid.NewGuid().ToString("N");
        await using var factory = new ReviewSignInApiTests.Factory();
        using var app = factory.WithWebHostBuilder(host => host.ConfigureTestServices(services =>
        {
            services.PostConfigure<ReviewSettings>(review =>
                review.Auth.Mode = githubSignIn ? ReviewAuthModes.GitHub : ReviewAuthModes.None);
            services.PostConfigure<PhoneHomeRunnerSettings>(phone =>
            {
                phone.Enabled = true;
                phone.AllowedRunnerId = runner;
                phone.SharedSecret = secret;
                phone.StandingAgentId = Guid.NewGuid();
                phone.HostWorkspaceRoot = Path.GetTempPath();
                phone.CallbackOrigin = "http://localhost";
                phone.Runners.Clear();
            });
        }));
        using var client = app.CreateClient();

        if (githubSignIn)
        {
            var ownerPath = $"/api/agent-tasks/retention-owner/{Guid.NewGuid():D}?runnerId={runner}&family=debug-task-evidence";
            using var anonymous = await client.GetAsync(ownerPath, ct);
            anonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            using var machineRequest = new HttpRequestMessage(HttpMethod.Get, ownerPath);
            machineRequest.Headers.Add(PhoneHomeProtocol.SecretHeader, secret);
            using var machine = await client.SendAsync(machineRequest, ct);
            machine.StatusCode.ShouldBe(HttpStatusCode.OK);
            return;
        }

        var route = $"/api/agent-tasks/worktree-residue/runner-retention/{runner}/preview?debugEvidence=true";
        var (token, hash) = AgentTaskService.NewToken();
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var taskId = Guid.NewGuid();
        db.AgentTasks.Add(new AgentTask
        {
            Id = taskId, RootTaskId = taskId, Title = "Census credential control", Goal = "Fixture",
            WorkingDirectory = Path.GetTempPath(), TokenHash = hash, Status = AgentTaskStatus.Working,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(ct);

        using var taskRequest = new HttpRequestMessage(HttpMethod.Post, route);
        taskRequest.Headers.Add(AgentTaskEndpoints.TokenHeader, token);
        using var task = await client.SendAsync(taskRequest, ct);
        task.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await task.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("code").GetString()
            .ShouldBe("operator_token_required");

        using var operatorRequest = new HttpRequestMessage(HttpMethod.Post, route);
        operatorRequest.Headers.Add(OperatorTokenFile.Header, OperatorTokenFile.ReadOrCreate(factory.OperatorTokenPath));
        using var accepted = await client.SendAsync(operatorRequest, ct);
        accepted.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Test]
    [Arguments("slot")]
    [Arguments("sent")]
    [Arguments("durable")]
    public async Task Debug_census_refuses_unconfirmed_owner_holds(string hold, CancellationToken ct)
    {
        await using var world = await World.StartAsync(evidenceRetentionV1: true, debugEvidence: true);
        world.Settings.Enabled = true;
        world.Settings.TempSweep.Enabled = true;
        world.Settings.TempSweep.EvidenceEnabled = true;
        var rig = world.Rig;
        var owner = await rig.SeedAsync(task =>
        {
            task.Role = AgentTaskRole.Debug;
            task.Status = AgentTaskStatus.Succeeded;
            task.CompletedAt = rig.Now.AddDays(-10);
            if (hold == "slot")
            {
                task.RemoteWorkspaceSlotId = "fixture-quarantined-slot";
                task.RemoteWorkspaceSlotReleasedAt = task.CompletedAt;
            }
        });
        if (hold != "slot")
        {
            await using var db = rig.NewDb();
            if (hold == "sent")
            {
                var session = new AgentSession { Id = Guid.NewGuid(), Status = SessionStatus.Stopped };
                db.AgentSessions.Add(session);
                db.SessionQueuedMessages.Add(new SessionQueuedMessage
                {
                    Id = Guid.NewGuid(), AgentSessionId = session.Id, SourceTaskId = owner, Status = QueuedMessageStatus.Sent,
                    Origin = QueuedMessageOrigin.Delegation, Body = "completion report awaiting its verdict",
                });
            }
            else
            {
                var source = new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = owner,
                    Type = AgentTaskEventType.Completed, At = rig.Now };
                db.AgentTaskEvents.Add(source);
                db.AgentTaskLandNotifications.Add(new AgentTaskLandNotification
                {
                    Id = Guid.NewGuid(), TaskId = owner, SourceEventId = source.Id,
                    Kind = LandNotificationKind.TaskCompletion, State = LandNotificationState.RetryPending,
                    CreatedAt = rig.Now, NextAttemptAt = rig.Now,
                });
            }
            await db.SaveChangesAsync(ct);
        }

        using var scope = rig.Provider.CreateScope();
        var retention = scope.ServiceProvider.GetRequiredService<RunnerWorktreeRetentionService>();
        (await retention.GetEvidenceOwnerAsync(rig.RunnerId, owner, ct, debug: true)).Terminal.ShouldBeFalse();
    }

    [Test]
    [NativeLinuxOnly("CARD-2269 correlates Linux custody and the physical unlink journal with the server receipt")]
    public async Task Debug_evidence_authority_rechecks_task_card_and_dependency_holds(CancellationToken ct)
    {
        await using var world = await World.StartAsync(evidenceRetentionV1: true, debugEvidence: true);
        world.Settings.TempSweep.Enabled = true;
        world.Settings.TempSweep.EvidenceEnabled = true;
        world.Settings.TempSweep.Execute.ShouldBeFalse();
        var rig = world.Rig;
        var old = rig.Now.AddDays(-10);
        Task<Guid> SeedOwnerAsync(Action<AgentTask>? change = null) => rig.SeedAsync(task =>
        {
            task.Role = AgentTaskRole.Debug;
            task.Status = AgentTaskStatus.Succeeded;
            task.CompletedAt = old;
            change?.Invoke(task);
        });

        var eligible = await SeedOwnerAsync();
        var done = await SeedCardAsync(rig, CardStatus.Done, ct);
        var removable = await SeedOwnerAsync(task => task.CardId = done);
        await SeedOwnerAsync(task => task.Status = AgentTaskStatus.Working);
        await SeedOwnerAsync(task => task.RunnerId = "other-fixture-runner");
        await SeedOwnerAsync(task => task.ResultFilePath = "unreceived-report.md");
        await SeedOwnerAsync(task => task.LandRequestedAt = old);
        await SeedOwnerAsync(task => task.CompletedAt = rig.Now.AddDays(-2));
        await SeedOwnerAsync(task => task.Role = AgentTaskRole.Code);
        await SeedOwnerAsync(task =>
        {
            task.Status = AgentTaskStatus.Failed;
            task.NextCheckAt = rig.Now;
        });
        var cardId = await SeedCardAsync(rig, CardStatus.NeedsDecision, ct);
        await SeedOwnerAsync(task => task.CardId = cardId);
        var repairHeld = await SeedOwnerAsync();
        await rig.SeedAsync(task =>
        {
            task.Role = AgentTaskRole.Code;
            task.RunnerId = "other-fixture-runner";
            task.RepairSourceTaskId = repairHeld;
        });
        (Action<AgentTask, Guid> Reference, AgentTaskStatus Status)[] references =
        [
            ((dependent, owner) => dependent.VerificationSubjectTaskId = owner, AgentTaskStatus.Dispatched),
            ((dependent, owner) => dependent.FollowUpOfTaskId = owner, AgentTaskStatus.Working),
            ((dependent, owner) => dependent.WorktreeBaseTaskId = owner, AgentTaskStatus.Blocked),
            ((dependent, owner) => dependent.RequestedWorktreeBaseTaskId = owner, AgentTaskStatus.Queued),
        ];
        foreach (var (reference, status) in references)
        {
            var owner = await SeedOwnerAsync();
            await rig.SeedAsync(task =>
            {
                task.Role = AgentTaskRole.Review;
                task.Status = status;
                task.RunnerId = "other-fixture-runner";
                reference(task, owner);
            });
        }

        var fallback = await SeedOwnerAsync();
        var subjectBranch = (await rig.ReadTaskAsync(fallback)).WorktreeBranch;
        await rig.SeedAsync(task =>
        {
            task.Role = AgentTaskRole.Review;
            task.WorktreeBaseRequestedRef = "refs/heads/" + subjectBranch;
        });
        await rig.SeedAsync(task =>
        {
            task.Role = AgentTaskRole.Review;
            task.Status = AgentTaskStatus.Succeeded;
            task.VerificationSubjectTaskId = removable;
        });

        var colliding = Guid.Parse("22690bad-0000-4000-8000-000000000001");
        await SeedOwnerAsync(task => task.RootTaskId = task.Id = colliding);
        await SeedOwnerAsync(task =>
        {
            task.RootTaskId = task.Id = Guid.Parse("22690bad-0000-4000-8000-000000000002");
            task.Status = AgentTaskStatus.Working;
        });

        var validator = new RunnerWorktreeRetentionSettingsValidator();
        foreach (var invalid in new[] { 0, 366 })
        {
            world.Settings.TempSweep.DebugEvidenceAgeDays = invalid;
            validator.Validate(null, world.Settings).Failures.ShouldContain(
                "RunnerWorktreeRetention:TempSweep:DebugEvidenceAgeDays must be between 1 and 365.");
        }
        world.Settings.TempSweep.DebugEvidenceAgeDays = 3;

        var ticks = rig.Provider.GetRequiredService<RunnerWorktreeRetentionTicks>();
        await using var scope = rig.Provider.CreateAsyncScope();
        var tasks = scope.ServiceProvider.GetRequiredService<AgentTaskService>();
        await using var server = await PhoneHomeTestHost.StartAsync(rig.Clock, connectionString: rig.Schema.ConnectionString,
            configureServices: services =>
            {
                services.AddSingleton<ISessionRunnerDirectory>(rig.Host.Directory);
                services.AddSingleton(tasks);
                services.AddSingleton(ticks);
                services.AddSingleton<TimeProvider>(rig.Clock);
                services.AddSingleton<IOptionsMonitor<RunnerWorktreeRetentionSettings>>(new Monitor(world.Settings));
                services.AddScoped<IRunnerWorktreeRetentionStore, RunnerWorktreeRetentionStore>();
                services.AddScoped<RunnerWorktreeRetentionService>();
            },
            mapEndpoints: app => app.MapGet("/api/agent-tasks/retention-owner/{id}", AgentTaskEndpoints.ReadRetentionOwnerAsync));

        var root = OwnedTempRoot.CreateOwned();
        try
        {
            var reportRoot = Path.Combine(root, "debug-evidence");
            var temp = Directory.CreateDirectory(Path.Combine(root, "tmp")).FullName;
            var uid = TempSweepNative.EffectiveUid();
            var custody = new DebugEvidenceCustody(reportRoot, Path.Combine(root, DebugEvidenceCustody.LockDirectoryName), uid);
            async Task<string> RegisterAsync(Guid owner)
            {
                string? result = null;
                await custody.UseAsync(owner, create: true, async (entry, _, _) =>
                {
                    result = entry;
                    var report = Path.Combine(entry, "report.log");
                    await File.WriteAllTextAsync(report, "fixture evidence", ct);
                    File.SetLastWriteTimeUtc(report, old);
                    File.SetLastWriteTimeUtc(Path.Combine(entry, DebugEvidenceCustody.Marker), old);
                    Directory.SetLastWriteTimeUtc(entry, old);
                });
                return result!;
            }

            var heldPath = await RegisterAsync(eligible);
            var removedPath = await RegisterAsync(removable);
            var bytes = Directory.EnumerateFiles(removedPath).Sum(path => new FileInfo(path).Length);
            var secret = Path.Combine(root, "fixture-secret");
            await File.WriteAllTextAsync(secret, server.Secret, ct);
            var probe = new RunnerEvidenceOwnerProbe(server.Http, new PhoneHomeSettings
            {
                RunnerId = rig.RunnerId, ServerOrigin = server.Http.BaseAddress!.AbsoluteUri, SecretPath = secret,
            });
            (await probe.IsDebugOwnerAsync(eligible, ct)).ShouldBeTrue();
            (await probe.IsDebugOwnerAsync(colliding, ct)).ShouldBeFalse();
            (await probe.IsDebugOwnerAsync(Guid.NewGuid(), ct)).ShouldBeFalse();
            (await probe.IsTerminalAsync(repairHeld, ct)).ShouldBeTrue();
            (await probe.IsDebugOwnerAsync(repairHeld, ct)).ShouldBeFalse();

            var journalRoot = Path.Combine(root, "dispositions");
            var runner = new RunnerTempSweep(temp, RunnerTempSweep.RegisteredFamilies, new EmptyHolderScan(),
                TempSweepNative.LstatUid, uid, rig.Clock, new TempSweepLimits(), _ => false, Path.Combine(root, "retiring"))
            {
                DebugOwnerIsCurrent = probe.IsDebugOwnerAsync,
                CheckExecutionAsync = probe.CheckExecutionAsync,
                Dispositions = new RunnerTempSweepDispositionJournal(journalRoot, probe.ReconcileAsync),
            };
            PhoneHomeTempSweepResponse? response = null;
            var loseReply = false;
            var unlinks = 0;
            runner.BeforeDebugNativeUnlink = _ => unlinks++;
            rig.Peer.ReplyAsync = async requestFrame =>
            {
                if (requestFrame.Operation != PhoneHomeOperation.TempSweep)
                    return null;
                var request = requestFrame.Payload!.Value.Deserialize<PhoneHomeTempSweepRequest>(PhoneHomeFraming.Json)!;
                response = await runner.SweepAsync(request, ct);
                return loseReply
                    ? new PhoneHomeFrame(PhoneHomeFrameKind.Error, requestFrame.Epoch, requestFrame.RequestId, requestFrame.Operation,
                        ErrorCode: "fixture_reply_lost", StatusCode: 503)
                    : World.Result(requestFrame, response);
            };

            await world.TickAsync(ct: ct);
            var request = world.Sweeps().ShouldHaveSingleItem();
            request.Mode.ShouldBe(TempSweepModes.DryRun);
            request.Evidence?.Debug.ShouldNotBeNull("a compatible runner must receive the separate Debug evidence policy");
            request.Evidence!.Debug!.AgeDays.ShouldBe(3);
            request.Evidence.Debug.Owners.ShouldBe([eligible, removable], ignoreOrder: true);
            var previews = await world.TempRowsAsync();
            previews.Where(row => row.Outcome == "Preview").Select(row => row.Path).ShouldBe([heldPath, removedPath], ignoreOrder: true);
            previews.Single(row => row.Path == removedPath).Branch.ShouldNotBeNull().ShouldContain($"newestWriteUtc={old:O}");
            File.Exists(Path.Combine(removedPath, "report.log")).ShouldBeTrue();

            TempSweepAuthorityStatus? beforeHold = null;
            TempSweepAuthorityStatus? afterHold = null;
            TempSweepAuthorityStatus? independent = null;
            var generation = (await rig.ReadTaskAsync(eligible)).ConcurrencyToken;
            world.Settings.TempSweep.Execute = true;
            await world.TickAsync(previewRunner: rig.RunnerId, ct: ct);
            world.Sweeps().Last().Mode.ShouldBe(TempSweepModes.DryRun);
            unlinks.ShouldBe(0);

            var sentBeforeRefusal = rig.Peer.RequestCount(PhoneHomeOperation.TempSweep);
            rig.Peer.SilentFor(PhoneHomeOperation.Capabilities);
            using (var release = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var occupied = rig.Live.RequestAsync(PhoneHomeOperation.Capabilities, null, release.Token);
                try
                {
                    await rig.Peer.WaitForAsync(PhoneHomeOperation.Capabilities);
                    // The sole request slot is occupied. The retention send is refused before the TempSweep frame.
                    await world.TickAsync(ct: ct);
                    rig.Peer.RequestCount(PhoneHomeOperation.TempSweep).ShouldBe(sentBeforeRefusal);
                }
                finally
                {
                    await release.CancelAsync();
                    await Should.ThrowAsync<OperationCanceledException>(() => occupied);
                    rig.Peer.Speak(PhoneHomeOperation.Capabilities);
                }
            }
            unlinks.ShouldBe(0);
            (await world.TempRowsAsync()).ShouldNotContain(row => row.Outcome == "Removed");
            File.Exists(Path.Combine(removedPath, "report.log")).ShouldBeTrue();

            runner.CheckExecutionAsync = async (check, token) =>
            {
                var grant = await probe.CheckExecutionAsync(check, token);
                if (check.Owner == eligible)
                {
                    check.Generation.ShouldBe(generation);
                    if (beforeHold is null)
                    {
                        beforeHold = grant;
                        await rig.SeedAsync(task =>
                        {
                            task.Role = AgentTaskRole.Code;
                            task.Status = AgentTaskStatus.Blocked;
                            task.RunnerId = "other-fixture-runner";
                            task.RepairSourceTaskId = eligible;
                        });
                    }
                    else
                        afterHold = grant;
                }
                if (check.Owner == removable)
                    independent = grant;
                return grant;
            };
            await world.TickAsync(ct: ct);
            beforeHold.ShouldBe(new TempSweepAuthorityStatus(true, true));
            afterHold.ShouldBe(new TempSweepAuthorityStatus(true, false));
            independent.ShouldBe(new TempSweepAuthorityStatus(true, true));
            var closed = world.Sweeps().Last();
            var closedGrant = closed.Execution!;
            (await probe.CheckExecutionAsync(new(closedGrant.RunId, closed.RequestId, removable,
                closedGrant.OwnerGenerations[removable], DebugEvidenceRetentionRequest.Family), ct))
                .ShouldBe(new TempSweepAuthorityStatus(false, false));
            (await rig.ReadTaskAsync(eligible)).ConcurrencyToken.ShouldBe(generation);
            (await probe.IsDebugOwnerAsync(eligible, ct)).ShouldBeFalse();
            File.Exists(Path.Combine(heldPath, DebugEvidenceCustody.Marker)).ShouldBeTrue();
            File.Exists(Path.Combine(heldPath, "report.log")).ShouldBeTrue();
            Directory.Exists(removedPath).ShouldBeFalse();

            var deletion = response!.Candidates.Single(row => row.Verdict == TempSweepCodes.Removed);
            var first = (await world.TempRowsAsync()).Single(row => row.Path == removedPath && row.Outcome == "Removed");
            var journalEntry = await ReadJournalAsync(deletion.DispositionId!.Value);
            var heldReply = response.Candidates.Single(row => row.TaskId == eligible);
            var interrupted = await ReadJournalAsync(heldReply.DispositionId!.Value);
            (interrupted.Outcome, interrupted.Bytes).ShouldBe(("interrupted", 0L));
            var interruptedRow = (await world.TempRowsAsync()).Single(row => row.Id == interrupted.Id);
            interruptedRow.Outcome.ShouldBe("Deferred");
            interruptedRow.Branch.ShouldNotBeNull().ShouldContain("bytes=0");
            (first.Id, first.TargetId, first.TaskId, first.OperationId).ShouldBe(
                (journalEntry.Id, (Guid?)journalEntry.Id, (Guid?)removable, (Guid?)journalEntry.BatchId));
            (journalEntry.Path, journalEntry.TaskId, journalEntry.Outcome, journalEntry.Bytes)
                .ShouldBe((removedPath, (Guid?)removable, TempSweepCodes.Removed, bytes));
            first.Branch.ShouldNotBeNull().ShouldContain("bytes=" + bytes);

            var lostOwner = await SeedOwnerAsync();
            var lostPath = await RegisterAsync(lostOwner);
            var changedAge = false;
            runner.CheckExecutionAsync = async (check, token) =>
            {
                if (check.Owner == lostOwner && !changedAge)
                {
                    changedAge = true;
                    world.Settings.TempSweep.DebugEvidenceAgeDays = 4;
                    (await probe.CheckExecutionAsync(check, token)).ShouldBe(new TempSweepAuthorityStatus(false, false));
                    return new TempSweepAuthorityStatus(false, false);
                }
                return await probe.CheckExecutionAsync(check, token);
            };
            await world.TickAsync(ct: ct);
            changedAge.ShouldBeTrue();
            Directory.Exists(lostPath).ShouldBeTrue();
            world.Settings.TempSweep.DebugEvidenceAgeDays = 3;
            runner.CheckExecutionAsync = probe.CheckExecutionAsync;

            loseReply = true;
            await world.TickAsync(ct: ct);
            Directory.Exists(lostPath).ShouldBeFalse();
            var lostDeletion = response!.Candidates.Single(row => row.Verdict == TempSweepCodes.Removed);
            var pending = await ReadJournalAsync(lostDeletion.DispositionId!.Value);
            (await world.TempRowsAsync()).ShouldNotContain(row => row.Id == pending.Id);

            var replayUnlinks = unlinks;
            var attempted = 0;
            var restarted = new RunnerTempSweepDispositionJournal(journalRoot, async (record, token) =>
            {
                if (++attempted == 1)
                    throw new RetentionAuthorityUnavailableException();
                await probe.ReconcileAsync(record, token);
                if (record.Id == pending.Id && attempted == 2)
                    throw new RetentionAuthorityUnavailableException(); // The recipient committed, but acknowledgement was lost.
            });
            await Should.ThrowAsync<RetentionAuthorityUnavailableException>(() => restarted.ReconcileAsync(ct));
            File.Exists(Path.Combine(journalRoot, pending.Id.ToString("N") + ".json")).ShouldBeTrue();
            await Should.ThrowAsync<RetentionAuthorityUnavailableException>(() => restarted.ReconcileAsync(ct));
            await restarted.ReconcileAsync(ct);
            await probe.ReconcileAsync(journalEntry, ct);
            var storedRows = await world.TempRowsAsync();
            var stored = storedRows.Single(row => row.Id == pending.Id);
            (stored.TaskId, stored.Path, stored.OperationId, stored.Outcome)
                .ShouldBe(((Guid?)lostOwner, lostPath, (Guid?)pending.BatchId, "Removed"));
            storedRows.Where(row => row.Outcome == "Removed").Select(row => row.Id).ShouldBe([first.Id, pending.Id], ignoreOrder: true);
            unlinks.ShouldBe(replayUnlinks);

            var legacyPath = await RegisterAsync(await SeedOwnerAsync());
            rig.Host.Directory.Disconnect(rig.Live, "fixture_runner_handoff");
            await using var legacyPeer = await rig.Host.ConnectPeerAsync(capabilities: new("InboxConhost", "inbox", "test", false,
                Features: [RunnerCapabilityFeatures.WorkspaceRetentionV1, RunnerCapabilityFeatures.TempSweepV1,
                    RunnerCapabilityFeatures.EvidenceRetentionV1, RunnerCapabilityFeatures.TempSweepAuthorityV1]));
            rig.Host.Directory.MarkRecovered(await rig.Host.WaitLiveAsync(epoch: legacyPeer.Epoch));
            legacyPeer.ReplyAsync = async frame =>
            {
                if (frame.Operation == PhoneHomeOperation.WorkspaceRetentionInventory)
                    return World.Result(frame, new PhoneHomeWorkspaceRetentionInventoryResponse([], true));
                if (frame.Operation != PhoneHomeOperation.TempSweep)
                    return null;
                var oldRequest = frame.Payload!.Value.Deserialize<PhoneHomeTempSweepRequest>(PhoneHomeFraming.Json)!;
                return World.Result(frame, await runner.SweepAsync(oldRequest, ct));
            };
            await world.TickAsync(ct: ct);
            var legacyRequest = legacyPeer.Incoming.ToArray().Where(frame => frame.Kind == PhoneHomeFrameKind.Request
                && frame.Operation == PhoneHomeOperation.TempSweep).ShouldHaveSingleItem();
            legacyRequest.Payload!.Value.GetProperty("evidence").TryGetProperty("debug", out _).ShouldBeFalse();
            Directory.Exists(legacyPath).ShouldBeTrue();
            unlinks.ShouldBe(replayUnlinks);

            async Task<TempSweepDisposition> ReadJournalAsync(Guid id) =>
                JsonSerializer.Deserialize<TempSweepDisposition>(await File.ReadAllTextAsync(
                    Path.Combine(journalRoot, id.ToString("N") + ".json"), ct))!;
        }
        finally
        {
            OwnedTempRoot.Release(root);
        }
    }

    private static async Task<Guid> SeedCardAsync(Rig rig, CardStatus status, CancellationToken ct)
    {
        var now = rig.Now;
        var projectId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var columnId = Guid.NewGuid();
        var cardId = Guid.NewGuid();
        await using var db = rig.NewDb();
        db.Projects.Add(new Project
        {
            Id = projectId, Name = $"Debug evidence project {projectId:N}", GitRepositoryUrl = "https://example.test/retention.git",
            LocalRepositoryPath = rig.WorkspacePath, BaseBranch = "master", CreatedAt = now, UpdatedAt = now,
        });
        db.Boards.Add(new Board { Id = boardId, ProjectId = projectId, Name = "Debug evidence board", CreatedAt = now, UpdatedAt = now });
        db.BoardColumns.Add(new BoardColumn
        {
            Id = columnId, BoardId = boardId, StateKey = status.ToString(), Name = status.ToString(),
            CardStatus = status, CreatedAt = now, UpdatedAt = now,
        });
        db.Cards.Add(new Card
        {
            Id = cardId, BoardId = boardId, BoardColumnId = columnId, Identifier = "CARD-2269",
            Title = "Debug evidence custody", Status = status,
            RevisionCount = 1, CreatedAt = now, UpdatedAt = now,
        });
        db.CardRevisions.Add(new CardRevision
        {
            Id = Guid.NewGuid(), CardId = cardId, RevisionNumber = 1, Kind = CardRevisionKind.Move,
            FromStatus = CardStatus.Backlog, ToStatus = status, ToColumnId = columnId,
            Reason = "Fixture evidence needs a decision", CreatedAt = now,
        });
        await db.SaveChangesAsync(ct);
        return cardId;
    }

    [Test]
    public async Task C2126_only_terminal_owners_enter_the_census_and_reopened_owners_lose_authority()
    {
        await using var world = await World.StartAsync(evidenceRetentionV1: true);
        world.Settings.TempSweep.Enabled = true;
        world.Settings.TempSweep.EvidenceEnabled = true;
        var expired = world.Rig.Now.AddDays(-2);
        var owner = await world.Rig.SeedAsync(task =>
        {
            task.Status = AgentTaskStatus.Succeeded;
            task.CompletedAt = expired;
        });
        await world.Rig.SeedAsync(task =>
        {
            task.Status = AgentTaskStatus.Blocked;
            task.CompletedAt = expired;
        });

        await world.TickAsync();
        world.Sweeps().ShouldHaveSingleItem().Evidence.ShouldNotBeNull().Owners.ShouldBe([owner]);

        using var scope = world.Rig.Provider.CreateScope();
        var retention = scope.ServiceProvider.GetRequiredService<RunnerWorktreeRetentionService>();
        (await retention.GetEvidenceOwnerAsync(world.Rig.RunnerId, owner, default)).Terminal.ShouldBeTrue();
        await using var db = world.Rig.NewDb();
        await db.AgentTasks.Where(task => task.Id == owner)
            .ExecuteUpdateAsync(update => update.SetProperty(task => task.Status, AgentTaskStatus.Working));
        (await retention.GetEvidenceOwnerAsync(world.Rig.RunnerId, owner, default)).Terminal.ShouldBeFalse();
    }

    [Test]
    public async Task Disabled_sweep_sends_nothing()
    {
        // V-51 (G-111). The retention tick itself runs (the inventory is read), but no TempSweep frame is sent.
        await using var w = await World.StartAsync();
        w.Settings.TempSweep.Enabled.ShouldBeFalse("the type default is off");
        await w.TickAsync();
        w.Inventories().ShouldBe(1, "control: the tick reached the runner");
        w.Sweeps().ShouldBeEmpty();
        (await w.TempRowsAsync()).ShouldBeEmpty();
    }

    [Test]
    [NativeLinuxOnly("CARD-2126 tests scheduled dry-run and explicit execute using private Linux runner paths")]
    public async Task Shipped_temp_sweep_previews_then_explicit_execute_removes_only_eligible_files(CancellationToken ct)
    {
        var path = Path.Combine(C1514Support.RepoRoot(), "server", "appsettings.json");
        var configuration = new ConfigurationBuilder().AddJsonFile(path).Build();
        using var configurationLifetime = (IDisposable)configuration;
        using var options = new ServiceCollection().AddOptions<RunnerWorktreeRetentionSettings>()
            .Bind(configuration.GetSection(RunnerWorktreeRetentionSettings.SectionName))
            .Services.BuildServiceProvider();
        var bound = options.GetRequiredService<IOptions<RunnerWorktreeRetentionSettings>>().Value;
        await using var world = await World.StartAsync(evidenceRetentionV1: true, bound: bound);
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            var aged = Path.Combine(root, "c487-reg-" + new string('a', 32) + ".txt");
            var fresh = Path.Combine(root, "c487-reg-" + new string('b', 32) + ".txt");
            var unknown = Path.Combine(root, "unregistered.txt");
            foreach (var file in new[] { aged, fresh, unknown })
                await File.WriteAllTextAsync(file, "fixture", ct);
            File.SetLastWriteTimeUtc(aged, DateTime.UtcNow.AddDays(-2));
            File.SetLastWriteTimeUtc(unknown, DateTime.UtcNow.AddDays(-2));
            var runner = new RunnerTempSweep(root, RunnerTempSweep.RegisteredFamilies, new EmptyHolderScan(),
                TempSweepNative.LstatUid, TempSweepNative.EffectiveUid(), TimeProvider.System,
                new TempSweepLimits(), _ => false, Path.Combine(root, "retiring"));

            await world.TickAsync();
            var preview = await runner.SweepAsync(world.Sweeps().ShouldHaveSingleItem(), ct);
            preview.Mode.ShouldBe(TempSweepModes.DryRun);
            preview.Candidates.Single(candidate => candidate.Name == Path.GetFileName(aged)).Verdict
                .ShouldBe(TempSweepCodes.WouldRemove);
            preview.Candidates.ShouldNotContain(candidate => candidate.Verdict == TempSweepCodes.Removed);
            File.Exists(aged).ShouldBeTrue();

            bound.TempSweep.Execute = true;
            await world.TickAsync();
            var executed = await runner.SweepAsync(world.Sweeps()[1], ct);
            executed.Candidates.Where(candidate => candidate.Verdict == TempSweepCodes.Removed)
                .Select(candidate => candidate.Name).ShouldBe([Path.GetFileName(aged)]);
            File.Exists(aged).ShouldBeFalse();
            File.Exists(fresh).ShouldBeTrue();
            File.Exists(unknown).ShouldBeTrue();
        }
        finally
        {
            OwnedTempRoot.Release(root);
        }
    }

    private sealed class EmptyHolderScan(Action? onScan = null) : IWorkspaceHolderScan
    {
        public HolderScan Scan(string path)
        {
            onScan?.Invoke();
            return new(true, []);
        }
    }

    [Test]
    [NativeLinuxOnly("CARD-2126 drives Linux fixture retention against a real HTTP owner probe")]
    public async Task Owner_http_outage_stops_the_whole_batch_after_the_first_disposition(CancellationToken ct)
    {
        await using var world = await World.StartAsync(evidenceRetentionV1: true);
        world.Settings.TempSweep.Enabled = true;
        world.Settings.TempSweep.EvidenceEnabled = true;
        world.Settings.TempSweep.Execute = true;
        async Task<Guid> OwnerAsync() => await world.Rig.SeedAsync(task =>
        {
            task.Status = AgentTaskStatus.Succeeded;
            task.CompletedAt = world.Rig.Now.AddDays(-10);
            task.RunnerId = world.Rig.RunnerId;
        });
        var owners = new[] { await OwnerAsync(), await OwnerAsync() }.Order().ToArray();
        var calls = 0;
        await using var server = await PhoneHomeTestHost.StartAsync(mapEndpoints: app =>
        {
            app.MapGet("/api/agent-tasks/retention-owner/{id}", async (string id, string runnerId, CancellationToken token) =>
            {
                if (Interlocked.Increment(ref calls) == 2)
                    return Results.StatusCode(503);
                var owner = owners.Single(task => task.ToString("N")[..8] == id);
                using var scope = world.Rig.Provider.CreateScope();
                var retention = scope.ServiceProvider.GetRequiredService<RunnerWorktreeRetentionService>();
                return Results.Ok(await retention.GetEvidenceOwnerAsync(runnerId, owner, token));
            });
        });
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            foreach (var owner in owners)
            {
                var path = Directory.CreateDirectory(Path.Combine(root, "review-evidence", "task-" + owner.ToString("N")[..8])).FullName;
                var receipt = Path.Combine(path, "receipt.log");
                await File.WriteAllTextAsync(receipt, "receipt", ct);
                File.SetLastWriteTimeUtc(receipt, DateTime.UtcNow.AddDays(-10));
            }
            var temp = Directory.CreateDirectory(Path.Combine(root, "tmp")).FullName;
            var ordinary = Path.Combine(temp, "c487-reg-" + new string('c', 32) + ".txt");
            await File.WriteAllTextAsync(ordinary, "keep after outage", ct);
            File.SetLastWriteTimeUtc(ordinary, DateTime.UtcNow.AddDays(-10));
            var probe = new RunnerEvidenceOwnerProbe(server.Http, new PhoneHomeSettings
            {
                RunnerId = world.Rig.RunnerId,
                ServerOrigin = server.Http.BaseAddress!.AbsoluteUri,
            });
            var runner = new RunnerTempSweep(temp, RunnerTempSweep.RegisteredFamilies, new EmptyHolderScan(),
                TempSweepNative.LstatUid, TempSweepNative.EffectiveUid(), TimeProvider.System,
                new TempSweepLimits(), _ => false, Path.Combine(root, "retiring"))
            {
                OwnerIsTerminal = probe.IsTerminalAsync,
            };

            await world.TickAsync();
            var result = await runner.SweepAsync(world.Sweeps().ShouldHaveSingleItem(), ct);

            calls.ShouldBe(2);
            result.Candidates.Count(row => row.Verdict == TempSweepCodes.Removed).ShouldBe(1);
            Directory.EnumerateDirectories(Path.Combine(root, "review-evidence")).ShouldHaveSingleItem();
            File.ReadAllText(ordinary).ShouldBe("keep after outage");
        }
        finally
        {
            OwnedTempRoot.Release(root);
        }
    }

    [Test]
    [Arguments("outage")]
    [Arguments("reopen")]
    [Arguments("lost-response")]
    [Arguments("lock-lost")]
    [Arguments("new-hold")]
    [NativeLinuxOnly("CARD-2126 exercises the configured HTTP authority and disposition routes with Linux fixtures")]
    public async Task Real_retention_transport_preserves_authority_and_reconciles_dispositions(string scenario, CancellationToken ct)
    {
        await using var world = await World.StartAsync(evidenceRetentionV1: true);
        world.Settings.TempSweep.Enabled = true;
        world.Settings.TempSweep.EvidenceEnabled = true;
        world.Settings.TempSweep.Execute = true;
        async Task<Guid> SeedOwnerAsync() => await world.Rig.SeedAsync(task =>
        {
            task.Status = AgentTaskStatus.Succeeded;
            task.CompletedAt = world.Rig.Now.AddDays(-10);
        });
        var owner = await SeedOwnerAsync();
        var owners = scenario == "outage" ? new[] { owner, await SeedOwnerAsync() } : [owner];
        var ticks = world.Rig.Provider.GetRequiredService<RunnerWorktreeRetentionTicks>();
        var checks = 0;
        await using var tickScope = world.Rig.Provider.CreateAsyncScope();
        var tickService = tickScope.ServiceProvider.GetRequiredService<RunnerWorktreeRetentionService>();
        string? heldPath = null;
        await using var server = await PhoneHomeTestHost.StartAsync(connectionString: world.Rig.Schema.ConnectionString,
            configureServices: services =>
            {
                services.AddSingleton<ISessionRunnerDirectory>(world.Rig.Host.Directory);
                services.AddSingleton(ticks);
                services.AddSingleton<IOptionsMonitor<RunnerWorktreeRetentionSettings>>(new Monitor(world.Settings));
                services.AddScoped<Antiphon.Server.Application.Interfaces.IRunnerWorktreeRetentionStore, Antiphon.Server.Infrastructure.Data.RunnerWorktreeRetentionStore>();
                services.AddScoped<RunnerWorktreeRetentionService>();
            },
            mapEndpoints: app => app.Use(async (context, next) =>
            {
                if (context.Request.Path.Value?.EndsWith("/temp-sweep-authority", StringComparison.Ordinal) == true)
                {
                    var check = Interlocked.Increment(ref checks);
                    if (check == 4 && scenario == "outage")
                    {
                        context.Response.StatusCode = 503;
                        return;
                    }
                    if (check == 2 && scenario == "lock-lost")
                    {
                        var db = tickScope.ServiceProvider.GetRequiredService<AppDbContext>();
                        await using var command = db.Database.GetDbConnection().CreateCommand();
                        command.CommandText = "SELECT pg_advisory_unlock_all()";
                        await command.ExecuteNonQueryAsync(ct);
                    }
                    if (check == 2 && scenario == "new-hold")
                        world.Settings.TempSweep.ExemptPaths.Add(heldPath!);
                }
                await next(context);
            }));
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            var evidence = Path.Combine(root, "review-evidence");
            var ownerPath = Path.Combine(evidence, "task-" + owner.ToString("N")[..8]);
            heldPath = ownerPath;
            foreach (var id in owners)
            {
                var directory = Directory.CreateDirectory(Path.Combine(evidence, "task-" + id.ToString("N")[..8])).FullName;
                var receipt = Path.Combine(directory, "receipt.log");
                await File.WriteAllTextAsync(receipt, "fixture", ct);
                File.SetLastWriteTimeUtc(receipt, DateTime.UtcNow.AddDays(-10));
            }
            var temp = Directory.CreateDirectory(Path.Combine(root, "tmp")).FullName;
            var ordinary = Path.Combine(temp, "c487-reg-" + new string('d', 32) + ".txt");
            if (scenario == "outage")
            {
                await File.WriteAllTextAsync(ordinary, "ordinary", ct);
                File.SetLastWriteTimeUtc(ordinary, DateTime.UtcNow.AddDays(-10));
            }
            var secret = Path.Combine(root, "fixture-secret");
            await File.WriteAllTextAsync(secret, server.Secret, ct);
            var probe = new RunnerEvidenceOwnerProbe(server.Http, new PhoneHomeSettings
            {
                RunnerId = world.Rig.RunnerId,
                ServerOrigin = server.Http.BaseAddress!.AbsoluteUri,
                SecretPath = secret,
            });
            var journalPath = Path.Combine(root, "dispositions");
            PhoneHomeTempSweepRequest? request = null;
            PhoneHomeTempSweepResponse? response = null;
            var scans = 0;
            void ReopenAfterRead()
            {
                if (scenario != "reopen" || ++scans != 2)
                    return;
                var authority = request!.Execution!;
                probe.CheckExecutionAsync(new(authority.RunId, request.RequestId, owner, authority.OwnerGenerations[owner]), ct)
                    .GetAwaiter().GetResult().OwnerCurrent.ShouldBeTrue();
                using var db = world.Rig.NewDb();
                db.AgentTasks.Where(task => task.Id == owner).ExecuteUpdate(update => update
                    .SetProperty(task => task.Status, AgentTaskStatus.Working)
                    .SetProperty(task => task.ConcurrencyToken, Guid.NewGuid()));
            }
            var runner = new RunnerTempSweep(temp, RunnerTempSweep.RegisteredFamilies, new EmptyHolderScan(ReopenAfterRead),
                TempSweepNative.LstatUid, TempSweepNative.EffectiveUid(), TimeProvider.System,
                new TempSweepLimits(), _ => false, Path.Combine(root, "retiring"))
            {
                CheckExecutionAsync = probe.CheckExecutionAsync,
                Dispositions = new RunnerTempSweepDispositionJournal(journalPath, probe.ReconcileAsync),
            };
            world.Rig.Peer.ReplyAsync = async frame =>
            {
                if (frame.Operation != PhoneHomeOperation.TempSweep)
                    return null;
                request = frame.Payload!.Value.Deserialize<PhoneHomeTempSweepRequest>(PhoneHomeFraming.Json)!;
                response = await runner.SweepAsync(request, ct);
                return scenario == "lost-response" && request.Mode == TempSweepModes.Execute
                    ? new PhoneHomeFrame(PhoneHomeFrameKind.Error, frame.Epoch, frame.RequestId, frame.Operation,
                        ErrorCode: "fixture_reply_lost", StatusCode: 503)
                    : World.Result(frame, response);
            };

            (await tickService.RunTickAsync(ct)).ShouldHaveSingleItem().RunnerId.ShouldBe(world.Rig.RunnerId);
            response.ShouldNotBeNull();
            if (scenario == "outage")
            {
                response.Reason.ShouldBe("retention_authority_unavailable");
                response.Removed.ShouldBe(1);
                Directory.EnumerateDirectories(evidence).ShouldHaveSingleItem();
                File.ReadAllText(ordinary).ShouldBe("ordinary");
                return;
            }

            if (scenario is "lock-lost" or "new-hold")
            {
                checks.ShouldBeGreaterThanOrEqualTo(2);
                File.Exists(Path.Combine(ownerPath, "receipt.log")).ShouldBeTrue("final authority must refuse unlink");
                File.ReadAllText(Path.Combine(ownerPath, "receipt.log")).ShouldBe("fixture");
                response.Removed.ShouldBe(0);
                return;
            }
            if (scenario == "reopen")
            {
                scans.ShouldBe(2);
                response.Candidates.Single().Reason.ShouldBe("owner_not_terminal");
                File.ReadAllText(Path.Combine(ownerPath, "receipt.log")).ShouldBe("fixture");
                return;
            }

            Directory.Exists(ownerPath).ShouldBeFalse();
            Directory.EnumerateFiles(journalPath, "*.json").ShouldHaveSingleItem();
            (await world.TempRowsAsync()).ShouldContain(row => row.ReasonCode == "unknown");
            world.Settings.TempSweep.Execute = false;
            await world.TickAsync(ct: ct);
            var reconciled = (await world.TempRowsAsync()).Single(row => row.Path == ownerPath);
            reconciled.Outcome.ShouldBe("Removed");
            reconciled.TargetId.ShouldNotBeNull();
            reconciled.EndpointIdentity.ShouldNotBeNull();
            Directory.EnumerateFiles(journalPath, "*.json").ShouldBeEmpty();
        }
        finally
        {
            OwnedTempRoot.Release(root);
        }
    }

    [Test]
    public async Task Enabled_sweep_defaults_to_dry_run_and_records_rows()
    {
        // V-51b (G-112). Execute stays at its default (false), so the frame is DryRun; the reply becomes rows.
        await using var w = await World.StartAsync();
        w.Settings.TempSweep.Enabled = true;
        w.Reply = new PhoneHomeTempSweepResponse(TempSweepModes.DryRun,
            [
                new TempSweepCandidate("c487-probe-" + new string('a', 32), "c487-probe", TempSweepCodes.WouldRemove, Bytes: 4096),
                new TempSweepCandidate("c1514-" + new string('b', 32), "c1514", TempSweepCodes.Kept, TempSweepCodes.TooYoung, Bytes: 10),
            ],
            [new TempSweepUnregistered("g104-<hex>", 3, 300, true)],
            Root: "/tmp");
        await w.TickAsync();
        var sweep = w.Sweeps().ShouldHaveSingleItem();
        sweep.Mode.ShouldBe(TempSweepModes.DryRun);
        sweep.MinAgeHours.ShouldBe(24);
        sweep.MaxEntries.ShouldBe(200);
        sweep.MaxBytes.ShouldBe(21_474_836_480);
        var rows = await w.TempRowsAsync();
        rows.Select(r => (r.Path, r.Outcome, r.ReasonCode, r.Branch)).ShouldBe(
        [
            ("/tmp/c1514-" + new string('b', 32), "Held", TempSweepCodes.TooYoung, "temp:c1514;bytes=10"),
            ("/tmp/c487-probe-" + new string('a', 32), "Preview", TempSweepCodes.WouldRemove, "temp:c487-probe;bytes=4096"),
            ("/tmp/g104-<hex>", "Held", "unregistered", "temp:unregistered;count=3;bytes=300"),
        ]);
        rows.ShouldAllBe(r => r.RunnerId == w.Rig.RunnerId && r.OperationId == sweep.RequestId && r.DirectoryRemoved == null);
    }

    [Test]
    public async Task Configured_ansi_root_is_preserved_in_the_residue_row()
    {
        await using var w = await World.StartAsync();
        w.Settings.TempSweep.Enabled = true;
        // Use the wire payload so the witness also fails against the pre-CARD-1896
        // contract, which ignored the candidate's root and attributed it to /tmp.
        w.Reply = JsonSerializer.Deserialize<PhoneHomeTempSweepResponse>("""
            {"mode":"DryRun","root":"/tmp","candidates":[
              {"name":"0123456789abcdef0123456789abcdef.ansi.log","family":"session-ansi",
               "verdict":"would_remove","bytes":4,"root":"/fixture/session-logs"}],"unregistered":[]}
            """, PhoneHomeFraming.Json)!;
        await w.TickAsync();
        var row = (await w.TempRowsAsync()).ShouldHaveSingleItem();
        row.Path.ShouldBe("/fixture/session-logs/0123456789abcdef0123456789abcdef.ansi.log");
        row.Branch.ShouldBe("temp:session-ansi;bytes=4");
        row.Outcome.ShouldBe("Preview");
    }

    [Test]
    public async Task Claude_scratch_is_sent_off_by_default()
    {
        // V-51c (G-113).
        await using var w = await World.StartAsync();
        w.Settings.TempSweep.Enabled = true;
        await w.TickAsync();
        var families = w.Sweeps().ShouldHaveSingleItem().Families.ShouldNotBeNull();
        families[RunnerTempSweepSettings.ClaudeScratch].ShouldBeFalse();
    }

    [Test]
    public async Task Runner_without_the_capability_gets_no_sweep()
    {
        // Review 12ba9a25 D-2(c). A runner that does not advertise tempSweepV1 is sent no TempSweep, even with the sweep
        // enabled and executing; the tick records it runner_not_eligible.
        await using var w = await World.StartAsync(tempSweepV1: false);
        w.Settings.TempSweep.Enabled = true;
        w.Settings.TempSweep.Execute = true;
        await w.TickAsync();
        w.Inventories().ShouldBe(1, "control: the tick reached the runner");
        w.Sweeps().ShouldBeEmpty();
        var row = (await w.TempRowsAsync()).ShouldHaveSingleItem();
        (row.Outcome, row.ReasonCode).ShouldBe(("Held", "runner_not_eligible"));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Execute_is_sent_only_outside_the_preview_route(bool preview)
    {
        // Review 12ba9a25 D-2(c). With TempSweep:Execute=true a scheduled tick sends Execute; the preview route for the
        // same runner sends DryRun.
        await using var w = await World.StartAsync();
        w.Settings.TempSweep.Enabled = true;
        w.Settings.TempSweep.Execute = true;
        await w.TickAsync(preview ? w.Rig.RunnerId : null);
        w.Sweeps().ShouldHaveSingleItem().Mode.ShouldBe(preview ? TempSweepModes.DryRun : TempSweepModes.Execute);
    }

    [Test]
    public async Task Retention_disabled_sends_no_sweep()
    {
        // Review 12ba9a25 D-2(c). RunnerWorktreeRetention:Enabled=false stops the whole tick, the temp sweep included,
        // even with TempSweep enabled and executing: no runner is contacted and no row is written.
        await using var w = await World.StartAsync();
        w.Settings.Enabled = false;
        w.Settings.TempSweep.Enabled = true;
        w.Settings.TempSweep.Execute = true;
        var before = w.Requests();
        (await w.RawTickAsync()).ShouldBeEmpty();
        w.Requests().ShouldBe(before, "no request of any kind reached the runner");
        w.Sweeps().ShouldBeEmpty();
        (await w.TempRowsAsync()).ShouldBeEmpty();
    }
}
