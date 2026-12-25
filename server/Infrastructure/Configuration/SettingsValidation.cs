using System.Reflection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Configuration;

/// <summary>
/// GitHub #264 slice 2: checks a server override against the settings' own options validation before it is stored. Every options type
/// with a registered <see cref="IValidateOptions{TOptions}"/> (validators, <c>Validate(...)</c>, data annotations) is built through its
/// own <see cref="IOptionsFactory{TOptions}"/> twice, without and with the candidate (<see cref="DatabaseSettingsProvider.Trial"/>, seen
/// only by this call), and the write is refused for the failures the candidate adds; a setting that was already failing does not block
/// an unrelated key. The factories build fresh instances, so no options cache or monitor sees the candidate. A type whose factory
/// fails for another reason (it needs a scoped service, say) is skipped.
/// </summary>
public sealed class SettingsValidation(IServiceProvider services, DatabaseSettingsSource source, Func<IReadOnlyList<Type>> optionTypes,
    ILogger<SettingsValidation> logger)
{
    private readonly Lazy<IReadOnlyList<Type>> types = new(optionTypes);

    /// <summary>The options types checked: each with at least one validator registered.</summary>
    public IReadOnlyList<Type> OptionTypes => types.Value;

    /// <summary>The validation failures setting <paramref name="key"/> to <paramref name="value"/> (null: clearing it) would add.</summary>
    public IReadOnlyList<string> Problems(string key, string? value) => Problems([new KeyValuePair<string, string?>(key, value)]);

    /// <summary>
    /// CARD-2543: the validation failures a batch would add with every one of its keys applied at once (a list row whose fields are
    /// only valid together).
    /// </summary>
    public IReadOnlyList<string> Problems(IReadOnlyList<KeyValuePair<string, string?>> values)
    {
        var before = Failures();
        HashSet<string> after;
        using (source.Provider.Trial(values))
            after = Failures();
        after.ExceptWith(before);
        return after.Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>The options types a service collection validates, read when first asked (after every registration).</summary>
    public static IReadOnlyList<Type> ValidatedTypes(IServiceCollection collection) =>
        collection.Select(d => d.ServiceType)
            .Where(t => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IValidateOptions<>))
            .Select(t => t.GetGenericArguments()[0])
            .Where(t => !t.ContainsGenericParameters)
            .Distinct()
            .ToList();

    private HashSet<string> Failures()
    {
        var failures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in OptionTypes)
        {
            var factoryType = typeof(IOptionsFactory<>).MakeGenericType(type);
            try
            {
                var factory = services.GetService(factoryType);
                factoryType.GetMethod(nameof(IOptionsFactory<object>.Create))!.Invoke(factory, [Options.DefaultName]);
            }
            catch (TargetInvocationException e) when (e.InnerException is OptionsValidationException validation)
            {
                foreach (var failure in validation.Failures)
                    failures.Add($"{type.Name}: {failure}");
            }
            catch (Exception e) when (e is TargetInvocationException or InvalidOperationException)
            {
                logger.LogDebug(e.InnerException ?? e, "Options type {Type} could not be built to check a setting override; skipped", type.Name);
            }
        }

        return failures;
    }
}
