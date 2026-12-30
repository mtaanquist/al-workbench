using ALDevToolbox.Services.ObjectExplorer.Import;
using ALDevToolbox.Services.ObjectExplorer.Projects;
using AwesomeAssertions;

namespace ALDevToolbox.Tests.ObjectExplorer;

public sealed class DotNetAssemblyProbingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dotnet-probing-" + Guid.NewGuid().ToString("N"));

    public DotNetAssemblyProbingTests() => Directory.CreateDirectory(_root);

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

    [Fact]
    public void A_dotnet_block_is_found_whatever_its_letter_case_and_brace_placement()
    {
        Write("app/src/codeunits/DotNet.al", "// types\nDotNet\n{\n    assembly(\"System.Data\") { }\n}\n");

        DotNetAssemblyProbing.DeclaresDotNet(Path.Combine(_root, "app")).Should().BeTrue();
    }

    [Fact]
    public void A_variable_of_a_dotnet_type_is_not_a_dotnet_block()
    {
        Write("app/src/Cu.al", "codeunit 50100 X\n{\n    var\n        Conn: DotNet SqlConnection;\n}\n");

        DotNetAssemblyProbing.DeclaresDotNet(Path.Combine(_root, "app")).Should().BeFalse();
    }

    [Fact]
    public void A_nested_extensions_dotnet_block_is_not_the_outer_ones()
    {
        Write("app/nested/app.json", "{}");
        Write("app/nested/src/DotNet.al", "dotnet\n{\n}\n");

        DotNetAssemblyProbing.DeclaresDotNet(Path.Combine(_root, "app")).Should().BeFalse();
        DotNetAssemblyProbing.DeclaresDotNet(Path.Combine(_root, "app", "nested")).Should().BeTrue();
    }

    [Fact]
    public void The_netpackages_folders_of_the_extension_and_the_repository_are_found_in_any_letter_case()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".netpackages"));
        Directory.CreateDirectory(Path.Combine(_root, "app", ".NetPackages"));
        Directory.CreateDirectory(Path.Combine(_root, "app", "src"));

        DotNetAssemblyProbing.NetPackagesFolders(Path.Combine(_root, "app"), _root).Should().BeEquivalentTo(
            [Path.Combine(_root, "app", ".NetPackages"), Path.Combine(_root, ".netpackages")]);
    }

    [Theory]
    [InlineData("OnPrem", "16.0", "18.1.43.24897", true)]
    [InlineData("onprem", null, "18.1.43.24897", true)]
    [InlineData("OnPrem", "17.0", "30.0.47.38153-beta", false)]
    [InlineData("OnPrem", "16", "18.1.43.24897", true)]
    [InlineData("OnPrem", "18.0", "18.1.43.24897", false)]
    [InlineData("Cloud", "16.0", "18.1.43.24897", false)]
    [InlineData(null, "16.0", "18.1.43.24897", false)]
    [InlineData("OnPrem", "16.0", "17.0.34.45391", false)]
    [InlineData("OnPrem", "16.0", "(pinned path)", false)]
    public void Only_an_on_premises_extension_the_older_compiler_can_build_falls_back_from_compiler_18(
        string? target, string? runtime, string compilerVersion, bool expected)
    {
        var manifest = new AppJsonManifest("app", "CRONUS App", "CRONUS", "1.0.0.0", "22.0.0.0", null, runtime, [], target);
        var compiler = new AlCompilerInfo("/alc/alc.dll", true, compilerVersion);

        DotNetAssemblyProbing.NeedsFrameworkAssemblyCompiler(manifest, compiler).Should().Be(expected);
    }
}
