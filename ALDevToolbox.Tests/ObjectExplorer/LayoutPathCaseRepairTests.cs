using ALDevToolbox.Services.ObjectExplorer.Projects;
using AwesomeAssertions;

namespace ALDevToolbox.Tests.ObjectExplorer;

public sealed class LayoutPathCaseRepairTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "layout-case-" + Guid.NewGuid().ToString("N"));

    public LayoutPathCaseRepairTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string Report(string layoutPath) => $$"""
        report 50100 "CRONUS Balance"
        {
            rendering
            {
                layout(FORNAV)
                {
                    Type = Word;
                    LayoutFile = '{{layoutPath}}';
                }
            }
        }
        """;

    [Fact]
    public void A_layout_path_that_differs_only_in_letter_case_gets_the_file_and_a_note()
    {
        Write("src/reports/layouts/Balance.docx", "word");
        Write("src/reports/Balance.Report.al", Report("./src/reports/Layouts/Balance.docx"));

        var notes = LayoutPathCaseRepair.Repair(_root);

        File.ReadAllText(Path.Combine(_root, "src/reports/Layouts/Balance.docx")).Should().Be("word");
        notes.Should().ContainSingle().Which.Should()
            .Contain("src/reports/Layouts/Balance.docx").And.Contain("src/reports/layouts/Balance.docx");
    }

    [Fact]
    public void The_older_layout_properties_and_backslashes_are_matched_too()
    {
        Write("Layouts/Invoice.rdl", "rdlc");
        Write("src/Invoice.Report.al", "report 50101 X { RDLCLayout = '.\\layouts\\INVOICE.rdl'; }");

        var notes = LayoutPathCaseRepair.Repair(_root);

        File.Exists(Path.Combine(_root, "layouts/INVOICE.rdl")).Should().BeTrue();
        notes.Should().ContainSingle();
    }

    [Fact]
    public void A_correct_path_and_a_file_that_is_missing_altogether_are_left_alone()
    {
        Write("src/Layouts/Ok.docx", "ok");
        Write("src/Ok.Report.al", Report("./src/Layouts/Ok.docx"));
        Write("src/Missing.Report.al", Report("./src/Layouts/Missing.docx"));

        LayoutPathCaseRepair.Repair(_root).Should().BeEmpty();
        File.Exists(Path.Combine(_root, "src/Layouts/Missing.docx")).Should().BeFalse();
    }

    [Fact]
    public void A_path_that_matches_two_files_ignoring_case_is_left_for_the_compiler()
    {
        Write("src/layouts/A.docx", "one");
        Write("src/LAYOUTS/A.docx", "two");
        Write("src/A.Report.al", Report("./src/Layouts/A.docx"));

        LayoutPathCaseRepair.Repair(_root).Should().BeEmpty();
        Directory.Exists(Path.Combine(_root, "src/Layouts")).Should().BeFalse();
    }

    [Fact]
    public void A_path_outside_the_extension_folder_is_never_followed()
    {
        var outside = Path.Combine(Path.GetDirectoryName(_root)!, Path.GetFileName(_root) + "-outside");
        Directory.CreateDirectory(outside);
        try
        {
            File.WriteAllText(Path.Combine(outside, "secret.docx"), "x");
            Write("src/A.Report.al", Report($"../{Path.GetFileName(outside)}/SECRET.docx"));

            LayoutPathCaseRepair.Repair(_root).Should().BeEmpty();
            File.Exists(Path.Combine(outside, "SECRET.docx")).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }
    [Fact]
    public void Two_spellings_of_one_layout_both_get_their_file()
    {
        Write("src/layouts/X.docx", "word");
        Write("src/A.Report.al", Report("./src/Layouts/X.docx"));
        Write("src/B.Report.al", Report("./src/LAYOUTS/X.docx"));

        LayoutPathCaseRepair.Repair(_root).Should().HaveCount(2);
        File.Exists(Path.Combine(_root, "src/Layouts/X.docx")).Should().BeTrue();
        File.Exists(Path.Combine(_root, "src/LAYOUTS/X.docx")).Should().BeTrue();
    }

    [Fact]
    public void A_nested_extension_is_left_to_its_own_compile()
    {
        Write("nested/app.json", "{}");
        Write("nested/layouts/X.docx", "word");
        Write("nested/A.Report.al", Report("./Layouts/X.docx"));

        LayoutPathCaseRepair.Repair(_root).Should().BeEmpty();
        Directory.Exists(Path.Combine(_root, "Layouts")).Should().BeFalse();
    }

    [Fact]
    public void A_path_through_a_link_is_never_followed()
    {
        var outside = Path.Combine(Path.GetDirectoryName(_root)!, Path.GetFileName(_root) + "-linked");
        Directory.CreateDirectory(outside);
        try
        {
            File.WriteAllText(Path.Combine(outside, "foo.docx"), "x");
            Directory.CreateSymbolicLink(Path.Combine(_root, "lnk"), outside);
            Write("A.Report.al", Report("./lnk/FOO.docx"));

            LayoutPathCaseRepair.Repair(_root).Should().BeEmpty();
            File.Exists(Path.Combine(outside, "FOO.docx")).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void A_segment_that_exists_as_a_file_leaves_the_path_to_the_compiler()
    {
        Write("src/Layouts", "not a folder");
        Write("src/LAYOUTS/X.docx", "word");
        Write("src/A.Report.al", Report("./src/Layouts/X.docx"));

        var act = () => LayoutPathCaseRepair.Repair(_root);

        act.Should().NotThrow().Which.Should().BeEmpty();
    }
}
