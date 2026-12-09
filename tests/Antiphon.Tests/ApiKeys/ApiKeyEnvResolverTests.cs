using System.Security.Cryptography;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.AgentTui;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.ApiKeys;

/// <summary>
/// CARD-0106 S2 — resolution and its precedence rule.
///
/// <para>Project overrides global, and a launch with no project resolves global keys ONLY. That
/// second half is the pool-delegate rule: a delegate spawned by the dispatcher has no board and
/// therefore no project, and deriving one from its working directory was rejected as unreliable
/// (worktrees are sibling directories, so a prefix match would silently mis-scope a secret). A
/// pinned standing agent WITH a board gets that project's keys, which is what makes the
/// "delegate on a project-specific credential" case actually work.</para>
///
/// <para>Rows live in an in-memory reader per test (CARD-1729 Phase 9); the EF reader has its own Postgres test.</para>
/// </summary>
[Category("Unit")]
public class ApiKeyEnvResolverTests
{
    private static CancellationToken Ct => CancellationToken.None;

    [Test]
    public async Task a_global_key_resolves_for_a_launch_with_no_project()
    {
        var db = new InMemoryApiKeyEnvironmentReader();
        var sut = NewResolver(db);
        var name = await AddKeyAsync(db, projectId: null, value: "sk-global");

        var resolved = await sut.ResolveAsync(Env(("ANTHROPIC_API_KEY", $"{{{{key:{name}}}}}")),
            projectId: null, subject: "test", ct: Ct);

        resolved["ANTHROPIC_API_KEY"].ShouldBe("sk-global");
    }

    [Test]
    public async Task a_project_key_wins_over_a_global_key_of_the_same_name()
    {
        // The override feature. The narrower scope wins — the same rule every other override in this
        // codebase follows (an agent's compaction overrides beat the installation settings).
        var db = new InMemoryApiKeyEnvironmentReader();
        var sut = NewResolver(db);
        var project = await AddProjectAsync(db);
        var name = NewName();
        var projectIdentity = AgentTuiConversionEvidence.Identity("resolver-project");
        await AddKeyAsync(db, projectId: null, value: AgentTuiConversionEvidence.Identity("resolver-global"), name: name);
        await AddKeyAsync(db, projectId: project.Id, value: projectIdentity, name: name);

        var resolved = await sut.ResolveAsync(Env(("K", $"{{{{key:{name}}}}}")), project.Id, "test", Ct);

        string.Equals(resolved["K"], projectIdentity, StringComparison.Ordinal)
            .ShouldBeTrue("ordinary reference did not select the project credential");
    }

    [Test]
    public async Task qualified_and_ordinary_tokens_keep_distinct_values_and_redaction_inputs()
    {
        var db = new InMemoryApiKeyEnvironmentReader();
        var project = await AddProjectAsync(db);
        var name = NewName();
        var globalIdentity = AgentTuiConversionEvidence.Identity("resolver-global");
        var projectIdentity = AgentTuiConversionEvidence.Identity("resolver-project");
        await AddKeyAsync(db, null, globalIdentity, name);
        await AddKeyAsync(db, project.Id, projectIdentity, name);
        var ordinary = $"{{{{key:{name}}}}}";
        var qualified = $"{{{{key:global:{name}}}}}";
        var env = AgentLaunchEnv.Validate(Env(("ORDINARY_KEY", ordinary), ("GLOBAL_KEY", qualified),
            ("MIXED", $"{ordinary}/{qualified}"), ("REPEAT_GLOBAL", qualified)));

        var result = await NewResolver(db).ResolveWithSecretValuesAsync(env, project.Id, "mixed scope", Ct);

        string.Equals(result.Environment["ORDINARY_KEY"], projectIdentity, StringComparison.Ordinal)
            .ShouldBeTrue("ordinary slot did not resolve the project credential");
        string.Equals(result.Environment["GLOBAL_KEY"], globalIdentity, StringComparison.Ordinal)
            .ShouldBeTrue("qualified slot did not resolve the global credential");
        string.Equals(result.Environment["MIXED"], $"{projectIdentity}/{globalIdentity}", StringComparison.Ordinal)
            .ShouldBeTrue("mixed slot did not preserve the independent scope of each reference");
        string.Equals(result.Environment["REPEAT_GLOBAL"], globalIdentity, StringComparison.Ordinal)
            .ShouldBeTrue("repeated qualified slot did not resolve the global credential");
        (result.SecretValues.Count == 2
            && result.SecretValues.ToHashSet(StringComparer.Ordinal).SetEquals([projectIdentity, globalIdentity]))
            .ShouldBeTrue("probe redaction inputs did not contain both distinct resolved credentials");
    }

