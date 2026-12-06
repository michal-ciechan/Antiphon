namespace Antiphon.Server.Application.Review.Abf;

internal enum AbfItemKind
{
    Field,
    MultiLineField,
    Row,
}

/// <summary>One lexed line (or multi-line field) of a record, before the schema is applied.</summary>
internal sealed record AbfRawItem(AbfItemKind Kind, int Line, string Key, string Text, bool HeadingSuffix = false, bool Escaped = false);

internal sealed class AbfRawRecord(string writtenType, string? id, int line)
{
    public string WrittenType { get; } = writtenType;
    public string? Id { get; } = id;
    public int Line { get; } = line;
    public List<AbfRawItem> Items { get; } = [];
}

internal readonly record struct AbfDeclaration(int Line, AbfLines.Header? Header);

/// <summary>A document found in the text, with its structural records and diagnostics.</summary>
internal sealed class AbfRawDocument
{
    public required int HeaderLine { get; init; }
    public required bool Wrapped { get; init; }
    public AbfLines.Header? Header { get; init; }
    public List<AbfDeclaration>? QuotedDeclarations { get; init; }

    /// <summary>0-based inclusive span (spec 6.2): header line to the line that ends it.</summary>
    public int SpanStart { get; set; }

    public int SpanEnd { get; set; }
    public List<AbfRawRecord> Records { get; } = [];
    public List<AbfDiagnostic> Diagnostics { get; } = [];
}

/// <summary>
/// The structural pass (spec sections 2 and 3): finds documents and lexes their lines into records,
/// single-line fields, multi-line fields and rows. It knows no schema.
/// </summary>
internal static class AbfScanner
{
    /// <summary>Finds explicit documents and, when requested, the first headerless candidate.</summary>
    public static List<AbfRawDocument> FindHeaderDocuments(IReadOnlyList<string> lines, out AbfRawDocument? headerless,
        bool allowHeaderless = false, bool allowAnswerContinuation = false, bool verifierAdmission = false)
    {
        var documents = new List<AbfRawDocument>();
        headerless = null;
        var headerlessWrapped = false;
        AbfFence? outsideFence = null;
        var fieldFenceClosers = new Lazy<int[]>(() => IndexFieldFenceClosers(lines));
        var i = 0;
        while (i < lines.Count)
        {
            var line = lines[i];
            if (AbfLines.TryDeclaration(line, verifierAdmission, out var header))
            {
                var document = new AbfRawDocument
                {
                    HeaderLine = i + 1,
                    Wrapped = outsideFence is not null,
                    Header = header,
                };
                documents.Add(document);
                if (document.Wrapped)
                    document.Diagnostics.Add(new(i + 1, AbfCodes.WrappedDocument, AbfSeverity.Warning));
                // An unreadable header cannot own any field content. Keep scanning the reply.
                i = header is null
                    ? i + 1
                    : ParseBody(lines, i + 1, document, outsideFence, fieldFenceClosers,
                        allowAnswerContinuation && header.Value.Type == "decision-response", verifierAdmission);
                continue;
            }

            if (allowHeaderless && headerless is null && documents.Count == 0
                && AbfLines.TryRecord(line, out var record) && !record.IsEnd)
            {
                // Scan the candidate's body before looking for more declarations so its field fences protect quoted headers.
                headerlessWrapped = outsideFence is not null;
                headerless = ScanHeaderless(i, outsideFence, out i);
                continue;
            }

            if (outsideFence is { } open)
            {
                if (AbfLines.IsFenceClose(line, open))
                    outsideFence = null;
            }
            else if (AbfLines.TryFenceOpen(line, out var fence))
            {
                outsideFence = fence;
            }

            i++;
        }

        // Headerless repair has always read the body without an outer wrapper boundary.
        if (!verifierAdmission && documents.Count == 0 && headerlessWrapped && headerless is not null)
            headerless = ScanHeaderless(headerless.HeaderLine - 1, wrapper: null, out _);
        return documents;

        AbfRawDocument ScanHeaderless(int start, AbfFence? wrapper, out int next)
        {
            // These quotes are protected only if the headerless candidate is used.
            var candidate = new AbfRawDocument
            {
                HeaderLine = start + 1,
                Wrapped = false,
                QuotedDeclarations = verifierAdmission ? [] : null,
            };
            candidate.Diagnostics.Add(new(start + 1, AbfCodes.MissingHeader, AbfSeverity.Warning));
            next = ParseBody(lines, start, candidate, wrapper, fieldFenceClosers, allowAnswerContinuation, verifierAdmission);
            return candidate;
        }
    }

