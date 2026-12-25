using System.Collections.Concurrent;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Antiphon.Tests.Review;

internal sealed class WarmupLog : ILogger<CliReviewAgentRunner>, ILogger<ApiReviewAgentRunner>
{
    private readonly ConcurrentQueue<Entry> _entries = new();
    public Entry[] Entries => _entries.ToArray();
    public Entry[] Leads => Entries.Where(e => e.Fields.GetValueOrDefault("WarmupRole") is "lead").ToArray();

    // Preserve the pack spans while making UTF-8 byte counts differ from character counts.
    public const string Marker = "Léase 漢字!";
    public static ReviewAgentRequest Mark(ReviewAgentRequest request) =>
        request with { Pack = request.Pack.Replace("Lease fix", Marker) };

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel) || state is not IEnumerable<KeyValuePair<string, object?>> values)
            return;
        var text = formatter(state, exception);
        var fields = values.ToDictionary(kv => kv.Key, kv => kv.Value);
        if (fields.ContainsKey("WarmupRole") || text.Contains("prefix warm-up") || text.Contains("PrefixWarmupMaxWaitSeconds"))
            _entries.Enqueue(new Entry(text, fields));
    }

    public sealed record Entry(string Text, IReadOnlyDictionary<string, object?> Fields)
    {
        public void CheckPrefix(Guid runId, string group, string role, string key, int chars)
        {
            Fields["RunId"].ShouldBe(runId);
            Fields["Iteration"].ShouldBe(2);
            Fields["Group"].ShouldBe(group);
            Fields["WarmupRole"].ShouldBe(role);
            Fields["WarmupKey"].ShouldBe(key);
            Fields["PrefixChars"].ShouldBe(chars);
            Fields["EstimatedPrefixTokens"].ShouldBe((chars + 3L) / 4);
        }

        public void CheckWait(string outcome, double seconds, double limit)
        {
            Fields["WarmupRole"].ShouldBe("follower");
            Fields["WarmupOutcome"].ShouldBe(outcome);
            Fields["WaitSeconds"].ShouldBe(seconds);
            Fields["LimitSeconds"].ShouldBe(limit);
            if (outcome != "first output")
                Fields.ContainsKey("LeadFirstOutputSeconds").ShouldBeFalse();
        }

        public void CheckMetadataOnly(params string[] sensitive)
        {
            var log = Text + string.Join(" ", Fields);
            log.Contains(Marker).ShouldBeFalse("pack marker");
            log.Contains("## Checks").ShouldBeFalse();
            log.Contains("You are reviewer group").ShouldBeFalse();
            foreach (var value in sensitive)
                log.Contains(value, StringComparison.OrdinalIgnoreCase).ShouldBeFalse("request data in warm-up metadata");
        }
    }
}
