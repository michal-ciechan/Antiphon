using Antiphon.Tests.Application;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-1913. An instance clock call, or any other call with no captured value, inside an EF query
/// lambda is inlined as a literal and recompiles the query (see <see cref="EfLambdaClockScanner"/>). Static <see cref="DateTime.UtcNow"/> and <see cref="DateTimeOffset.UtcNow"/>
/// are Npgsql intrinsics translated to PostgreSQL <c>now()</c> and stay inline.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public class EfLambdaClockGuardTests
{
    [Test]
    public void Server_ef_lambdas_do_not_call_the_clock()
    {
        var hits = EfLambdaClockScanner.Find(DockerStackDocuments.RepoRoot);
        hits.ShouldBeEmpty("\n" + string.Join("\n", hits));
    }

    [Test]
    public void In_memory_clocks_are_not_ef_hits()
    {
        const string sample = """
            var expired = messages.Where(m => m.ExecutionDeadlineAt <= UtcNow()).ToList();
            settings.Directives.Where(d => HasEffects(settings, d, time.GetUtcNow())).ToList();
            if (delivery.DeadlineAt <= UtcNow()) { }
            if (await _db.Foo.AnyAsync(ct) && UtcNow() > deadline) { }
            private DateTime UtcNow() => _clock.GetUtcNow().UtcDateTime;
            """;
        EfLambdaClockScanner.FindIn(sample, "sample.cs").ShouldBeEmpty();
    }

    [Test]
    public void Ef_query_clocks_are_hits()
    {
        const string sample = """
            await _db.AgentTasks.Where(t => t.ExecutionDeadlineAt <= UtcNow())
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.CompletedAt, UtcNow()), ct);
            await _db.Rows.Where(d => d.LeaseUntil > clock.GetUtcNow().UtcDateTime).ToListAsync(ct);
            """;
        var hits = EfLambdaClockScanner.FindIn(sample, "sample.cs");
        hits.Count.ShouldBe(3);
        hits.ShouldContain("sample.cs:1");
        hits.ShouldContain("sample.cs:2");
        hits.ShouldContain("sample.cs:3");
    }

    [Test]
    public void Static_provider_clocks_stay_inline()
    {
        const string sample = """
            await _db.Rows.Where(d => d.LeaseUntil > DateTime.UtcNow).ToListAsync(ct);
            await _db.Rows.Where(d => d.LeaseUntil > DateTimeOffset.UtcNow).ToListAsync(ct);
            """;
        EfLambdaClockScanner.FindIn(sample, "sample.cs").ShouldBeEmpty();
    }

    [Test]
    public void Whitespace_before_an_instance_clock_call_is_a_hit()
    {
        const string sample = """
            await _db.Rows.Where(x => x.At < UtcNow ()).ToListAsync();
            """;
        var hits = EfLambdaClockScanner.FindIn(sample, "sample.cs");
        hits.ShouldBe(["sample.cs:1"]);
    }

    [Test]
    public void Query_finished_with_to_array_async_is_a_hit()
    {
        const string sample = """
            await query.Where(x => x.At < UtcNow()).ToArrayAsync();
            """;
        var hits = EfLambdaClockScanner.FindIn(sample, "sample.cs");
        hits.ShouldBe(["sample.cs:1"]);
    }

    [Test]
    public void Bare_call_without_arguments_in_a_query_is_a_hit()
    {
        const string sample = """
            await _db.Rows.Where(x => x.LeaseUntil < LeaseCutoff()).ToListAsync(ct);
            await rows.Select(x => new { x.Id, At = this.Stamp() }).FirstOrDefaultAsync(ct);
            await _db.Rows.AnyAsync(x => x.Children.Any(c => c.Owner == CurrentOwner()), ct);
            """;
        EfLambdaClockScanner.FindIn(sample, "sample.cs").ShouldBe(["sample.cs:1", "sample.cs:2", "sample.cs:3"]);
    }

    [Test]
    public void Parameterised_calls_and_calls_outside_the_lambda_are_not_hits()
    {
        // EF 9 turns a call that reads a captured value into a parameter, so only argument-free bare calls inline.
        const string sample = """
            await _db.Rows.Where(x => x.LeaseUntil < Add(now) && x.Off < Prop).ToListAsync(Token());
            await _db.Rows.Where(x => x.Owner == _owners.Current()).ToListAsync(ct);
            var cached = rows.Where(x => x.Owner == CurrentOwner()).ToList();
            """;
        EfLambdaClockScanner.FindIn(sample, "sample.cs").ShouldBeEmpty();
    }

    [Test]
    public void In_memory_where_beside_a_database_count_is_not_a_hit()
    {
        const string sample = """
            return cached.Where(x => x.At < UtcNow()).Count() > await db.Rows.CountAsync();
            """;
        EfLambdaClockScanner.FindIn(sample, "sample.cs").ShouldBeEmpty();
    }

    [Test]
    public void Outbound_conversion_lease_keeps_database_now()
    {
        var source = File.ReadAllText(Path.Combine(ServerRoot(),
            "Infrastructure", "Data", "OutboundConversionTaskStore.cs"));
        source.ShouldContain("d.LeaseUntil > DateTime.UtcNow");
        source.ShouldNotContain("= DateTime.UtcNow");
    }

    [Test]
    public void Bulk_optional_work_expiry_keeps_a_per_row_token()
    {
        // CARD-1729 (fcd03e04b) moved both expiry updates out of AgentTaskDispatcher into its store.
        var source = File.ReadAllText(Path.Combine(ServerRoot(),
            "Infrastructure", "Data", "AgentTaskDispatcherStore.Queries.cs"));
        const string marker = "Optional work expired before execution.";
        var bulk = Slice(source, marker, 0, 80, 160);
        bulk.ShouldContain(".SetProperty(t => t.ConcurrencyToken, Guid.NewGuid())");
        var single = Slice(source, marker, 1, 400, 160);
        single.ShouldContain("t.Id == taskId");
        single.ShouldContain(".SetProperty(t => t.ConcurrencyToken, expiryToken)");
        var dispatcher = File.ReadAllText(Path.Combine(ServerRoot(),
            "Application", "Services", "AgentTaskDispatcher.cs"));
        dispatcher.ShouldContain("CancelExpiredOptionalWorkAsync(claimed.Id, expiredAt, expiryToken, ct)");
    }

    [Test]
    public void Pinned_provider_translates_static_clocks_and_parameters_differently()
    {
        using var db = new ClockProbeContext();

        var inline = db.Rows
            .Where(row => row.LeaseUntil > DateTime.UtcNow)
            .Select(row => new { row.Id, Token = Guid.NewGuid() })
            .ToQueryString();
        inline.ShouldContain("now()");
        inline.ShouldContain("gen_random_uuid()");

        var offset = db.Rows
            .Where(row => row.OffsetUntil > DateTimeOffset.UtcNow)
            .Select(row => row.Id)
            .ToQueryString();
        offset.ShouldContain("now()");

        var now = DateTime.UtcNow;
        var token = Guid.NewGuid();
        var hoisted = db.Rows
            .Where(row => row.LeaseUntil > now)
            .Select(row => new { row.Id, Token = token })
            .ToQueryString();
        hoisted.ShouldContain("@__now_0");
        hoisted.ShouldContain("@__token_1");
        hoisted.ShouldNotContain("now()");
        hoisted.ShouldNotContain("gen_random_uuid()");
    }

    private static string Slice(string source, string marker, int occurrence, int before, int after)
    {
        var at = -1;
        for (var n = 0; n <= occurrence; n++)
        {
            at = source.IndexOf(marker, at + 1, StringComparison.Ordinal);
            if (at < 0)
                throw new InvalidOperationException("missing marker occurrence " + occurrence.ToString());
        }

        var start = Math.Max(0, at - before);
        var end = Math.Min(source.Length, at + marker.Length + after);
        return source.Substring(start, end - start);
    }

    private static string ServerRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "server", "Antiphon.Server.csproj");
            if (File.Exists(candidate))
                return Path.GetDirectoryName(candidate)!;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("server project root");
    }
}

