using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-2424 (D-7, D-11): runs one workflow command node against a detached worktree of the pinned head. The runner owns the
/// checkout (<see cref="IReviewCheckout"/>) and hands the child to <see cref="IReviewCommandProcess"/>; it never receives a
/// credential, and the fetch credential stays in the checkout's own git process.
/// </summary>
public interface IReviewCommandRunner
{
    Task<ReviewCommandResult> RunAsync(ReviewCommandRequest request, CancellationToken ct);
}

/// <summary>
/// One command node call. <see cref="HeadSha"/> is the iteration's pinned head, and <c>{headSha}</c> in
/// <see cref="Arguments"/> is already expanded to it; <c>{checkout}</c> and <c>{scratch}</c> are expanded by the process
/// launcher to the paths the child sees. <see cref="TimeoutSeconds"/> is the node's own <c>timeout</c>, or null for
/// <c>Review:CommandTimeoutSeconds</c>.
/// </summary>
public sealed record ReviewCommandRequest(
    string NodeId,
    ReviewHost Host,
    string Repo,
    string? LocalPath,
    int? PrNumber,
    string HeadSha,
    string Executable,
    IReadOnlyList<string> Arguments,
    IReadOnlyList<int> AcceptExit,
    int? TimeoutSeconds);

/// <summary>
/// A command call's outcome. <see cref="Status"/> is <c>ok</c> or one of the refusal and failure codes
/// (<c>command-nodes-disabled</c>, <c>script-extensions-disabled</c>, <c>isolation-unavailable</c>,
/// <c>invalid-configuration</c>, <c>checkout-unavailable</c>, <c>checkout-failed</c>, <c>response-too-large</c>,
/// <c>timeout</c>, <c>process-error</c>, <c>invalid-output</c>). <see cref="Stdout"/> is set only for <c>ok</c>.
/// </summary>
public sealed record ReviewCommandResult(string Status, string? Stdout = null, int? ExitCode = null, string? Isolation = null);

/// <summary>
/// CARD-2424 (D-11): the process port for a command node, implemented by the script launcher beside its extension
/// <c>InvokeAsync</c>. Stdin is empty; stdout and stderr are capped at 16 KiB; an exit outside
/// <see cref="ReviewCommandProcessRequest.AcceptExit"/> discards stdout.
/// </summary>
public interface IReviewCommandProcess
{
    Task<ReviewCommandResult> RunCommandAsync(ReviewCommandProcessRequest request, CancellationToken ct);
}

/// <summary>
/// One child start. <see cref="Checkout"/> is the host path of the detached worktree (bound read-only at
/// <c>/work/checkout</c> under Linux bubblewrap). <see cref="Isolation"/> is <c>Review:CommandIsolation</c>.
/// </summary>
public sealed record ReviewCommandProcessRequest(
    string Executable,
    IReadOnlyList<string> Arguments,
    string Checkout,
    string Isolation,
    int TimeoutSeconds,
    IReadOnlyList<int> AcceptExit);
