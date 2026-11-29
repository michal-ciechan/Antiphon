using Antiphon.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Messaging.Service;

internal static class MessagingDatabase
{
    internal static PostgresConnection AddMessagingDatabase(this IServiceCollection services, IConfiguration configuration)
    {
        var policy = configuration.GetSection(PostgresConnectionSettings.SectionName).Get<PostgresConnectionSettings>()
            ?? new PostgresConnectionSettings();
        var connectionString = configuration.GetConnectionString("Messaging");
        var source = services.AddPostgresConnection("Messaging service", connectionString, policy);
        services.AddDbContext<MessagingDbContext>(options => options.UseAntiphonPostgres(source));
        return services.AddPostgresConnection("Messaging startup migrations", connectionString, policy.ForMigrations());
    }
}
