namespace Antiphon.PtyHost;

/// <summary>
/// Minimal append-only file logger. The host is detached with no console; this file
/// (<c>logs/pty-hosts/&lt;sessionId&gt;.log</c>) is its only diagnostic surface.
/// </summary>
public sealed class HostLog(string? path)
{
    private Thread? _signalWriter;
    internal object Gate { get; } = new();

    public void Info(string message) => Write("INF", message);
    public void Warn(string message) => Write("WRN", message);

    public void Error(string message, Exception? ex = null) =>
        Write("ERR", ex is null ? message : $"{message}: {ex}");

    internal void TryWriteSignal(string message)
    {
        if (path is null || !Monitor.TryEnter(Gate))
            return;

        Thread writer;
        try
        {
            if (_signalWriter is { IsAlive: true })
                return;

            writer = new Thread(() => Append("WRN", message, createDirectory: false)) { IsBackground = true };
            _signalWriter = writer;
            writer.Start();
        }
        catch
        {
            // Failure to start the writer must still allow shutdown.
            return;
        }
        finally
        {
            Monitor.Exit(Gate);
        }

        // TERM/HUP can terminate the process as soon as the callback returns.
        // Give healthy storage a chance to record the signal, even on a busy thread pool.
        writer.Join(TimeSpan.FromMilliseconds(100));
    }

    private void Write(string level, string message)
    {
        lock (Gate)
        {
            // Child exit publication and console shutdown also log to this file.
            // Skip competing writes while the single background append is outstanding.
            if (_signalWriter is not { IsAlive: true })
                Append(level, message, createDirectory: true);
        }
    }

    private void Append(string level, string message, bool createDirectory)
    {
        if (path is null)
            return;

        try
        {
            if (createDirectory)
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, $"{DateTime.UtcNow:O} [{level}] {message}{Environment.NewLine}");
        }
        catch
        {
            // Logging must never take the host down.
        }
    }
}
