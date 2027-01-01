using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #97: saving and clearing the viewer's own GitHub login, and the viewers who cannot.</summary>
[Category("Unit")]
public class ReviewViewerIdentityServiceTests
{
    private sealed class Monitor(ReviewSettings value) : IOptionsMonitor<ReviewSettings>
    {
        public ReviewSettings CurrentValue => value;
        public ReviewSettings Get(string? name) => value;
        public IDisposable? OnChange(Action<ReviewSettings, string?> listener) => null;
    }

    private sealed class MemoryStore : IReviewViewerIdentityStore
    {
        public int Upserts { get; private set; }
        public int Deletes { get; private set; }
        public ReviewViewerIdentity? Row { get; private set; }

        public ReviewViewerIdentity? Find(string identity, string host) =>
            Row is not null && Row.Identity == identity && Row.Host == host ? Row : null;

        public void Upsert(string identity, string host, string login, DateTimeOffset updatedAt)
        {
            Upserts++;
            Row = new ReviewViewerIdentity { Identity = identity, Host = host, Login = login, UpdatedAt = updatedAt };
        }

        public void Delete(string identity, string host)
        {
            Deletes++;
            if (Row is not null && Row.Identity == identity && Row.Host == host)
                Row = null;
        }

        public IReadOnlyList<ReviewViewerIdentity> LoadAll() => Row is null ? [] : [Row];
    }

    /// <summary>The identity the editor showed: the viewer's own.</summary>
    private const string Me = "First.Last";

    private static ReviewViewer Viewer(string source) =>
        new("flast", null, []) { Identity = "First.Last", LoginSource = source };

    private static (ReviewViewerIdentityService Service, MemoryStore Store, ReviewViewerIdentityCatalog Catalog) Subject(
        string source = "identity", ReviewSettings? settings = null)
    {
        var store = new MemoryStore();
        var catalog = new ReviewViewerIdentityCatalog(NullLogger<ReviewViewerIdentityCatalog>.Instance);
        var service = new ReviewViewerIdentityService(
            Viewer(source), store, catalog, new Monitor(settings ?? new ReviewSettings()), TimeProvider.System);
        return (service, store, catalog);
    }

    [Test]
    public void A_valid_github_login_is_stored_and_published()
    {
        var (service, store, catalog) = Subject();

        var response = service.Put(new ReviewViewerIdentityUpdate(null, "flast-mine", Me));

        store.Row.ShouldNotBeNull();
        (store.Row.Host, store.Row.Login).ShouldBe(("github", "flast-mine"));
        catalog.TryGet("FIRST.LAST", "GitHub", out var login).ShouldBeTrue();
        login.ShouldBe("flast-mine");
        response.CanEdit.ShouldBeTrue();
        response.Items.Count.ShouldBe(1);
        response.Items[0].Login.ShouldBe("flast-mine");
    }

    [Test]
    public void A_save_for_the_identity_the_editor_showed_is_stored_and_one_for_another_identity_is_refused()
    {
        // CARD-2933 review: the person changed in another tab while this page still showed A's editor.
        var (service, store, _) = Subject();

        service.Put(new ReviewViewerIdentityUpdate(null, "flast-mine", "first.last")).Items.Single().Login.ShouldBe("flast-mine");
        var refused = Should.Throw<ConflictException>(() => service.Put(new ReviewViewerIdentityUpdate(null, "someone-else", "Other.Person")));

        refused.StatusCode.ShouldBe(409);
        refused.Code.ShouldBe("identity_changed");
        store.Upserts.ShouldBe(1);
        store.Row!.Login.ShouldBe("flast-mine");
        Should.Throw<ConflictException>(() => service.Put(new ReviewViewerIdentityUpdate(null, null, "Other.Person")));
        store.Deletes.ShouldBe(0);
    }

