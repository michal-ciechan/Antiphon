using System.Text;

namespace Antiphon.Tests.TestHelpers;

/// <summary>The end of an owned child that a test starts on its own assembly with a worker marker (CARD-0646).</summary>
internal static class OwnedWorkerExit
{
    /// <summary>Runs the requested worker and exits: 0 on success, 1 on failure.</summary>
    internal static async Task RunAndExitAsync(string marker, Func<string, Task> run, string payload)
    {
        try
        {
            await run(payload);
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            var text = marker + " failed (dbLifecycle=" + TestDbFixture.Lifecycle.State + "): "
                + ex.GetType().Name + ": " + ex.Message + Environment.NewLine + ex.StackTrace + Environment.NewLine;
            Console.Error.Write(text);
            Console.Error.Flush();
            try
            {
                var stderr = Console.OpenStandardError();
                var bytes = Encoding.UTF8.GetBytes(text);
                stderr.Write(bytes, 0, bytes.Length);
                stderr.Flush();
            }
            catch
            {
                // Best-effort: Environment.Exit still reports failure.
            }

            Environment.Exit(1);
        }
    }
}
