namespace Antiphon.TestSupport;

/// <summary>The launcher rendezvous is separate from the holder's challenged connection.</summary>
internal static class FixturePublicationProtocol
{
    public const string Command = "publish-fake-pty-host";
    public const string Prepared = "prepared";
    public const string Commit = "commit";
    public const string Committed = "committed";
    public const string Report = "report";
    public const string ReportThenDisconnect = "report-then-disconnect";
    public const string Published = "published";
    public const string CloseStdout = "close-stdout";
    public const string Cancel = "cancel";
    public const string Disconnect = "disconnect";
    public const string Stopped = "stopped";
    public const string JoinedPrefix = "fake-host joined ";
    public static readonly TimeSpan LaunchBudget = TimeSpan.FromSeconds(5);

    public sealed record Started(int LauncherPid, FixtureProcessIdentity Child);
    public sealed record Joined(Started Launch, int ExitCode);
}
