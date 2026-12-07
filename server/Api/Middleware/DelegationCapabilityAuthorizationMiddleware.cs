using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Security;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api.Middleware;

internal sealed class DelegationCapabilityWriteEndpoint;

/// <summary>Require the existing operator credential before a capability write binds its request body.</summary>
public sealed class DelegationCapabilityAuthorizationMiddleware(RequestDelegate next, IOptions<PhoneHomeRunnerSettings> settings)
{
    public Task InvokeAsync(HttpContext context)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<DelegationCapabilityWriteEndpoint>() is not null)
            OperatorCredential.Require(context, settings.Value, "An operator token is required.", readExistingOnly: true);

        return next(context);
    }
}
