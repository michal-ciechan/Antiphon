using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Antiphon.Nightly;

public static class TimingCommand
{
    public const string Usage = "timing task <id> [--json] | timing top --phases --since <UTC|Nd> [--project <key>] [--offset N] [--limit N] [--json] | timing import <task-id> --digest <sha256>";

    public static async Task<int> RunAsync(string[] args, HttpClient client, TimeProvider clock, TextWriter output, TextWriter error, CancellationToken ct)
    {
        var json = args.Contains("--json");
        var values = args.Where(a => a != "--json").ToArray();
        var path = PathFor(values, clock.GetUtcNow());
        if (path == null)
        {
            error.WriteLine(Usage);
            return 2;
        }
        try
        {
            using var request = new HttpRequestMessage(values[0] == "import" ? HttpMethod.Post : HttpMethod.Get, path);
            using var reply = await client.SendAsync(request, ct);
            if (!reply.IsSuccessStatusCode)
            {
                error.WriteLine(reply.StatusCode == System.Net.HttpStatusCode.Conflict
                    ? "Ambiguous task ID or conflicting timing digest." : $"Timing unavailable (HTTP {(int)reply.StatusCode}).");
                return 1;
            }
            var body = await reply.Content.ReadAsStringAsync(ct);
            using var document = JsonDocument.Parse(body);
            var view = document.RootElement;
            if (json || values[0] == "import") output.WriteLine(body);
            else if (values[0] == "top")
            {
                output.WriteLine($"Summed phase seconds across {view.GetProperty("count")} task summaries ({view.GetProperty("coverage")})");
                foreach (var item in view.GetProperty("items").EnumerateArray())
                    output.WriteLine($"{item.GetProperty("phase")} {Seconds(item.GetProperty("seconds"))}");
                if (view.GetProperty("next").ValueKind == JsonValueKind.Number)
                    output.WriteLine($"Next page --offset {view.GetProperty("next")}");
            }
            else
            {
                var wall = view.GetProperty("wall");
                output.WriteLine($"Task {view.GetProperty("taskId")} {view.GetProperty("outcome")} elapsed {Seconds(wall.GetProperty("elapsedSeconds"))}");
                output.WriteLine($"Active {Seconds(wall.GetProperty("activeSeconds"))}, admission only {Seconds(wall.GetProperty("admissionOnlySeconds"))}, unattributed {Seconds(wall.GetProperty("unattributedSeconds"))}");
                foreach (var phase in view.GetProperty("phases").EnumerateObject().OrderByDescending(p => p.Value.GetDouble()).Take(10))
                    output.WriteLine($"{phase.Name} {Seconds(phase.Value)} summed");
                var sources = view.GetProperty("provenance").EnumerateArray().Take(3)
                    .Select(p => p.GetProperty("origin").GetString() + "/" + p.GetProperty("digest").GetString()[..8]);
                output.WriteLine($"Coverage {view.GetProperty("coverage")}, checkpoint {view.GetProperty("checkpoint")}, caller delivery {view.GetProperty("delivery")}");
                output.WriteLine("Sources " + string.Join(", ", sources.DefaultIfEmpty("unknown (no retained summary)")));
            }
            return 0;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            error.WriteLine("Timing service unavailable.");
            return 1;
        }
    }

    private static string Seconds(JsonElement value) => value.ValueKind == JsonValueKind.Number
        ? value.GetDouble().ToString("0.###", CultureInfo.InvariantCulture) + "s" : "unknown";

    private static string PathFor(string[] values, DateTimeOffset now)
    {
        if (values is ["task", var key] && (Guid.TryParseExact(key, "D", out _) || key.Length is >= 8 and <= 32 && key.All(Uri.IsHexDigit)))
            return $"api/agent-tasks/{key}/timing";
        if (values is ["import", var task, "--digest", var digest] && Guid.TryParseExact(task, "D", out _)
            && digest.Length == 64 && digest.All(Uri.IsHexDigit))
            return $"api/agent-tasks/{task}/timing/import/{digest}";
        if (values.Length < 4 || values[0] != "top" || values[1] != "--phases" || values.Length % 2 != 0) return null;
        string since = null, project = null;
        int? offset = null, limit = null;
        for (var i = 2; i < values.Length; i += 2)
        {
            var value = values[i + 1];
            switch (values[i])
            {
                case "--since" when since == null: since = value; break;
                case "--project" when project == null && value.Length > 0: project = value; break;
                case "--limit" when limit == null && int.TryParse(value, out var n) && n is >= 1 and <= 100: limit = n; break;
                case "--offset" when offset == null && int.TryParse(value, out var skip) && skip >= 0: offset = skip; break;
                default: return null;
            }
        }
        if (since == null) return null;
        DateTimeOffset start;
        if (since.EndsWith('d') && int.TryParse(since[..^1], out var days) && days is >= 1 and <= 90)
            start = now.AddDays(-days);
        else if (!(since.EndsWith('Z') || since.EndsWith("+00:00", StringComparison.Ordinal))
            || !DateTimeOffset.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.None, out start)) return null;
        var url = $"api/timing/phases?since={start.UtcDateTime:O}&limit={limit ?? 10}&offset={offset ?? 0}";
        return project == null ? url : url + "&project=" + Uri.EscapeDataString(project);
    }
}
