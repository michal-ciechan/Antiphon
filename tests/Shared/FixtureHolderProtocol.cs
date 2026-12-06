using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Antiphon.SessionRunner;

namespace Antiphon.TestSupport;

internal readonly record struct FixtureProcessIdentity(int Pid, long StartTime, string? BootId = null)
{
    private static readonly AsyncLocal<bool> PidLookupsForbidden = new();

    // Scope the witness to its own cleanup flow so other fixture owners can still launch.
    internal static async Task ForbidPidLookupsAsync(Func<Task> action)
    {
        var previous = PidLookupsForbidden.Value;
        PidLookupsForbidden.Value = true;
        try { await action(); }
        finally { PidLookupsForbidden.Value = previous; }
    }

    internal static void RequirePidLookupAllowed(int pid)
    {
        if (PidLookupsForbidden.Value)
            throw new InvalidOperationException($"Numeric PID lookup for fixture holder {pid} is forbidden during cleanup.");
    }

    public static FixtureProcessIdentity? Read(int pid)
    {
        RequirePidLookupAllowed(pid);
        if (OperatingSystem.IsLinux())
        {
            var identity = LinuxProcessIdentity.TryRead(pid);
            return identity is null ? null : new(pid, identity.StartTicks, identity.BootId);
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return new(pid, process.StartTime.ToUniversalTime().ToFileTimeUtc());
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"pid={Pid} start={StartTime} boot={BootId ?? "-"}");
}

internal static class FixtureHolderProtocol
{
    public const string Command = "owned-fixture-holder";
    public const string Admit = "admit";
    public const string Abort = "abort";
    public const string Stop = "stop";
    public static readonly TimeSpan AdmissionBudget = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan LifetimeBudget = TimeSpan.FromSeconds(30);

    public sealed record Hello(string Nonce, FixtureProcessIdentity Identity);
    public sealed record Reply(string Nonce, string Challenge, FixtureProcessIdentity Identity);

    public enum Exit { Stopped, Aborted, Disconnected, StartupExpired, LifetimeExpired, InvalidCommand }

    public static Task SendAsync(Stream stream, string line, CancellationToken ct) =>
        stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), ct).AsTask();

    // The same child loop runs in the real Git leaf and in the ordered deadline tests.
    public static async Task<Exit> HoldAsync(Func<CancellationToken, ValueTask<string?>> read,
        Func<string, CancellationToken, Task> send, Hello hello, CancellationToken startup,
        TimeProvider clock)
    {
        try
        {
            await send(JsonSerializer.Serialize(hello), startup);
            var challenge = await read(startup);
            if (challenge is null) return Exit.Disconnected;
            if (challenge == Abort) return Exit.Aborted;
            if (!Guid.TryParseExact(challenge, "N", out _)) return Exit.InvalidCommand;

            await send(JsonSerializer.Serialize(new Reply(hello.Nonce, challenge, hello.Identity)), startup);
            var decision = await read(startup);
            if (decision != Admit)
                return decision switch { null => Exit.Disconnected, Abort => Exit.Aborted, _ => Exit.InvalidCommand };
        }
        catch (OperationCanceledException) when (startup.IsCancellationRequested)
        {
            return Exit.StartupExpired;
        }

        using var lifetime = new CancellationTokenSource(LifetimeBudget, clock);
        try
        {
            return (await read(lifetime.Token)) switch
            {
                Stop => Exit.Stopped,
                Abort => Exit.Aborted,
                null => Exit.Disconnected,
                _ => Exit.InvalidCommand,
            };
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return Exit.LifetimeExpired;
        }
    }
}
