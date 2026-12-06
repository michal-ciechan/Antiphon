using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Antiphon.TestSupport;
using static Antiphon.TestSupport.FixturePublicationProtocol;

[SupportedOSPlatform("linux")]
internal static class FakePtyHostPublisher
{
    private static readonly TimeSpan StopAckBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan JoinBudget = TimeSpan.FromSeconds(2);

    public static async Task<int> RunAsync(string destination, string controlPipe, string holderPipe, string nonce)
    {
        using var launch = new CancellationTokenSource(LaunchBudget);
        using var control = new NamedPipeClientStream(".", controlPipe, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await control.ConnectAsync(launch.Token);
        using var reader = new StreamReader(control, Encoding.UTF8, leaveOpen: true);

        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(FixtureHolderProtocol.Command);
        start.ArgumentList.Add(holderPipe);
        start.ArgumentList.Add(nonce);
        using var child = Process.Start(start) ?? throw new IOException("Could not start the fake PTY host.");
        Started? started = null;
        var reported = false;
        var stdoutClosed = false;
        var leaveStopToOwner = false;
        var failure = Environment.GetEnvironmentVariable("ANTIPHON_FAKE_PTYHOST_FAILURE");
        string? report;
        try
        {
            child.StandardInput.Close();
            var identity = FixtureProcessIdentity.Read(child.Id)
                ?? throw new IOException("Could not read the direct child's birth identity.");
            started = new Started(Environment.ProcessId, identity);
            await FixtureHolderProtocol.SendAsync(control, JsonSerializer.Serialize(started), launch.Token);
            await RequireAsync(reader, FixtureHolderProtocol.Admit, launch.Token);

            var pidLine = identity.Pid.ToString(CultureInfo.InvariantCulture) + "\n";
            using (var publication = await ChildWrittenPath.WriteSiblingAsync(destination, pidLine, launch.Token))
            {
                await FixtureHolderProtocol.SendAsync(control, Prepared, launch.Token);
                var commit = await reader.ReadLineAsync(launch.Token);
                if (commit == Disconnect)
                    control.Dispose();
                Require(commit, Commit);

                publication.Commit();
            }
            await FixtureHolderProtocol.SendAsync(control, Committed, launch.Token);
            report = await reader.ReadLineAsync(launch.Token);
            if (report == CloseStdout)
            {
                Close(1);
                stdoutClosed = true;
            }
            else
                Require(report, Report);
            if (report == Report && failure == "BeforeStdout")
            {
                Close(1);
                stdoutClosed = true;
                control.Dispose();
                // Hold the direct parent open at this cut so an owner stop can be reaped by
                // the original parent. A publisher fallback would mask the EOF witness.
                leaveStopToOwner = true;
                throw new IOException("The publication channel was lost before stdout.");
            }
            launch.Token.ThrowIfCancellationRequested();
            WritePid(pidLine);
            // On the normal path the owner closes control as soon as the actual stdout
            // read completes. Control loss after the write never changes launcher success.
            try { await reader.ReadLineAsync(launch.Token); }
            catch (IOException) { }
            catch (OperationCanceledException) when (launch.IsCancellationRequested) { }
            if (failure == "AfterStdout")
            {
                // Reap the direct child before injecting the contradictory exit status.
                child.Kill();
                throw new IOException("The publisher failed after writing stdout.");
            }
            reported = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or OperationCanceledException)
        {
            Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            if (!reported)
            {
                if (!stdoutClosed)
                    Close(1);
                await StopAndJoinAsync(control, reader, child, started, leaveStopToOwner);
            }
        }

        return 0;
    }

    private static async Task StopAndJoinAsync(NamedPipeClientStream control, StreamReader reader, Process child,
        Started? started, bool leaveStopToOwner)
    {
        using var acknowledgement = new CancellationTokenSource(StopAckBudget);
        var stopDirectly = false;
        try
        {
            if (control.IsConnected)
            {
                await FixtureHolderProtocol.SendAsync(control, FixtureHolderProtocol.Stop, acknowledgement.Token);
                await RequireAsync(reader, Stopped, acknowledgement.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
        {
            if (ex is OperationCanceledException && acknowledgement.IsCancellationRequested)
                Console.Error.WriteLine("The fake host stop acknowledgement expired.");
            control.Dispose();
            stopDirectly = !leaveStopToOwner;
        }
        finally
        {
            // A lost acknowledgement must leave a full budget for the direct wait.
            using var join = new CancellationTokenSource(JoinBudget);
            try
            {
                var exit = child.WaitForExitAsync(join.Token);
                if (stopDirectly && !child.HasExited)
                {
                    try { child.Kill(); }
                    catch (InvalidOperationException) when (child.HasExited) { }
                }
                await exit;
            }
            catch (OperationCanceledException) when (join.IsCancellationRequested && !leaveStopToOwner)
            {
                if (!child.HasExited)
                    child.Kill();
                throw new IOException("The direct fake host child did not join within its cleanup budget.");
            }
            if (started is not null)
                Console.Error.WriteLine(JoinedPrefix + JsonSerializer.Serialize(new Joined(started, child.ExitCode)));
        }
    }

    private static async Task RequireAsync(StreamReader reader, string expected, CancellationToken ct) =>
        Require(await reader.ReadLineAsync(ct), expected);

    private static void Require(string? actual, string expected)
    {
        if (actual != expected)
            throw new IOException($"Fake host publication expected {expected}, received {actual ?? "EOF"}.");
    }

    private static void WritePid(string pidLine)
    {
        var bytes = Encoding.UTF8.GetBytes(pidLine);
        if (Write(1, bytes, (nuint)bytes.Length) != bytes.Length)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not write the fake host PID to stdout.");
    }

    [DllImport("libc", EntryPoint = "write", SetLastError = true)]
    private static extern nint Write(int fd, byte[] buffer, nuint count);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int fd);
}
