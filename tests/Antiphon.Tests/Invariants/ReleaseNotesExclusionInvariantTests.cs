using System.Collections;
using Antiphon.Nightly;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.Scripts;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class ReleaseNotesExclusionInvariantTests
{
    [Test]
    public void Every_published_exclusion_passes_the_notes_scan()
    {
        // The frozen release policy always selects Windows, including when this runs on Linux.
        var path = Path.Combine(DockerStackDocuments.RepoRoot, ReleaseAuthority.PolicyPath);
        var exclusions = ReleaseAuthority.PolicyFromBytes(File.ReadAllBytes(path)).Exclusions;
        exclusions.ShouldNotBeEmpty();
        var notes = ReleasePublish.NotesBody(new Hashtable { ["exclusions"] = exclusions }, "", []);
        notes.Split('\n').Count(line => line.Contains(" (owner ", StringComparison.Ordinal)).ShouldBe(exclusions.Length);
        ReleasePublishTests.CredentialFindings(notes).ShouldBeEmpty();
    }
}
