using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api;

/// <summary>
/// GitHub #292: logs, once at startup, when the instance shares reviewer sessions but Claude Code could not keep one
/// (<see cref="ReviewReviewerSessions.StartupWarning"/>). A run that asks for shared sessions itself (an eval variant) is warned
/// about in the run, once, when a resume finds no conversation.
/// </summary>
internal sealed class ReviewReviewerStartupWarnings(IOptions<ReviewReviewerSettings> reviewers, ILogger<ReviewReviewerStartupWarnings> logger)
    : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var settings = reviewers.Value;
        if (ReviewReviewerSessions.StartupWarning(settings.Session, settings.SessionConfigDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.GetEnvironmentVariable, Writable, File.Exists)
            is { } warning)
            logger.LogWarning("{Warning}", warning);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>The folder exists or can be made, and a file can be written in it (as the reviewer runner will need).</summary>
    private static bool Writable(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }

        return CliReviewAgentRunner.CanWrite(directory);
    }
}
