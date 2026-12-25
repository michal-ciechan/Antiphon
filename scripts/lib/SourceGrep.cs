// The source pre-check of the checkout readers (LiveLaneGateScan and the expected-skip scans of Antiphon.Nightly, the plan
// coverage command of Antiphon.Checkpoints). Each of them used to read every *.cs file under a folder to find the few that
// can matter; git grep names those files first, and the reader opens them alone, ReadWidth at a time.
//
// Why git: on Windows, the first open of a file Defender has not scanned yet waits for that scan (25-37 ms a file measured
// for .NET, Python, Node and cmd, serial), and a reader that opens thousands of them one at a time waits minutes. git grep
// is one process that searches on all cores, and on the maintainers' laptop git.exe is not scanned at all.
//
// The search is git grep --no-index --exclude-standard: the files under the directory that no .gitignore rule hides, tracked
// or not, so a file counts before git add, and a folder outside any repository (a test fixture) is searched the same way.
// bin, obj and bin-* folders are left out by pathspec as well, as the readers' own walks left them out. User configuration
// that would change git grep's output (grep.fullName, grep.lineNumber, grep.column, colour) is pinned on the command line.
// Plain C#, ASCII only.
#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;

namespace Antiphon.SourceSearch;

internal static class SourceGrep
{
    /// <summary>How many files a reader opens at once.</summary>
    public const int ReadWidth = 16;

    /// <summary>The C# sources under a folder, as one pathspec.</summary>
    public static readonly IReadOnlyList<string> CSharpFiles = new[] { "*.cs" };

    private static readonly string[] BuildOutput =
    {
        ":(exclude,glob,icase)**/bin/**", ":(exclude,glob,icase)**/obj/**", ":(exclude,glob,icase)**/bin-*/**",
    };

    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

    /// <summary>
    /// Full paths of the files under <paramref name="directory"/> matching <paramref name="pathspecs"/> (relative to it)
    /// with a line that matches the POSIX extended regular expression, in git's path order.
    /// </summary>
    public static List<string> FilesMatching(string git, string directory, IReadOnlyList<string> pathspecs, string pattern, bool ignoreCase)
    {
        var arguments = new List<string> { "-l" };
        if (ignoreCase) arguments.Add("-i");
        arguments.Add("-E");
        arguments.Add("-e");
        arguments.Add(pattern);
        return Paths(directory, Run(git, directory, arguments, pathspecs, null));
    }

    /// <summary>
    /// Full paths of the files under <paramref name="directory"/> matching <paramref name="pathspecs"/> that contain at
    /// least one of the literals (ordinal, case-sensitive), in git's path order. No literal: no file.
    /// </summary>
    public static List<string> FilesContaining(string git, string directory, IReadOnlyList<string> pathspecs, IEnumerable<string> literals)
    {
        var patterns = new StringBuilder();
        foreach (var literal in literals)
        {
            if (string.IsNullOrEmpty(literal)) continue;
            if (literal.IndexOf('\n') >= 0 || literal.IndexOf('\r') >= 0) throw new ArgumentException("A literal holds a line break.", nameof(literals));
            patterns.Append(literal).Append('\n');
        }
        if (patterns.Length == 0) return new List<string>();
        var arguments = new List<string> { "-l", "-F", "-f", "-" };
        return Paths(directory, Run(git, directory, arguments, pathspecs, patterns.ToString()));
    }

    /// <summary>
    /// Every match of the POSIX extended regular expression in the files under <paramref name="directory"/>, as the
    /// file's full path and the matched text, in git's path order and then line order. A word-bounded match neither
    /// starts after nor ends before a word character.
    /// </summary>
    public static List<KeyValuePair<string, string>> Matches(string git, string directory, IReadOnlyList<string> pathspecs, string pattern, bool wordBounded)
    {
        var arguments = new List<string> { "-o" };
        if (wordBounded) arguments.Add("-w");
        arguments.Add("-E");
        arguments.Add("-e");
        arguments.Add(pattern);
        var output = Run(git, directory, arguments, pathspecs, null);
        var matches = new List<KeyValuePair<string, string>>();
        foreach (var record in output.Split('\n'))
        {
            var cut = record.IndexOf('\0');
            if (cut <= 0) continue;
            matches.Add(new KeyValuePair<string, string>(FullPath(directory, record.Substring(0, cut)), record.Substring(cut + 1).TrimEnd('\r')));
        }
        return matches;
    }

