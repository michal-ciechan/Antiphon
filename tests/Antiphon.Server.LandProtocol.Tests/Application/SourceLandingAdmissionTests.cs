using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

// CARD-0604 D-19 / G-31. Custody support is a property of the runner that will EXECUTE the task,
// not of whatever runner happens to be local.
//
// Before Cut B this method took no runner at all and asked the local client. For a Mutation bound
// to server2 that is a Windows machine answering on behalf of a Linux one: the admission passes,
// the execution is reserved with the desktop's store id and windows-job-v1, and the runner that
// actually runs it can only ever refuse the binding or produce a receipt in a method it did not
// use. Either way the row is unresolvable, which is precisely what CARD-0598 asked to be made
// impossible.
[Category("Unit")]
public sealed class SourceLandingAdmissionTests
{
    [Test]
    public async Task Remote_task_checks_remote_runner_capabilities()
    {
        var directory = new FakeDirectory
        {
            Local = Capable(VerificationCustodyBackends.WindowsJob),
            Remote = Capable(VerificationCustodyBackends.LinuxCgroup),
        };
        var admission = Admission(directory);

        var support = await admission.RequireSupportAsync("server2", CancellationToken.None);

        support.Backend.ShouldBe(VerificationCustodyBackends.LinuxCgroup);
        support.RunnerStoreId.ShouldBe(directory.Remote!.StoreId);
        directory.Asked.ShouldBe(["server2"]);

        // And the local task still gets the local answer, unchanged.
        var local = await admission.RequireSupportAsync(null, CancellationToken.None);
        local.Backend.ShouldBe(VerificationCustodyBackends.WindowsJob);
        local.RunnerStoreId.ShouldBe(directory.Local!.StoreId);
    }

    // The unavailable remote runner is the phone-home 503 the directory already raises. It must
    // NOT be caught and turned into a local answer: that is how a remote Mutation would end up
    // admitted against the desktop's custody store.
    [Test]
    public async Task Unavailable_remote_runner_is_503_not_local()
    {
        var directory = new FakeDirectory
        {
            Local = Capable(VerificationCustodyBackends.WindowsJob),
            RemoteUnavailable = true,
        };
        var admission = Admission(directory);

        var error = await Should.ThrowAsync<ServiceUnavailableException>(
            () => admission.RequireSupportAsync("server2", CancellationToken.None));

        error.Code.ShouldBe(PhoneHomeProblemTypes.Unavailable);
        directory.Asked.ShouldBe(["server2"]);
    }

    [Test]
    public async Task Foreign_backend_capability_is_refused()
    {
        foreach (var backend in new[] { "cgroup-v9", "", "linux-cgroup-v2", "job" })
        {
            var directory = new FakeDirectory { Remote = Capable(backend) };
            var error = await Should.ThrowAsync<ConflictException>(
                () => Admission(directory).RequireSupportAsync("server2", CancellationToken.None));
            error.Code.ShouldBe("verification_custody_unsupported_backend");
        }

        // A runner that advertises a supported backend but no store id is equally unusable: the
        // binding has to name a store for the receipt to be checked against.
        var storeless = new FakeDirectory
        {
            Remote = new FakeClient(VerificationCustodyBackends.LinuxCgroup, Guid.Empty, advertise: true),
        };
        (await Should.ThrowAsync<ConflictException>(
                () => Admission(storeless).RequireSupportAsync("server2", CancellationToken.None)))
            .Code.ShouldBe("verification_custody_unsupported_backend");

        // As is one that has the backend string but never advertised the feature.
        var unfeatured = new FakeDirectory
        {
            Remote = new FakeClient(VerificationCustodyBackends.LinuxCgroup, Guid.NewGuid(), advertise: false),
        };
        (await Should.ThrowAsync<ConflictException>(
                () => Admission(unfeatured).RequireSupportAsync("server2", CancellationToken.None)))
            .Code.ShouldBe("verification_custody_unsupported_backend");
    }

