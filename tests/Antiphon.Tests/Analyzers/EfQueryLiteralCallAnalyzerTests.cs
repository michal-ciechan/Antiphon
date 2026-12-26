using System.Collections.Immutable;
using Antiphon.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Analyzers;

/// <summary>
/// ANT1003 (<see cref="EfQueryLiteralCallAnalyzer"/>, CARD-1913) on small compilations: a store over IQueryable with stub EF
/// terminals. EfLambdaClockGuardTests keeps the provider translation test and the source pins.
/// </summary>
[Category("Unit")]
public sealed class EfQueryLiteralCallAnalyzerTests
{
    private const string Prelude = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Linq.Expressions;
        using System.Threading;
        using System.Threading.Tasks;

        namespace Fixture;

        public sealed class Row
        {
            public Guid Id;
            public DateTime At;
            public DateTime LeaseUntil;
            public DateTimeOffset OffsetUntil;
            public DateTime? CompletedAt;
            public string Owner = "";
            public List<Row> Children = new();
        }

        public sealed class Setters<T>
        {
            public Setters<T> SetProperty<TProperty>(Func<T, TProperty> property, TProperty value) => this;
        }

        public static class Ef
        {
            public static Task<List<T>> ToListAsync<T>(this IQueryable<T> source, CancellationToken ct = default) => Task.FromResult(source.ToList());
            public static Task<T[]> ToArrayAsync<T>(this IQueryable<T> source, CancellationToken ct = default) => Task.FromResult(source.ToArray());
            public static Task<int> CountAsync<T>(this IQueryable<T> source, CancellationToken ct = default) => Task.FromResult(source.Count());
            public static Task<bool> AnyAsync<T>(this IQueryable<T> source, Expression<Func<T, bool>> predicate, CancellationToken ct = default) =>
                Task.FromResult(source.Any(predicate));
            public static Task<int> ExecuteUpdateAsync<T>(this IQueryable<T> source, Expression<Func<Setters<T>, Setters<T>>> set,
                CancellationToken ct = default) => Task.FromResult(0);
        }

        public sealed class Owners { public string Current() => "me"; }

        public sealed class Store(IQueryable<Row> db, List<Row> cached, Owners owners, TimeProvider clock)
        {
            private readonly IQueryable<Row> _db = db;
            private DateTime UtcNow() => clock.GetUtcNow().UtcDateTime;
            private DateTime LeaseCutoff() => UtcNow();
            private DateTime Stamp() => UtcNow();
            private static string CurrentOwner() => "me";
            private static DateTime Add(DateTime at) => at;
            private static CancellationToken Token() => default;

