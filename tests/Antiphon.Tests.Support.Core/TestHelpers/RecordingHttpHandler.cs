using System.Net;
using System.Text;

namespace Antiphon.Tests.TestHelpers;

internal sealed record ScriptedResponse(int Status, string? BodyJson = null, int DelayMs = 0, bool Cancel = false);

/// <summary>Answers from a script, in order, and keeps every request.</summary>
internal sealed class RecordingHttpHandler(IEnumerable<ScriptedResponse> responses) : HttpMessageHandler
{
    private readonly Queue<ScriptedResponse> _responses = new(responses);
    public List<(HttpMethod Method, Uri Uri, string? BodyJson, string? Authorization, int AuthorizationCount)> Requests { get; } = [];

    public void Enqueue(ScriptedResponse response) => _responses.Enqueue(response);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var auth = request.Headers.TryGetValues("Authorization", out var values) ? values.ToList() : [];
        Requests.Add((request.Method, request.RequestUri!, body, auth.FirstOrDefault(), auth.Count));
        var next = _responses.Count > 0 ? _responses.Dequeue() : new ScriptedResponse(200, "{}");
        // A positive DelayMs used to sleep. That raced HttpClient.Timeout: when the delay
        // finished first, the success body was accepted. Cancel is the same scripted timeout.
        if (next.Cancel || next.DelayMs > 0)
            throw new TaskCanceledException("scripted request timeout");
        return new HttpResponseMessage((HttpStatusCode)next.Status)
        {
            Content = new StringContent(next.BodyJson ?? "", Encoding.UTF8, "application/json"),
        };
    }
}