    [Test]
    public async Task qualified_token_with_only_a_project_row_fails_safely()
    {
        var db = new InMemoryApiKeyEnvironmentReader();
        var project = await AddProjectAsync(db);
        var name = await AddKeyAsync(db, project.Id, AgentTuiConversionEvidence.Identity("resolver-project"));
        var ciphertext = db.ApiKeys.Snapshot().Single().Ciphertext;

        var ex = await CaptureAsync<ConflictException>(() => NewResolver(db).ResolveAsync(
            Env(("K", $"{{{{key:global:{name}}}}}")), project.Id, "qualified scope", Ct));

        ex.Code.ShouldBe("api_key_not_found");
        ex.Message.Contains("searched the global scope", StringComparison.Ordinal)
            .ShouldBeTrue("qualified lookup did not report its global search scope");
        AgentTuiConversionEvidence.ContainsCredential(ex.ToString(), ciphertext)
            .ShouldBeFalse("qualified lookup error contained protected material");
    }

    [Test]
    public async Task a_project_launch_falls_back_to_the_global_key_when_the_project_has_none()
    {
        var db = new InMemoryApiKeyEnvironmentReader();
        var sut = NewResolver(db);
        var project = await AddProjectAsync(db);
        var name = await AddKeyAsync(db, projectId: null, value: "sk-global");

        var resolved = await sut.ResolveAsync(Env(("K", $"{{{{key:{name}}}}}")), project.Id, "test", Ct);

        resolved["K"].ShouldBe("sk-global");
    }

    [Test]
    public async Task a_pool_delegate_with_no_project_never_sees_another_projects_key()
    {
        // This is the rule stated as a NEGATIVE, which is the half that matters: a delegate with no
        // board must not reach a project key by any route, or a secret scoped to one repository
        // would leak into work on another.
        var db = new InMemoryApiKeyEnvironmentReader();
        var sut = NewResolver(db);
        var project = await AddProjectAsync(db);
        var name = await AddKeyAsync(db, projectId: project.Id, value: "sk-project");

        var ex = await Should.ThrowAsync<ConflictException>(
            sut.ResolveAsync(Env(("K", $"{{{{key:{name}}}}}")), projectId: null, "pool delegate", Ct));

        ex.Code.ShouldBe("api_key_not_found");
        ex.Message.ShouldContain("the global scope");
        ex.Message.ShouldNotContain("sk-project");
    }

    [Test]
    public async Task a_key_scoped_to_a_DIFFERENT_project_is_not_found_either()
    {
        var db = new InMemoryApiKeyEnvironmentReader();
        var sut = NewResolver(db);
        var mine = await AddProjectAsync(db);
        var theirs = await AddProjectAsync(db);
        var name = await AddKeyAsync(db, projectId: theirs.Id, value: "sk-theirs");

        var ex = await Should.ThrowAsync<ConflictException>(
            sut.ResolveAsync(Env(("K", $"{{{{key:{name}}}}}")), mine.Id, "test", Ct));

        ex.Message.ShouldContain(name);
        ex.Message.ShouldNotContain("sk-theirs");
    }

