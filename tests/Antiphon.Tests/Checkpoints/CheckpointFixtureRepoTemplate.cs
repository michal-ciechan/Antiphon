using Antiphon.Tests.TestHelpers;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// Group-110 round 9b: a fixture repository shape that several tests set up identically (init, config, seed files,
/// add, commit) is built once per test process by its own setup code, as a <see cref="GitTreeTemplate"/>, and each
/// test gets a private copy of it instead of running those git children again. The copy is files only (objects
/// copied, never linked), with each file's creation and last-write times restored, so on Windows git and libgit2
/// trust the copied index stat data as they trusted the original, and an entry that was racy in the template (same
/// second as the index file) is racy in the copy. Off Windows (inode numbers change) <see cref="GitTreeTemplate"/>
/// refreshes each copied index once. Every copy of one shape shares the template's commit ids.
/// <para>
/// <c>ANTIPHON_TEST_GIT_TEMPLATE=off</c> runs <c>build</c> in the test's own folder instead, for A/B timing or for
/// bisecting a copy-only failure.
/// </para>
/// </summary>
internal static class CheckpointFixtureRepoTemplate
{
    /// <summary>
    /// Puts a private repository of shape <paramref name="key"/> at <paramref name="target"/> (absent, or an empty
    /// folder). <paramref name="build"/> sets the shape up in an empty folder it is given; it must not write the
    /// folder's absolute path into a committed file.
    /// </summary>
    public static void CloneOrBuild(string key, string target, Action<string> build)
    {
        if (!GitTreeTemplate.Enabled)
        {
            Directory.CreateDirectory(target);
            build(target);
            return;
        }
        var template = GitTreeTemplate.BuildOnceAsync("checkpoint-fixture:" + key, [], (root, _) =>
        {
            build(root);
            return Task.FromResult(new Dictionary<string, string>());
        }).GetAwaiter().GetResult();
        template.CloneTo(target);
    }
}
