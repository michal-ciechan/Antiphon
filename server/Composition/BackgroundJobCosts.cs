using Antiphon.Server.Application.Core;
using Hangfire;
using Hangfire.Common;
using Hangfire.Server;

namespace Antiphon.Server.Composition;

/// <summary>Per worker, preserving Hangfire's filters and leaving the global collection unchanged.</summary>
internal sealed class BackgroundJobCosts(IJobFilterProvider filters, BackgroundCosts costs) : IJobFilterProvider, IServerFilter
{
    public static void Configure(IServiceProvider services, BackgroundJobServerOptions options)
    {
        if (services.GetService<BackgroundCosts>() is { } costs)
            options.FilterProvider = new BackgroundJobCosts(options.FilterProvider ??
                services.GetService<IJobFilterProvider>() ?? JobFilterProviders.Providers, costs);
    }

    public IEnumerable<JobFilter> GetFilters(Job job) =>
        filters.GetFilters(job).Append(new JobFilter(this, JobFilterScope.Global, null));

    public void OnPerforming(PerformingContext context)
    {
        var job = context.BackgroundJob.Job;
        context.Items[nameof(BackgroundJobCosts)] = costs.Start(job.Type.Name + "." + job.Method.Name);
    }

    public void OnPerformed(PerformedContext context)
    {
        if (context.Items.TryGetValue(nameof(BackgroundJobCosts), out var pass))
            (pass as IDisposable)?.Dispose();
    }
}