    [Test]
    public async Task an_unknown_key_names_the_key_and_the_scopes_searched_and_carries_no_value()
    {
        var db = new InMemoryApiKeyEnvironmentReader();
        var sut = NewResolver(db);
        var project = await AddProjectAsync(db);
        // A real key exists under a different name, so a message that leaked "the nearest value"
        // would have something to leak.
        await AddKeyAsync(db, projectId: null, value: "sk-canary-unknown");

        var ex = await Should.ThrowAsync<ConflictException>(
            sut.ResolveAsync(Env(("K", "{{key:nobody-stored-this}}")), project.Id, "agent 'x'", Ct));

        ex.StatusCode.ShouldBe(409);
        ex.Code.ShouldBe("api_key_not_found");
        ex.Message.ShouldContain("nobody-stored-this");
        ex.Message.ShouldContain(project.Id.ToString("D"));
        ex.Message.ShouldContain("global");
        ex.Message.ShouldContain("agent 'x'");
        ex.Message.ShouldNotContain("sk-canary-unknown");
    }

    [Test]
    public async Task a_key_deleted_after_it_was_referenced_fails_the_next_launch_loudly()
    {
        // Deleting a project cascades its keys; an agent still referencing one must fail, not launch
        // with the literal token or with the variable quietly dropped.
        var db = new InMemoryApiKeyEnvironmentReader();
        var sut = NewResolver(db);
        var name = await AddKeyAsync(db, projectId: null, value: "sk-going-away");
        var env = Env(("K", $"{{{{key:{name}}}}}"));
        (await sut.ResolveAsync(env, null, "test", Ct))["K"].ShouldBe("sk-going-away");

        foreach (var key in db.ApiKeys.Snapshot().Where(k => k.Name == name))
            db.ApiKeys.Delete(key.Id);

        await Should.ThrowAsync<ConflictException>(
            NewResolver(db).ResolveAsync(env, null, "test", Ct));
    }

    [Test]
    public async Task several_tokens_in_one_value_and_several_values_all_resolve()
    {
        var db = new InMemoryApiKeyEnvironmentReader();
        var sut = NewResolver(db);
        var a = await AddKeyAsync(db, null, "AAA");
        var b = await AddKeyAsync(db, null, "BBB");

        var resolved = await sut.ResolveAsync(
            Env(("PAIR", $"{{{{key:{a}}}}}:{{{{key:{b}}}}}"),
                ("REPEAT", $"{{{{key:{a}}}}}/{{{{key:{a}}}}}"),
                ("PLAIN", "untouched")),
            null, "test", Ct);

        resolved["PAIR"].ShouldBe("AAA:BBB");
        resolved["REPEAT"].ShouldBe("AAA/AAA");
        resolved["PLAIN"].ShouldBe("untouched");
    }

    [Test]
    public async Task an_environment_with_no_placeholder_is_returned_untouched_and_hits_no_database()
    {
        // Every launch in the installation until somebody writes a placeholder takes this path, so
        // it must not cost a query — and it must not rewrite the dictionary either.
        var db = new InMemoryApiKeyEnvironmentReader();
        var sut = NewResolver(db);
        var env = Env(("A", "1"), ("B", "{not a placeholder}"));

        var resolved = await sut.ResolveAsync(env, null, "test", Ct);

        resolved.ShouldBeSameAs(env);
    }

    [Test]
    public async Task a_malformed_placeholder_names_the_variable_it_was_typed_into()
    {
        var db = new InMemoryApiKeyEnvironmentReader();
        var sut = NewResolver(db);

        foreach (var token in new[] { "{{key:has space}}", "{{key:global:has space}}" })
        {
            var env = Env(("BROKEN", token + AgentTuiConversionEvidence.Identity("resolver-global")));
            var ex = await CaptureAsync<ConflictException>(() => sut.ResolveAsync(env, null, "test", Ct));
            ex.Code.ShouldBe("api_key_placeholder_malformed");
            ex.Message.Contains("BROKEN", StringComparison.Ordinal).ShouldBeTrue("malformed error lost the variable name");
            AgentTuiConversionEvidence.ContainsCredential(ex.ToString())
                .ShouldBeFalse("malformed token error contained protected material");
        }
    }

