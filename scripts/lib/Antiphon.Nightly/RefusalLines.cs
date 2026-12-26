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
        private const string Ellipsis = "...";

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
                yield return prefix + Visible(reason);
            }
            if (seen.Count > MaxReasons)
                yield return prefix + "+" + (seen.Count - MaxReasons).ToString(CultureInfo.InvariantCulture) + " more, full list in summary.json";
        }

        // A cut reason stays inside the length cap and ends with an ellipsis so a reader can see it was cut.
        private static string Visible(string reason)
        {
            var cut = reason.Length > MaxLength;
            var length = cut ? MaxLength - Ellipsis.Length : reason.Length;
            if (length > 0 && char.IsHighSurrogate(reason[length - 1])) length--;
            var chars = reason.ToCharArray(0, length);
            for (var i = 0; i < chars.Length; i++)
                if (char.IsControl(chars[i]) || chars[i] is '\u2028' or '\u2029') chars[i] = ' ';
            var text = new string(chars);
            return cut ? text + Ellipsis : text;
        }

        // Null is no run. A node that is present but not a reasons object is unreadable.
        internal static IEnumerable<string> Lines(JsonNode node)
        {
            if (node == null) return Array.Empty<string>();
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
            JsonNode node = null;
            var unreadable = false;
            try
            {
                if (string.IsNullOrWhiteSpace(text)) unreadable = true;
                else node = JsonNode.Parse(text);
            }
            catch (JsonException) { unreadable = true; }
            if (unreadable || node == null)
            {
                output.WriteLine(Prefix + UnknownLater);
                return;
            }
            foreach (var line in Lines(node)) output.WriteLine(line);
        }

        internal static string WithUnknown(IEnumerable<string> early, JsonObject facts = null)
        {
            var reasons = early.Concat(Recorded(facts?["reasons"] as JsonArray)).Where(reason => reason != UnknownLater);
            return string.Join("; ", Limit(reasons, "").Append(UnknownLater));
        }
    }
}
