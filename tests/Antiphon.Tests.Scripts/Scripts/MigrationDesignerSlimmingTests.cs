using System.IO.Abstractions.TestingHelpers;
using System.Text;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// slim-migration-designers (MigrationDesignerSlimming) on an in-memory server/Migrations. The two newest migrations keep their
/// designer model copy, and so do a migration whose Up has data operations and one whose successor's Down has them. The cut
/// keeps the attributes, the class, the byte order mark and the line endings, and a second run changes nothing. A needed copy
/// that is missing, or a designer not in the scaffolded shape, stops the run before anything is written.
/// MigrationTargetModelTests checks the same rule on the real migrations assembly.
/// </summary>
[Category("Unit")]
public sealed class MigrationDesignerSlimmingTests
{
    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\repo" : "/repo";
    private static readonly string Folder = Path.Combine(Root, "server", "Migrations");
    private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];

    [Test]
    public void Cuts_every_copy_but_the_two_newest_and_those_next_to_data_operations()
    {
        var files = new MockFileSystem();
        Add(files, "20260101000000_Seeds", up: "            migrationBuilder.InsertData(table: \"Users\");\r\n");
        Add(files, "20260102000000_Plain", bom: true);
        Add(files, "20260103000000_BeforeDataDown");
        Add(files, "20260104000000_DataDown", down: "            migrationBuilder.UpdateData(table: \"Users\");\r\n", newline: "\n");
        Add(files, "20260105000000_SecondNewest");
        Add(files, "20260106000000_Newest");

        var (exit, output, error) = Run(files);

        exit.ShouldBe(0, error);
        output.ShouldContain("cut 20260102000000_Plain (");
        output.ShouldContain("cut 20260104000000_DataDown (");
        output.ShouldContain("4 of 6 migrations keep a model copy (20260101000000_Seeds: its Up has data operations; "
            + "20260103000000_BeforeDataDown: the Down of 20260104000000_DataDown has data operations; "
            + "20260105000000_SecondNewest: one of the 2 newest; 20260106000000_Newest: one of the 2 newest); cut 2 now");
        files.File.ReadAllBytes(DesignerPath("20260102000000_Plain")).ShouldBe(Bytes(Designer("20260102000000_Plain", model: false), bom: true));
        files.File.ReadAllBytes(DesignerPath("20260104000000_DataDown"))
            .ShouldBe(Bytes(Designer("20260104000000_DataDown", model: false, newline: "\n"), bom: false));
        foreach (var kept in new[] { "20260101000000_Seeds", "20260103000000_BeforeDataDown", "20260105000000_SecondNewest", "20260106000000_Newest" })
            files.File.ReadAllText(DesignerPath(kept)).ShouldContain(MigrationDesignerSlimming.Method);

        var snapshot = Snapshot(files);
        var again = Run(files);
        again.Exit.ShouldBe(0, again.Error);
        again.Output.ShouldEndWith("cut 0 now" + Environment.NewLine);
        Snapshot(files).ShouldBe(snapshot);
    }

    [Test]
    public void A_needed_copy_that_is_missing_stops_the_run_with_the_restore_command()
    {
        var files = new MockFileSystem();
        Add(files, "20260101000000_Old");
        Add(files, "20260102000000_SecondNewest", model: false);
        Add(files, "20260103000000_Newest");
        var before = Snapshot(files);

        var (exit, output, error) = Run(files, "--repo", ".");

        exit.ShouldBe(1);
        output.ShouldBeEmpty();
        error.ShouldContain("20260102000000_SecondNewest needs its model copy (one of the 2 newest) but has none. Restore it from the commit"
            + " before the cut: git checkout \"$(git log -1 --format=%H -S BuildTargetModel -- server/Migrations/20260102000000_SecondNewest.Designer.cs)~1\""
            + " -- server/Migrations/20260102000000_SecondNewest.Designer.cs");
        error.ShouldContain("nothing was written");
        Snapshot(files).ShouldBe(before);
    }

    [Test]
    public void A_designer_not_in_the_scaffolded_shape_stops_the_run_before_anything_is_written()
    {
        var files = new MockFileSystem();
        Add(files, "20260101000000_Fine");
        Add(files, "20260102000000_Edited");
        files.File.WriteAllText(DesignerPath("20260102000000_Edited"),
            Designer("20260102000000_Edited", model: true).Replace("        /// <inheritdoc />\r\n", ""));
        Add(files, "20260103000000_SecondNewest");
        Add(files, "20260104000000_Newest");
        var before = Snapshot(files);

        var (exit, _, error) = Run(files);

        exit.ShouldBe(1);
        error.ShouldContain("20260102000000_Edited.Designer.cs is not in the scaffolded shape");
        Snapshot(files).ShouldBe(before);
    }

    [Test]
    public void An_unknown_flag_is_a_usage_error()
    {
        Should.Throw<NightlyUsageException>(() => { Run(new MockFileSystem(), "--everything"); });
    }

    private static (int Exit, string Output, string Error) Run(MockFileSystem files, params string[] arguments)
    {
        files.Directory.CreateDirectory(Folder);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = MigrationDesignerSlimming.Run(arguments, Root, Root, files, output, error);
        return (exit, output.ToString(), error.ToString());
    }

    private static void Add(MockFileSystem files, string id, string up = "", string down = "", bool model = true, bool bom = false,
        string newline = "\r\n")
    {
        files.AddFile(DesignerPath(id), new MockFileData(Bytes(Designer(id, model, newline), bom)));
        files.AddFile(Path.Combine(Folder, id + ".cs"), new MockFileData(
            "namespace Antiphon.Server.Migrations\r\n{\r\n    public partial class " + Name(id) + " : Migration\r\n    {\r\n"
            + "        protected override void Up(MigrationBuilder migrationBuilder)\r\n        {\r\n" + up + "        }\r\n\r\n"
            + "        protected override void Down(MigrationBuilder migrationBuilder)\r\n        {\r\n" + down + "        }\r\n    }\r\n}\r\n"));
    }

    private static string Designer(string id, bool model, string newline = "\r\n")
    {
        var lines = new List<string>
        {
            "// <auto-generated />", "using Antiphon.Server.Infrastructure.Data;", "using Microsoft.EntityFrameworkCore.Migrations;", "",
            "#nullable disable", "", "namespace Antiphon.Server.Migrations", "{", "    [DbContext(typeof(AppDbContext))]",
            "    [Migration(\"" + id + "\")]", "    partial class " + Name(id), "    {",
        };
        lines.AddRange(model
            ? new[] { "        /// <inheritdoc />", MigrationDesignerSlimming.Method, "        {", "#pragma warning disable 612, 618",
                "            modelBuilder.HasAnnotation(\"ProductVersion\", \"9.0.21\");", "#pragma warning restore 612, 618", "        }" }
            : new[] { MigrationDesignerSlimming.Marker });
        lines.AddRange(["    }", "}", ""]);
        return string.Join(newline, lines);
    }

    private static byte[] Bytes(string text, bool bom) => bom ? [.. Bom, .. Encoding.UTF8.GetBytes(text)] : Encoding.UTF8.GetBytes(text);

    private static string DesignerPath(string id) => Path.Combine(Folder, id + ".Designer.cs");

    private static string Name(string id) => id[(id.IndexOf('_') + 1)..];

    private static Dictionary<string, string> Snapshot(MockFileSystem files) =>
        files.AllFiles.ToDictionary(path => path, path => Convert.ToBase64String(files.File.ReadAllBytes(path)));
}
