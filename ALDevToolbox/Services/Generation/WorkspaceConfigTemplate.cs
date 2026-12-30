using System.Text.RegularExpressions;

namespace ALDevToolbox.Services.Generation;

/// <summary>
/// Reads and rewrites the template a workspace's <c>workspace.aldt.toml</c> names,
/// touching nothing else in the file. A text edit rather than a parse and re-serialise,
/// because the file is the repository's own: a comment or a key a later version added
/// must survive a template change. Only the <c>[workspace]</c> table's
/// <c>template = "..."</c> line counts; a file made for a single extension has none.
/// </summary>
public static partial class WorkspaceConfigTemplate
{
    /// <summary>The template the file's <c>[workspace]</c> table names, or null when it names none.</summary>
    public static string? Read(string toml)
    {
        foreach (var (line, _) in WorkspaceTemplateLines(toml))
        {
            return TemplateLine().Match(line).Groups["key"].Value;
        }
        return null;
    }

    /// <summary>
    /// The file with its <c>[workspace]</c> template set to <paramref name="templateKey"/>,
    /// or null when the file has no such line to change.
    /// </summary>
    public static string? Write(string toml, string templateKey)
    {
        var lines = toml.Split('\n');
        foreach (var (line, index) in WorkspaceTemplateLines(toml))
        {
            var match = TemplateLine().Match(line);
            var carriageReturn = line.EndsWith('\r') ? "\r" : string.Empty;
            var comment = match.Groups["comment"].Success ? " " + match.Groups["comment"].Value : string.Empty;
            lines[index] = $"{match.Groups["indent"].Value}template = \"{templateKey}\"{comment}{carriageReturn}";
            return string.Join('\n', lines);
        }
        return null;
    }

    private static IEnumerable<(string Line, int Index)> WorkspaceTemplateLines(string toml)
    {
        var lines = toml.Split('\n');
        var inWorkspace = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var header = HeaderLine().Match(lines[i]);
            if (header.Success)
            {
                inWorkspace = header.Groups["name"].Value.Trim() == "workspace";
                continue;
            }
            if (inWorkspace && TemplateLine().IsMatch(lines[i])) yield return (lines[i], i);
        }
    }

    [GeneratedRegex(@"^\s*\[{1,2}(?<name>[^\[\]]+)\]{1,2}\s*(#.*)?\r?$")]
    private static partial Regex HeaderLine();

    [GeneratedRegex(@"^(?<indent>\s*)template\s*=\s*""(?<key>[^""\\]*)""\s*(?<comment>#[^\r]*)?\r?$")]
    private static partial Regex TemplateLine();
}
