using System.Diagnostics;
using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Infrastructure.GitHub;

public sealed class GhMasterCiRunReader : IMasterCiRunReader
{
    internal GhMasterCiRunReader(string executable, string repository, long workflowId, string tokenPath,
        ILogger<GhMasterCiRunReader> logger, Func<ProcessStartInfo, CancellationToken, Task<GhCapture>> run)
    {
    }

    // Pre-implementation reader for the V-1 red witness.
    public Task<MasterCiReadResult> ReadAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new MasterCiReadResult(MasterCiReadOutcome.NoConclusiveRun));

    internal sealed record GhCapture(int ExitCode, ReadOnlyMemory<byte> Stdout, ReadOnlyMemory<byte> Stderr,
        MasterCiReadOutcome? Refusal = null);
}