    /// <summary>Lexes a document body from <paramref name="start"/>. Returns the index where scanning resumes.</summary>
    private static int ParseBody(IReadOnlyList<string> lines, int start, AbfRawDocument document, AbfFence? wrapper,
        Lazy<int[]> fieldFenceClosers, bool allowAnswerContinuation, bool verifierAdmission)
    {
        document.SpanStart = document.HeaderLine - 1;
        AbfRawRecord? record = null;
        string? fieldName = null;
        var fieldLine = 0;
        var fieldSuffix = false;
        var content = new List<string>();
        var fenceCloseAt = -1;

        void CloseField()
        {
            if (fieldName is null || record is null)
            {
                fieldName = null;
                return;
            }

            record.Items.Add(new AbfRawItem(AbfItemKind.MultiLineField, fieldLine, fieldName, JoinContent(content), fieldSuffix));
            fieldName = null;
            content.Clear();
            fenceCloseAt = -1;
        }

        int EndOutside(int index)
        {
            // Ended by a line that does not belong to the document.
            CloseField();
            document.Diagnostics.Add(new(index + 1, AbfCodes.MissingEnd, AbfSeverity.Warning));
            document.SpanEnd = index - 1;
            return index;
        }

        for (var i = start; i < lines.Count; i++)
        {
            var line = lines[i];
            var number = i + 1;

            if (fieldName is not null && fenceCloseAt >= 0)
            {
                // Protected fence content inside a multi-line field.
                if (i == fenceCloseAt)
                {
                    content.Add(line);
                    fenceCloseAt = -1;
                    continue;
                }

                if (AbfLines.IsEnd(line) && AbfLines.TryRecord(line, out var endLine))
                    return EndDocument(i, endLine);
                if (AbfLines.TryUnescape(line, verifierAdmission, out var unescapedInFence))
                {
                    content.Add(unescapedInFence);
                    continue;
                }

                var quoted = AbfLines.TryDeclaration(line, verifierAdmission, out var quotedHeader);
                if (quoted)
                    document.QuotedDeclarations?.Add(new(number, quotedHeader));
                if (quoted || AbfLines.IsRecordOrHeading(line))
                    document.Diagnostics.Add(new(number, AbfCodes.UnescapedInFence, AbfSeverity.Warning));
                content.Add(line);
                continue;
            }

            if (wrapper is { } wrap && AbfLines.IsFenceClose(line, wrap))
                return EndOutside(i);

            if (AbfLines.TryUnescape(line, verifierAdmission, out var unescaped))
            {
                if (fieldName is not null)
                    content.Add(unescaped);
                else if (record is not null)
                    record.Items.Add(new AbfRawItem(AbfItemKind.Row, number, "", unescaped.Trim(), Escaped: true));
                else
                    document.Diagnostics.Add(new(number, AbfCodes.StrayText, AbfSeverity.Warning));
                continue;
            }

            if (AbfLines.TryDeclaration(line, verifierAdmission, out var header))
            {
                // Within a multi-line value an indented declaration is content. A column-zero
                // declaration remains structural unless the field has a closed fence.
                if (fieldName is null || !char.IsWhiteSpace(line[0]))
                    return EndOutside(i);
                document.QuotedDeclarations?.Add(new(number, header));
            }

            if (AbfLines.TryRecord(line, out var recordLine))
            {
                if (recordLine.IsEnd)
                {
                    // Some verifiers close each answer pair. Continue only into an adjacent answer.
                    if (allowAnswerContinuation && recordLine.Stray is null && record is not null
                        && AbfNames.Fold(record.WrittenType) == "answer")
                    {
                        var next = i + 1;
                        while (next < lines.Count && AbfLines.IsBlank(lines[next]))
                            next++;
                        if (next < lines.Count && AbfLines.TryRecord(lines[next], out var answer)
                            && AbfNames.Fold(answer.Type) == "answer" && answer.Id is not null)
                        {
                            CloseField();
                            i = next - 1;
                            continue;
                        }
                    }
                    return EndDocument(i, recordLine);
                }
                CloseField();
                record = new AbfRawRecord(recordLine.Type, recordLine.Id, number);
                document.Records.Add(record);
                if (recordLine.Stray is not null)
                    document.Diagnostics.Add(new(number, AbfCodes.StrayText, AbfSeverity.Warning));
                continue;
            }

            if (AbfLines.TryLegacyHeading(line, out var words))
            {
                if (words.Contains(' '))
                    return EndOutside(i);
                CloseField();
                if (record is null)
                {
                    document.Diagnostics.Add(new(number, AbfCodes.StrayText, AbfSeverity.Warning));
                    continue;
                }

                StartField(words, number, suffix: true);
                continue;
            }

            if (AbfLines.TryFieldHeading(line, out var heading))
            {
                CloseField();
                if (record is null)
                {
                    document.Diagnostics.Add(new(number, AbfCodes.StrayText, AbfSeverity.Warning));
                    continue;
                }

                StartField(heading, number, suffix: false);
                continue;
            }

            if (fieldName is not null)
            {
                if (AbfLines.TryFenceOpen(line, out _))
                {
                    var close = fieldFenceClosers.Value[i];
                    if (close == 0)
                        document.Diagnostics.Add(new(number, AbfCodes.UnterminatedFence, AbfSeverity.Warning));
                    else
                        fenceCloseAt = close;
                }

                content.Add(line);
                continue;
            }

            if (AbfLines.IsBlank(line))
                continue;

            if (record is null)
            {
                document.Diagnostics.Add(new(number, AbfCodes.StrayText, AbfSeverity.Warning));
                continue;
            }

            if (AbfLines.TryField(line, out var key, out var value))
                record.Items.Add(new AbfRawItem(AbfItemKind.Field, number, key, value));
            else
                record.Items.Add(new AbfRawItem(AbfItemKind.Row, number, "", line.Trim()));
        }

        // End of input.
        CloseField();
        var last = Math.Max(lines.Count, 1);
        document.Diagnostics.Add(new(last, AbfCodes.MissingEnd, AbfSeverity.Warning));
        document.SpanEnd = lines.Count - 1;
        return lines.Count;

        void StartField(string name, int line, bool suffix)
        {
            fieldName = name;
            fieldLine = line;
            fieldSuffix = suffix;
            content.Clear();
            fenceCloseAt = -1;
        }

        int EndDocument(int index, AbfLines.RecordLine endLine)
        {
            CloseField();
            if (endLine.Stray is not null)
                document.Diagnostics.Add(new(index + 1, AbfCodes.StrayText, AbfSeverity.Warning));
            document.SpanEnd = index;
            return index + 1;
        }
    }

