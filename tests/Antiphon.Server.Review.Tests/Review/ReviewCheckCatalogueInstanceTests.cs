using Antiphon.Server.Application.Review.Checks;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #82: a whole-ConfigMap mount yields each instance check once.</summary>
[Category("Unit")]
public class ReviewCheckCatalogueInstanceTests
{
    [Test]
    public void A_configmap_layout_reads_each_check_once_and_skips_the_hidden_folders()
    {
        var root = Path.Combine(Path.GetTempPath(), "antiphon-checks-" + Guid.NewGuid().ToString("N"));
        try
        {
            // The layout of a ConfigMap volume, with copies standing in for the links: the real files in
            // a timestamped folder, ..data pointing at it, and each file at the top pointing into ..data.
            var stamped = Directory.CreateDirectory(Path.Combine(root, "..2026_11_30_11_55_01.123456789")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(root, "..data")).FullName;
            var nested = Directory.CreateDirectory(Path.Combine(root, "security")).FullName;
            foreach (var folder in new[] { stamped, data, root })
                File.WriteAllText(Path.Combine(folder, "example-check.md"), "check");
            File.WriteAllText(Path.Combine(nested, "secrets.md"), "check");
            File.WriteAllText(Path.Combine(root, "..hidden.md"), "check");
            File.WriteAllText(Path.Combine(root, "notes.txt"), "not a check");

            ReviewCheckCatalogue.InstanceFiles(root)
                .Select(f => Path.GetRelativePath(root, f).Replace(Path.DirectorySeparatorChar, '/'))
                .ShouldBe(["example-check.md", "security/secrets.md"]);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
