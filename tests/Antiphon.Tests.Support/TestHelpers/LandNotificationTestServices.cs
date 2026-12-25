using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Antiphon.Tests.TestHelpers;

internal static class LandNotificationTestServices
{
    public static IServiceCollection AddLandNotificationPorts(this IServiceCollection services)
    {
        services.TryAddScoped<ILandNotificationStore, LandNotificationStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        return services;
    }
}