/// <summary>
/// CARD-1913. EF 9 evaluates a call with no captured value inside a query lambda, such as the instance
/// <c>UtcNow()</c> on <c>this</c> or a static helper of the same type, and writes the result into the SQL as a
/// literal, so every call compiles a new query. A call on a field or captured local, or one that takes a captured
/// argument, becomes a parameter. The guard therefore flags, inside a lambda passed to an EF query operator, a bare
/// or <c>this.</c> call with no arguments, plus any <c>UtcNow()</c>/<c>GetUtcNow()</c> call.
/// </summary>
internal static class EfLambdaClockScanner
{
    // EF-only operators: their lambdas are always part of a query.
    private static readonly HashSet<string> EfOperators = new(StringComparer.Ordinal)
    {
        "ExecuteUpdateAsync", "ExecuteUpdate", "ExecuteDeleteAsync", "ExecuteDelete", "SetProperty",
        "ToListAsync", "ToArrayAsync", "AnyAsync", "AllAsync", "CountAsync", "LongCountAsync", "FirstOrDefaultAsync",
        "SingleOrDefaultAsync", "FirstAsync", "SingleAsync", "MaxAsync", "MinAsync", "SumAsync", "Include", "ThenInclude",
    };

    // Operators shared with LINQ to objects: a query only when their chain reaches an EF terminal or starts at a db.
    private static readonly HashSet<string> SharedOperators = new(StringComparer.Ordinal)
    {
        "Where", "Select", "Any", "All", "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending",
    };

