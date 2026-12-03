namespace Antiphon.Server.Application.Exceptions;

internal sealed class InsecureGitHubTrackerTransportException()
    : ValidationException("tracker.base_url", UserMessage, "tracker_insecure_transport", UserMessage)
{
    public const string UserMessage = "The stored GitHub tracker key requires an HTTPS endpoint.";
}
