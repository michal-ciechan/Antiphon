using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Tests.TestHelpers;

internal static class MatrixDefaultComplexityBinding
{
    internal static ServiceProvider Bind(bool present, string? value)
    {
        var values = new Dictionary<string, string?>();
        if (present)
            values["Delegation:DefaultComplexity"] = value;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IValidateOptions<DelegationSettings>, DelegationSettingsValidator>();
        services.AddOptions<DelegationSettings>().Bind(configuration.GetSection("Delegation")).ValidateOnStart();
        return services.BuildServiceProvider();
    }
}
