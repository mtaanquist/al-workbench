using System.IO.Compression;
using System.Text;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using AwesomeAssertions;

namespace ALDevToolbox.Tests.ObjectExplorer;

/// <summary>#1921: what a shared extension's build keeps of an app's folder for New Workspace to copy.</summary>
public sealed class SharedExtensionSourceTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("shared-source-");

    public void Dispose() => _dir.Delete(recursive: true);

    private void Write(string relative, string content = "x")
    {
        var path = Path.Combine(_dir.FullName, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public void The_folder_is_kept_without_symbols_build_output_or_a_nested_app()
    {
        Write("app.json", "{}");
        Write("src/Profile.Codeunit.al", "codeunit 70000 Profile { }");
        Write("Translations/Profiles.da-DK.xlf");
        Write(".alpackages/Microsoft_System.app");
        Write(".snapshots/x.snap");
        Write("CRONUS_Profiles_1.0.0.0.app");
        Write(".git/config");
        Write("Test/app.json", "{}");
        Write("Test/src/ProfileTest.Codeunit.al");

        // The test app is not among the build's apps: the build skips test apps, and the
        // copy leaves out any subfolder that holds an app.json of its own.
        var (zip, refusal) = SharedExtensionSource.Capture(_dir.FullName, [_dir.FullName]);

        refusal.Should().BeNull();
        var files = SharedExtensionSource.Read(zip!);
        files.Select(f => f.Path).Should().Equal("Translations/Profiles.da-DK.xlf", "app.json", "src/Profile.Codeunit.al");
        Encoding.UTF8.GetString(files.Single(f => f.Path == "src/Profile.Codeunit.al").Content).Should().Be("codeunit 70000 Profile { }");
    }

    [Fact]
    public void An_app_at_the_repository_root_leaves_the_repositorys_own_set_up_behind()
    {
        Write("app.json", "{}");
        Write("src/Profile.Codeunit.al");
        Write(".github/workflows/build.yaml");
        Write(".AL-Go/settings.json");
        Write("Profiles.code-workspace");

        var (zip, _) = SharedExtensionSource.Capture(_dir.FullName, [], atRepositoryRoot: true);

        SharedExtensionSource.Read(zip!).Select(f => f.Path).Should().Equal("app.json", "src/Profile.Codeunit.al");
    }

    [Fact]
    public void The_shared_extensions_editor_set_up_is_left_out_at_any_depth()
    {
        Write("app.json", "{}");
        Write("src/Profile.Codeunit.al");
        Write(".vscode/launch.json", "{\"tenant\": \"their-tenant\"}");
        Write(".VSCode/settings.json");
        Write("src/.vscode/settings.json");

        var (zip, _) = SharedExtensionSource.Capture(_dir.FullName, []);

        SharedExtensionSource.Read(zip!).Select(f => f.Path).Should().Equal("app.json", "src/Profile.Codeunit.al");
    }

    [Fact]
    public void A_folder_past_the_size_limit_keeps_nothing_and_says_why()
    {
        Write("app.json", "{}");
        File.WriteAllBytes(Path.Combine(_dir.FullName, "big.bin"), new byte[SharedExtensionSource.MaxTotalBytes + 1]);

        var (zip, refusal) = SharedExtensionSource.Capture(_dir.FullName, []);

        zip.Should().BeNull();
        refusal.Should().Contain("50 MB");
    }

    [Fact]
    public void A_zip_entry_outside_the_folder_is_refused()
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            archive.CreateEntry("../escape.al");
        }

        var read = () => SharedExtensionSource.Read(stream.ToArray());

        read.Should().Throw<InvalidDataException>();
    }

    [Theory]
    [InlineData("src/Profiles", "CRONUS Profiles", "Profiles")]
    [InlineData("", "CRONUS Profiles", "CRONUSProfiles")]
    [InlineData("App", "CRONUS Profiles", "CRONUSProfiles")]
    [InlineData("", "---", "SharedExtension")]
    public void The_copy_is_named_after_its_folder_or_else_its_app(string folder, string appName, string expected) =>
        SharedExtensionSource.FolderName(folder, appName).Should().Be(expected);
}
