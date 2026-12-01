using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Infrastructure.Security;

/// <summary>
/// The readiness handshake of the app-wide data protection key ring. The API key protector and the agent
/// TUI secret protector both ask it before and after every operation, so a key ring whose folder, keys or
/// key protection drifted after startup refuses instead of encrypting with something that will not decrypt.
/// </summary>
public sealed class DataProtectionKeyRingReadiness
{
    private readonly Func<bool> _evaluate;
    private readonly Func<bool> _revalidateAndObserveBeforeOperation;
    private readonly Func<bool> _revalidateAndObserveAfterOperation;
    private readonly Func<Guid, bool> _revalidateAndObserveBeforeOperationForKey;
    private readonly Func<Guid, bool> _revalidateAndObserveAfterOperationForKey;

    internal DataProtectionKeyRingReadiness(
        Func<bool> evaluate,
        Func<bool>? revalidateAndObserveBeforeOperation = null,
        Func<bool>? revalidateAndObserveAfterOperation = null,
        Func<Guid, bool>? revalidateAndObserveBeforeOperationForKey = null,
        Func<Guid, bool>? revalidateAndObserveAfterOperationForKey = null)
    {
        _evaluate = evaluate ?? throw new ArgumentNullException(nameof(evaluate));
        _revalidateAndObserveBeforeOperation = revalidateAndObserveBeforeOperation ?? evaluate;
        _revalidateAndObserveAfterOperation = revalidateAndObserveAfterOperation
            ?? _revalidateAndObserveBeforeOperation;
        _revalidateAndObserveBeforeOperationForKey = revalidateAndObserveBeforeOperationForKey
            ?? (_ => _revalidateAndObserveBeforeOperation());
        _revalidateAndObserveAfterOperationForKey = revalidateAndObserveAfterOperationForKey
            ?? (_ => _revalidateAndObserveAfterOperation());
    }

    public bool IsReady => TryEvaluate(_evaluate);

    internal bool RevalidateAndObserveBeforeOperation() =>
        TryEvaluate(_revalidateAndObserveBeforeOperation);

    internal bool RevalidateAndObserveAfterOperation() =>
        TryEvaluate(_revalidateAndObserveAfterOperation);

    internal bool RevalidateAndObserveBeforeOperation(Guid requiredKeyId) =>
        TryEvaluate(() => _revalidateAndObserveBeforeOperationForKey(requiredKeyId));

    internal bool RevalidateAndObserveAfterOperation(Guid requiredKeyId) =>
        TryEvaluate(() => _revalidateAndObserveAfterOperationForKey(requiredKeyId));

    private static bool TryEvaluate(Func<bool> evaluate)
    {
        try
        {
            return evaluate();
        }
        catch (Exception exception) when (exception is CryptographicException
                                          or InvalidDataException
                                          or IOException
                                          or UnauthorizedAccessException
                                          or PlatformNotSupportedException
                                          or System.Security.SecurityException
                                          or ArgumentException)
        {
            return false;
        }
    }
}

/// <summary>
/// What the data protection key ring setup found at startup (GitHub #84). When <see cref="Ready"/> is false
/// no key is created, so the framework's own key ring preload fails on every start; the startup notice
/// replaces that stack trace with one warning that says what will not work.
/// </summary>
public sealed record DataProtectionKeyRingStatus(bool Ready, string? KeyRingPath, string? Reason)
{
    /// <summary>The framework's startup event for an empty ring that may not grow a key.</summary>
    public const int KeyRingFailedToLoadOnStartupEventId = 66;

    /// <summary>
    /// Deprecated <c>AgentTui:*</c> keys whose values were used because the <c>DataProtection:*</c> key was not
    /// set. The startup notice warns once per entry.
    /// </summary>
    public IReadOnlyList<DataProtectionKeyAlias> DeprecatedKeysUsed { get; init; } = [];

    /// <summary>Whether <paramref name="e"/> is the framework's key ring preload failure (event 66 of the key ring provider).</summary>
    public static bool IsPreloadFailure(Serilog.Events.LogEvent e) =>
        e.Properties.TryGetValue("SourceContext", out var source)
        && source is Serilog.Events.ScalarValue { Value: string context }
        && context.StartsWith("Microsoft.AspNetCore.DataProtection", StringComparison.Ordinal)
        && e.Properties.TryGetValue("EventId", out var eventId)
        && eventId is Serilog.Events.StructureValue structure
        && structure.Properties.Any(p => p.Name == "Id"
            && p.Value is Serilog.Events.ScalarValue { Value: int id } && id == KeyRingFailedToLoadOnStartupEventId);

    /// <summary>
    /// The exclusion the server's Serilog pipeline installs (Program.cs): it drops the preload failure only while
    /// <paramref name="status"/> says the ring is not ready; a ready or unknown ring keeps every event.
    /// </summary>
    public static Func<Serilog.Events.LogEvent, bool> PreloadFailureExclusion(DataProtectionKeyRingStatus? status)
    {
        var unready = status is { Ready: false };
        return e => unready && IsPreloadFailure(e);
    }
}

/// <summary>
/// Logs, once at startup, each deprecated key ring setting still in use, and what an unready key ring means
/// for this server (GitHub #84).
/// </summary>
internal sealed class DataProtectionKeyRingStartupNotice(
    DataProtectionKeyRingStatus status,
    IOptions<ReviewSettings> review,
    Microsoft.Extensions.Logging.ILogger<DataProtectionKeyRingStartupNotice> logger) : Microsoft.Extensions.Hosting.IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var alias in status.DeprecatedKeysUsed)
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger,
                "Configuration key {OldKey} is deprecated and is removed in the next major. Its value is used because {NewKey} is not set; rename it (environment variable {NewEnvironmentKey}). See docs/agent-credentials.md (Key ring).",
                alias.OldKey, alias.NewKey, alias.NewKey.Replace(":", "__", StringComparison.Ordinal));
        }

        if (status.Ready)
            return Task.CompletedTask;

        var auth = review.Value.Auth;
        var signInOn = string.Equals(auth.Mode?.Trim(), ReviewAuthModes.GitHub, StringComparison.OrdinalIgnoreCase);
        var signIn = !signInOn
            ? "Review sign-in is off."
            : string.IsNullOrWhiteSpace(auth.KeyRingPath)
                ? "Review sign-in is on and uses this key ring, so sign-in cookies cannot be issued: set Review:Auth:KeyRingPath to a folder that survives restarts."
                : $"Review sign-in uses its own key ring ({auth.KeyRingPath}) and is not affected.";
        var level = signInOn && string.IsNullOrWhiteSpace(auth.KeyRingPath)
            ? Microsoft.Extensions.Logging.LogLevel.Error
            : Microsoft.Extensions.Logging.LogLevel.Warning;
        Microsoft.Extensions.Logging.LoggerExtensions.Log(logger, level,
            "Data protection key ring {KeyRingPath} is not ready ({Reason}), so no key is created. Stored API keys and agent TUI managed secrets cannot be saved or read until it is. {SignIn} See docs/agent-credentials.md (Key ring in containers).",
            status.KeyRingPath ?? "(none)", status.Reason ?? "unknown", signIn);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
