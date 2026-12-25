using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>CARD-0271: RED STUB.</summary>
public sealed class MasterCiSweep(IMasterCiRunReader reader, IOptions<MasterCiSweepSettings> settings, TimeProvider clock,
    ILogger<MasterCiSweep> logger)
{
    public Task RunAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public IReadOnlyList<AttentionItemDto> Attention() => [];
}
