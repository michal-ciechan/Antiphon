using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.ApiKeys;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0166 S2 over the in-memory key reader (CARD-1729 Phase 9): global fallback, a missing key, the env-var path
/// and the unauthenticated path. The project-over-global pick through the real reader stays on Postgres in
/// <see cref="TrackerTokenResolverTests"/>; the reader's own query is ApiKeyEnvironmentReaderTests'.
/// </summary>
[Category("Unit")]
public sealed class TrackerTokenResolverUnitTests
{
    [Test]
    public async Task token_key_falls_back_to_global_when_project_has_none()
    {
        var keys = new InMemoryApiKeyEnvironmentReader();
        var projectId = Guid.NewGuid();
        var name = AddKey(keys, projectId: null, value: "sk-global");
        var sut = NewResolver(keys);

        var resolved = await sut.ResolveAsync(
            NewConfig() with { TokenKeyName = name },
            projectId,
            CancellationToken.None);

        resolved.ShouldNotBeNull();
        resolved!.ResolvedToken.ShouldBe("sk-global");
    }

    [Test]
    public async Task missing_token_key_returns_null_without_throwing()
    {
        var sut = NewResolver(new InMemoryApiKeyEnvironmentReader());

        var resolved = await sut.ResolveAsync(
            NewConfig() with { TokenKeyName = "does-not-exist" },
            projectId: null,
            CancellationToken.None);

        resolved.ShouldBeNull();
    }

    [Test]
    public async Task api_key_env_fallback_reads_environment_variable()
    {
        var envName = $"ANTIPHON_TEST_GH_TOKEN_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(envName, "env-token-value");
        try
        {
            var sut = NewResolver(new InMemoryApiKeyEnvironmentReader());
            var resolved = await sut.ResolveAsync(
                NewConfig() with { ApiKeyEnv = envName },
                projectId: null,
                CancellationToken.None);

            resolved.ShouldNotBeNull();
            resolved!.ResolvedToken.ShouldBe("env-token-value");
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
        }
    }

    [Test]
    public async Task no_token_key_and_no_env_resolves_unauthenticated()
    {
        var sut = NewResolver(new InMemoryApiKeyEnvironmentReader());

        var resolved = await sut.ResolveAsync(NewConfig(), projectId: null, CancellationToken.None);

        resolved.ShouldNotBeNull();
        resolved!.ResolvedToken.ShouldBeNull();
    }

    [Test]
    public void parser_reads_token_key_into_TokenKeyName()
    {
        var board = new Board
        {
            Id = Guid.NewGuid(),
            TrackerKind = TrackerKind.GitHubIssues,
            WorkflowDefinitions =
            [
                new BoardWorkflowDefinition
                {
                    Id = Guid.NewGuid(),
                    IsActive = true,
                    Version = 1,
                    Name = "wf",
                    Content = """
                        ---
                        tracker:
                          kind: github
                          repository: acme/app
                          token_key: github-antiphon-sync
                        ---
                        Work.
                        """,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                }
            ]
        };

        IssueTrackerConfigParser.TryParse(board, out var config, out var error).ShouldBeTrue(error);
        config!.TokenKeyName.ShouldBe("github-antiphon-sync");
    }

    private static TrackerTokenResolver NewResolver(IApiKeyEnvironmentReader keys) =>
        new(keys, new FakeApiKeyProtector(), NullLogger<TrackerTokenResolver>.Instance);

    private static IssueTrackerConfig NewConfig() =>
        new(
            TrackerKind.GitHubIssues,
            BaseUrl: "https://api.github.com",
            ProjectKey: null,
            Repository: "acme/app",
            ActiveStates: ["open"],
            ApiKeyEnv: null,
            Jql: null,
            Options: new Dictionary<string, string>());

    private static string AddKey(InMemoryApiKeyEnvironmentReader keys, Guid? projectId, string value)
    {
        var keyName = $"tok-{Guid.NewGuid():N}";
        var id = Guid.NewGuid();
        keys.ApiKeys.Insert(new ApiKey
        {
            Id = id,
            Name = keyName,
            ProjectId = projectId,
            Ciphertext = new FakeApiKeyProtector().Protect(id, value),
            ProtectionVersion = "v1",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        return keyName;
    }
}
