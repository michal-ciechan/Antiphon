using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Shouldly;

namespace Antiphon.Tests.Review;

/// <summary>Allows adapter protocol tests to exercise the transport with a known bound target.</summary>
internal sealed class GitHubWriteFenceStub : IGitHubReviewWriteFence
{
    internal static readonly CodeHostTarget Target = new("ghe", ReviewHost.GitHub, "acme/widgets", 42)
    {
        GitHubAuthority = "https://ghe.example/api/v3",
        GitHubRepositoryId = 4242,
        ReviewRunId = Guid.Parse("122155a3-65ef-4737-bb3d-c50324de1776"),
    };

    public Task<HttpResponseMessage> SendAsync(Guid runId, CodeHostTarget target,
        Func<CancellationToken, Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        runId.ShouldBe(Target.ReviewRunId!.Value);
        target.ShouldBe(Target);
        return send(ct);
    }
}
