using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// A <see cref="PtyDeliveryProfile"/> on the modern-pair verdict for a host whose attached fake adapter stands in for the
/// pseudoconsole: these fixtures certify the queue, brief and receipt paths, and Linux cannot load the Windows
/// redistributable that gates the production modern verdict. Only the verdict is given (through the profile's internal
/// decision constructor); the ceilings are still built from <paramref name="settings"/> at every read, so they are exactly
/// <c>settings.CeilingsFor(PtyBackend.ModernConPty, ...)</c> (CARD-2495 removed the cached ceilings field these fixtures
/// used to overwrite by reflection).
/// </summary>
internal static class SyntheticPtyDeliveryProfile
{
    /// <summary>
    /// No session runner to corroborate: the probe a paste-path verdict starts finds no client, which is no evidence, so
    /// the given verdict stands. The host's own runner fakes answer capabilities with a non-pty backend and would downgrade it.
    /// </summary>
    private static readonly IServiceScopeFactory NoRunner =
        new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

    public static PtyDeliveryProfile Modern(DelegationSettings settings, string reason) =>
        new(NoRunner, NullLogger<PtyDeliveryProfile>.Instance, Options.Create(settings), timeProvider: null,
            new PtyBackendDecision(PtyBackend.ModernConPty, ConPtyDllPath: null, Requested: "modern", Reason: reason));
}
