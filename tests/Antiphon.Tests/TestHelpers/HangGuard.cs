using System.Diagnostics;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Waits for something the product has to do. The limit only ends a hang, and the failure names what never came: on a slow
/// host the wait is longer and the test still passes. Each wait has the whole limit, whatever the steps before it took. Not for
/// a case whose own Timeout is shorter: that would end first, without the name.
/// </summary>
internal static class HangGuard
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);

    public static async Task ForAsync(Task awaited, string what)
    {
        try { await awaited.WaitAsync(Limit); }
        catch (TimeoutException error) when (!awaited.IsCompleted) { throw Hung(what, error); }
    }

    public static async Task<T> ForAsync<T>(Task<T> awaited, string what)
    {
        try { return await awaited.WaitAsync(Limit); }
        catch (TimeoutException error) when (!awaited.IsCompleted) { throw Hung(what, error); }
    }

    /// <summary>For a state that can only be read, such as a row or a lock of the database.</summary>
    public static async Task UntilAsync(Func<Task<bool>> reached, string what)
    {
        var started = Stopwatch.GetTimestamp();
        while (!await reached())
        {
            if (Stopwatch.GetElapsedTime(started) >= Limit)
                throw Hung(what);
            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }
    }

    private static TimeoutException Hung(string what, TimeoutException? error = null) =>
        new($"Waited {Limit.TotalSeconds:0} s for {what}", error);
}
