using System.Net;
using Antiphon.E2E.Fixtures;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.E2E;

/// <summary>
/// rc run 10c0fae6 (e2e-ordinary-all-split-46): Program boots in Development, whose host defaults add the server assembly's
/// <c>dotnet user-secrets</c> store (antiphon-server). On the desktop that store holds the operator's review settings,
/// <c>Review:DefaultViewerLogin</c> among them, so every request to the E2E host ran as the operator rather than the seeded
/// admin and <c>ContractSnapshotTests.Page_story_contracts</c> saw none of the asks it opened for "admin"; server2, with no
/// store, passed. The E2E host reads no user-secrets source at all, whatever machine it boots on (the service host's twin is
/// <c>ProductionRunnerIsolationTests.The_shared_host_reads_no_user_secrets_store</c>).
/// </summary>
[NotInParallel]
[ParallelLimiter<ProcessSpawnLimit>]
public class E2EHostConfigurationIsolationTests
{
    [Test]
    public async Task The_shared_E2E_host_reads_no_user_secrets_store()
    {
        var app = await SharedApp.GetAsync();
        (await app.HttpClient.GetAsync("/health")).StatusCode.ShouldBe(HttpStatusCode.OK, "control: the shared host is up");

        var root = (IConfigurationRoot)app.Services.GetRequiredService<IConfiguration>();
        UserSecretsProviders(root.Providers).ShouldBeEmpty("the machine's user-secrets store must not configure the E2E host");
    }

    private static IEnumerable<string> UserSecretsProviders(IEnumerable<IConfigurationProvider> providers) =>
        providers.SelectMany(p => p switch
        {
            JsonConfigurationProvider { Source.Path: AntiphonAppFixture.UserSecretsFileName } json => new[] { json.Source.Path! },
            ChainedConfigurationProvider { Configuration: IConfigurationRoot inner } => UserSecretsProviders(inner.Providers),
            _ => Enumerable.Empty<string>(),
        });
}
