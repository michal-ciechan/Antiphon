using System.Text.Json.Serialization;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Tests.TestHelpers;

/// <summary>The agent task endpoints on a test server, over the services and the database of a delivery rig.</summary>
internal static class AgentTaskApiHost
{
    internal static async Task<WebApplication> StartAsync(C544DeliveryRig rig, Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        foreach (var descriptor in rig.World.ServiceGraph)
            ((IServiceCollection)builder.Services).Add(descriptor);
        // Unused endpoints still need their service parameters identified by the mapper.
        foreach (var type in typeof(AgentTaskService).Assembly.GetTypes().Where(type =>
                     !type.IsGenericTypeDefinition && !type.IsAbstract && type.Namespace == typeof(AgentTaskService).Namespace))
            if (!builder.Services.Any(descriptor => descriptor.ServiceType == type))
                builder.Services.AddScoped(type, _ => throw new InvalidOperationException($"Unexpected endpoint service {type.Name}."));

        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Error);
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddSingleton<AgentTaskGetPollMetrics>();
        builder.Services.AddSingleton(Options.Create(new ReviewSettings()));
        builder.Services.AddSingleton<CodeHostRouter>();
        builder.Services.AddScoped<IReviewStore, ReviewStore>();
        builder.Services.AddScoped<ReviewReadScope>();
        builder.Services.AddScoped(_ => new ReviewViewer("delegate-watch-test", null, []));
        // Keep the endpoint's real service on this database without resolving optional
        // dispatch dependencies registered above solely for route metadata.
        builder.Services.AddScoped(sp => new AgentTaskService(
            new AgentTaskStore(sp.GetRequiredService<AppDbContext>()), sp.GetRequiredService<DelegationWorkspaceResolver>(),
            sp.GetRequiredService<IOptions<DelegationSettings>>(), sp.GetRequiredService<IEventBus>(),
            sp.GetRequiredService<IDelegateSessionStopper>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<AgentTaskService>>()));
        // POST /api/agent-tasks takes ICurrentUser. Route metadata is inferred for every mapped
        // endpoint, including ones these tests never call.
        builder.Services.AddScoped<ICurrentUser>(_ => new RegisteredCurrentUser());
        configure?.Invoke(builder.Services);
        var app = builder.Build();
        try
        {
            app.UseMiddleware<ExceptionMiddleware>();
            app.MapAgentTaskEndpoints();
            await app.StartAsync();
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private sealed class RegisteredCurrentUser : ICurrentUser
    {
        public Guid UserId => CurrentUserMiddleware.DefaultAdminId;
        public string UserName => CurrentUserMiddleware.DefaultAdminUserName;
        public string IpAddress => "127.0.0.1";
    }
}
