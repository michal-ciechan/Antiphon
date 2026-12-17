using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// GitHub #323: the on-disk store's stats (read-only: per namespace its entries, bytes, hits, misses, hit rate, evictions and the fetch
/// time its hits saved) and the operator's delete of a namespace, one key, or every key under a prefix.
/// </summary>
public static class StoreEndpoints
{
    public sealed record StoreDeleteResult(string Namespace, int Deleted);

    public static void MapStoreEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/store").WithTags("Store");
        group.MapGet("/stats", (ILocalStore store) => Results.Ok(store.Stats()));
        group.MapDelete("/{ns}", (string ns, string? key, string? prefix, ILocalStore store, ReviewReadScope reads, ReviewViewer viewer) =>
        {
            if (!reads.IsOperator(viewer))
                throw new ForbiddenException("Only an operator can delete store entries.");
            if (!StoreSettings.IsNamespace(ns))
                throw new BadRequestException($"'{ns}' is not a store namespace (lower-case letters, digits and '-').");
            if (key is not null && prefix is not null)
                throw new BadRequestException("Give key or prefix, not both.");
            var deleted = key is { Length: > 0 } ? store.Delete(ns, key) ? 1 : 0
                : prefix is { Length: > 0 } ? store.DeletePrefix(ns, prefix)
                : key is not null || prefix is not null ? throw new BadRequestException("key and prefix must not be empty.")
                : store.DeleteNamespace(ns);
            return Results.Ok(new StoreDeleteResult(ns, deleted));
        });
    }
}
