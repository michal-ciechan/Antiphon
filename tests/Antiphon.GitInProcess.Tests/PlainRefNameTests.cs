using System.Diagnostics;
using System.Text;
using Antiphon.GitInProcess;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// <see cref="InProcessGitReads.PlainRefName"/> answers for git, so every name it calls valid must be valid to git. Random
/// names are made of the pieces git-check-ref-format(1) has rules about, and one git process judges all of them. Git looks
/// for each ref, about 4 ms a name on Windows; 20,000 names of both seeds passed on 2027-01-02.
/// </summary>
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class PlainRefNameTests
{
    private static readonly string[] Pieces =
    [
        "a", "Z", "0", "_", "-", "feat", "card-task", "x1", ".", ".", "/", "/", ".lock", "lock", ".LOCK", "..", "//", "/.", "./",
        "@", "@{", "{", "}", "~", "^", ":", "?", "*", "[", "]", "\\", " ", "\t", "\n", "\u0001", "\u001f", "\u007f", "+", "%", "é",
    ];

    [Test]
    [Arguments(20270102)]
    [Arguments(2943)]
    public async Task Every_random_name_called_plain_is_valid_to_git(int seed)
    {
        var random = new Random(seed);
        var plain = new List<string>();
        for (var i = 0; i < 400_000 && plain.Count < 3_000; i++)
        {
            // A directory of its own for each name: git refuses a and a/b in one transaction.
            var name = new StringBuilder("refs/n").Append(i).Append('/');
            for (var pieces = random.Next(1, 9); pieces > 0; pieces--) name.Append(Pieces[random.Next(Pieces.Length)]);
            if (InProcessGitReads.PlainRefName.IsMatch(name.ToString())) plain.Add(name.ToString());
        }
        plain.Count.ShouldBe(3_000, "the pieces must make enough plain names to prove anything");
        foreach (var shape in new[] { ".lock.", "-", "_", "." })
            plain.ShouldContain(name => name.Contains(shape, StringComparison.Ordinal), $"no plain name with '{shape}' was tried");

        var (exit, error) = await JudgeAsync(plain);
        exit.ShouldBe(0, $"seed {seed}: {error}");
    }

    [Test]
    public async Task The_judge_refuses_a_bad_name_among_good_ones()
    {
        // Without this a judge that accepts everything would prove nothing.
        foreach (var bad in new[] { "refs/n/a.lock", "refs/n/a.lock/b", "refs/n/a..b", "refs/n/.a", "refs/n/a.", "refs/n/a@{b", "refs/n/a\u007f" })
        {
            InProcessGitReads.PlainRefName.IsMatch(bad).ShouldBeFalse(bad);
            var (exit, error) = await JudgeAsync(["refs/heads/good", bad]);
            exit.ShouldNotBe(0, bad);
            error.ShouldContain("invalid ref format");
        }
    }

    [Test]
    public async Task Length_is_no_rule()
    {
        var name = "refs/heads/" + new string('a', 9_000) + "/" + string.Join('.', Enumerable.Repeat("b", 4_000));
        InProcessGitReads.PlainRefName.IsMatch(name).ShouldBeTrue();
        InProcessGitReads.PlainRefName.IsMatch(name + ".lock").ShouldBeFalse();
        (await GitAsync(["check-ref-format", name], input: null)).Exit.ShouldBe(0);
    }

    /// <summary>Asks git to verify that none of the refs exists, which it does only for names it accepts. Nothing is written.</summary>
    private static async Task<(int Exit, string Error)> JudgeAsync(IReadOnlyList<string> names)
    {
        var root = Path.Combine(Path.GetTempPath(), "antiphon-plain-ref-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            (await GitAsync(["init", "-q", "--bare", root], input: null)).Exit.ShouldBe(0);
            return await GitAsync(["--git-dir", root, "update-ref", "-z", "--stdin"],
                string.Concat(names.Select(name => $"verify {name}\0{new string('0', 40)}\0")));
        }
        finally { ReadOnlyDirectory.Delete(root); }
    }

    private static async Task<(int Exit, string Error)> GitAsync(string[] arguments, string? input)
    {
        var start = new ProcessStartInfo("git", arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        using var process = Process.Start(start).ShouldNotBeNull();
        var (output, error) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        try
        {
            if (input is not null) await process.StandardInput.WriteAsync(input);
            process.StandardInput.Close();
        }
        catch (IOException) { /* git stopped at the first bad name; its exit code says so. */ }
        await process.WaitForExitAsync();
        _ = await output;
        return (process.ExitCode, await error);
    }
}
