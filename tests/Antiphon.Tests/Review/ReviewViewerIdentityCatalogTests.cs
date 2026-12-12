using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #97: a reload that started before <c>Set</c> keeps it, and a failed reload keeps the previous snapshot.</summary>
[Category("Unit")]
public class ReviewViewerIdentityCatalogTests
{
    private sealed class ScriptedStore : IReviewViewerIdentityStore
    {
        public List<ReviewViewerIdentity> Rows { get; } = [];
        public Exception? Failure { get; set; }
        public Action? AfterRead { get; set; }

        public IReadOnlyList<ReviewViewerIdentity> LoadAll()
        {
            if (Failure is not null)
                throw Failure;
            var rows = Rows.ToList();
            AfterRead?.Invoke();
            return rows;
        }

        public ReviewViewerIdentity? Find(string identity, string host) => throw new NotSupportedException();
        public void Upsert(string identity, string host, string login, DateTimeOffset updatedAt) => throw new NotSupportedException();
        public void Delete(string identity, string host) => throw new NotSupportedException();
    }

    private sealed class CapturingLogger : ILogger<ReviewViewerIdentityCatalog>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Lines.Add(formatter(state, exception) + " " + exception);
        }
    }

    [Test]
    public void A_reload_that_started_before_set_does_not_drop_it()
    {
        var catalog = new ReviewViewerIdentityCatalog(NullLogger<ReviewViewerIdentityCatalog>.Instance);
        var store = new ScriptedStore
        {
            AfterRead = () => catalog.Set("first.last", "github", "flast-new"),
        };
        store.Rows.Add(new ReviewViewerIdentity
        {
            Identity = "first.last", Host = "github", Login = "flast-old",
            UpdatedAt = DateTimeOffset.Parse("2026-12-10T00:00:00Z"),
        });

        catalog.ReloadOnce(store);

        catalog.FindByLogin("flast-new", "github").ShouldBe(["first.last"], "the newer set survives the stale reload");
        catalog.FindByLogin("flast-old", "github").ShouldBeEmpty();
        catalog.TryGet("FIRST.LAST", "GitHub", out var login).ShouldBeTrue();
        login.ShouldBe("flast-new");
    }

    [Test]
    public void A_failed_reload_keeps_the_previous_snapshot()
    {
        var logger = new CapturingLogger();
        var catalog = new ReviewViewerIdentityCatalog(logger);
        catalog.Set("first.last", "github", "flast-mine");
        var store = new ScriptedStore { Failure = new InvalidOperationException("database offline") };

        catalog.ReloadOnce(store);

        catalog.TryGet("FIRST.LAST", "GitHub", out var login).ShouldBeTrue();
        login.ShouldBe("flast-mine");
        logger.Lines.ShouldNotBeEmpty();
        logger.Lines.ShouldAllBe(line => !line.Contains("flast-mine", StringComparison.Ordinal));
    }

    [Test]
    public void A_failed_reload_keeps_a_reverse_hit()
    {
        const string login = "flast-mine";
        var logger = new CapturingLogger();
        var catalog = new ReviewViewerIdentityCatalog(logger);
        catalog.Set("first.last", "github", login);
        var store = new ScriptedStore { Failure = new InvalidOperationException($"read failed for {login}") };

        catalog.FindByLogin(login, "github").ShouldBe(["first.last"]);
        catalog.ReloadOnce(store);

        catalog.FindByLogin(login, "github").ShouldBe(["first.last"], "a failed load keeps the previous reverse hit");
        var warning = logger.Lines.ShouldHaveSingleItem();
        warning.ShouldContain(nameof(InvalidOperationException));
        warning.ShouldNotContain(login);

        var fresh = new ReviewViewerIdentityCatalog(logger);
        fresh.ReloadOnce(store);
        fresh.FindByLogin(login, "github").ShouldBeEmpty();
        store.Failure = null;
        store.Rows.Add(new ReviewViewerIdentity { Identity = "first.last", Host = "github", Login = login });
        fresh.ReloadOnce(store);
        fresh.FindByLogin(login, "github").ShouldBe(["first.last"]);
        fresh.FindByLogin(login, "github").ShouldBe(["first.last"]);
    }
}
