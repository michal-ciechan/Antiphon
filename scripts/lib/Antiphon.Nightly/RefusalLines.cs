// CARD-2740. One display limit for the qualification summary, status, watch and credit refusal.
// Plain C#: no PowerShell types. ASCII only.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Antiphon.Nightly
{
    internal static class RefusalLines
    {
        internal const string UnknownLater = "later reasons are unknown";
        internal const string Prefix = "REFUSAL ";
        private const int MaxReasons = 20;
        private const int MaxLength = 300;

        private static IEnumerable<string> Recorded(JsonArray array)
        {
            if (array == null) yield break;
            foreach (var item in array)
                if (item is JsonValue value && value.TryGetValue<string>(out var text)) yield return text;
        }

        // Count distinct originals, even when two long names have the same visible prefix.
        private static IEnumerable<string> Limit(IEnumerable<string> reasons, string prefix)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var reason in reasons)
            {
                if (string.IsNullOrWhiteSpace(reason) || !seen.Add(reason) || seen.Count > MaxReasons) continue;
                var length = Math.Min(reason.Length, MaxLength);
                if (char.IsHighSurrogate(reason[length - 1])) length--;
                var chars = reason.ToCharArray(0, length);
                for (var i = 0; i < chars.Length; i++)
                    if (char.IsControl(chars[i]) || chars[i] is '\u2028' or '\u2029') chars[i] = ' ';
                yield return prefix + new string(chars);
            }
            if (seen.Count > MaxReasons)
                yield return "+" + (seen.Count - MaxReasons).ToString(CultureInfo.InvariantCulture) + " more, full list in summary.json";
        }

        internal static IEnumerable<string> Lines(JsonNode node)
        {
            if (node is JsonObject record)
            {
                var reasons = record["reasons"];
                if (reasons == null) return Array.Empty<string>();
                if (reasons is JsonArray array) return Limit(Recorded(array), Prefix);
            }
            return new[] { Prefix + UnknownLater };
        }

        internal static void WriteText(TextWriter output, string text)
        {
            if (output == null) throw new ArgumentNullException(nameof(output));
            JsonNode node;
            try { node = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text); }
            catch (JsonException) { node = null; }
            foreach (var line in Lines(node)) output.WriteLine(line);
        }

        internal static string WithUnknown(IEnumerable<string> early, JsonObject facts = null)
        {
            var reasons = early.Concat(Recorded(facts?["reasons"] as JsonArray)).Where(reason => reason != UnknownLater);
            return string.Join("; ", Limit(reasons, "").Append(UnknownLater));
        }
    }
}
