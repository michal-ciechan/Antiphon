using System.IO.Pipes;
using System.Text;
using Antiphon.TestSupport;

internal static class OwnedFixtureHolderChild
{
    public static async Task<int> RunAsync(string pipeName, string nonce)
    {
        if (!Console.IsOutputRedirected || !Console.IsErrorRedirected) return 2;

        using var startup = new CancellationTokenSource(FixtureHolderProtocol.AdmissionBudget);
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(startup.Token);
            var identity = FixtureProcessIdentity.Read(Environment.ProcessId)
                ?? throw new InvalidOperationException("The fixture holder could not read its own birth identity.");
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            var exit = await FixtureHolderProtocol.HoldAsync(reader.ReadLineAsync,
                (line, ct) => FixtureHolderProtocol.SendAsync(pipe, line, ct),
                new(nonce, identity), startup.Token, TimeProvider.System);
            return exit is FixtureHolderProtocol.Exit.Stopped or FixtureHolderProtocol.Exit.Disconnected ? 0 : 3;
        }
        catch (OperationCanceledException) when (startup.IsCancellationRequested)
        {
            return 3;
        }
        catch (IOException)
        {
            // A disconnected owner releases the child even if it closed during a send.
            return 3;
        }
    }
}
