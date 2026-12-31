using System.Net.Http.Json;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-2896 S4 review. The three task-retention routes refuse a caller without the operator token and change nothing.</summary>
[NotInParallel]
[ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerClass)]
[Category("Integration")]
public sealed class TaskRetentionEndpointTests
{
    private readonly AntiphonWebAppFactory _factory;
    public TaskRetentionEndpointTests(AntiphonWebAppFactory factory) => _factory = factory;

    [Test]
    public async Task C2896_Every_task_retention_route_needs_the_operator_token()
    {
        using var client = _factory.CreateClient();

        using var list = await client.GetAsync(TaskRetentionEndpoints.ArchivesPath);
        using var restore = await client.PostAsJsonAsync(TaskRetentionEndpoints.RestorePath, new { rootTaskId = Guid.NewGuid(), dryRun = false });
        using var prune = await client.PostAsJsonAsync(TaskRetentionEndpoints.PrunePath, new { execute = true });

        foreach (var response in new[] { list, restore, prune })
        {
            ((int)response.StatusCode).ShouldBe(403, response.RequestMessage?.RequestUri?.AbsolutePath);
            (await response.Content.ReadAsStringAsync()).ShouldContain("operator_token_required");
        }
    }
}
