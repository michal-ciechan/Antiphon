#nullable enable
using System;
using System.IO;
using System.Linq;

namespace Antiphon;

// Microsoft.Testing.Platform.Helpers.ExitCode, 2.5.3. These are test process
// statuses, distinct from build, checkpoint, slot and wrapper exit codes.
internal static class TestHostExit
{
    internal const int TestFailed = 2;
    internal const int Abnormal = 7;
    internal const int ZeroTests = 8;

    internal static bool Accepted(int? exit, bool allowZeroTests) =>
        exit == 0 || exit == ZeroTests && allowZeroTests;

    internal static string Name(int exit) => exit switch
    {
        0 => "success",
        1 => "generic failure",
        TestFailed => "at least one test failed",
        3 => "test session aborted",
        4 => "invalid platform setup",
        5 => "invalid command line",
        Abnormal => "the test host ended abnormally",
        ZeroTests => "zero tests",
        9 => "minimum expected tests policy violated",
        10 => "test adapter session failure",
        11 => "dependent process exited",
        12 => "incompatible protocol version",
        13 => "test execution stopped for maximum failed tests",
        14 => "coverage threshold failed",
        15 => "test execution stopped at deadline",
        _ => "unknown test host exit"
    };

    // Keep each stream's last lines, on one diagnostic line so child text
    // cannot introduce another checkpoint trailer.
    internal static string Describe(int exit, string? output = null, string? error = null)
    {
        var message = $"runner exit {exit} ({Name(exit)})";
        return exit == Abnormal ? message + Tail(output) + Tail(error) : message;
    }

    internal static string FromLog(int exit, string path, string? captured = null)
    {
        if (exit != Abnormal || !string.IsNullOrEmpty(captured)) return Describe(exit, captured);
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Position = Math.Max(0, stream.Length - 8192);
            using var reader = new StreamReader(stream);
            return Describe(exit, reader.ReadToEnd());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Describe(exit) + " (output unavailable)";
        }
    }

    private static string Tail(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var end = text.AsSpan().TrimEnd();
        var tail = end.Length > 768 ? end[^768..] : end;
        return " | " + string.Join(" | ", tail.ToString().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).TakeLast(6));
    }
}