    public static IReadOnlyList<string> Find(string repoRoot)
    {
        var files = CheckoutSnapshot.Files("server", name => name is "bin" or "obj" or "Migrations"
                || name.StartsWith("bin-", StringComparison.Ordinal) || name.StartsWith('.'))
            .Where(path => path.EndsWith(".cs", StringComparison.Ordinal)).ToList();
        _ = CheckoutText.ReadAll(files.Select(path => Path.Combine(repoRoot, path)));
        var hits = files
            .Where(path => CheckoutText.Read(Path.Combine(repoRoot, path)).Contains("=>", StringComparison.Ordinal))
            .AsParallel()
            .SelectMany(path => Scan(CheckoutSnapshot.Tree(path), path["server/".Length..]))
            .ToList();
        hits.Sort(StringComparer.Ordinal);
        return hits;
    }

    public static IReadOnlyList<string> FindIn(string source, string relativePath) =>
        Scan(CSharpSyntaxTree.ParseText(source, CheckoutSnapshot.Options, relativePath), relativePath);

    private static List<string> Scan(SyntaxTree tree, string relativePath)
    {
        var hits = new List<string>();
        foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (!InlinesAsLiteral(call) || !call.Ancestors().OfType<LambdaExpressionSyntax>().Any(IsQueryLambda))
                continue;
            var line = call.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            var label = relativePath + ":" + line.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!hits.Contains(label))
                hits.Add(label);
        }

        return hits;
    }

    private static bool InlinesAsLiteral(InvocationExpressionSyntax call)
    {
        var name = Name(call.Expression);
        if (name is "UtcNow" or "GetUtcNow")
            return true;
        var bare = call.Expression is IdentifierNameSyntax
            || call.Expression is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax };
        return bare && call.ArgumentList.Arguments.Count == 0;
    }

    private static bool IsQueryLambda(LambdaExpressionSyntax lambda)
    {
        if (lambda.Parent is not ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax call } })
            return false;
        var name = Name(call.Expression);
        if (name is null)
            return false;
        if (EfOperators.Contains(name))
            return true;
        return SharedOperators.Contains(name) && (ChainHasEfOperator(call) || ReceiverIsDb(call));
    }

    // Only the fluent chain this call belongs to counts; a database call elsewhere in the statement does not.
    private static bool ChainHasEfOperator(InvocationExpressionSyntax call)
    {
        SyntaxNode current = call;
        while (current.Parent is MemberAccessExpressionSyntax access && access.Expression == current
               && access.Parent is InvocationExpressionSyntax next)
        {
            if (EfOperators.Contains(access.Name.Identifier.ValueText))
                return true;
            current = next;
        }

        return false;
    }

    private static bool ReceiverIsDb(InvocationExpressionSyntax call)
    {
        var receiver = (call.Expression as MemberAccessExpressionSyntax)?.Expression.ToString() ?? "";
        return receiver.Contains("_db", StringComparison.Ordinal)
            || System.Text.RegularExpressions.Regex.IsMatch(receiver, @"(?<![A-Za-z0-9_])db(?![A-Za-z0-9_])");
    }

    private static string? Name(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
        GenericNameSyntax generic => generic.Identifier.ValueText,
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        _ => null,
    };
}

internal sealed class ClockProbeContext : DbContext
{
    public DbSet<ClockProbeRow> Rows => Set<ClockProbeRow>();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
        optionsBuilder.UseNpgsql(
            "Host=unreachable;Database=diagnostic;Username=diagnostic",
            npgsql => npgsql.SetPostgresVersion(16, 0));

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<ClockProbeRow>().HasKey(row => row.Id);
}

internal sealed class ClockProbeRow
{
    public Guid Id { get; set; }
    public DateTime LeaseUntil { get; set; }
    public DateTimeOffset OffsetUntil { get; set; }
}
