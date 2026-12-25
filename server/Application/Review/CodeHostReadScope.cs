using System.Collections.Concurrent;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #324: the code-host reads of one refresh, event or poll of a pull request. A GET repeated within the window
/// (<c>Review:CodeHostCalls:ReadScopeSeconds</c>) is answered from the first answer, so the same pull request read twice (under its
/// <c>/repositories/{id}</c> and <c>/repos/{owner}/{name}</c> forms too) costs one call. A write forgets every answer, so a read
/// after it goes to the host. It also counts the calls made, for the refresh budget (<c>Review:CodeHostCalls:RefreshBudget</c>).
/// Shared by every nested <see cref="CodeHostCallContext"/> of the scope that began it.
/// </summary>
internal sealed class CodeHostReadScope
{
    private readonly ConcurrentDictionary<string, (string Body, DateTimeOffset At)> _answers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _routes = new(StringComparer.Ordinal);
    private int _calls;
    private int _served;
    private int _overBudget;
    private int _budget;

    /// <summary>
    /// The key under which a fresh <c>pull_request</c> event's payload answers its own pull request's read
    /// (<see cref="ReviewPrStates.FreshPayload"/>), by repository identity key and number.
    /// </summary>
    public static string PayloadKey(string repositoryKey, int number) => FormattableString.Invariant($"payload|{repositoryKey}#{number}");

    /// <summary>Calls this scope made to the host.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>Reads answered from an earlier answer of this scope, with no call.</summary>
    public int Served => Volatile.Read(ref _served);

    /// <summary>The calls made, by endpoint (the literal route the meter uses).</summary>
    public IReadOnlyDictionary<string, int> Routes => _routes;

    /// <summary>The answer to an earlier read of <paramref name="key"/> no older than <paramref name="window"/>.</summary>
    public bool TryGet(string key, DateTimeOffset now, TimeSpan window, out string body)
    {
        if (window > TimeSpan.Zero && _answers.TryGetValue(key, out var answer) && now - answer.At <= window)
        {
            Interlocked.Increment(ref _served);
            body = answer.Body;
            return true;
        }

        body = "";
        return false;
    }

    public void Remember(string key, string body, DateTimeOffset at) => _answers[key] = (body, at);

    /// <summary>Forgets every answer: something was written, so a later read must see the host's state.</summary>
    public void Forget() => _answers.Clear();

    /// <summary>Counts one call; true exactly once, for the call that reaches <paramref name="budget"/> (0: no budget).</summary>
    public bool Count(string route, int budget)
    {
        Volatile.Write(ref _budget, budget);
        _routes.AddOrUpdate(route, 1, (_, n) => n + 1);
        var calls = Interlocked.Increment(ref _calls);
        return budget > 0 && calls >= budget && Interlocked.Exchange(ref _overBudget, 1) == 0;
    }

    /// <summary>The scope has made as many calls as its budget (<c>Review:CodeHostCalls:RefreshBudget</c>, 0: none) or more.</summary>
    public bool OverBudget => Volatile.Read(ref _budget) is var budget && budget > 0 && Calls >= budget;

    /// <summary>The busiest endpoints, for the over-budget log line.</summary>
    public string Breakdown(int top = 6) =>
        string.Join(", ", _routes.OrderByDescending(r => r.Value).ThenBy(r => r.Key, StringComparer.Ordinal).Take(top)
            .Select(r => $"{r.Key} x{r.Value}"));
}
