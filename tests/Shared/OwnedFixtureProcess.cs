using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Antiphon.TestSupport;

internal abstract class OwnedFixtureProcess(FixtureProcessIdentity identity, string backend) : IDisposable
{
    public FixtureProcessIdentity Identity { get; } = identity;
    public string Backend { get; } = backend;

    public abstract bool HasExited { get; }
    public abstract Task RequestStopAsync(CancellationToken ct);
    public abstract void Dispose();

    public virtual async Task WaitForExitAsync(CancellationToken ct)
    {
        while (!HasExited)
            await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
    }
}

internal sealed class FixtureProcessOwner(
    string nonce, Func<int, OwnedFixtureProcess?> open,
    TimeProvider? cleanupClock = null)
{
    public static readonly TimeSpan CleanupBudget = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private OwnedFixtureProcess? _owned;
    private bool _closed;
    private Task<FixtureProcessIdentity?>? _stopping;

    public async Task<OwnedFixtureProcess?> BindAsync(FixtureHolderProtocol.Hello hello,
        Func<string, CancellationToken, Task<FixtureHolderProtocol.Reply?>> exchange, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_closed) return null;
        }

        OwnedFixtureProcess? candidate = null;
        try
        {
            if (hello.Nonce != nonce || hello.Identity.Pid <= 0) return null;
            ct.ThrowIfCancellationRequested();
            candidate = open(hello.Identity.Pid);
            if (candidate is null) return null;

            // The same peer must answer after open. A replacement may have inherited the PID
            // before open, but cannot answer on the original holder's connection.
            var challenge = Guid.NewGuid().ToString("N");
            var reply = await exchange(challenge, ct);
            if (reply != new FixtureHolderProtocol.Reply(nonce, challenge, hello.Identity)
                || candidate.Identity != hello.Identity || candidate.HasExited)
                return null;

            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                if (_closed || _owned is not null) return null;
                _owned = candidate;
                candidate = null;
                return _owned;
            }
        }
        finally
        {
            candidate?.Dispose();
            lock (_gate)
            {
                if (_owned is null) _closed = true;
            }
        }
    }

    public Task<FixtureProcessIdentity?> StopAsync()
    {
        lock (_gate)
        {
            _closed = true;
            return _stopping ??= _owned is null ? Task.FromResult<FixtureProcessIdentity?>(null) : StopAsync(_owned);
        }
    }

    private async Task<FixtureProcessIdentity?> StopAsync(OwnedFixtureProcess process)
    {
        using (process)
        using (var deadline = new CancellationTokenSource(CleanupBudget, cleanupClock ?? TimeProvider.System))
        {
            try
            {
                if (!process.HasExited)
                    await process.RequestStopAsync(deadline.Token);
                await process.WaitForExitAsync(deadline.Token);
                return process.Identity;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Fixture holder {process.Identity} ({process.Backend}) failed to stop and exit.", ex);
            }
        }
    }
}

internal sealed class FixtureHolderConnection : IAsyncDisposable
{
    public string PipeName { get; } = "antiphon-fixture-" + Guid.NewGuid().ToString("N");
    public string Nonce { get; } = Guid.NewGuid().ToString("N");

    private readonly NamedPipeServerStream _pipe;
    private readonly FixtureProcessOwner _owner;

    public FixtureHolderConnection()
    {
        _pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        _owner = new FixtureProcessOwner(Nonce, pid => FixtureProcessHandles.Open(pid, RequestPeerStopAsync));
    }

    public Task<OwnedFixtureProcess> AcceptAsync(CancellationToken ct) => AcceptAsync(null, ct);

    public async Task<OwnedFixtureProcess> AcceptAsync(
        Func<FixtureHolderProtocol.Hello, CancellationToken, Task>? beforeBind, CancellationToken ct)
    {
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(ct);
        admission.CancelAfter(FixtureHolderProtocol.AdmissionBudget);
        var token = admission.Token;
        await _pipe.WaitForConnectionAsync(token);
        using var reader = new StreamReader(_pipe, Encoding.UTF8, leaveOpen: true);
        var line = await reader.ReadLineAsync(token);
        var hello = line is null ? null : JsonSerializer.Deserialize<FixtureHolderProtocol.Hello>(line);
        if (hello is not null && beforeBind is not null)
            await beforeBind(hello, token);
        var holder = hello is null ? null : await _owner.BindAsync(hello, async (challenge, exchangeToken) =>
        {
            await FixtureHolderProtocol.SendAsync(_pipe, challenge, exchangeToken);
            var reply = await reader.ReadLineAsync(exchangeToken);
            return reply is null ? null : JsonSerializer.Deserialize<FixtureHolderProtocol.Reply>(reply);
        }, token);
        await FixtureHolderProtocol.SendAsync(_pipe,
            holder is null ? FixtureHolderProtocol.Abort : FixtureHolderProtocol.Admit, token);
        return holder ?? throw new InvalidOperationException("The holder failed fixture admission.");
    }

    public Task<FixtureProcessIdentity?> StopAsync() => _owner.StopAsync();

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(); }
        finally { await _pipe.DisposeAsync(); }
    }

    private async Task RequestPeerStopAsync(CancellationToken ct)
    {
        try { await FixtureHolderProtocol.SendAsync(_pipe, FixtureHolderProtocol.Stop, ct); }
        catch (IOException) { await _pipe.DisposeAsync(); }
    }
}
