using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Messaging.Client;

/// <summary>DI registration for the Antiphon messaging client (Kafka-backed producer + consumer).</summary>
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddAntiphonMessaging(this IServiceCollection services, Action<AntiphonMessagingOptions> configure)
    {
        services.Configure(configure);
        return services.AddAntiphonMessagingCore();
    }

    /// <summary>Bind from a config section (defaults to <see cref="AntiphonMessagingOptions.SectionName"/>).</summary>
    public static IServiceCollection AddAntiphonMessaging(this IServiceCollection services, IConfiguration configuration, string sectionName = AntiphonMessagingOptions.SectionName)
    {
        services.Configure<AntiphonMessagingOptions>(configuration.GetSection(sectionName));
        return services.AddAntiphonMessagingCore();
    }

    /// <summary>
    /// The producer and consumer are chosen when first resolved: with <see cref="AntiphonMessagingOptions.Enabled"/> false
    /// (GitHub #184) neither builds a Kafka client.
    /// </summary>
    private static IServiceCollection AddAntiphonMessagingCore(this IServiceCollection services)
    {
        services.AddSingleton<IAntiphonMessagingProducer>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<AntiphonMessagingOptions>>();
            return options.Value.Enabled
                ? new KafkaAntiphonMessagingProducer(options)
                : new DisabledAntiphonMessagingProducer();
        });
        services.AddSingleton<IAntiphonMessagingConsumer>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<AntiphonMessagingOptions>>();
            return options.Value.Enabled
                ? new KafkaAntiphonMessagingConsumer(options, sp.GetRequiredService<ILogger<KafkaAntiphonMessagingConsumer>>())
                : new DisabledAntiphonMessagingConsumer();
        });
        return services;
    }
}
