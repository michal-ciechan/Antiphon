// CARD-2740. One list of refusal reasons for the qualification summary, status and watch.
// Plain C#: no PowerShell types. ASCII only.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Antiphon.Nightly
{
    internal static class RefusalLines
    {
        internal const string UnknownLater = "later reasons are unknown";
        internal const string Prefix = "REFUSAL ";

        /// <summary>The recorded reasons, in order, blanks and repeats dropped. An absent or non-array field is none.</summary>
        internal static string[] From(JsonNode node)
        {
            var reasons = new List<string>();
            if (!(node is JsonObject obj) || !(obj["reasons"] is JsonArray array)) return new string[0];
            foreach (var item in array)
            {
                if (!(item is JsonValue value) || !value.TryGetValue<string>(out var text)) continue;
                if (string.IsNullOrWhiteSpace(text) || reasons.Contains(text)) continue;
                reasons.Add(text);
            }
            return reasons.ToArray();
        }

        /// <summary>
        /// Print one REFUSAL line per recorded reason. A document that is not an object, or whose reasons field is
        /// present and not an array, cannot be read: one line that later reasons are unknown, and no invented row.
        /// </summary>
        internal static void WriteText(TextWriter output, string text)
        {
            if (output == null) throw new ArgumentNullException(nameof(output));
            JsonNode node;
            try { node = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text); }
            catch (JsonException) { output.WriteLine(Prefix + UnknownLater); return; }
            if (!(node is JsonObject obj)) { output.WriteLine(Prefix + UnknownLater); return; }
            if (obj["reasons"] != null && !(obj["reasons"] is JsonArray)) { output.WriteLine(Prefix + UnknownLater); return; }
            foreach (var reason in From(obj)) output.WriteLine(Prefix + reason);
        }

        internal static string WithUnknown(string reason)
        {
            if (string.IsNullOrEmpty(reason)) return UnknownLater;
            if (reason.IndexOf(UnknownLater, StringComparison.Ordinal) >= 0) return reason;
            return reason + "; " + UnknownLater;
        }
    }
}
