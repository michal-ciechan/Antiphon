namespace Antiphon.Server.Application.Settings;

/// <summary>
/// CARD-0271. Section <c>MasterCiSweep</c>: the scheduled read of the latest finished CI push run on
/// master. An empty <see cref="Repository"/> (the default) switches it off: no recurring job, no row.
/// </summary>
public sealed class MasterCiSweepSettings
{
    public const string SectionName = "MasterCiSweep";

    /// <summary><c>github.com/OWNER/REPO</c>. Empty switches the sweep off.</summary>
    public string Repository { get; set; } = "";

    /// <summary>The numeric id of the <c>CI</c> workflow (<c>.github/workflows/ci.yml</c>) in <see cref="Repository"/>.</summary>
    public long WorkflowId { get; set; }

    /// <summary>The <c>gh</c> executable the server runs.</summary>
    public string GhExecutable { get; set; } = "gh";

    /// <summary>A file holding an Actions-read token for <see cref="Repository"/>, read on every attempt.</summary>
    public string TokenPath { get; set; } = "";

    /// <summary>Five-field cron, UTC. Default every five minutes.</summary>
    public string Cron { get; set; } = "*/5 * * * *";

    public string RecurringJobId { get; set; } = "antiphon:master-ci-sweep";

    public bool IsConfigured() => !string.IsNullOrWhiteSpace(Repository);
}
