namespace Antiphon.Server.Application.Settings;

/// <summary>
/// CARD-2711. The nightly git maintenance of the main repositories in <see cref="Repositories"/>.
/// Section <c>RepositoryGitMaintenance</c>. <see cref="Enabled"/> false removes the recurring job.
/// </summary>
public sealed class RepositoryGitMaintenanceSettings
{
    public const string SectionName = "RepositoryGitMaintenance";

    /// <summary>
    /// False removes the recurring job. The pass writes <c>maintenance.auto=false</c> and <c>gc.auto=0</c>
    /// to each maintained repository's own config, and switching the job off does not remove them: that
    /// repository then gets no automatic gc or maintenance at all. To undo, run
    /// <c>git config --local --unset gc.auto</c> and <c>git config --local --unset maintenance.auto</c> in it.
    /// </summary>
    public bool Enabled { get; set; } = true;

    public string RecurringJobId { get; set; } = "antiphon:repository-git-maintenance";

    /// <summary>
    /// The main repositories to maintain, separated by <c>;</c>. Default: Antiphon's own checkout
    /// <c>C:\src\Antiphon</c> on Windows, and nothing elsewhere (Linux runner mirrors keep their own gc,
    /// CARD-1817). Other projects' repositories are never maintained or configured unless listed here.
    /// </summary>
    public string Repositories { get; set; } = OperatingSystem.IsWindows() ? @"C:\src\Antiphon" : "";

    /// <summary><see cref="Repositories"/> split on <c>;</c>, trimmed, blanks dropped.</summary>
    public IReadOnlyList<string> RepositoryList() =>
        Repositories.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Five-field daily cron. Default 23:00, before the nightly run takes the native-run lock
    /// (it must start by 01:00 London and may run to 08:00). A busy night defers to the next one.
    /// </summary>
    public string Cron { get; set; } = "0 23 * * *";

    /// <summary>IANA timezone id. Default Europe/London.</summary>
    public string TimeZoneId { get; set; } = "Europe/London";

    /// <summary>
    /// Wall-clock limit for one <c>git maintenance run --task</c>. The 2026-12-24 backlog pass
    /// (eight weeks) took 203 s for pack-refs and about 110 s per loose-objects run; a daily pass
    /// is far smaller. A kill at the limit can leave maintenance.lock, which the attention item reports.
    /// </summary>
    public int StepTimeoutMinutes { get; set; } = 30;

    /// <summary><c>pack.threads</c> for each step, so a repack cannot take every core.</summary>
    public int PackThreads { get; set; } = 2;

    /// <summary>
    /// The shared native-run lock a release cut, nightly or Impact run holds on this machine
    /// (<c>&lt;CoordinationRoot&gt;\native-run.lock</c>). While it exists no step starts. Empty
    /// disables the check; the default is empty off Windows, where no such run takes it.
    /// </summary>
    public string ReleaseLaneLockPath { get; set; } =
        OperatingSystem.IsWindows() ? @"C:\Antiphon\verification\native-run.lock" : "";

    /// <summary>
    /// Loose objects above this raise attention. Git's own <c>gc.auto</c> threshold is 6,700 and a
    /// daily loose-objects step leaves almost none, so 20,000 means several nights were missed.
    /// 130,514 made a one-branch fetch take 38 to 100 s.
    /// </summary>
    public int LooseObjectLimit { get; set; } = 20_000;

    /// <summary>
    /// Pack files above this raise attention. 415 packs went with 21 s fetches; one pass left 244
    /// with 4 s fetches, and incremental-repack only merges small packs, so the count falls slowly.
    /// </summary>
    public int PackLimit { get; set; } = 300;

    /// <summary>
    /// Loose ref files above this raise attention. Normal work moves a few hundred refs a day, so
    /// 5,000 means pack-refs has not run for days; 36,770 made listing all refs take 8.5 s.
    /// </summary>
    public int LooseRefLimit { get; set; } = 5_000;

    public IEnumerable<string> Validate()
    {
        if (string.IsNullOrWhiteSpace(RecurringJobId))
            yield return SectionName + ":RecurringJobId must not be empty.";
        if (string.IsNullOrWhiteSpace(Cron) || Cron.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length != 5)
            yield return SectionName + ":Cron must have five fields.";
        if (string.IsNullOrWhiteSpace(TimeZoneId))
            yield return SectionName + ":TimeZoneId must not be empty.";
        if (StepTimeoutMinutes is < 1 or > 180)
            yield return SectionName + ":StepTimeoutMinutes must be between 1 and 180.";
        if (PackThreads is < 1 or > 64)
            yield return SectionName + ":PackThreads must be between 1 and 64.";
        if (LooseObjectLimit < 1 || PackLimit < 1 || LooseRefLimit < 1)
            yield return SectionName + ": LooseObjectLimit, PackLimit and LooseRefLimit must be at least 1.";
    }
}
