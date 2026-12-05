using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.ApiKeys;

[Category("Unit")]
public sealed class ApiKeyWriteValidationUnitTests
{
    private static CancellationToken Ct => CancellationToken.None;

    [Test]
    public async Task a_value_over_the_environment_ceiling_is_refused_at_write_time()
    {
        // 4000 is the same ceiling AgentTuiLaunchResolver enforces on a managed environment value.
        // Refused HERE so the operator hears it while typing, rather than at a launch weeks later.
        var service = NewService(new EmptyStore());

        var ex = await Should.ThrowAsync<ValidationException>(service.PutAsync(
            NewName(), null, new string('x', ApiKeyNaming.MaxValueLength + 1), Ct));

        ex.StatusCode.ShouldBe(422);
        ex.Errors.Values.SelectMany(e => e).ShouldContain(e => e.Contains("4000"));
        // The length is the operator's own input; the value itself never appears.
        ex.Errors.Values.SelectMany(e => e).ShouldNotContain(e => e.Contains("xxxxxxxxxx"));
    }

    [Test]
    public async Task an_empty_value_is_refused()
    {
        var service = NewService(new EmptyStore());

        await Should.ThrowAsync<ValidationException>(service.PutAsync(NewName(), null, "", Ct));
    }

    [Test]
    [Arguments("has space")]
    [Arguments("has/slash")]
    [Arguments("{{key:nested}}")]
    [Arguments("")]
    public async Task a_name_that_no_placeholder_could_spell_is_refused(string name)
    {
        // A name storable here but unspellable in {{key:NAME}} would be a key nothing can ever
        // reference — it would save cleanly and then never resolve.
        var service = NewService(new EmptyStore());

        await Should.ThrowAsync<ValidationException>(service.PutAsync(name, null, "value", Ct));
    }

    [Test]
    public async Task a_key_written_against_a_project_that_does_not_exist_is_a_404_not_a_global_key()
    {
        // Falling back to global here would silently widen a secret's scope.
        var service = NewService(new EmptyStore());

        await Should.ThrowAsync<NotFoundException>(
            service.PutAsync(NewName(), Guid.NewGuid(), "value", Ct));
    }

    [Test]
    public async Task a_protection_failure_reports_the_key_name_and_never_the_value()
    {
        var service = NewService(new EmptyStore(), new ThrowingApiKeyProtector());
        var name = NewName();

        var ex = await Should.ThrowAsync<ServiceUnavailableException>(
            service.PutAsync(name, null, "sk-canary-protect", Ct));

        ex.StatusCode.ShouldBe(503);
        ex.Message.ShouldContain(name);
        ex.Message.ShouldNotContain("sk-canary-protect");
    }

    private static string NewName() => $"test-{Guid.NewGuid():N}";

    private static ApiKeyService NewService(EmptyStore store, IApiKeyProtector? protector = null) =>
        new(store, new InMemoryUnitOfWork(new InMemoryDatabase()),
            protector ?? new FakeApiKeyProtector(), NullLogger<ApiKeyService>.Instance);

    private sealed class ThrowingApiKeyProtector : IApiKeyProtector
    {
        public string Protect(Guid keyId, string plaintext) =>
            throw new System.Security.Cryptography.CryptographicException("not ready");

        public string Unprotect(Guid keyId, string protectedValue) =>
            throw new System.Security.Cryptography.CryptographicException("not ready");
    }

    // These cases start with no key or project. Any attempted mutation fails the case.
    private sealed class EmptyStore : IApiKeyStore
    {
        public Task<bool> ProjectExistsAsync(Guid projectId, CancellationToken ct) => Task.FromResult(false);
        public Task<ApiKey?> FindAsync(Guid? projectId, string name, CancellationToken ct) => Task.FromResult<ApiKey?>(null);
        public Task<ApiKey?> FindAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ApiKeyDto>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ApiKeyDto>> ListScopeAsync(Guid? projectId, CancellationToken ct) => throw new NotSupportedException();
        public Task<ApiKeyDto> GetDtoAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public void Add(ApiKey key) => throw new NotSupportedException();
        public void Remove(ApiKey key) => throw new NotSupportedException();
        public void AddAudit(AuditRecord audit) => throw new NotSupportedException();
        public Task<Exception?> SavePutAsync(CancellationToken ct) => throw new NotSupportedException();
    }
}