    // CARD-2463 V-1. A capability read the server's own limiter, circuit or deadline refused is
    // not an answer from the runner. Admission must defer (the dispatcher holds the task Queued),
    // never report the runner as lacking custody: that ConflictException fails the task.
    [Test]
    public async Task C2463_refused_capability_read_defers_admission()
    {
        foreach (var reason in new[] { "limiter", "circuit", "deadline", "transport" })
        {
            foreach (var runnerId in new string?[] { null, "server2" })
            {
                var directory = new FakeDirectory { Local = Refused(reason), Remote = Refused(reason) };
                var error = await Should.ThrowAsync<RunnerLaunchDeferredException>(
                    () => Admission(directory).RequireSupportAsync(runnerId, CancellationToken.None));
                error.Reason.ShouldBe(reason);
                error.Code.ShouldBe(RunnerLaunchDeferredException.ProblemCode);
                directory.Asked.ShouldBe([runnerId]);
            }
        }
    }

    // CARD-2463 R-1. A runner that ANSWERED without the capability (an older runner's 404, a
    // body with no capabilities, a client that cannot say) still refuses custody.
    [Test]
    public async Task C2463_definite_answer_without_capability_still_refuses()
    {
        foreach (var failure in new[]
                 {
                     new RunnerCapabilitiesProbe(null, "http-404", true),
                     new RunnerCapabilitiesProbe(null, "bad-body", true),
                     new RunnerCapabilitiesProbe(null, RunnerCapabilitiesProbe.NoAnswer, false),
                 })
        {
            var directory = new FakeDirectory
            {
                Local = new FakeClient(VerificationCustodyBackends.WindowsJob, Guid.NewGuid(), true, failure),
            };
            (await Should.ThrowAsync<ConflictException>(
                    () => Admission(directory).RequireSupportAsync(null, CancellationToken.None)))
                .Code.ShouldBe("verification_custody_unsupported_backend");
        }
    }

    private static FakeClient Refused(string reason) =>
        new(VerificationCustodyBackends.WindowsJob, Guid.NewGuid(), advertise: true, new(null, reason, false));

    private static SourceLandingAdmission Admission(ISessionRunnerDirectory directory) =>
        new(null!, null!, null!, null!, directory);

    private static FakeClient Capable(string backend) => new(backend, Guid.NewGuid(), advertise: true);

    private sealed class FakeClient(string backend, Guid storeId, bool advertise,
        RunnerCapabilitiesProbe? failure = null) : ISessionRunnerClient
    {
        public Guid StoreId { get; } = storeId;

        // Like the HTTP client: the one-shot read is the probe's capabilities, null on any failure.
        public async Task<RunnerCapabilitiesProbe> ProbeCapabilitiesAsync(CancellationToken ct) =>
            failure ?? RunnerCapabilitiesProbe.From(await GetCapabilitiesAsync(ct));

        public Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct) =>
            Task.FromResult<RunnerCapabilitiesDto?>(failure is not null ? null : new("InboxConhost", "inbox", "test", false,
                Features: advertise ? [RunnerCapabilityFeatures.VerificationCustodyV1] : [],
                VerificationCustodyBackend: backend, RunnerStoreId: StoreId));

        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => throw new NotSupportedException();
        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct) => throw new NotSupportedException();
    
        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
}

    private sealed class FakeDirectory : ISessionRunnerDirectory
    {
        public FakeClient? Local { get; init; }
        public FakeClient? Remote { get; init; }
        public bool RemoteUnavailable { get; init; }
        public List<string?> Asked { get; } = [];

        ISessionRunnerClient ISessionRunnerDirectory.Local => Local!;

        public ISessionRunnerClient Resolve(string? runnerId)
        {
            Asked.Add(runnerId);
            if (string.IsNullOrWhiteSpace(runnerId)) return Local!;
            if (RemoteUnavailable)
                throw new ServiceUnavailableException("Phone-home runner is unavailable.", PhoneHomeProblemTypes.Unavailable);
            return Remote!;
        }

        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public IReadOnlyList<string> KnownRunnerIds => ["server2"];
        public Guid? GetLiveStoreId(string? runnerId) => string.IsNullOrWhiteSpace(runnerId) ? null : Remote?.StoreId;
    }
}
