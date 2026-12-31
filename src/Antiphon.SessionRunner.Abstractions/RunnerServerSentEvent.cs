using System.Text;
using System.Text.Json;

namespace Antiphon.SessionRunner;

/// <summary>The hub owns the JSON. Local SSE and Herdr can still read it as text.</summary>
public sealed class RunnerServerSentEvent
{
    private RunnerServerSentEvent(string name, byte[] json)
    {
        EventName = name;
        Utf8Json = json;
    }

    public string EventName { get; }
    public string Json => Encoding.UTF8.GetString(Utf8Json.Span);
    internal ReadOnlyMemory<byte> Utf8Json { get; }
    internal int MeasuredBytes => Utf8Json.Length + EventName.Length;

    internal static RunnerServerSentEvent Create<T>(string name, T payload) =>
        new(name, JsonSerializer.SerializeToUtf8Bytes(payload));
}
