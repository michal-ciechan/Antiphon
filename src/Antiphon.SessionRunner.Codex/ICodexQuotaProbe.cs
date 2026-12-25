using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// The phone-home subscription quota read (<c>PhoneHomeOperation.ReadCodexQuota</c>) as the runner's command
/// dispatcher sees it (Herdr/Codex extraction slice 15, group R7): the members it called on
/// <see cref="CodexSubscriptionUsageProbe"/>, which implements this port. The registered probe is
/// <see cref="ICodexRunnerBackend.QuotaProbe"/>.
/// </summary>
public interface ICodexQuotaProbe
{
    /// <summary>The quota probe is configured and enabled (<c>PhoneHome:CodexQuota</c>).</summary>
    bool Enabled { get; }

    /// <summary>One bounded quota read for a runner-local account binding.</summary>
    Task<CodexQuotaReadResult> ReadAsync(CodexQuotaReadRequest request, CancellationToken ct);
}
