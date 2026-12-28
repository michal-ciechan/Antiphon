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
    private readonly InputWriteTrace? _request;
    private volatile bool _mayHaveLeft;

    private InputWriteTrace(bool escapeIsMessage, InputWriteTrace? request) =>
        (_escapeIsMessage, _request) = (escapeIsMessage, request);

    public bool MayHaveLeft => _mayHaveLeft;

    public static InputWriteTrace Begin(bool escapeIsMessage = false) => Current.Value = new(escapeIsMessage, null);

    /// <summary>The record of one write inside a request, whose own record goes on (CARD-2813).</summary>
    public static InputWriteTrace BeginWrite() => Current.Value = new(escapeIsMessage: true, Current.Value);

    /// <summary>
    /// Runs one write of input. It counts as sent unless the connection for it was never made or gave it up before
    /// the send. An Esc carries no part of a message, unless the request itself sends keys.
    /// </summary>
    public static async Task<T> WriteAsync<T>(string input, Func<Task<T>> write)
    {
        var marked = new List<InputWriteTrace>();
        for (var trace = Current.Value; trace is not null; trace = trace._request)
            if (!trace._mayHaveLeft && (input != "\u001b" || trace._escapeIsMessage))
            {
                trace._mayHaveLeft = true;
                marked.Add(trace);
            }
        try
        {
            return await write();
        }
        catch (Exception ex) when (PhoneHomeTransportLoss.IsBeforeSend(ex) || PhoneHomeTransportLoss.IsTooLargeToSend(ex)
            || ex is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError })
        {
            marked.ForEach(trace => trace._mayHaveLeft = false);
            throw;
        }
    }

    public static Task WriteAsync(string input, Func<Task> write) =>
        WriteAsync(input, async () => { await write(); return true; });
}
