using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Infrastructure.Configuration;
using Antiphon.Server.Infrastructure.Data;

namespace Antiphon.Server.Composition;

internal static class SettingOverridesComposition
{
    /// <summary>
    /// GitHub #264: adds the database override layer as the last configuration source, before any section is bound, and
    /// registers its reload service, the settings catalog and the override store.
    /// </summary>
    public static void AddAntiphonSettingOverrides(this WebApplicationBuilder builder)
    {
        var source = DatabaseSettingsSource.AddTo(builder.Configuration);
        builder.Services.AddSingleton(source);
        builder.Services.AddSingleton<SettingsCatalog>();
        builder.Services.AddSingleton<DatabaseSettingsReloadService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<DatabaseSettingsReloadService>());
        builder.Services.AddScoped<ISettingOverrideStore>(sp =>
            sp.GetService<AppDbContext>() is { } db ? new SettingOverrideStore(db) : null!);
    }
}
