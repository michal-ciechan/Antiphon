using System.Text;

namespace Antiphon.Postgres;

/// <summary>Composes startup options using PostgreSQL's pg_split_opts quoting rules.</summary>
public static class PostgresStartupOptions
{
    public static bool TryAppend(string? options, string assignments, string[] names, out string applied)
    {
        options ??= "";
        applied = options;
        if (options.Length == 0)
        {
            applied = assignments;
            return true;
        }

        var (tokens, terminator, incompleteEscape) = Scan(options);
        var added = assignments.Split(' ');
        if (!incompleteEscape && tokens.TakeLast(added.Length).SequenceEqual(added))
            return true;

        if (terminator >= 0)
        {
            applied = options.Insert(terminator, assignments + " ");
            return true;
        }

        // With a dangling escape, a separator appended at the end would become part of that token.
        // Prefix only when the existing options cannot override one of these assignments.
        if (incompleteEscape)
        {
            if (tokens.Take(added.Length).SequenceEqual(added) && !AssignsAny(tokens, added.Length, names))
                return true;
            if (AssignsAny(tokens, 0, names))
                return false;
            applied = assignments + " " + options;
            return true;
        }

        applied = options + " " + assignments;
        return true;
    }

    private static (List<string> Tokens, int Terminator, bool IncompleteEscape) Scan(string options)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < options.Length)
        {
            while (i < options.Length && IsPgSpace(options[i]))
                i++;
            if (i >= options.Length)
                break;

            var start = i;
            var escaped = false;
            var text = new StringBuilder();
            while (i < options.Length)
            {
                var c = options[i];
                if (IsPgSpace(c) && !escaped)
                    break;
                if (!escaped && c == '\\')
                    escaped = true;
                else
                {
                    escaped = false;
                    text.Append(c);
                }
                i++;
            }

            var token = text.ToString();
            if (token == "--")
                return (tokens, start, false);
            tokens.Add(token);
            if (escaped)
                return (tokens, -1, true);
        }
        return (tokens, -1, false);
    }

    private static bool IsPgSpace(char c) =>
        c is ' ' or '\t' or '\n' or '\v' or '\f' or '\r';

    private static bool AssignsAny(List<string> tokens, int start, string[] names)
    {
        for (var i = start; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token == "-c" && i + 1 < tokens.Count)
                token = tokens[++i];
            else if (token.StartsWith("-c", StringComparison.Ordinal) || token.StartsWith("--", StringComparison.Ordinal))
                token = token[2..];
            else
                continue;

            var equals = token.IndexOf('=');
            if (equals >= 0 && names.Contains(token[..equals].Replace('-', '_'), StringComparer.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
