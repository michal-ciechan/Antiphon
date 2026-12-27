namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2797: tells a request whether any of its input may have left for a runner. The same exception (a timeout, a
/// refused connection) can come from a read before the message, from the message or from its Enter, so only the place
/// that writes knows it. It only records, for the async flow that called <see cref="Begin"/>.
/// </summary>
public sealed class InputWriteTrace
{
    private static readonly AsyncLocal<InputWriteTrace?> Current = new();
    private readonly bool _escapeIsMessage;
    private volatile bool _mayHaveLeft;

    private InputWriteTrace(bool escapeIsMessage) => _escapeIsMessage = escapeIsMessage;

    public bool MayHaveLeft => _mayHaveLeft;

    public static InputWriteTrace Begin(bool escapeIsMessage = false) => Current.Value = new(escapeIsMessage);

    /// <summary>
    /// Runs one write of input. It counts as sent unless the connection for it was never made or gave it up before
    /// the send. An Esc carries no part of a message, unless the request itself sends keys.
    /// </summary>
    public static async Task<T> WriteAsync<T>(string input, Func<Task<T>> write)
    {
        if (Current.Value is not { } trace || input == "\u001b" && !trace._escapeIsMessage)
            return await write();
        var before = trace._mayHaveLeft;
        trace._mayHaveLeft = true;
        try
        {
            return await write();
        }
        catch (Exception ex) when (PhoneHomeTransportLoss.IsBeforeSend(ex)
            || ex is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError })
        {
            trace._mayHaveLeft = before;
            throw;
        }
    }

    public static Task WriteAsync(string input, Func<Task> write) =>
        WriteAsync(input, async () => { await write(); return true; });
}
