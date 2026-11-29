using Antiphon.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Messaging.Service;

internal static class MessagingDatabase
{
    internal static void AddMessagingDatabase(this IServiceCollection services, IConfiguration configuration)
    {
        var policy = configuration.GetSection(PostgresConnectionSettings.SectionName).Get<PostgresConnectionSettings>()
            ?? new PostgresConnectionSettings();
        var source = services.AddPostgresConnection("Messaging service", configuration.GetConnectionString("Messaging"), policy);
        services.AddDbContext<MessagingDbContext>(options => options.UseAntiphonPostgres(source));
    }
}
