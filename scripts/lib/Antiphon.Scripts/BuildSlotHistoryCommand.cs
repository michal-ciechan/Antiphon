#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Antiphon.Nightly;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Scripts;

internal static class BuildSlotHistoryCommand
{
    internal const string Name = "build-slot-history";
    internal const string Usage = Name + " [--from <UTC instant> --to <UTC instant>] [--csv]";

    private static readonly string[] Columns =
    [
        "minute_utc", "at_utc", "event", "request_id", "lease_id", "label", "wait_s", "held_s",
        "load1", "cpu_pct", "mem_available_mib", "disk_busy_pct", "disk_device",
    ];

    internal static int Run(string[] args) => RunAsync(args).GetAwaiter().GetResult();

    private static async Task<int> RunAsync(string[] args)
    {
        var flags = NightlyArgs.Parse(args[1..], ["--from", "--to"], ["--csv"]);
        var from = flags.Value("--from");
        var to = flags.Value("--to");
        if ((from is null) != (to is null))
            throw new NightlyUsageException("supply both --from and --to");

        var endpoint = Environment.GetEnvironmentVariable("ANTIPHON_BUILD_SLOTS_URL")?.Trim().TrimEnd('/');
        if (!Uri.TryCreate(endpoint + "/history", UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new NightlyUsageException("set ANTIPHON_BUILD_SLOTS_URL to the shared broker's /build-slots URL");

        if (from is not null)
            uri = new UriBuilder(uri) { Query = "from=" + Uri.EscapeDataString(from) + "&to=" + Uri.EscapeDataString(to!) }.Uri;

        BuildSlotHistoryPage? page;
        try
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            {
                Timeout = TimeSpan.FromSeconds(30),
            };
            using var deadline = new System.Threading.CancellationTokenSource(http.Timeout);
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                Console.Error.WriteLine($"{Name}: broker history GET returned HTTP {(int)response.StatusCode}.");
                return 1;
            }
            page = await response.Content.ReadFromJsonAsync<BuildSlotHistoryPage>(deadline.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or IOException)
        {
            Console.Error.WriteLine($"{Name}: could not read broker history.");
            return 1;
        }

        if (page is null || page.StartedAtUtc == default || page.RetainedFromUtc == default
            || page.Events is null || page.Samples is null)
        {
            Console.Error.WriteLine($"{Name}: invalid broker history response.");
            return 1;
        }

        Console.Error.WriteLine($"{Name}: broker started {Utc(page.StartedAtUtc)}, history retained from {Utc(page.RetainedFromUtc)}."
            + (page.EventsTruncated ? " Earlier slot events in this window may have been evicted." : ""));
        var rows = Rows(page);
        if (flags.Switch("--csv"))
        {
            Console.WriteLine(string.Join(',', Columns));
            foreach (var row in rows)
                Console.WriteLine(string.Join(',', row.Select(Csv)));
        }
        else
        {
            WriteTable(rows);
        }
        return 0;
    }

    private static IEnumerable<string[]> Rows(BuildSlotHistoryPage page)
    {
        var samples = page.Samples.GroupBy(sample => Minute(sample.AtUtc))
            .ToDictionary(group => group.Key, group => group.MaxBy(sample => sample.AtUtc));
        var events = page.Events.ToLookup(entry => Minute(entry.AtUtc));
        foreach (var minute in samples.Keys.Union(events.Select(group => group.Key)).Order())
        {
            var sample = samples.GetValueOrDefault(minute);
            if (!events.Contains(minute))
                yield return Row(minute, null, sample);
            foreach (var entry in events[minute].OrderBy(entry => entry.AtUtc))
                yield return Row(minute, entry, sample);
        }
    }

    private static string[] Row(DateTimeOffset minute, BuildSlotHistoryEvent? entry, BuildSlotHostMinute? sample) =>
    [
        Utc(minute), Utc(entry?.AtUtc ?? sample!.AtUtc), entry?.Kind ?? "", entry?.RequestId.ToString() ?? "",
        entry?.LeaseId?.ToString() ?? "", entry?.Label ?? "", Number(entry?.WaitSeconds), Number(entry?.HeldSeconds),
        Number(sample?.Load1), Number(sample?.CpuPercent), sample?.MemoryAvailableMiB?.ToString(CultureInfo.InvariantCulture) ?? "",
        Number(sample?.DiskBusyPercent), sample?.DiskDevice ?? "",
    ];

    private static string Utc(DateTimeOffset value) => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset Minute(DateTimeOffset value) =>
        new(value.UtcTicks - value.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero);

    private static string Number(double? value) => value?.ToString("0.###", CultureInfo.InvariantCulture) ?? "";

    private static string Csv(string field) =>
        field.IndexOfAny([',', '"', '\r', '\n']) < 0 ? field : "\"" + field.Replace("\"", "\"\"") + "\"";

    private static void WriteTable(IEnumerable<string[]> rows)
    {
        // Keep full request/lease IDs and sub-second timestamps in CSV. Fit the common table on a terminal.
        Console.WriteLine($"{"Time (UTC)",-20} {"Event",-9} {"Label",-30} {"Wait s",8} {"Held s",8} {"Load1",7} {"CPU %",7} {"Mem MiB",9} {"Disk %",7} Device");
        foreach (var row in rows)
        {
            var label = string.Concat(row[5].Take(30).Select(ch => char.IsControl(ch) ? ' ' : ch));
            Console.WriteLine($"{row[1][..19],-20} {row[2],-9} {label,-30} {row[6],8} {row[7],8} {row[8],7} {row[9],7} {row[10],9} {row[11],7} {row[12]}");
        }
    }
}
