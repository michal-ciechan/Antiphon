using Antiphon.Server.Application.Services;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// CARD-1677 S3: the <c>WorkspaceDiskLow</c> attention row. Report only: the alarm never deletes
/// anything. <see cref="Runners"/> maps an allow-listed runner id to the volume path its host
/// stats report for the worktree mount (<c>server2 -&gt; /work</c> in <c>appsettings.json</c>).
/// CARD-2639 retires D-11: <c>desktop -&gt; C:\</c> watches the desktop's drive root, matched by drive letter,
/// with the absolute floors only (no <see cref="UsedPercent"/>), and holds desktop Worktree tasks.
/// </summary>
public sealed class WorkspaceDiskAlarmSettings
{
    public const string SectionName = "WorkspaceDiskAlarm";
    public const int MinUsedPercent = 50;
    public const int MaxUsedPercent = 99;
    public const int MaxSampleFreshMinutes = 24 * 60;
    public const int MaxMinFreeGiB = 100_000;

    public bool Enabled { get; set; } = true;

    /// <summary>The row raises at this used percentage or above (integer compare, S-7). 50..99.</summary>
    public int UsedPercent { get; set; } = 85;

    /// <summary>A sample the server first observed longer ago than this raises nothing.</summary>
    public int SampleFreshMinutes { get; set; } = 15;

    /// <summary>
    /// CARD-1794 (5). Free space below this many GiB raises the row as an Error, even under <see cref="UsedPercent"/>
    /// (server2 reached 1.8 GB free with no alert). 0 turns the floor off. 0..<see cref="MaxMinFreeGiB"/>.
    /// </summary>
    public int MinFreeGiB { get; set; } = 40;

    /// <summary>Optional absolute warning floor in addition to the percentage warning.</summary>
    public int WarnFreeGiB { get; set; }

    /// <summary>Below this threshold new work waits on the affected runner. Zero disables admission holding.</summary>
    public int HoldFreeGiB { get; set; } = 20;

    public bool IncludeRootAndTemp { get; set; }

    /// <summary>
    /// Runner id to volume path. Empty in code: configuration binding merges dictionary keys, so a
    /// code default could never be removed by an operator. <c>appsettings.json</c> lists server2.
    /// </summary>
    public Dictionary<string, string> Runners { get; set; } = new(StringComparer.Ordinal);

    /// <summary>CARD-2639 D-1: a Windows drive root such as <c>C:\</c>. A pure string test, so it reads the same on Linux.</summary>
    internal static bool IsDriveRoot(string? volume) =>
        volume is { Length: 3 } && char.IsAsciiLetter(volume[0]) && volume[1] == ':' && volume[2] == '\\';

    /// <summary>CARD-2639 D-1: a desktop alias that is not exactly <c>desktop</c> (for example <c>Desktop</c> or <c>local</c>).</summary>
    internal static bool IsNonCanonicalDesktopKey(string runnerId) =>
        RunnerRequestIntent.IsDesktopAlias(runnerId)
        && !string.Equals(runnerId, RunnerPlatformWire.DesktopId, StringComparison.Ordinal);
}
