using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Infrastructure.GitHub;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class MasterCiRunReaderTests
{
    [Test]
    public async Task Completed_master_failure_yields_a_typed_observation()
    {
        var tokenPath = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tokenPath, "fake-actions-read-token\n");
            var reader = new GhMasterCiRunReader("gh", "github.com/acme/antiphon", 71, tokenPath,
                NullLogger<GhMasterCiRunReader>.Instance, (_, _) => Task.FromResult(new GhMasterCiRunReader.GhCapture(
                    0, """
                        [{"workflowDatabaseId":71,"databaseId":12345678901,"number":19,"attempt":2,"headBranch":"master","headSha":"0123456789abcdef0123456789abcdef01234567","event":"push","status":"completed","conclusion":"failure","updatedAt":"2026-12-02T10:11:12Z"}]
                        """u8.ToArray(), ReadOnlyMemory<byte>.Empty)));

            var result = await reader.ReadAsync(CancellationToken.None);

            result.Outcome.ShouldBe(MasterCiReadOutcome.Observed);
            result.Run.ShouldBe(new MasterCiRun(12345678901, 19, 2,
                "0123456789abcdef0123456789abcdef01234567", MasterCiConclusion.Failure,
                new DateTimeOffset(2026, 12, 2, 10, 11, 12, TimeSpan.Zero),
                new Uri("https://github.com/acme/antiphon/actions/runs/12345678901")));
        }
        finally
        {
            File.Delete(tokenPath);
        }
    }
}
