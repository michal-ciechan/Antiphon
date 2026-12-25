namespace Antiphon.SessionRunner;

/// <summary>
/// The phone-home settings the runner's Codex code reads (Herdr/Codex extraction slice 15): the port the
/// Codex project declares and the runner's <c>PhoneHomeSettings</c> implements, so the auth and quota probes
/// read the same bound, validated and post-configured <c>PhoneHome</c> object as before without the Codex
/// project referencing the runner. The <c>PhoneHome:CodexHome</c> and <c>PhoneHome:CodexQuota</c>
/// configuration shape is unchanged.
/// </summary>
public interface ICodexPhoneHomeSettings
{
    /// <summary><c>PhoneHome:CodexHome</c>: the runner's own <c>CODEX_HOME</c>.</summary>
    string CodexHome { get; }

    /// <summary><c>PhoneHome:CodexQuota</c>: the standing subscription quota probe.</summary>
    CodexQuotaProbeSettings CodexQuota { get; }
}
