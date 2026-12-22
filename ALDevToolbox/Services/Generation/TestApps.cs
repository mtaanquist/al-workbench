using ALDevToolbox.Domain.ValueObjects;

namespace ALDevToolbox.Services.Generation;

/// <summary>
/// The test app the generator puts beside an extension when asked (#1889, and
/// #1888 for an existing repository): its folder and name, and the Microsoft
/// test libraries it depends on. One place, so a new workspace and a repository
/// that gains test apps later lay them out the same way. See
/// <c>.design/generation-engine.md</c>, "Test apps".
/// </summary>
public static class TestApps
{
    /// <summary>
    /// Microsoft's test libraries every generated test app depends on, at the
    /// extension's application version: Library Assert for assertions and Any
    /// for random test data. The ids are the ones the build recognises a test
    /// app by (<c>AppJsonManifestParser.IsTestApp</c>).
    /// </summary>
    public static readonly IReadOnlyList<(string Id, string Name)> Libraries =
    [
        ("dd0be2ea-f733-4d65-bb34-a28f4624fb14", "Library Assert"),
        ("e7320ebb-08b3-4406-b1ec-b4927d3e280b", "Any"),
    ];

    /// <summary>
    /// Where test app object ids come from (Mads, 2026-12-22): a range of their own,
    /// apart from the shipped extensions', so test code never takes an id shippable
    /// code might want. Each test app takes the next slice of it.
    /// </summary>
    public const int IdRangeFrom = 60000;

    /// <summary>The end of <see cref="IdRangeFrom"/>'s range.</summary>
    public const int IdRangeTo = 69999;

    /// <summary>The publisher of <see cref="Libraries"/>.</summary>
    public const string LibraryPublisher = "Microsoft";

    /// <summary>
    /// The folder beside <paramref name="extensionFolder"/>: "Core Tests", or
    /// "CoreTests", "core-tests", "core_tests" when the organisation names folders
    /// that way, so the pair reads like the rest of the workspace.
    /// </summary>
    public static string FolderFor(string extensionFolder, NamingStyle style) => style switch
    {
        NamingStyle.PascalCase or NamingStyle.CamelCase => extensionFolder + "Tests",
        NamingStyle.Lowercase => extensionFolder + "tests",
        NamingStyle.KebabCase => extensionFolder + "-tests",
        NamingStyle.SnakeCase => extensionFolder + "_tests",
        _ => extensionFolder + " Tests",
    };

    /// <summary>The test app's name: the extension's, with " Tests" after it ("CRONUS Core Tests").</summary>
    public static string NameFor(string extensionName) => extensionName + " Tests";
}
