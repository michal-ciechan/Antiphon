using Antiphon.Server.Api.Byoa;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Review;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// GitHub #159: user-managed LLM credentials. A signed-in person adds, lists, rotates, re-scopes, tests and revokes their own (or
/// their team's) credentials; administrators see every credential's metadata and may revoke any. Values go in and never come out:
/// every answer carries the fingerprint only, and is not cached. A stored credential is selected by its <c>profile</c>
/// (<c>cred:&lt;id&gt;</c>) like any credential profile (#157). Not open to BYOA keys.
/// </summary>
public static class ReviewCredentialEndpoints
{
    public static void MapReviewCredentialEndpoints(this WebApplication app)
    {
        var credentials = app.MapGroup("/api/credentials").WithTags("Review engine");

        credentials.MapGet("/", async (HttpContext http, ReviewStoredCredentialService service, CancellationToken ct) =>
        {
            Refuse(http, "Listing LLM credentials");
            return NoStore(http, Results.Ok(await service.ListAsync(ct)));
        }).WithMetadata(new RepositoryReviewEndpoint());

        credentials.MapPost("/", async (CreateStoredCredentialRequest request, HttpContext http, ReviewStoredCredentialService service,
            CancellationToken ct) =>
        {
            Refuse(http, "Adding an LLM credential");
            var created = await service.CreateAsync(request, ct);
            return NoStore(http, Results.Created($"/api/credentials/{created.Id}", created));
        }).WithMetadata(new RepositoryReviewEndpoint());

        credentials.MapGet("/{id:guid}", async (Guid id, HttpContext http, ReviewStoredCredentialService service, CancellationToken ct) =>
        {
            Refuse(http, "Reading an LLM credential");
            return NoStore(http, Results.Ok(await service.GetAsync(id, ct)));
        }).WithMetadata(new RepositoryReviewEndpoint());

        credentials.MapPatch("/{id:guid}", async (Guid id, UpdateStoredCredentialRequest request, HttpContext http,
            ReviewStoredCredentialService service, CancellationToken ct) =>
        {
            Refuse(http, "Changing an LLM credential");
            return NoStore(http, Results.Ok(await service.UpdateAsync(id, request, ct)));
        }).WithMetadata(new RepositoryReviewEndpoint());

        credentials.MapDelete("/{id:guid}", async (Guid id, HttpContext http, ReviewStoredCredentialService service, CancellationToken ct) =>
        {
            Refuse(http, "Revoking an LLM credential");
            return NoStore(http, Results.Ok(await service.RevokeAsync(id, ct)));
        }).WithMetadata(new RepositoryReviewEndpoint());

        credentials.MapPost("/{id:guid}/test", async (Guid id, TestStoredCredentialRequest? request, HttpContext http,
            ReviewStoredCredentialService service, CancellationToken ct) =>
        {
            Refuse(http, "Testing an LLM credential");
            return NoStore(http, Results.Ok(await service.TestAsync(id, request, ct)));
        }).WithMetadata(new RepositoryReviewEndpoint());

        credentials.MapGet("/{id:guid}/events", async (Guid id, int? limit, HttpContext http, ReviewStoredCredentialService service,
            CancellationToken ct) =>
        {
            Refuse(http, "Reading an LLM credential's audit trail");
            return NoStore(http, Results.Ok(await service.EventsAsync(id, limit, ct)));
        }).WithMetadata(new RepositoryReviewEndpoint());

        // Master-key rotation: re-wrap every data key under the current master key. Instance administrators only.
        app.MapPost("/api/admin/credentials/rewrap", async (HttpContext http, ReviewStoredCredentialService service, CancellationToken ct) =>
            NoStore(http, Results.Ok(await service.RewrapAsync(ct)))).WithTags("Review engine");
    }

    private static void Refuse(HttpContext http, string what) => ByoaRequest.RefuseKey(http, what);

    private static IResult NoStore(HttpContext http, IResult result)
    {
        http.Response.Headers.CacheControl = "no-store";
        return result;
    }
}
