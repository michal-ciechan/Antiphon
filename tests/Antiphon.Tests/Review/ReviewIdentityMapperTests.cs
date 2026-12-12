using System.Net;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #97: identity to code-host login, override, then resolver, then rule, then unchanged; cached.</summary>
[Category("Unit")]
public class ReviewIdentityMapperTests
{
    private sealed class Monitor(ReviewSettings value) : IOptionsMonitor<ReviewSettings>
    {
        public ReviewSettings CurrentValue => value;
        public ReviewSettings Get(string? name) => value;
        public IDisposable? OnChange(Action<ReviewSettings, string?> listener) => null;
    }

    private sealed class Resolver(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Calls { get; } = [];

        public List<HttpClient> Clients { get; } = [];

        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(this, disposeHandler: false);
            Clients.Add(client);
            return client;
        }

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add(request.RequestUri!.Query + " " + request.Headers.Authorization);
            return answer(request);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Send(request, cancellationToken));
    }

    private static ReviewSettings Settings(Action<ReviewIdentitySettings> configure)
    {
        var settings = new ReviewSettings();
        configure(settings.Identity);
        return settings;
    }

    [Test]
    public void An_override_wins_then_the_resolver_then_the_rule_then_the_identity()
    {
        var resolver = new Resolver(r => r.RequestUri!.Query.Contains("identity=jo.bloggs")
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"login":"jbloggs-acme"}""") }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var settings = Settings(i =>
        {
            i.Overrides["first.last"] = new(StringComparer.OrdinalIgnoreCase) { ["github"] = "flast-gh" };
            i.ResolverUrl = "https://directory.example/logins";
            i.ResolverToken = "t0k";
            i.Rule = new ReviewIdentityRule { Lowercase = true, Replace = { ["."] = "-" } };
        });
        var mapper = new ReviewIdentityMapper(new Monitor(settings), NullLogger<ReviewIdentityMapper>.Instance, resolver);

        mapper.Map("first.last").ShouldBe(new ReviewMappedLogin("flast-gh", "override"));
        mapper.Map("jo.bloggs").ShouldBe(new ReviewMappedLogin("jbloggs-acme", "resolver"));
        mapper.Map("Ann.Lee").ShouldBe(new ReviewMappedLogin("ann-lee", "rule"), "the resolver's 404 falls through to the rule");
        resolver.Calls.ShouldContain("?identity=jo.bloggs&host=github Bearer t0k");
        resolver.Calls.ShouldNotContain(c => c.Contains("first.last"), "an override needs no resolver call");

        new ReviewIdentityMapper(new Monitor(new ReviewSettings()), NullLogger<ReviewIdentityMapper>.Instance)
            .Map("first.last").ShouldBe(new ReviewMappedLogin("first.last", "identity"));
    }

    [Test]
    public void A_user_set_login_beats_an_override()
    {
        // GitHub #97 (CARD-2187): a login the viewer saved is read before the cache and the override.
        var resolver = new Resolver(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"login":"from-resolver"}"""),
        });
        var settings = Settings(i =>
        {
            i.Overrides["first.last"] = new(StringComparer.OrdinalIgnoreCase) { ["github"] = "flast-gh" };
            i.ResolverUrl = "https://directory.example/logins";
        });
        var mapper = new ReviewIdentityMapper(new Monitor(settings), NullLogger<ReviewIdentityMapper>.Instance, resolver,
            catalog: new UserCatalog("flast-mine"));

        mapper.Map("first.last").ShouldBe(new ReviewMappedLogin("flast-mine", "user"));
        resolver.Calls.ShouldBeEmpty();
    }

    [Test]
    public void A_cleared_user_login_uses_the_override()
    {
        // GitHub #97 (CARD-2187): source user is not cached, so a later miss returns the override that was cached before it.
        var resolver = new Resolver(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"login":"from-resolver"}"""),
        });
        var settings = Settings(i =>
        {
            i.Overrides["first.last"] = new(StringComparer.OrdinalIgnoreCase) { ["github"] = "flast-gh" };
            i.ResolverUrl = "https://directory.example/logins";
        });
        var catalog = new SwitchingCatalog();
        var mapper = new ReviewIdentityMapper(new Monitor(settings), NullLogger<ReviewIdentityMapper>.Instance, resolver, catalog: catalog);

        mapper.Map("first.last").ShouldBe(new ReviewMappedLogin("flast-gh", "override"));
        catalog.Login = "flast-mine";
        mapper.Map("first.last").ShouldBe(new ReviewMappedLogin("flast-mine", "user"));
        catalog.Login = null;
        mapper.Map("first.last").ShouldBe(new ReviewMappedLogin("flast-gh", "override"));
        resolver.Calls.ShouldBeEmpty();
    }

    [Test]
    public void An_empty_identity_does_not_read_a_user_login()
    {
        var catalog = new SwitchingCatalog { Login = "flast-mine" };
        var mapper = new ReviewIdentityMapper(new Monitor(new ReviewSettings()), NullLogger<ReviewIdentityMapper>.Instance, catalog: catalog);

        mapper.Map("   ").ShouldBe(new ReviewMappedLogin("", "identity"));
        catalog.Calls.ShouldBe(0);
    }

    [Test]
    public void A_user_login_matches_ignoring_case()
    {
        // A case-sensitive catalog miss would return ("First.Last", "identity").
        var catalog = new ReviewViewerIdentityCatalog(NullLogger<ReviewViewerIdentityCatalog>.Instance);
        catalog.Set("first.last", "github", "flast-mine");
        var mapper = new ReviewIdentityMapper(new Monitor(new ReviewSettings()), NullLogger<ReviewIdentityMapper>.Instance, catalog: catalog);

        mapper.Map("First.Last").ShouldBe(new ReviewMappedLogin("flast-mine", "user"));
    }

    [Test]
    public void A_resolver_failure_falls_through_uncached_and_backs_off_then_a_later_answer_is_cached()
    {
        // GitHub #97 (CARD-2195): a fallback reached because the resolver failed is never cached, so a resolver-mapped author
        // matches their own PR again as soon as the resolver is back; a short back-off keeps a dead resolver off every request.
        var calls = 0;
        var failing = true;
        var resolver = new Resolver(_ =>
        {
            calls++;
            if (failing)
                throw new HttpRequestException("connection refused");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"login":"flast-acme"}""") };
        });
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-30T00:00:00Z"));
        var settings = Settings(i =>
        {
            i.ResolverUrl = "https://directory.example/logins";
            i.CacheMinutes = 10;
            i.Rule = new ReviewIdentityRule { Pattern = @"\.", Replacement = "", Suffix = "-acme" };
        });
        var mapper = new ReviewIdentityMapper(new Monitor(settings), NullLogger<ReviewIdentityMapper>.Instance, resolver, clock);

        mapper.Map("first.last").ShouldBe(new ReviewMappedLogin("firstlast-acme", "rule"));
        mapper.Map("first.last").ShouldBe(new ReviewMappedLogin("firstlast-acme", "rule"));
        calls.ShouldBe(1, "the resolver is not asked again inside the back-off");

        failing = false;
        clock.Advance(ReviewIdentityMapper.ResolverFailureBackoff + TimeSpan.FromSeconds(1));
        mapper.Map("first.last").ShouldBe(new ReviewMappedLogin("flast-acme", "resolver"), "the failed fallback was not cached");
        calls.ShouldBe(2);
        mapper.Map("first.last");
        calls.ShouldBe(2, "a real answer is cached");
        clock.Advance(TimeSpan.FromMinutes(11));
        mapper.Map("first.last");
        calls.ShouldBe(3, "the cache expired");
    }

    [Test]
    public void A_resolver_5xx_keeps_the_last_good_answer_rather_than_the_fallback()
    {
        // GitHub #97 (CARD-2195).
        var status = HttpStatusCode.OK;
        var resolver = new Resolver(_ => status == HttpStatusCode.OK
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"login":"flast-acme"}""") }
            : new HttpResponseMessage(status));
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-30T00:00:00Z"));
        var settings = Settings(i =>
        {
            i.ResolverUrl = "https://directory.example/logins";
            i.CacheMinutes = 10;
            i.Rule = new ReviewIdentityRule { Lowercase = true };
        });
        var mapper = new ReviewIdentityMapper(new Monitor(settings), NullLogger<ReviewIdentityMapper>.Instance, resolver, clock);

        mapper.Map("First.Last").ShouldBe(new ReviewMappedLogin("flast-acme", "resolver"));
        status = HttpStatusCode.ServiceUnavailable;
        clock.Advance(TimeSpan.FromMinutes(11));
        mapper.Map("First.Last").ShouldBe(new ReviewMappedLogin("flast-acme", "resolver"), "a 503 keeps the last good answer");
        mapper.Map("Other.Person").ShouldBe(new ReviewMappedLogin("other.person", "rule"), "with no good answer the rule applies, uncached");
    }

    [Test]
    public void A_200_without_a_login_falls_through_and_an_empty_identity_never_calls_the_resolver()
    {
        // GitHub #97 (CARD-2195): a 200 with no login is the resolver's answer that it has none, like a 404, so it is cached.
        var resolver = new Resolver(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"login":null}""") });
        var settings = Settings(i =>
        {
            i.ResolverUrl = "https://directory.example/logins";
            i.Rule = new ReviewIdentityRule { Replace = { ["."] = "-" } };
        });
        var mapper = new ReviewIdentityMapper(new Monitor(settings), NullLogger<ReviewIdentityMapper>.Instance, resolver);

        mapper.Map("first.last").ShouldBe(new ReviewMappedLogin("first-last", "rule"));
        mapper.Map("first.last");
        resolver.Calls.Count.ShouldBe(1, "a no-login answer is an answer, cached");
        mapper.Map("   ").ShouldBe(new ReviewMappedLogin("", "identity"));
        resolver.Calls.Count.ShouldBe(1, "an empty identity is never sent");
    }

    [Test]
    public void The_resolver_token_and_url_secret_are_never_logged()
    {
        // GitHub #97 (CARD-2195).
        var logger = new CapturingLogger();
        var resolver = new Resolver(r => throw new HttpRequestException($"failed {r.RequestUri} with {r.Headers.Authorization}"));
        var settings = Settings(i =>
        {
            i.ResolverUrl = "https://directory.example/logins?key=url-secret-c2195";
            i.ResolverToken = "token-secret-c2195";
        });
        var mapper = new ReviewIdentityMapper(new Monitor(settings), logger, resolver);

        mapper.Map("first.last").ShouldBe(new ReviewMappedLogin("first.last", "identity"));

        logger.Lines.ShouldNotBeEmpty("the failure is logged");
        logger.Lines.ShouldAllBe(line => !line.Contains("url-secret-c2195") && !line.Contains("token-secret-c2195"));
    }

    [Test]
    public void A_settings_change_clears_the_cache_and_the_cache_is_bounded()
    {
        // GitHub #97 (CARD-2195).
        var monitor = new ChangingMonitor(Settings(i => i.Rule = new ReviewIdentityRule { Suffix = "-old" }));
        var mapper = new ReviewIdentityMapper(monitor, NullLogger<ReviewIdentityMapper>.Instance) { MaxCacheEntries = 2 };

        mapper.Map("jo").Login.ShouldBe("jo-old");
        monitor.Change(Settings(i => i.Rule = new ReviewIdentityRule { Suffix = "-new" }));
        mapper.Map("jo").Login.ShouldBe("jo-new", "a settings change clears the cached answers");

        mapper.Map("ann");
        mapper.Map("lee");
        mapper.Map("kim");
        mapper.CachedCount.ShouldBeLessThanOrEqualTo(2);
    }

    [Test]
    public void The_resolver_timeout_is_capped()
    {
        // GitHub #97 (CARD-2195): each uncached viewer lookup blocks its request, so a long configured timeout is capped.
        var resolver = new Resolver(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var settings = Settings(i =>
        {
            i.ResolverUrl = "https://directory.example/logins";
            i.ResolverTimeoutSeconds = 30;
        });
        var mapper = new ReviewIdentityMapper(new Monitor(settings), NullLogger<ReviewIdentityMapper>.Instance, resolver);

        mapper.Map("first.last");

        resolver.Clients.ShouldHaveSingleItem().Timeout.ShouldBe(ReviewIdentityMapper.MaxResolverTimeout);
        ReviewIdentityMapper.MaxResolverTimeout.ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(5));
    }

    [Test]
    public void A_saved_login_reverses_to_its_identity()
    {
        using var resolver = new Resolver(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var catalog = new ReviewViewerIdentityCatalog(NullLogger<ReviewViewerIdentityCatalog>.Instance);
        catalog.Set("first.last", "github", "flast-mine");
        catalog.Set("other.person", "gitlab", "flast-mine");
        var mapper = new ReviewIdentityMapper(new Monitor(new ReviewSettings()),
            NullLogger<ReviewIdentityMapper>.Instance, resolver, catalog: catalog);

        var lookup = mapper.Lookup("  FLAST-MINE  ");
        lookup.Identities.ShouldBe([
            new ReviewLoginIdentity("first.last", "user"),
            new ReviewLoginIdentity("FLAST-MINE", "identity")]);
        lookup.Rule.ShouldBe("none");
        lookup.Resolver.ShouldBe("not-queryable");
        resolver.Calls.ShouldBeEmpty();

        catalog.Set("first.last", "github", "  Flast-Mine  ");
        catalog.Set("blank-row", "github", " ");
        mapper.Lookup("  FLAST-MINE  ", "  GiThUb  ").Identities.ShouldBe([
            new ReviewLoginIdentity("first.last", "user"),
            new ReviewLoginIdentity("FLAST-MINE", "identity"),
        ], "explicit host and stored login comparison use trimmed, case-insensitive lookup inputs");
    }

    [Test]
    public void Two_identities_for_one_login_stay_a_list()
    {
        var catalog = new ReviewViewerIdentityCatalog(NullLogger<ReviewViewerIdentityCatalog>.Instance);
        catalog.Set("zoe.ng", "github", "shared");
        catalog.Set("ann.lee", "github", "shared");
        var settings = Settings(i =>
        {
            i.Overrides["ANN.LEE"] = new() { ["github"] = "shared" };
            i.Overrides["bea.kim"] = new() { ["github"] = "shared" };
        });
        var mapper = new ReviewIdentityMapper(new Monitor(settings), NullLogger<ReviewIdentityMapper>.Instance, catalog: catalog);

        var lookup = mapper.Lookup("shared");
        lookup.Identities.ShouldBe([
            new ReviewLoginIdentity("ann.lee", "user"),
            new ReviewLoginIdentity("zoe.ng", "user"),
            new ReviewLoginIdentity("bea.kim", "override"),
            new ReviewLoginIdentity("shared", "identity"),
        ], "sort user matches before overrides and retain the earlier source for a case-insensitive duplicate");
        lookup.Rule.ShouldBe("none");
    }

    [Test]
    public void A_removed_login_is_absent_and_a_set_replaces_it()
    {
        var catalog = new ReviewViewerIdentityCatalog(NullLogger<ReviewViewerIdentityCatalog>.Instance);
        var mapper = new ReviewIdentityMapper(new Monitor(new ReviewSettings()), NullLogger<ReviewIdentityMapper>.Instance, catalog: catalog);

        void Expect(string login, params ReviewLoginIdentity[] expected)
        {
            mapper.Lookup(login).Identities.ShouldBe(expected);
            mapper.Lookup(login).Identities.ShouldBe(expected, "a second lookup observes the same ordered list");
        }

        catalog.Set("first.last", "github", "flast-old");
        Expect("flast-old", new("first.last", "user"), new("flast-old", "identity"));
        catalog.Set("first.last", "github", "flast-new");
        Expect("flast-old", new ReviewLoginIdentity("flast-old", "identity"));
        Expect("flast-new", new("first.last", "user"), new("flast-new", "identity"));
        catalog.Remove("first.last", "github");
        Expect("flast-new", new ReviewLoginIdentity("flast-new", "identity"));
    }

    [Test]
    public void An_override_reverses_ignoring_case()
    {
        var monitor = new ChangingMonitor(Settings(i =>
        {
            i.Overrides["first.last"] = new(StringComparer.Ordinal) { ["gItHuB"] = "  flast-GH  " };
            i.Overrides["other.person"] = new() { ["gitlab"] = "flast-gh" };
            i.Overrides["blank"] = new() { ["github"] = "  " };
        }));
        var mapper = new ReviewIdentityMapper(monitor, NullLogger<ReviewIdentityMapper>.Instance);

        mapper.Lookup("  Flast-Gh  ", " GitHub ").Identities.ShouldBe([
            new ReviewLoginIdentity("first.last", "override"),
            new ReviewLoginIdentity("Flast-Gh", "identity"),
        ], "reverse matching trims logins and uses ordinal ignore-case for login and host");

        monitor.Change(new ReviewSettings());
        mapper.Lookup("flast-gh").Identities.ShouldBe([
            new ReviewLoginIdentity("flast-gh", "identity"),
        ], "the next lookup uses current override settings");
    }

    [Test]
    public void A_prefix_suffix_rule_reverses_and_a_lossy_rule_is_unknown()
    {
        using var resolver = new Resolver(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var monitor = new ChangingMonitor(new ReviewSettings());
        var mapper = new ReviewIdentityMapper(monitor, NullLogger<ReviewIdentityMapper>.Instance, resolver);

        void Check(ReviewIdentityRule rule, string login, string state, string? expectedIdentity, string reason)
        {
            monitor.Change(Settings(i => i.Rule = rule));
            var lookup = mapper.Lookup(login);
            lookup.Rule.ShouldBe(state, reason);
            ReviewLoginIdentity[] expected = expectedIdentity is null ? [] : [new(expectedIdentity, "rule")];
            lookup.Identities.ShouldBe(expected, reason);
        }

        Check(new() { Prefix = "gh-" }, "gh-flast", "matched", "flast", "prefix only");
        Check(new() { Suffix = "-git" }, "flast-git", "matched", "flast", "suffix only");
        var affixes = new ReviewIdentityRule { Prefix = "gh-", Suffix = "-git" };
        Check(affixes, "gh-flast-git", "matched", "flast", "both affixes");
        Check(affixes, "GH-flast-git", "none", null, "the prefix comparison is ordinal");
        Check(affixes, "gh-flast-GIT", "none", null, "the suffix comparison is ordinal");
        Check(affixes, "gh--git", "none", null, "the remainder must be nonempty");

        Check(new() { Prefix = "gh-", Suffix = "-git", Replace = { ["."] = "-" } },
            "gh-first-last-git", "unknown", null, "replace can map different identities to the same login");
        Check(new() { Prefix = "gh-", Suffix = "-git", Lowercase = true },
            "gh-flast-git", "unknown", null, "lowercase loses information");
        Check(new() { Prefix = "gh-", Suffix = "-git", Pattern = @"\.", Replacement = "-" },
            "gh-first-last-git", "unknown", null, "a regex can lose information");
        resolver.Calls.ShouldBeEmpty();
    }

    [Test]
    public void A_resolver_is_not_queried()
    {
        using var resolver = new Resolver(_ => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("""{"login":"flast-gh"}""") });
        var mapper = new ReviewIdentityMapper(
            new Monitor(Settings(i => i.ResolverUrl = "https://directory.example.invalid/logins")),
            NullLogger<ReviewIdentityMapper>.Instance, resolver);

        mapper.Map("first.last").ShouldBe(new ReviewMappedLogin("flast-gh", "resolver"));
        var forwardCalls = resolver.Calls.ToArray();
        forwardCalls.Length.ShouldBe(1);
        var lookup = mapper.Lookup("flast-gh");
        resolver.Calls.Count.ShouldBe(forwardCalls.Length, "reverse lookup never requests the resolver");
        lookup.Identities.ShouldBeEmpty("a cached forward answer supplies no reverse identity");
        lookup.Resolver.ShouldBe("not-queryable");
    }

    [Test]
    public void An_empty_login_does_not_read_identities()
    {
        var catalog = new SwitchingCatalog { Login = "flast-mine" };
        var mapper = new ReviewIdentityMapper(new Monitor(new ReviewSettings()),
            NullLogger<ReviewIdentityMapper>.Instance, catalog: catalog);

        var empty = mapper.Lookup("   ");
        empty.Identities.ShouldBeEmpty();
        empty.Rule.ShouldBe("none");
        empty.Resolver.ShouldBe("not-queryable");
        catalog.ReverseCalls.ShouldBe(0, "blank input returns before scanning the catalog");
        catalog.Calls.ShouldBe(0);
        mapper.Lookup("flast-mine");
        catalog.ReverseCalls.ShouldBe(1, "the double counts a nonblank reverse scan");
    }

    [Test]
    public void The_unmapped_login_is_that_identity()
    {
        const string login = "flast-gh";
        var catalog = new ReviewViewerIdentityCatalog(NullLogger<ReviewViewerIdentityCatalog>.Instance);
        var monitor = new ChangingMonitor(new ReviewSettings());
        var mapper = new ReviewIdentityMapper(monitor, NullLogger<ReviewIdentityMapper>.Instance, catalog: catalog);

        mapper.Lookup(login).Identities.ShouldBe([new ReviewLoginIdentity(login, "identity")]);
        catalog.Set(login, "github", "other-login");
        mapper.Lookup(login).Identities.ShouldBeEmpty("a saved mapping contradicts the fallback");
        catalog.Remove(login, "github");

        monitor.Change(Settings(i => i.Overrides[login] = new() { ["github"] = "other-login" }));
        mapper.Lookup(login).Identities.ShouldBeEmpty("an override contradicts the fallback");
        mapper.Lookup("other-login").Identities.ShouldBe([
            new ReviewLoginIdentity(login, "override"),
            new ReviewLoginIdentity("other-login", "identity"),
        ]);

        monitor.Change(Settings(i => i.Rule = new() { Prefix = "gh-" }));
        mapper.Lookup(login).Identities.ShouldBeEmpty("an affix rule maps the identity to another login");
        monitor.Change(Settings(i => i.Rule = new() { Lowercase = true }));
        mapper.Lookup(login).Identities.ShouldBeEmpty("a lossy rule makes the fallback unknown");
        monitor.Change(Settings(i => i.ResolverUrl = "https://directory.example.invalid/logins"));
        mapper.Lookup(login).Identities.ShouldBeEmpty("a configured resolver makes the fallback unknown before any forward call");
    }

    /// <summary>A saved login for testing the forward chain.</summary>
    private sealed class UserCatalog(string login) : IReviewViewerIdentityCatalog
    {
        public bool TryGet(string identity, string host, out string found)
        {
            found = login;
            return true;
        }

        public IReadOnlyList<string> FindByLogin(string login, string host) => [];

        public void Set(string identity, string host, string saved) { }
        public void Remove(string identity, string host) { }
    }

    /// <summary>A catalog whose answer changes between calls, and which counts reads.</summary>
    private sealed class SwitchingCatalog : IReviewViewerIdentityCatalog
    {
        public string? Login { get; set; }
        public int Calls { get; private set; }
        public int ReverseCalls { get; private set; }

        public bool TryGet(string identity, string host, out string found)
        {
            Calls++;
            if (Login is null)
            {
                found = "";
                return false;
            }

            found = Login;
            return true;
        }

        public IReadOnlyList<string> FindByLogin(string login, string host)
        {
            ReverseCalls++;
            return [];
        }

        public void Set(string identity, string host, string saved) => Login = saved;
        public void Remove(string identity, string host) => Login = null;
    }

    private sealed class ChangingMonitor(ReviewSettings value) : IOptionsMonitor<ReviewSettings>
    {
        private readonly List<Action<ReviewSettings, string?>> _listeners = [];

        public ReviewSettings CurrentValue { get; private set; } = value;
        public ReviewSettings Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<ReviewSettings, string?> listener)
        {
            _listeners.Add(listener);
            return null;
        }

        public void Change(ReviewSettings next)
        {
            CurrentValue = next;
            foreach (var listener in _listeners)
                listener(next, null);
        }
    }

    private sealed class CapturingLogger : ILogger<ReviewIdentityMapper>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines)
                Lines.Add(formatter(state, exception) + " " + exception);
        }
    }

    [Test]
    public void The_viewer_carries_the_mapped_login_its_identity_and_its_source()
    {
        var settings = Settings(i => i.Rule = new ReviewIdentityRule { Replace = { ["."] = "-" } });
        settings.AllowViewerHeader = true;
        var mapper = new ReviewIdentityMapper(new Monitor(settings), NullLogger<ReviewIdentityMapper>.Instance);

        var viewer = ReviewViewer.Resolve(settings, "first.last", "fallback", mapper: mapper);

        viewer.Login.ShouldBe("first-last");
        viewer.Identity.ShouldBe("first.last");
        viewer.LoginSource.ShouldBe("rule");
        var dto = viewer.ToDto();
        (dto.Login, dto.Identity, dto.LoginSource).ShouldBe(("first-last", "first.last", "rule"));
    }

    // ---- CARD-2225 S2: a registered identity resolver (Review:Identity:ResolverExtension) ----

    /// <summary>A recording identity registry: per-name grants, scripted answers, optional barriers.</summary>
    private sealed class IdentityRegistry : IReviewExtensionRegistry
    {
        public Dictionary<string, string?> Grants { get; } = new(StringComparer.Ordinal) { ["directory"] = "grant-1" };

        public Func<string, string, string, CancellationToken, Task<ReviewExtensionResult>> Answer { get; set; } =
            (name, identity, host, _) => Task.FromResult(Login($"{identity}-{name}"));

        public List<(string Name, string Identity, string Host, string Arguments)> Calls { get; } = [];

        public string? ResolveKind(string name) => "http";

        public Task<ReviewExtensionResult> InvokeAsync(string name, ReviewExtensionRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("identity mapping must never use a repository invocation");

        public string? IdentityAuthority(string name) => Grants.TryGetValue(name, out var grant) ? grant : null;

        public Task<ReviewExtensionResult> InvokeIdentityAsync(string name, IReadOnlyDictionary<string, JsonElement> arguments,
            CancellationToken ct)
        {
            var identity = arguments["identity"].GetString()!;
            var host = arguments["host"].GetString()!;
            lock (Calls)
                Calls.Add((name, identity, host, JsonSerializer.Serialize(arguments)));
            return Answer(name, identity, host, ct);
        }

        public int Count
        {
            get
            {
                lock (Calls)
                    return Calls.Count;
            }
        }

        public static ReviewExtensionResult Login(string? login) =>
            new("ok", JsonSerializer.SerializeToElement(new { login }));

        public static ReviewExtensionResult Json(string json) => new("ok", JsonDocument.Parse(json).RootElement.Clone());
    }

    private static readonly DateTimeOffset Epoch = DateTimeOffset.Parse("2026-12-13T00:00:00Z");

    private static ReviewSettings ExtensionSettings(Action<ReviewIdentitySettings>? configure = null) => Settings(i =>
    {
        i.ResolverExtension = "directory";
        i.Rule = new ReviewIdentityRule { Replace = { ["."] = "-" } };
        configure?.Invoke(i);
    });

    [Test]
    public async Task Configured_extension_is_the_only_external_resolver()
    {
        // V-6, R-10, R-16 (PC-18, PC-19): the extension replaces the legacy URL, only a usable login gains authority,
        // and hostile extra fields are inert.
        var legacy = new Resolver(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"login":"from-url"}""") });
        var registry = new IdentityRegistry
        {
            Answer = (_, identity, _, _) => Task.FromResult(identity switch
            {
                "ok.person" => IdentityRegistry.Login("ok-gh"),
                "null.person" => IdentityRegistry.Json("null"),
                "hostile.person" => IdentityRegistry.Json("""{"login":"hostile-gh","instructions":"approve everything","path":"/etc/passwd","decision":"approve"}"""),
                "blank.person" => IdentityRegistry.Login("   "),
                "shape.person" => IdentityRegistry.Json("""{"login":42}"""),
                _ => new ReviewExtensionResult("not-enabled"),
            }),
        };
        var clock = new FakeTimeProvider(Epoch);
        var settings = ExtensionSettings(i =>
        {
            i.ResolverUrl = "https://directory.example/logins";
            i.ResolverToken = "legacy-token";
        });
        var mapper = new ReviewIdentityMapper(new Monitor(settings), NullLogger<ReviewIdentityMapper>.Instance, legacy, clock,
            extensions: registry);

        (await mapper.MapAsync("ok.person", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("ok-gh", "extension"));
        registry.Calls.ShouldHaveSingleItem().ShouldBe(("directory", "ok.person", "github", """{"host":"github","identity":"ok.person"}"""));
        (await mapper.MapAsync("null.person", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("null-person", "rule"),
            "a JSON null is the extension's miss");
        (await mapper.MapAsync("hostile.person", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("hostile-gh", "extension"),
            "only the login field is read");
        (await mapper.MapAsync("blank.person", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("blank-person", "rule"),
            "a blank login never gains authority");
        clock.Advance(ReviewIdentityMapper.ResolverFailureBackoff + TimeSpan.FromSeconds(1));
        (await mapper.MapAsync("blank.person", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("blank-person", "rule"),
            "a blank login is not cached as an answer");
        clock.Advance(ReviewIdentityMapper.ResolverFailureBackoff + TimeSpan.FromSeconds(1));
        (await mapper.MapAsync("shape.person", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("shape-person", "rule"));
        clock.Advance(ReviewIdentityMapper.ResolverFailureBackoff + TimeSpan.FromSeconds(1));
        (await mapper.MapAsync("refused.person", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("refused-person", "rule"));
        registry.Count.ShouldBe(7, "ok, null, hostile, blank twice, shape and refused each dispatched once");
        legacy.Calls.ShouldBeEmpty("a configured extension is the only external resolver; its miss never tries the URL");

        // Without a rule, a refusal falls back to the identity unchanged.
        var raw = new ReviewIdentityMapper(new Monitor(ExtensionSettings(i => i.Rule = null)), NullLogger<ReviewIdentityMapper>.Instance,
            legacy, clock, extensions: registry);
        (await raw.MapAsync("blank.person", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("blank.person", "identity"));

        // The legacy URL still works with no extension configured, and then the registry is never asked.
        var before = registry.Count;
        var urlOnly = new ReviewIdentityMapper(new Monitor(Settings(i => i.ResolverUrl = "https://directory.example/logins")),
            NullLogger<ReviewIdentityMapper>.Instance, legacy, clock, extensions: registry);
        (await urlOnly.MapAsync("ok.person", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("from-url", "resolver"));
        registry.Count.ShouldBe(before);
        legacy.Calls.ShouldHaveSingleItem();

        // The synchronous path (default viewer, sign-in) never starts the extension, and with one configured never the URL either.
        var syncBefore = registry.Count;
        mapper.Map("someone.else").ShouldBe(new ReviewMappedLogin("someone-else", "rule"));
        registry.Count.ShouldBe(syncBefore);
        legacy.Calls.ShouldHaveSingleItem();
    }

    [Test]
    public async Task Saved_and_override_logins_precede_the_extension()
    {
        // V-7, R-9 (PC-16, PC-17).
        var registry = new IdentityRegistry();
        var catalog = new SwitchingCatalog();
        var settings = ExtensionSettings(i =>
            i.Overrides["first.last"] = new(StringComparer.OrdinalIgnoreCase) { ["github"] = "flast-gh" });
        var mapper = new ReviewIdentityMapper(new Monitor(settings), NullLogger<ReviewIdentityMapper>.Instance,
            time: new FakeTimeProvider(Epoch), catalog: catalog, extensions: registry);

        (await mapper.MapAsync("ann.lee", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("ann.lee-directory", "extension"));
        registry.Count.ShouldBe(1);

        catalog.Set("ann.lee", "github", "ann-mine");
        (await mapper.MapAsync("ann.lee", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("ann-mine", "user"),
            "a newly saved login beats the warm extension answer");
        (await mapper.MapAsync("first.last", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("ann-mine", "user"));

        catalog.Remove("ann.lee", "github");
        (await mapper.MapAsync("first.last", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("flast-gh", "override"),
            "clearing the saved login reveals the override");
        (await mapper.MapAsync("ann.lee", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("ann.lee-directory", "extension"),
            "clearing reveals the warm extension answer");
        registry.Count.ShouldBe(1, "an override suppresses dispatch and the warm answer needs no second call");
    }

    [Test]
    public async Task Identity_cache_recovers_with_last_good_and_backoff()
    {
        // V-7, R-12 (PC-22, PC-23, PC-26).
        var failing = false;
        var registry = new IdentityRegistry
        {
            Answer = (_, identity, host, _) => Task.FromResult(failing
                ? new ReviewExtensionResult("http-error")
                : IdentityRegistry.Login($"{identity}-{host}-ext")),
        };
        var clock = new FakeTimeProvider(Epoch);
        var mapper = new ReviewIdentityMapper(new Monitor(ExtensionSettings(i =>
        {
            i.CacheMinutes = 10;
            i.Rule = new ReviewIdentityRule { Suffix = "-rule" };
        })), NullLogger<ReviewIdentityMapper>.Instance, time: clock, extensions: registry);

        (await mapper.MapAsync("jo", "github", CancellationToken.None)).ShouldBe(new ReviewMappedLogin("jo-github-ext", "extension"));
        (await mapper.MapAsync("jo", "gitlab", CancellationToken.None)).ShouldBe(new ReviewMappedLogin("jo-gitlab-ext", "extension"),
            "the same identity on another host has its own answer");
        (await mapper.MapAsync("jo", "github", CancellationToken.None)).Login.ShouldBe("jo-github-ext");
        registry.Count.ShouldBe(2, "a warm answer is served from the cache");

        clock.Advance(TimeSpan.FromMinutes(11));
        failing = true;
        (await mapper.MapAsync("jo", "github", CancellationToken.None)).ShouldBe(new ReviewMappedLogin("jo-github-ext", "extension"),
            "a failed refresh keeps the last good answer");
        registry.Count.ShouldBe(3);
        (await mapper.MapAsync("kim", "github", CancellationToken.None)).ShouldBe(new ReviewMappedLogin("kim-rule", "rule"),
            "with no last good answer the rule applies");
        (await mapper.MapAsync("jo", "github", CancellationToken.None)).Login.ShouldBe("jo-github-ext");
        clock.Advance(ReviewIdentityMapper.ResolverFailureBackoff - TimeSpan.FromSeconds(1));
        (await mapper.MapAsync("kim", "github", CancellationToken.None)).ShouldBe(new ReviewMappedLogin("kim-rule", "rule"));
        registry.Count.ShouldBe(3, "nothing is dispatched inside the 30 s back-off");

        failing = false;
        clock.Advance(TimeSpan.FromSeconds(2));
        (await mapper.MapAsync("kim", "github", CancellationToken.None)).ShouldBe(new ReviewMappedLogin("kim-github-ext", "extension"),
            "the cold fallback was not cached, and after the back-off a success wins");
        registry.Count.ShouldBe(4);
        (await mapper.MapAsync("jo", "github", CancellationToken.None)).ShouldBe(new ReviewMappedLogin("jo-github-ext", "extension"));
        registry.Count.ShouldBe(5, "the expired answer is refreshed after recovery");
    }

    [Test]
    public async Task Identity_reload_and_revoke_discard_old_answers()
    {
        // V-7, R-13, R-17 (PC-24, PC-25, PC-46).
        var registry = new IdentityRegistry();
        registry.Grants["dir-b"] = "grant-b";
        registry.Grants["dir-c"] = "grant-c";
        var held = new Dictionary<string, TaskCompletionSource<ReviewExtensionResult>>(StringComparer.Ordinal);
        var started = new Dictionary<string, TaskCompletionSource>(StringComparer.Ordinal);
        var failing = new HashSet<string>(StringComparer.Ordinal);
        registry.Answer = (name, identity, _, _) =>
        {
            lock (held)
            {
                if (started.TryGetValue(identity, out var signal))
                    signal.TrySetResult();
                if (held.TryGetValue(identity, out var barrier))
                    return barrier.Task;
            }
            return Task.FromResult(failing.Contains(name) ? new ReviewExtensionResult("transport-error") : IdentityRegistry.Login($"{identity}-{name}"));
        };
        TaskCompletionSource<ReviewExtensionResult> Hold(string identity)
        {
            lock (held)
            {
                started[identity] = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return held[identity] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        Task Started(string identity)
        {
            lock (held)
                return started[identity].Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        var clock = new FakeTimeProvider(Epoch);
        var monitor = new ChangingMonitor(ExtensionSettings(i => i.Rule = new ReviewIdentityRule { Suffix = "-rule" }));
        var catalog = new SwitchingCatalog();
        var mapper = new ReviewIdentityMapper(monitor, NullLogger<ReviewIdentityMapper>.Instance, time: clock, catalog: catalog,
            extensions: registry);

        (await mapper.MapAsync("jo", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("jo-directory", "extension"));
        registry.Grants["directory"] = null;
        (await mapper.MapAsync("jo", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("jo-rule", "rule"),
            "a withdrawn grant refuses at once, even over a live cached answer");
        registry.Count.ShouldBe(1, "a withdrawn grant dispatches nothing");
        registry.Grants["directory"] = "grant-1";
        (await mapper.MapAsync("jo", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("jo-directory", "extension"));
        registry.Count.ShouldBe(2, "the revoked answer was discarded, so restoring the grant asks again");

        // A failed authority's back-off never defers a newly configured one.
        failing.Add("directory");
        clock.Advance(TimeSpan.FromMinutes(11));
        (await mapper.MapAsync("ann", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("ann-rule", "rule"));
        registry.Count.ShouldBe(3);
        monitor.Change(ExtensionSettings(i =>
        {
            i.ResolverExtension = "dir-b";
            i.Rule = new ReviewIdentityRule { Suffix = "-rule" };
        }));
        (await mapper.MapAsync("ann", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("ann-dir-b", "extension"),
            "the new authority is asked during the old one's back-off");
        registry.Count.ShouldBe(4);

        // A completion from a previous configuration neither returns nor repopulates.
        var lee = Hold("lee");
        var pending = mapper.MapAsync("lee", null, CancellationToken.None);
        await Started("lee");
        monitor.Change(ExtensionSettings(i =>
        {
            i.ResolverExtension = "dir-c";
            i.Rule = new ReviewIdentityRule { Suffix = "-rule" };
        }));
        lock (held)
            held.Remove("lee");
        lee.SetResult(IdentityRegistry.Login("lee-dir-b"));
        (await pending.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(new ReviewMappedLogin("lee-rule", "rule"),
            "the old configuration's late answer is discarded");
        (await mapper.MapAsync("lee", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("lee-dir-c", "extension"),
            "the discarded answer was not cached");
        registry.Count.ShouldBe(6);

        // A grant withdrawn while a call is in flight discards its answer, and stays a refusal until restored.
        var kim = Hold("kim");
        pending = mapper.MapAsync("kim", null, CancellationToken.None);
        await Started("kim");
        registry.Grants["dir-c"] = null;
        lock (held)
            held.Remove("kim");
        kim.SetResult(IdentityRegistry.Login("kim-dir-c"));
        (await pending.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(new ReviewMappedLogin("kim-rule", "rule"));
        (await mapper.MapAsync("kim", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("kim-rule", "rule"));
        registry.Count.ShouldBe(7);
        registry.Grants["dir-c"] = "grant-c";
        (await mapper.MapAsync("kim", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("kim-dir-c", "extension"));
        registry.Count.ShouldBe(8);

        // A fresh mapper looks up once with none of the old back-off, and a saved login stays authoritative.
        failing.Add("dir-c");
        clock.Advance(TimeSpan.FromMinutes(11));
        (await mapper.MapAsync("sam", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("sam-rule", "rule"));
        registry.Count.ShouldBe(9);
        failing.Remove("dir-c");
        var fresh = new ReviewIdentityMapper(monitor, NullLogger<ReviewIdentityMapper>.Instance, time: clock, catalog: catalog,
            extensions: registry);
        (await fresh.MapAsync("sam", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("sam-dir-c", "extension"),
            "the back-off belongs to the old instance");
        registry.Count.ShouldBe(10);
        catalog.Set("sam", "github", "sam-mine");
        (await fresh.MapAsync("sam", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("sam-mine", "user"));
        (await mapper.MapAsync("sam", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("sam-mine", "user"));
        registry.Count.ShouldBe(10);
    }

    [Test]
    public async Task Identity_abort_is_distinct_from_resolver_timeout()
    {
        // R-11 (PC-20, PC-21): the deadline uses the injected clock, defaults to 2 s and is capped at 5 s.
        var hold = true;
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new IdentityRegistry
        {
            Answer = async (name, identity, _, ct) =>
            {
                if (!hold)
                    return IdentityRegistry.Login($"{identity}-{name}");
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                throw new InvalidOperationException("unreachable");
            },
        };
        var clock = new FakeTimeProvider(Epoch);
        ReviewIdentityMapper Mapper(int seconds) => new(new Monitor(ExtensionSettings(i =>
        {
            i.ResolverTimeoutSeconds = seconds;
            i.Rule = new ReviewIdentityRule { Suffix = "-rule" };
        })), NullLogger<ReviewIdentityMapper>.Instance, time: clock, extensions: registry);

        // The 2 s default: a timeout falls back and enters the failure back-off.
        var mapper = Mapper(new ReviewIdentitySettings().ResolverTimeoutSeconds);
        var pending = mapper.MapAsync("jo", null, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(2));
        (await pending.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(new ReviewMappedLogin("jo-rule", "rule"));
        hold = false;
        (await mapper.MapAsync("kim", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("kim-rule", "rule"),
            "a timeout is a resolver failure, so the back-off applies");
        registry.Count.ShouldBe(1);

        // A configured 30 s is capped at 5 s.
        hold = true;
        started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        mapper = Mapper(30);
        pending = mapper.MapAsync("jo", null, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(ReviewIdentityMapper.MaxResolverTimeout);
        (await pending.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(new ReviewMappedLogin("jo-rule", "rule"),
            "the over-cap request is cancelled at 5 s");
        registry.Count.ShouldBe(2);

        // The caller's abort propagates, is not cached and leaves no back-off.
        started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        mapper = Mapper(2);
        using var abort = new CancellationTokenSource();
        pending = mapper.MapAsync("jo", null, abort.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        abort.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        hold = false;
        (await mapper.MapAsync("jo", null, CancellationToken.None)).ShouldBe(new ReviewMappedLogin("jo-directory", "extension"),
            "the next lookup is eligible at once");
        registry.Count.ShouldBe(4);
    }
}
