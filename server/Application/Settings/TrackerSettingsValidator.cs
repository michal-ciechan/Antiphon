using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

public sealed class TrackerSettingsValidator : IValidateOptions<TrackerSettings>
{
    public ValidateOptionsResult Validate(string? name, TrackerSettings options)
    {
        if (options.CardStatePushTimeoutSeconds < 1)
        {
            return ValidateOptionsResult.Fail(
                "Tracker:CardStatePushTimeoutSeconds must be at least 1.");
        }

        if (options.GitHubEnterpriseHosts is null
            || options.GitHubEnterpriseHosts.Any(host => Uri.CheckHostName(host) != UriHostNameType.Dns
                || !host.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-')))
        {
            return ValidateOptionsResult.Fail(
                "Tracker:GitHubEnterpriseHosts must contain bare DNS hostnames (use ASCII or punycode).");
        }

        return ValidateOptionsResult.Success;
    }
}