            public async Task<object> Case(DateTime now, DateTime deadline, CancellationToken ct)
            {
        """;

    private const string Epilogue = """

                return 0;
            }
        }
        """;

    private static readonly Lazy<MetadataReference[]> References = new(() =>
    {
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        string[] names = ["System.Private.CoreLib", "System.Runtime", "System.Linq", "System.Linq.Queryable", "System.Linq.Expressions",
            "System.Collections", "System.Threading.Tasks"];
        // The trusted platform list can name a file twice (the shared framework and a host copy); the first is the runtime's.
        return names.Select(name => platform.First(path => Path.GetFileNameWithoutExtension(path) == name))
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToArray();
    });

    /// <summary>The called names ANT1003 reports for the statements, in source order.</summary>
    private static async Task<string[]> Reported(string statements, string assembly = "Antiphon.Server")
    {
        var tree = CSharpSyntaxTree.ParseText(Prelude + statements + Epilogue, new CSharpParseOptions(LanguageVersion.Preview), @"C:\repo\server\Store.cs");
        var compilation = CSharpCompilation.Create(assembly, [tree], References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ShouldBeEmpty("the fixture compiles");
        var diagnostics = await compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new EfQueryLiteralCallAnalyzer()))
            .GetAnalyzerDiagnosticsAsync();
        diagnostics.ShouldAllBe(diagnostic => diagnostic.Id == EfQueryLiteralCallAnalyzer.Id && diagnostic.Severity == DiagnosticSeverity.Error);
        return diagnostics.OrderBy(diagnostic => diagnostic.Location.SourceSpan.Start)
            .Select(diagnostic => diagnostic.GetMessage().Split("()")[0]).ToArray();
    }

    [Test]
    public async Task In_memory_clocks_are_not_reported()
    {
        (await Reported("""
            var expired = cached.Where(m => m.At <= UtcNow()).ToList();
            if (deadline <= UtcNow()) { }
            if (await _db.CountAsync(ct) > 0 && UtcNow() > deadline) { }
            """)).ShouldBeEmpty();
    }

    [Test]
    public async Task Query_clocks_are_reported()
    {
        (await Reported("""
            await _db.Where(t => t.At <= UtcNow())
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.CompletedAt, UtcNow()), ct);
            await _db.Where(d => d.LeaseUntil > clock.GetUtcNow().UtcDateTime).ToListAsync(ct);
            """)).ShouldBe(["UtcNow", "UtcNow", "GetUtcNow"]);
    }

    [Test]
    public async Task Static_provider_clocks_stay_inline()
    {
        (await Reported("""
            await _db.Where(d => d.LeaseUntil > DateTime.UtcNow).ToListAsync(ct);
            await _db.Where(d => d.OffsetUntil > DateTimeOffset.UtcNow).ToListAsync(ct);
            """)).ShouldBeEmpty();
    }

    [Test]
    public async Task Whitespace_before_the_argument_list_is_still_a_call()
    {
        (await Reported("await _db.Where(x => x.At < UtcNow ()).ToArrayAsync(ct);")).ShouldBe(["UtcNow"]);
    }

    [Test]
    public async Task Bare_calls_without_arguments_in_a_query_are_reported()
    {
        (await Reported("""
            await _db.Where(x => x.LeaseUntil < LeaseCutoff()).ToListAsync(ct);
            _ = _db.Select(x => new { x.Id, At = this.Stamp() }).FirstOrDefault();
            await _db.AnyAsync(x => x.Children.Any(c => c.Owner == CurrentOwner()), ct);
            """)).ShouldBe(["LeaseCutoff", "Stamp", "CurrentOwner"]);
    }

    [Test]
    public async Task Parameterised_calls_and_calls_outside_the_query_are_not_reported()
    {
        // EF 9 turns a call that reads a captured value into a parameter, so only argument-free bare calls inline.
        (await Reported("""
            await _db.Where(x => x.LeaseUntil < Add(now) && x.Owner == owners.Current()).ToListAsync(Token());
            var mine = cached.Where(x => x.Owner == CurrentOwner()).ToList();
            var named = _db.Where(x => x.Owner == nameof(Row)).ToList();
            """)).ShouldBeEmpty();
    }

    [Test]
    public async Task An_in_memory_filter_beside_a_database_count_is_not_reported()
    {
        (await Reported("_ = cached.Where(x => x.At < UtcNow()).Count() > await _db.CountAsync(ct);")).ShouldBeEmpty();
    }

    [Test]
    public async Task A_query_under_any_name_is_reported()
    {
        // The checkout scan this replaced knew a query by its operators' names or a receiver called db.
        (await Reported("""
            IQueryable<Row> recent = _db;
            var rows = recent.Where(x => x.At < UtcNow()).ToList();
            """)).ShouldBe(["UtcNow"]);
    }

    [Test]
    public async Task A_test_project_is_not_checked()
    {
        // The analyzer assembly is wired into test projects too (ANT1004); their in-memory queries are not EF queries.
        (await Reported("_ = _db.Where(x => x.At < UtcNow()).ToList();", "Antiphon.Server.Persistence.Tests")).ShouldBeEmpty();
        (await Reported("_ = _db.Where(x => x.At < UtcNow()).ToList();", "Antiphon.Tests")).ShouldBeEmpty();
    }
}
