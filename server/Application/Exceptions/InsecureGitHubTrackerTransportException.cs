namespace Antiphon.Server.Application.Exceptions;

internal sealed class InsecureGitHubTrackerTransportException(string host, string publicMessage)
    : ValidationException("tracker.base_url", publicMessage, "tracker_insecure_transport",
        $"{publicMessage} Endpoint host: {host}.")
{
    public string Host { get; } = host;
    public string PublicMessage { get; } = publicMessage;
}
