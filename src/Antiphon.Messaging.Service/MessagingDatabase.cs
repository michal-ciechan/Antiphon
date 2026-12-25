using Antiphon.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Messaging.Service;

internal static class MessagingDatabase
{
    internal static void AddMessagingDatabase(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(PostgresConnectionSettings.SectionName);
        var policy = section.Get<PostgresConnectionSettings>() ?? new PostgresConnectionSettings();
        services.Configure<PostgresConnectionSettings>(section);
        var connectionString = configuration.GetConnectionString("Messaging");
        var source = services.AddPostgresConnection("Messaging service", connectionString, policy);
        services.AddDbContext<MessagingDbContext>(options => options.UseAntiphonPostgres(source));
    }
}
