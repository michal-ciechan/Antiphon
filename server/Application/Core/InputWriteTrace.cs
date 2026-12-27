namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2797: tells a request whether any of its input may have left for a runner. The same exception (a timeout, a
/// refused connection) can come from a read before the message, from the message or from its Enter, so only the place
/// that writes knows it. It only records, for the async flow that called <see cref="Begin"/>.
/// </summary>
public sealed class InputWriteTrace
{
    private static readonly AsyncLocal<InputWriteTrace?> Current = new();
    private volatile bool _mayHaveLeft;

    private InputWriteTrace()
    {
    }

    public bool MayHaveLeft => _mayHaveLeft;

    public static InputWriteTrace Begin() => Current.Value = new();

    /// <summary>
    /// Runs one write of input. It counts as sent unless the connection for it was never made. An Esc carries no part
    /// of a message.
    /// </summary>
    public static async Task<T> WriteAsync<T>(string input, Func<Task<T>> write)
    {
        if (Current.Value is not { } trace || input == "\u001b")
            return await write();
        var before = trace._mayHaveLeft;
        trace._mayHaveLeft = true;
        try
        {
            return await write();
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
        {
            trace._mayHaveLeft = before;
            throw;
        }
    }

    public static Task WriteAsync(string input, Func<Task> write) =>
        WriteAsync(input, async () => { await write(); return true; });
}
