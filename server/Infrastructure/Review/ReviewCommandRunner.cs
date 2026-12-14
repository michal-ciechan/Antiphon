using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Review;

/// <summary>
/// CARD-2424 (D-3, D-7, D-8, D-11): runs a command node. It requires the script launcher (<see cref="IReviewCommandProcess"/>,
/// registered with <c>Review:ScriptExtensionsEnabled</c>), refuses <c>Review:CommandIsolation</c> <c>none</c> and a timeout
/// setting outside 1 to 30 seconds before any checkout, cuts a detached worktree of the pinned head through
/// <see cref="IReviewCheckout"/> (the mirror under <c>Review:Agents:MirrorRoot</c>), and removes it afterwards. It takes no
/// git credential: the fetch credential stays in the checkout's own git process.
/// </summary>
/// <remarks>S2 stub: every call is refused with <c>script-extensions-disabled</c> and nothing is checked out. S4 wires the checkout.</remarks>
public sealed class ReviewCommandRunner(
    IReviewCheckout checkout,
    IOptionsMonitor<ReviewCommandSettings> settings,
    IOptions<ReviewAgentSettings> agents,
    IReviewCommandProcess? process = null) : IReviewCommandRunner
{
    internal IReviewCheckout Checkout { get; } = checkout;
    internal IOptionsMonitor<ReviewCommandSettings> Settings { get; } = settings;
    internal IOptions<ReviewAgentSettings> Agents { get; } = agents;
    internal IReviewCommandProcess? Process { get; } = process;

    public Task<ReviewCommandResult> RunAsync(ReviewCommandRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new ReviewCommandResult("script-extensions-disabled"));
    }
}
