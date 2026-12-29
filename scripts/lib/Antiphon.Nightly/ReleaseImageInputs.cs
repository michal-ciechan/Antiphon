using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Antiphon.Nightly;

// The three runner targets all consume the same COPY . . stage. The server has its own context.
// Build and admission read only the pin. A batch reader keeps the archive independent of checkout
// filters, export-ignore, command line length and untracked files.
internal static class ReleaseImageInputs
{
    internal sealed record Input(string Mode, string Blob, bool Runner, bool Server);

    internal static Dictionary<string, Input> Read(string checkout, string sha, string archive = null)
    {
        using var git = new RcInputInventory.GitReader(checkout);
        var listing = git.Run("ls-tree", "-r", "-z", "--full-tree", sha + "^{commit}");
        var runner = Context(git, sha, CodexImageQualification.Dockerfile);
        var server = Context(git, sha, "Dockerfile");
        var inputs = new Dictionary<string, Input>(StringComparer.Ordinal);
        foreach (var line in listing.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = line.IndexOf('\t');
            if (tab < 0) throw new NightlyRefusal("inputs-unreadable");
            var path = line[(tab + 1)..];
            var forRunner = runner(path);
            var forServer = server(path);
            if (!forRunner && !forServer) continue;
            var fields = line[..tab].Split(' ');
            if (fields is not ["100644" or "100755", "blob", _] || path.Contains('\\'))
                throw new NightlyRefusal("unsupported-input:" + path);
            inputs.Add(path, new Input(fields[0], fields[2], forRunner, forServer));
        }

        if (archive != null)
        {
            using var tar = new TarWriter(File.Create(archive));
            foreach (var (path, input) in inputs)
            {
                var bytes = git.BlobBytes(input.Blob) ?? throw new NightlyRefusal("missing-input:" + path);
                if (input.Runner) Write("runner/");
                if (input.Server) Write("server/");

                void Write(string prefix)
                {
                    using var data = new MemoryStream(bytes, writable: false);
                    tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, prefix + path)
                    {
                        Mode = (UnixFileMode)Convert.ToInt32(input.Mode[3..], 8),
                        DataStream = data,
                    });
                }
            }
        }
        return inputs;
    }

    private static Func<string, bool> Context(RcInputInventory.GitReader git, string sha, string dockerfile)
    {
        var text = git.Blob(sha + ":" + dockerfile) ?? throw new NightlyRefusal("inputs-missing:" + dockerfile);
        var ignore = dockerfile + ".dockerignore";
        var rules = git.Blob(sha + ":" + ignore);
        if (rules == null)
        {
            ignore = ".dockerignore";
            rules = git.Blob(sha + ":" + ignore) ?? "";
        }

        // Match directory ancestors too. Later negations can bring files back into the context.
        var exclusions = new List<(bool Exclude, Regex Pattern)>();
        foreach (var line in rules.Split('\n'))
        {
            var rule = line.Trim();
            if (rule is "" or "." || line.StartsWith('#')) continue;
            var negate = rule.StartsWith('!');
            if (negate)
            {
                rule = rule[1..].Trim();
                if (rule.Length == 0) throw new NightlyRefusal("bare-ignore-negation:" + ignore);
            }
            exclusions.Add((!negate, Pattern(rule)));
        }
        var sources = new List<Regex>();
        var all = false;
        foreach (var line in Regex.Replace(text, @"\\\r?\n", " ").Split('\n'))
        {
            if (Regex.IsMatch(line, @"^\s*(ADD\s|RUN\s+--mount|#\s*escape\s*=)", RegexOptions.IgnoreCase))
                throw new NightlyRefusal("unsupported-context:" + dockerfile);
            var copy = ServerDockerInputs.LocalCopy(line.TrimEnd());
            if (copy == null) continue;
            foreach (var source in copy[..^1])
            {
                if (ServerDockerInputs.Normalize(source) == "") all = true;
                else sources.Add(Pattern(source));
            }
        }
        if (!all && sources.Count == 0) throw new NightlyRefusal("no-copy:" + dockerfile);

        return path =>
        {
            if (path == dockerfile || path == ignore) return true;
            if (!all && !sources.Any(pattern => pattern.IsMatch(path))) return false;
            for (var i = exclusions.Count - 1; i >= 0; i--)
                if (exclusions[i].Pattern.IsMatch(path)) return !exclusions[i].Exclude;
            return true;
        };
    }

    private static Regex Pattern(string pattern)
    {
        // Refuse syntax outside the shared glob dialect instead of dropping a possible input.
        if (pattern.IndexOfAny(['[', '\\', '\'', '$']) >= 0) throw new NightlyRefusal("unsupported-pattern");
        return ServerDockerInputs.GlobPattern(ServerDockerInputs.Normalize(pattern), descendants: true);
    }
}