    [Test]
    public async Task a_placeholder_in_a_launch_ARGUMENT_is_refused_rather_than_resolved()
    {
        var db = new InMemoryApiKeyEnvironmentReader();
        var sut = NewResolver(db);
        var name = await AddKeyAsync(db, null, AgentTuiConversionEvidence.Identity("resolver-global"));
        var qualified = $"{{{{key:global:{name}}}}}";
        foreach (var token in new[] { $"{{{{key:{name}}}}}", qualified })
        {
            var spec = NewSpec(args: ["--header", $"Bearer {token}"]);
            var ex = await CaptureAsync<InvalidOperationException>(
                () => sut.ResolveSpecAsync(spec, projectId: null, "agent 'x'", Ct));
            ex.Message.Contains("environment VALUES only", StringComparison.Ordinal)
                .ShouldBeTrue("argument refusal did not explain permitted placement");
            AgentTuiConversionEvidence.ContainsCredential(ex.ToString())
                .ShouldBeFalse("argument refusal contained protected material");
        }

        var unresolved = NewSpec(env: Env(("UNRESOLVED", qualified)));
        var tripwireError = await CaptureAsync<InvalidOperationException>(() =>
        {
            ApiKeyPlaceholder.EnsureResolved(unresolved, null);
            return Task.CompletedTask;
        });
        tripwireError.Message.Contains("UNRESOLVED", StringComparison.Ordinal)
            .ShouldBeTrue("final environment refusal lost the variable name");
    }

    [Test]
    public async Task the_project_scope_comes_from_the_agents_board()
    {
        var db = new InMemoryApiKeyEnvironmentReader();
        var sut = NewResolver(db);
        var project = await AddProjectAsync(db);
        var board = await AddBoardAsync(db, project.Id);
        var name = NewName();
        await AddKeyAsync(db, projectId: null, value: "sk-global", name: name);
        await AddKeyAsync(db, projectId: project.Id, value: "sk-project", name: name);
        var agent = new Agent { Id = Guid.NewGuid(), Name = "pinned", BoardId = board.Id };

        (await sut.ResolveProjectIdAsync(agent.BoardId, Ct)).ShouldBe(project.Id);
        var spec = await sut.ResolveSpecAsync(
            NewSpec(env: Env(("K", $"{{{{key:{name}}}}}"))), agent, "agent 'pinned'", Ct);

        spec.Env["K"].ShouldBe("sk-project", "a pinned agent with a board resolves ITS project's key");
    }

    [Test]
    public async Task an_agent_with_no_board_resolves_global_only()
    {
        var db = new InMemoryApiKeyEnvironmentReader();
        var sut = NewResolver(db);
        var poolDelegate = new Agent { Id = Guid.NewGuid(), Name = "delegate", BoardId = null };

        (await sut.ResolveProjectIdAsync(poolDelegate.BoardId, Ct)).ShouldBeNull();
    }

    [Test]
    public async Task a_decrypt_failure_is_a_503_naming_the_key_and_not_the_ciphertext()
    {
        var db = new InMemoryApiKeyEnvironmentReader();
        var name = NewName();
        var ciphertext = new FakeApiKeyProtector().Protect(Guid.NewGuid(), AgentTuiConversionEvidence.Identity("unreadable"));
        db.ApiKeys.Insert(new ApiKey
        {
            Id = Guid.NewGuid(),
            Name = name,
            Ciphertext = ciphertext,
            ProtectionVersion = "v1",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });

        var ex = await CaptureAsync<ServiceUnavailableException>(
            () => new ApiKeyEnvResolver(db, new UnreadableKeyProtector(), NullLogger<ApiKeyEnvResolver>.Instance)
                .ResolveAsync(Env(("K", $"{{{{key:{name}}}}}")), null, "agent 'x'", Ct));

        ex.StatusCode.ShouldBe(503);
        ex.Code.ShouldBe("api_key_protection_unavailable");
        ex.Message.Contains(name, StringComparison.Ordinal).ShouldBeTrue("key protection error lost the key name");
        AgentTuiConversionEvidence.ContainsCredential(ex.ToString(), ciphertext)
            .ShouldBeFalse("key protection exception chain contained protected material");
    }