    [Test]
    public void A_save_or_clear_without_the_identity_is_refused_and_changes_nothing()
    {
        // CARD-2933 review 2: an old page that never sends the identity must not overwrite or clear the login.
        var (service, store, _) = Subject();
        service.Put(new ReviewViewerIdentityUpdate(null, "flast-mine", Me));

        foreach (var identity in new string?[] { null, "", "   " })
        {
            Should.Throw<BadRequestException>(() => service.Put(new ReviewViewerIdentityUpdate(null, "someone-else", identity))).Code.ShouldBe("identity_required");
            Should.Throw<BadRequestException>(() => service.Put(new ReviewViewerIdentityUpdate(null, null, identity))).Code.ShouldBe("identity_required");
        }

        (store.Upserts, store.Deletes).ShouldBe((1, 0));
        store.Row!.Login.ShouldBe("flast-mine");
    }

    [Test]
    public void An_empty_login_clears_the_row()
    {
        var (service, store, catalog) = Subject();
        service.Put(new ReviewViewerIdentityUpdate(null, "flast-mine", Me));

        service.Put(new ReviewViewerIdentityUpdate(null, "  ", Me));

        store.Row.ShouldBeNull();
        store.Deletes.ShouldBe(1);
        catalog.TryGet("FIRST.LAST", "GitHub", out _).ShouldBeFalse();

        service.Put(new ReviewViewerIdentityUpdate(null, "flast-mine", Me));
        service.Put(new ReviewViewerIdentityUpdate(null, null, Me));
        store.Row.ShouldBeNull();
        catalog.TryGet("FIRST.LAST", "GitHub", out _).ShouldBeFalse();
    }

    [Test]
    public void A_login_with_a_dot_is_refused()
    {
        var (service, store, _) = Subject();

        foreach (var login in new[] { "first.last", "-ab", "ab-", "a--b", new string('a', 40) })
        {
            var ex = Should.Throw<BadRequestException>(() => service.Put(new ReviewViewerIdentityUpdate(null, login, Me)));
            ex.Code.ShouldBe("identity_login_invalid");
        }

        store.Upserts.ShouldBe(0);
        store.Row.ShouldBeNull();
    }

    [Test]
    public void A_code_host_sign_in_cannot_store_a_login()
    {
        var (service, store, _) = Subject("code-host sign-in");

        var ex = Should.Throw<ConflictException>(() => service.Put(new ReviewViewerIdentityUpdate(null, "flast-mine", Me)));
        ex.Code.ShouldBe("identity_login_from_code_host");
        store.Upserts.ShouldBe(0);

        var read = service.Get();
        read.CanEdit.ShouldBeFalse();
        read.Items.ShouldBeEmpty();
    }

    [Test]
    public void A_byoa_viewer_cannot_store_a_login()
    {
        var (service, store, _) = Subject(ByoaAuth.LoginSource);

        var ex = Should.Throw<ForbiddenException>(() => service.Put(new ReviewViewerIdentityUpdate(null, "flast-mine", Me)));

        ex.Code.ShouldBe("identity_login_not_for_byoa");
        store.Upserts.ShouldBe(0);
    }

    [Test]
    public void A_byoa_key_is_kept_off_the_route()
    {
        var get = ByoaRouteScopes.Resolve("GET", "/api/me/identities");
        var put = ByoaRouteScopes.Resolve("PUT", "/api/me/identities");

        get.Denied.ShouldBeTrue();
        get.Mapped.ShouldBeTrue();
        put.Denied.ShouldBeTrue();
        put.Mapped.ShouldBeTrue();
    }

    [Test]
    public void An_unsupported_host_is_refused()
    {
        var settings = new ReviewSettings();
        var (service, store, _) = Subject(settings: settings);

        var named = Should.Throw<BadRequestException>(() => service.Put(new ReviewViewerIdentityUpdate("gitlab", "flast-mine", Me)));
        named.Code.ShouldBe("identity_host_unsupported");
        store.Upserts.ShouldBe(0);

        settings.Identity.DefaultHost = "gitlab";
        var omitted = Should.Throw<BadRequestException>(() => service.Put(new ReviewViewerIdentityUpdate(null, "flast-mine", Me)));
        omitted.Code.ShouldBe("identity_host_unsupported");
        store.Upserts.ShouldBe(0);
        store.Row.ShouldBeNull();
    }
}
