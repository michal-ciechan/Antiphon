using System.Reflection;
using System.Runtime.ExceptionServices;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Tests.Review;

/// <summary>
/// Scopes for a test's own <see cref="ReviewWorkflowExecutor"/> that claim only the given runs. A test executor on a clock ahead of the
/// host's sees every running run in a shared host as stale: without this it claims and walks other tests' runs too (C2110 counted one,
/// and the other test's run got a second walker).
/// </summary>
internal sealed class OnlyRunsExecutorScopes(IServiceScopeFactory inner, params Guid[] runs) : IServiceScopeFactory
{
    private readonly HashSet<Guid> _runs = [.. runs];

    public IServiceScope CreateScope() => new Scope(inner.CreateScope(), _runs);

    private sealed class Scope(IServiceScope inner, HashSet<Guid> runs) : IServiceScope, IServiceProvider, IAsyncDisposable
    {
        private IReviewWorkflowExecutorStore? _store;

        public IServiceProvider ServiceProvider => this;

        public object? GetService(Type serviceType) =>
            serviceType == typeof(IReviewWorkflowExecutorStore)
                ? _store ??= OnlyRunsStore.Wrap(inner.ServiceProvider.GetRequiredService<IReviewWorkflowExecutorStore>(), runs)
                : inner.ServiceProvider.GetService(serviceType);

        public void Dispose() => inner.Dispose();

        public ValueTask DisposeAsync()
        {
            if (inner is IAsyncDisposable async)
                return async.DisposeAsync();
            inner.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>The executor store with <see cref="IReviewWorkflowExecutorStore.ClaimableRunIdsAsync"/> narrowed to the given runs.</summary>
public class OnlyRunsStore : DispatchProxy
{
    private IReviewWorkflowExecutorStore _target = null!;
    private IReadOnlySet<Guid> _runs = null!;

    internal static IReviewWorkflowExecutorStore Wrap(IReviewWorkflowExecutorStore target, IReadOnlySet<Guid> runs)
    {
        var proxy = Create<IReviewWorkflowExecutorStore, OnlyRunsStore>();
        var self = (OnlyRunsStore)(object)proxy;
        (self._target, self._runs) = (target, runs);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        object? result;
        try
        {
            result = targetMethod.Invoke(_target, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }

        return targetMethod.Name == nameof(IReviewWorkflowExecutorStore.ClaimableRunIdsAsync) ? Narrow((Task<List<Guid>>)result!) : result;
    }

    private async Task<List<Guid>> Narrow(Task<List<Guid>> ids) => [.. (await ids).Where(_runs.Contains)];
}
