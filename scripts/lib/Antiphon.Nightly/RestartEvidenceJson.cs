using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace Antiphon.Nightly
{
    // Reads only the restart fields, but validates all bytes and continues past bulk members. Complete identity
    // claims survive a torn or invalid tail. Incomplete strings never become claims.
    internal sealed class RestartEvidenceJson
    {
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private static readonly HashSet<string> HeaderFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "runId", "sha", "candidateId", "timingRoot", "startedAt", "completedAt", "lastPhase", "lastPhaseUtc", "why", "suite", "chunk",
        };
        private static readonly HashSet<string> RowFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "id", "chunk", "result", "trx", "log", "runId", "completedAt",
        };

        private readonly Dictionary<string, string> _header = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _prefix = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<(string Field, string Value)> _claims = new List<(string Field, string Value)>();
        private readonly List<SummaryRow> _rows = new List<SummaryRow>();

        public RestartEvidenceStatus Status { get; private set; }
        public IReadOnlyList<(string Field, string Value)> Claims => _claims;
        public IReadOnlyList<SummaryRow> Rows => _rows;
        public string Value(string field) => Get(_header, field);
        public string PrefixValue(string field) => Get(_prefix, field);
        private static string Get(Dictionary<string, string> fields, string name) => fields.TryGetValue(name, out var value) ? value : "";

        internal readonly record struct SummaryRow(string Suite, string Chunk, string Result, string Trx, string Log, string CompletedAt);

        public static RestartEvidenceJson Unreadable() => new RestartEvidenceJson { Status = RestartEvidenceStatus.Unreadable };

        public static RestartEvidenceJson Read(ReadOnlySpan<byte> bytes, bool summary)
        {
            var evidence = new RestartEvidenceJson();
            if (bytes.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) bytes = bytes.Slice(3);
            var reader = new Utf8JsonReader(bytes, isFinalBlock: false, new JsonReaderState(new JsonReaderOptions { MaxDepth = 1024 }));
            var objects = new HashSet<string>[8];
            var prefix = true;
            var suiteArray = false;
            var complete = false;
            var ambiguous = false;
            var invalid = false;
            var root = false;
            Dictionary<string, string> row = null;

            try
            {
                while (reader.Read())
                {
                    var depth = reader.CurrentDepth;
                    if (!root)
                    {
                        if (reader.TokenType != JsonTokenType.StartObject) return Unreadable();
                        root = true;
                    }
                    if (suiteArray && depth == 2 && reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.EndObject))
                        ambiguous = true;
                    switch (reader.TokenType)
                    {
                        case JsonTokenType.StartObject:
                            if (depth >= objects.Length) Array.Resize(ref objects, Math.Min(1025, depth * 2));
                            (objects[depth] ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Clear();
                            if (suiteArray && depth == 2) row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            break;
                        case JsonTokenType.EndObject:
                            if (depth == 0) complete = true;
                            if (suiteArray && depth == 2 && row != null)
                            {
                                evidence._rows.Add(new SummaryRow(Get(row, "id"), Get(row, "chunk"), Get(row, "result"),
                                    Get(row, "trx"), Get(row, "log"), Get(row, "completedAt")));
                                row = null;
                            }
                            break;
                        case JsonTokenType.EndArray when depth == 1:
                            suiteArray = false;
                            break;
                        case JsonTokenType.PropertyName:
                            var name = reader.GetString();
                            if (name.Length == 0 || !objects[depth - 1].Add(name)) ambiguous = true;
                            if (summary && depth == 1 && IsBulk(name)) prefix = false;
                            if (depth == 1 && summary && Same(name, "suites"))
                            {
                                var next = reader;
                                if (next.Read())
                                {
                                    suiteArray = next.TokenType == JsonTokenType.StartArray;
                                    if (suiteArray) reader = next;
                                    else ambiguous = true;
                                }
                            }
                            else if (depth == 1 && HeaderFields.Contains(name))
                            {
                                var value = ReadString(ref reader, ref ambiguous);
                                if (value == null) break;
                                if (IsTimestamp(name) && !string.IsNullOrWhiteSpace(value) && RestartObservation.Time(value) == null)
                                    ambiguous = true;
                                evidence._header.TryAdd(name, value);
                                if (prefix) evidence._prefix.TryAdd(name, value);
                                if (IsIdentity(name) && value.Length > 0) evidence._claims.Add((name, value));
                            }
                            else if (depth == 3 && row != null && RowFields.Contains(name))
                            {
                                var value = ReadString(ref reader, ref ambiguous);
                                if (value == null) break;
                                if (IsTimestamp(name) && !string.IsNullOrWhiteSpace(value) && RestartObservation.Time(value) == null)
                                    ambiguous = true;
                                row.TryAdd(name, value);
                                if (Same(name, "runId") && value.Length > 0) evidence._claims.Add((name, value));
                            }
                            break;
                    }
                }
            }
            catch (Exception e) when (e is JsonException || e is InvalidOperationException) { invalid = true; }

            try { StrictUtf8.GetCharCount(bytes); }
            catch (DecoderFallbackException) { ambiguous = true; }
            if (complete)
                foreach (var b in bytes.Slice((int)reader.BytesConsumed))
                    if (b is not ((byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t')) invalid = true;
            evidence.Status = ambiguous ? RestartEvidenceStatus.Ambiguous
                : invalid || !root ? RestartEvidenceStatus.Unreadable
                : complete ? RestartEvidenceStatus.Complete : RestartEvidenceStatus.Torn;
            return evidence;
        }

        private static string ReadString(ref Utf8JsonReader reader, ref bool ambiguous)
        {
            var next = reader;
            if (!next.Read()) return null;
            if (next.TokenType == JsonTokenType.String)
            {
                reader = next;
                return reader.GetString();
            }
            if (next.TokenType != JsonTokenType.Null) ambiguous = true;
            return null;
        }

        private static bool IsBulk(string name) => Same(name, "suites") || Same(name, "timingChunks") || Same(name, "suiteTimeline");
        private static bool IsIdentity(string name) => Same(name, "runId") || Same(name, "sha") || Same(name, "candidateId");
        private static bool IsTimestamp(string name) => Same(name, "startedAt") || Same(name, "completedAt") || Same(name, "lastPhaseUtc");
        private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