    /// <summary>
    /// Runs <paramref name="body"/> for every index below <paramref name="count"/>, ReadWidth at a time on threads of its
    /// own (a busy thread pool does not slow it). The first exception by index is rethrown once every body has ended.
    /// </summary>
    public static void ForEach(int count, Action<int> body)
    {
        if (count <= 0) return;
        var errors = new Exception?[count];
        var next = -1;
        void Work()
        {
            int i;
            while ((i = Interlocked.Increment(ref next)) < count)
            {
                try { body(i); }
                catch (Exception ex) { errors[i] = ex; }
            }
        }
        var width = Math.Min(ReadWidth, count);
        var workers = new Thread[width - 1];
        for (var t = 0; t < workers.Length; t++)
        {
            workers[t] = new Thread(Work) { IsBackground = true, Name = "SourceGrep read" };
            workers[t].Start();
        }
        Work();
        foreach (var worker in workers) worker.Join();
        foreach (var error in errors)
            if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
    }

    /// <summary>Reads every path with <paramref name="read"/>, ReadWidth at a time; the texts in the paths' order.</summary>
    public static string[] ReadAll(IReadOnlyList<string> paths, Func<string, string> read)
    {
        var texts = new string[paths.Count];
        ForEach(paths.Count, i => texts[i] = read(paths[i]));
        return texts;
    }

    private static List<string> Paths(string directory, string output)
    {
        var paths = new List<string>();
        foreach (var relative in output.Split('\0'))
        {
            var trimmed = relative.Trim('\r', '\n');
            if (trimmed.Length > 0) paths.Add(FullPath(directory, trimmed));
        }
        return paths;
    }

    private static string FullPath(string directory, string relative) =>
        Path.GetFullPath(Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar)));

    // git grep's exit code 1 is "no line matched": an empty result. Any other failure throws with git's own message.
    // No thread-pool work: a test host's busy pool must not delay the read. Standard error drains on a thread of its own;
    // the patterns are written before standard output is read, which cannot block, since git reads every -f pattern
    // before it searches (and so before it writes a line).
    private static string Run(string git, string directory, List<string> mode, IReadOnlyList<string> pathspecs, string? standardInput)
    {
        var start = new ProcessStartInfo(git)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
        };
        foreach (var argument in new[]
        {
            "-c", "core.fsmonitor=false", "-c", "grep.fullName=false", "-c", "grep.lineNumber=false", "-c", "grep.column=false",
            "-C", directory, "grep", "--no-index", "--exclude-standard", "--no-color", "-z", "-I",
        })
            start.ArgumentList.Add(argument);
        foreach (var argument in mode) start.ArgumentList.Add(argument);
        start.ArgumentList.Add("--");
        foreach (var pathspec in pathspecs) start.ArgumentList.Add(pathspec);
        foreach (var pathspec in BuildOutput) start.ArgumentList.Add(pathspec);

        using var process = new Process { StartInfo = start };
        try { process.Start(); }
        catch (Win32Exception ex) { throw new IOException("git grep could not start (" + git + "): " + ex.Message, ex); }
        var message = "";
        var drain = new Thread(() => message = process.StandardError.ReadToEnd()) { IsBackground = true, Name = "SourceGrep stderr" };
        drain.Start();
        try
        {
            if (standardInput != null) process.StandardInput.Write(standardInput);
            process.StandardInput.Close();
        }
        catch (IOException) { /* git ended first; its exit code tells why */ }
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        drain.Join();
        if (process.ExitCode == 0) return output;
        if (process.ExitCode == 1 && message.Trim().Length == 0) return "";
        throw new IOException("git grep failed in " + directory + " (exit " + process.ExitCode + "): " + message.Trim());
    }
}
