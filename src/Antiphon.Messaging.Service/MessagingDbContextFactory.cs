using Antiphon.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Antiphon.Messaging.Service;

/// <summary>Lets <c>dotnet ef migrations</c> build the context offline (no live database needed).</summary>
public sealed class MessagingDbContextFactory : IDesignTimeDbContextFactory<MessagingDbContext>
{
    public MessagingDbContext CreateDbContext(string[] args)
    {
        var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        var policy = configuration.GetSection(PostgresConnectionSettings.SectionName).Get<PostgresConnectionSettings>()
            ?? new PostgresConnectionSettings();
        var options = new DbContextOptionsBuilder<MessagingDbContext>();
        options.UseAntiphonPostgresForDesignTimeMigrations("Messaging design-time migrations",
            "Host=localhost;Database=antiphon_messaging;Username=antiphon;Password=antiphon", policy, LogSettings);
        return new MessagingDbContext(options.Options);
    }

    private static void LogSettings(PostgresConnection source)
    {
        using var loggerFactory = LoggerFactory.Create(logging => logging.AddConsole(options =>
            options.LogToStandardErrorThreshold = LogLevel.Information));
        source.LogSettings(loggerFactory.CreateLogger<MessagingDbContextFactory>());
    }
}