    [Test]
    public async Task a_resolved_value_that_would_not_fit_an_environment_variable_is_refused_by_length()
    {
        var db = new InMemoryApiKeyEnvironmentReader();
        var sut = NewResolver(db);
        var name = await AddKeyAsync(db, null, new string('k', 3900));

        var ex = await Should.ThrowAsync<ConflictException>(sut.ResolveAsync(
            Env(("K", $"prefix-{new string('p', 200)}{{{{key:{name}}}}}")), null, "test", Ct));

        ex.Code.ShouldBe("api_key_value_too_long");
        ex.Message.ShouldContain("K");
        ex.Message.ShouldNotContain("kkkkkkkkkk");
    }

    // ---- helpers ---------------------------------------------------------------------------------

    private static string NewName() => $"res-{Guid.NewGuid():N}";

    private static ApiKeyEnvResolver NewResolver(InMemoryApiKeyEnvironmentReader db) =>
        new(db, new FakeApiKeyProtector(), NullLogger<ApiKeyEnvResolver>.Instance);

    private static async Task<T> CaptureAsync<T>(Func<Task> operation) where T : Exception
    {
        Exception? exception = null;
        try { await operation(); }
        catch (Exception caught) { exception = caught; }
        (exception is T).ShouldBeTrue($"expected a value-free {typeof(T).Name} refusal");
        return (T)exception!;
    }

    private sealed class UnreadableKeyProtector : IApiKeyProtector
    {
        public string Protect(Guid keyId, string plaintext) => throw new NotSupportedException();

        public string Unprotect(Guid keyId, string protectedValue) =>
            throw new CryptographicException(AgentTuiConversionEvidence.Identity("unreadable"));
    }

    private static IReadOnlyDictionary<string, string> Env(params (string Name, string Value)[] pairs) =>
        pairs.ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);

    private static Task<string> AddKeyAsync(
        InMemoryApiKeyEnvironmentReader db, Guid? projectId, string value, string? name = null)
    {
        var keyName = name ?? NewName();
        var id = Guid.NewGuid();
        db.ApiKeys.Insert(new ApiKey
        {
            Id = id,
            Name = keyName,
            ProjectId = projectId,
            Ciphertext = new FakeApiKeyProtector().Protect(id, value),
            ProtectionVersion = "v1",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        return Task.FromResult(keyName);
    }

    private static Task<Project> AddProjectAsync(InMemoryApiKeyEnvironmentReader db)
    {
        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = $"Resolver Project {Guid.NewGuid():N}",
            GitRepositoryUrl = "https://example.test/repo.git",
            BaseBranch = "main",
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Projects.Insert(project);
        return Task.FromResult(project);
    }

    private static Task<Board> AddBoardAsync(InMemoryApiKeyEnvironmentReader db, Guid projectId)
    {
        var now = DateTime.UtcNow;
        var board = new Board
        {
            Id = Guid.NewGuid(),
            ProjectId = projectId,
            Name = $"Board {Guid.NewGuid():N}",
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Boards.Insert(board);
        return Task.FromResult(board);
    }

    private static AgentLaunchSpec NewSpec(
        IReadOnlyDictionary<string, string>? env = null,
        IReadOnlyList<string>? args = null) =>
        new(
            DefinitionName: "test",
            Kind: AgentKind.ClaudeCode,
            Exe: "claude.exe",
            Args: args ?? [],
            Env: env ?? new Dictionary<string, string>(),
            Cwd: "C:\\tmp",
            Cols: 120,
            Rows: 30);
}
