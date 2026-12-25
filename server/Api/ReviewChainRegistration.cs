using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api;

public static class ReviewChainRegistration
{
    public static void AddReviewChainOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ReviewDecisionSettings>()
            .Bind(configuration.GetSection(ReviewDecisionSettings.SectionName))
            .PostConfigure(s =>
            {
                s.ApplyDefaults();
                // A provider names its key by configuration key only; the value never reaches a log.
                foreach (var provider in s.Providers.Values)
                {
                    if (string.IsNullOrEmpty(provider.ApiKey) && !string.IsNullOrWhiteSpace(provider.ApiKeyConfigKey))
                        provider.ApiKey = configuration[provider.ApiKeyConfigKey];
                }
            })
            // GitHub #156: per-question categorise sampling (Samples 1-9, Aggregate max or majority, VarianceThreshold >= 0), and the
            // follow-up's CutoffMargin (0-0.5) and routes (next-entry, human or chain:<name>).
            .Validate(s => s.Categorise.SamplingProblems().Count == 0,
                "Review:Decisions:Categorise:Questions sampling settings are not valid: Samples must be 1 to 9, Aggregate max or majority, "
                + "VarianceThreshold 0 or more, SampleProviders must name providers, CutoffMargin 0 to 0.5, and VarianceRoute and "
                + "UncertainRoute next-entry, human or chain:<name>.")
            .Validate(s => s.Categorise.RouteChainProblems(s.Chains.Keys).Count == 0,
                "Review:Decisions:Categorise:Questions names a chain:<name> route whose chain is not under Review:Decisions:Chains.")
            .ValidateOnStart();

        services.AddOptions<ReviewCompletionSettings>()
            .Bind(configuration.GetSection(ReviewCompletionSettings.SectionName))
            .PostConfigure(s =>
            {
                s.ApplyDefaultProviders();
                // A provider names its key by configuration key only; the value never reaches a log.
                foreach (var provider in s.Providers.Values)
                {
                    if (string.IsNullOrEmpty(provider.ApiKey) && !string.IsNullOrWhiteSpace(provider.ApiKeyConfigKey))
                        provider.ApiKey = configuration[provider.ApiKeyConfigKey];
                }

                s.ApplyDefaultChain();
            });

        // GitHub #157: credential profiles name their key by file, configuration key or a stored key's name only; the value
        // never reaches a log. GitHub #158: it is not resolved here but when each call or CLI launch starts
        // (ReviewCredentialKeys), and the profiles themselves are read through IOptionsMonitor, so neither needs a restart.
        services.AddOptions<ReviewCredentialSettings>()
            .Bind(configuration.GetSection(ReviewCredentialSettings.SectionName))
            .Validate(s => s.Problems().Count == 0,
                "Review:Credentials is not valid: KeyCacheSeconds 0 or more, SpendCapUsd 0 or more, SpendCapDays 1 or more, one of ApiKeyFile, "
                + "ApiKeyConfigKey and SecretRef per entry, Triggers keyed by polling, kafka, comment or schedule naming configured profiles "
                + "(or a stored credential, cred:<id>), and Store:KeyWrapper data-protection or file (with MasterKeyFile).")
            .ValidateOnStart();

        // GitHub #120: a claude-cli provider's CliProfile must be a built-in profile that can run read-only.
        services.AddSingleton<IValidateOptions<ReviewDecisionSettings>, ReviewDecisionCliProfileValidator>();
        services.AddSingleton<IValidateOptions<ReviewCompletionSettings>, ReviewCompletionCliProfileValidator>();
        services.AddOptions<ReviewDecisionSettings>().ValidateOnStart();
        services.AddOptions<ReviewCompletionSettings>().ValidateOnStart();
        services.AddHostedService<ReviewChainStartup>();
    }

    public static void WriteEffectiveReviewChains(IServiceProvider services, TextWriter output)
    {
        var decisions = services.GetRequiredService<IOptions<ReviewDecisionSettings>>().Value;
        var completions = services.GetRequiredService<IOptions<ReviewCompletionSettings>>().Value;
        foreach (var entry in Entries(decisions, completions))
            output.WriteLine($"{entry.Section} chain '{entry.Chain}' entry {entry.Index} provider '{entry.Entry.Provider}' "
                + $"transport '{entry.Entry.Transport}' dialect '{entry.Dialect ?? "(missing)"}'");
    }

    private static IEnumerable<ChainEntry> Entries(ReviewDecisionSettings decisions, ReviewCompletionSettings completions) =>
        EntriesIn(ReviewDecisionSettings.SectionName, decisions.Chains, id => decisions.Providers.GetValueOrDefault(id)?.Dialect)
            .Concat(EntriesIn(ReviewCompletionSettings.SectionName, completions.Chains, id => completions.Providers.GetValueOrDefault(id)?.Dialect));

    private static IEnumerable<ChainEntry> EntriesIn(string section, Dictionary<string, List<ReviewDecisionChainEntry>> chains,
        Func<string, string?> dialect) =>
        chains.SelectMany(chain => chain.Value.Select((entry, index) => new ChainEntry(section, chain.Key, index, entry, dialect(entry.Provider))));

    private sealed record ChainEntry(string Section, string Chain, int Index, ReviewDecisionChainEntry Entry, string? Dialect);

    private sealed class ReviewChainStartup(
        IOptions<ReviewDecisionSettings> decisions,
        IOptions<ReviewCompletionSettings> completions,
        ILogger<ReviewChainStartup> logger) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            foreach (var entry in Entries(decisions.Value, completions.Value).Where(e => !e.Entry.HasValidOneShotDialect(e.Dialect)))
                logger.LogWarning("{Section} chain '{Chain}' entry {Entry} provider '{Provider}' uses Transport=OneShot with dialect '{Dialect}'. "
                    + "Provider dialect still selects the adapter. Set Transport to match the provider.",
                    entry.Section, entry.Chain, entry.Index, entry.Entry.Provider, entry.Dialect ?? "(missing)");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
