namespace Antiphon.PtyHost;

/// <summary>
/// Minimal append-only file logger. The host is detached with no console; this file
/// (<c>logs/pty-hosts/&lt;sessionId&gt;.log</c>) is its only diagnostic surface.
/// </summary>
public sealed class HostLog(string? path)
{
    internal object Gate { get; } = new();

    public void Info(string message) => Write("INF", message);
    public void Warn(string message) => Write("WRN", message);

    public void Error(string message, Exception? ex = null) =>
        Write("ERR", ex is null ? message : $"{message}: {ex}");

    internal void TryWriteSignal(string message) => Write("WRN", message, skipIfBusy: true);

    private void Write(string level, string message, bool skipIfBusy = false)
    {
        if (path is null)
            return;

        var entered = false;
        try
        {
            if (skipIfBusy)
            {
                Monitor.TryEnter(Gate, ref entered);
                if (!entered)
                    return;
            }
            else
            {
                Monitor.Enter(Gate, ref entered);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            }
            File.AppendAllText(path, $"{DateTime.UtcNow:O} [{level}] {message}{Environment.NewLine}");
        }
        catch
        {
            // Logging must never take the host down.
        }
        finally
        {
            if (entered)
                Monitor.Exit(Gate);
        }
    }
}
