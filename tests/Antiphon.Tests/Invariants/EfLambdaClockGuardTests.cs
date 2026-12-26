using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-1913. An instance clock call, or any other call with no captured value, inside an EF query lambda is inlined as a
/// literal and recompiles the query. The build checks that rule on every server source (ANT1003,
/// src/Antiphon.Analyzers/EfQueryLiteralCallAnalyzer.cs, tested in Antiphon.Tests.Analyzers). These tests pin the provider
/// behaviour it rests on, and two hoisted sites: static <see cref="DateTime.UtcNow"/> and <see cref="DateTimeOffset.UtcNow"/>
/// are Npgsql intrinsics translated to PostgreSQL <c>now()</c> and stay inline.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public class EfLambdaClockGuardTests
{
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