    /// <summary>Indexes matching closers for every opener, bounded by the next <c>=== end</c> (3.6).</summary>
    private static int[] IndexFieldFenceClosers(IReadOnlyList<string> lines)
    {
        var result = new int[lines.Count];
        // For each character, slot n stores the nearest bare fence of length at least n + 3.
        // Updating those slots costs at most the length of that line.
        var backticks = new List<int>();
        var tildes = new List<int>();
        var nextEnd = lines.Count;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var line = lines[i];
            if (AbfLines.IsEnd(line))
            {
                nextEnd = i;
                continue;
            }
            if (!AbfLines.TryFenceOpen(line, out var fence))
                continue;

            var nearest = fence.Char == '`' ? backticks : tildes;
            var slot = fence.Length - 3;
            if (slot < nearest.Count && nearest[slot] < nextEnd)
                result[i] = nearest[slot];

            if (!AbfLines.IsFenceClose(line, fence))
                continue;
            while (nearest.Count <= slot)
                nearest.Add(0);
            for (var length = 0; length <= slot; length++)
                nearest[length] = i;
        }

        return result;
    }

    /// <summary>Multi-line values drop leading and trailing blank lines and join with LF (3.4).</summary>
    private static string JoinContent(List<string> content)
    {
        var first = 0;
        var last = content.Count - 1;
        while (first <= last && AbfLines.IsBlank(content[first]))
            first++;
        while (last >= first && AbfLines.IsBlank(content[last]))
            last--;
        return first > last ? "" : string.Join('\n', content.GetRange(first, last - first + 1));
    }
}
