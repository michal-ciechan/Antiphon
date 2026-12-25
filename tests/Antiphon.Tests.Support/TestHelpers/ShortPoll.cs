namespace Antiphon.Tests.TestHelpers;

/// <summary>Waits up to five seconds for a condition that another task makes true, and looks every ten milliseconds.</summary>
internal static class ShortPoll
{
    internal static Task UntilAsync(Func<bool> condition) => UntilAsync(() => Task.FromResult(condition()));
    internal static async Task UntilAsync(Func<Task<bool>> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!await condition()) await Task.Delay(10, deadline.Token);
    }
}
