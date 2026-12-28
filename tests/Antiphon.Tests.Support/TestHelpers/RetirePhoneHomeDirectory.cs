using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// CARD-2436: a phone-home directory whose inventory the test writes. Its live client answers a forced retire the way the
/// runner does (KillAllAsync: every non-exited listed session exits) and records each retire's force flag.
/// </summary>
internal sealed class RetirePhoneHomeDirectory : IPhoneHomeRunnerDirectory
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);
    private readonly Dictionary<string, List<SessionRunnerSessionDto>> _inventory = new(StringComparer.Ordinal);
    public List<bool> Retires { get; } = [];
    public bool InventoryAvailable { get; set; } = true;
    public bool PhoneHomeAvailable { get; set; } = true;
    public Exception? RetireException { get; set; }
    public List<SessionRunnerSessionDto> Inventory(string runnerId) =>
        _inventory.TryGetValue(runnerId, out var list) ? list : _inventory[runnerId] = [];

    public IReadOnlyList<string> KnownRunnerIds => [.. _inventory.Keys];
    public ISessionRunnerClient Local => throw new NotSupportedException();
    public ISessionRunnerClient Resolve(string? runnerId) => throw new NotSupportedException();
    public Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
    public int? DeclaredCapacity(string runnerId) => throw new NotSupportedException();
    public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
    public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
    public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) =>
        Task.FromResult<RunnerInventory>(InventoryAvailable
            ? new RunnerInventory.Available([.. Inventory(runnerId!)])
            : new RunnerInventory.Unavailable("session list failed"));
    public Guid? GetLiveStoreId(string? runnerId) => throw new NotSupportedException();
    public DateTimeOffset CodexCliEvidenceNow => T0;
    public PhoneHomeRunnerStatusDto Status(string runnerId) =>
        new(runnerId, null, null, 1, PhoneHomeAvailable, true, T0, "linux", null, null);
    public void ApplyState(string runnerId, RunnerState state) { }
    public int? KnownLiveSessionCount(string runnerId) => Inventory(runnerId).Count(s => s.Status != "Exited");

    public IPhoneHomeRunnerClient? TryGetLiveClient(string runnerId)
    {
        var client = System.Reflection.DispatchProxy.Create<IPhoneHomeRunnerClient, RetireProxy>();
        ((RetireProxy)(object)client).OnRetire = force =>
        {
            if (RetireException is not null)
                throw RetireException;
            Retires.Add(force);
            var sessions = Inventory(runnerId);
            var killed = 0;
            for (var i = 0; force && i < sessions.Count; i++)
            {
                if (sessions[i].Status == "Exited")
                    continue;
                sessions[i] = sessions[i] with { Status = "Exited" };
                killed++;
            }
            return new RunnerRetireResult(Guid.NewGuid(), killed, T0.UtcDateTime.AddMilliseconds(250));
        };
        return client;
    }
}

/// <summary>The live client of <see cref="RetirePhoneHomeDirectory"/>: RetireAsync only.</summary>
public class RetireProxy : System.Reflection.DispatchProxy
{
    public Func<bool, RunnerRetireResult>? OnRetire { get; set; }

    protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) =>
        targetMethod?.Name == nameof(IPhoneHomeRunnerClient.RetireAsync)
            ? Task.FromResult(OnRetire!((bool)args![0]!))
            : throw new NotSupportedException(targetMethod?.Name);
}
