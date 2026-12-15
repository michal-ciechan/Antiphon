using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Configuration;

/// <summary>
/// GitHub #264 slice 4: <see cref="IOptions{TOptions}"/> whose <see cref="Value"/> is the options monitor's current value, so a
/// reader that takes <see cref="Value"/> per use sees a database override (or a reloaded settings file) at once, with no change
/// to the reader. A section moves to live by registering it here (<see cref="LiveOptionsRegistration.AddLiveOptions{TOptions}"/>)
/// once every reader of it is checked to read per use, and by listing it in <c>SettingKeys.LiveSections</c>.
/// A reload that fails the type's validation keeps the last valid value and logs the failure once; the settings API refuses such
/// an override before it is stored (slice 2), so this only meets a hand-edited settings file.
/// CARD-2493: a value that cannot bind at all (<c>Enabled=yes</c>, <c>PollSeconds=5s</c>: the binder throws an
/// <see cref="InvalidOperationException"/> around a <see cref="FormatException"/>) is treated the same way, because the settings API
/// stores such a value when no other source sets the key. With no good value yet (the first read after a start) the type's defaults
/// apply. A hosted loop that reads <see cref="Value"/> every tick therefore never throws from that read.
/// </summary>
internal sealed class LiveOptions<TOptions>(IOptionsMonitor<TOptions> monitor, ILogger<LiveOptions<TOptions>> logger) : IOptions<TOptions>
    where TOptions : class
{
    private TOptions? lastGood;
    private string? lastFailure;

    public TOptions Value
    {
        get
        {
            try
            {
                var value = monitor.CurrentValue;
                Volatile.Write(ref lastGood, value);
                Volatile.Write(ref lastFailure, null);
                return value;
            }
            catch (OptionsValidationException ex) when (Volatile.Read(ref lastGood) is { } kept)
            {
                if (FirstReport(ex))
                    logger.LogError(ex, "The reloaded {Options} settings fail their validation; the last valid value stays in use until they are fixed",
                        typeof(TOptions).Name);
                return kept;
            }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException)
            {
                var kept = Volatile.Read(ref lastGood);
                if (FirstReport(ex))
                {
                    if (kept is null)
                        logger.LogError(ex, "The {Options} settings cannot be bound; their defaults stay in use until they are fixed",
                            typeof(TOptions).Name);
                    else
                        logger.LogError(ex, "The reloaded {Options} settings cannot be bound; the last valid value stays in use until they are fixed",
                            typeof(TOptions).Name);
                }
                if (kept is not null)
                    return kept;

                var defaults = Activator.CreateInstance<TOptions>();
                Interlocked.CompareExchange(ref lastGood, defaults, null);
                return Volatile.Read(ref lastGood)!;
            }
        }
    }

    private bool FirstReport(Exception ex) =>
        !string.Equals(Interlocked.Exchange(ref lastFailure, ex.Message), ex.Message, StringComparison.Ordinal);
}

internal static class LiveOptionsRegistration
{
    /// <summary>
    /// GitHub #264 slice 4: <c>IOptions&lt;TOptions&gt;</c> follows the options monitor (<see cref="LiveOptions{TOptions}"/>). A closed
    /// registration wins over the framework's open generic one, whatever the order.
    /// </summary>
    public static IServiceCollection AddLiveOptions<TOptions>(this IServiceCollection services) where TOptions : class
    {
        services.AddSingleton<LiveOptions<TOptions>>();
        services.AddSingleton<IOptions<TOptions>>(sp => sp.GetRequiredService<LiveOptions<TOptions>>());
        return services;
    }
}
