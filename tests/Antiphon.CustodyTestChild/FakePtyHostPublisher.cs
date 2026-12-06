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
                Close(1);
            else if (report != ReportThenDisconnect)
                Require(report, Report);
            if (report == Report && Environment.GetEnvironmentVariable("ANTIPHON_FAKE_PTYHOST_DROP_REPORT") == "1")
            {
                control.Dispose();
                throw new IOException("The publication channel was lost before stdout.");
            }
            WritePid(pidLine);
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
                await StopAndJoinAsync(control, reader, child, started);
        }

        // The PID line commits launcher success. The independently owned child stays live
        // even if the publication observer drops its connection or the deadline expires.
        try
        {
            if (report == ReportThenDisconnect)
                await reader.ReadLineAsync(launch.Token); // The test closes the pipe once it has read stdout.
            await FixtureHolderProtocol.SendAsync(control, Published, launch.Token);
        }
        catch (Exception) { /* The publication notification is best effort. */ }
        return 0;
    }

    private static async Task StopAndJoinAsync(NamedPipeClientStream control, StreamReader reader, Process child, Started? started)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            if (control.IsConnected)
            {
                await FixtureHolderProtocol.SendAsync(control, FixtureHolderProtocol.Stop, cleanup.Token);
                await RequireAsync(reader, Stopped, cleanup.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
        {
            // EOF on this connection asks the owner to recover through the independent holder pipe.
            control.Dispose();
        }
        finally
        {
            try
            {
                await child.WaitForExitAsync(cleanup.Token);
                if (started is not null)
                    Console.Error.WriteLine(JoinedPrefix + JsonSerializer.Serialize(new Joined(started, child.ExitCode)));
            }
            catch (OperationCanceledException) when (cleanup.IsCancellationRequested)
            {
                Console.Error.WriteLine("The direct fake host child did not join within its cleanup budget.");
            }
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
