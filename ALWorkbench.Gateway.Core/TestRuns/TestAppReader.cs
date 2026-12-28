using System.IO.Compression;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using ALWorkbench.Gateway.Core.PublishInstall;

namespace ALWorkbench.Gateway.Core.TestRuns;

/// <summary>An app another app depends on, as its manifest names it.</summary>
public sealed record AppDependency(Guid Id, string Name, string Publisher);

/// <summary>A codeunit with <c>Subtype = Test</c>.</summary>
public sealed record TestCodeunit(int Id, string Name);

/// <summary>
/// What a test run needs to know about an <c>.app</c> beyond who it is: the apps it
/// depends on (so the test framework apps it needs can be published first) and, for a
/// test app, its test codeunits (so <c>al runtests</c> can be told what to run). Read from
/// the file itself, never from what the command says.
/// </summary>
public static class TestAppReader
{
    /// <summary>The largest symbol file read. A test app's is a few megabytes at most.</summary>
    public const long MaxSymbolBytes = 256L * 1024 * 1024;

    public static IReadOnlyList<AppDependency> Dependencies(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return AppFile.ReadPackage(stream, archive =>
        {
            var manifest = archive.Entries.FirstOrDefault(e => string.Equals(e.FullName, "NavxManifest.xml", StringComparison.OrdinalIgnoreCase))
                ?? throw new AppFileException("Its package has no NavxManifest.xml.");
            if (manifest.Length > AppFile.MaxManifestBytes) throw new AppFileException("Its NavxManifest.xml is far larger than a manifest is.");
            XDocument document;
            try
            {
                using var content = manifest.Open();
                using var reader = XmlReader.Create(content, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = AppFile.MaxManifestBytes,
                });
                document = XDocument.Load(reader);
            }
            catch (XmlException ex)
            {
                throw new AppFileException($"Its NavxManifest.xml could not be read: {ex.Message}");
            }
            var ns = document.Root?.GetDefaultNamespace() ?? XNamespace.None;
            var list = new List<AppDependency>();
            foreach (var dependency in document.Root?.Element(ns + "Dependencies")?.Elements(ns + "Dependency") ?? [])
            {
                // Older manifests spell the id AppId.
                var idText = dependency.Attribute("Id")?.Value ?? dependency.Attribute("AppId")?.Value;
                if (!Guid.TryParse(idText, out var id)) continue;
                list.Add(new AppDependency(id, dependency.Attribute("Name")?.Value ?? string.Empty, dependency.Attribute("Publisher")?.Value ?? string.Empty));
            }
            return (IReadOnlyList<AppDependency>)list;
        });
    }

    /// <summary>
    /// The app's codeunits whose <c>Subtype</c> is <c>Test</c>, from its
    /// <c>SymbolReference.json</c>, in id order. Empty when the app has none or no symbols.
    /// </summary>
    public static IReadOnlyList<TestCodeunit> TestCodeunits(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return AppFile.ReadPackage(stream, ReadTestCodeunits);
    }

    private static IReadOnlyList<TestCodeunit> ReadTestCodeunits(ZipArchive archive)
    {
        var symbols = archive.Entries.FirstOrDefault(e => string.Equals(e.FullName, "SymbolReference.json", StringComparison.OrdinalIgnoreCase));
        if (symbols is null) return [];
        if (symbols.Length > MaxSymbolBytes) throw new AppFileException("Its SymbolReference.json is too large to read.");
        JsonDocument document;
        try
        {
            using var content = symbols.Open();
            using var buffer = new MemoryStream();
            content.CopyTo(buffer);
            var bytes = buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
            // The compiler writes it with a byte order mark.
            if (bytes.Span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) bytes = bytes[3..];
            document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 256 });
        }
        catch (JsonException ex)
        {
            throw new AppFileException($"Its SymbolReference.json could not be read: {ex.Message}");
        }
        using (document)
        {
            var found = new Dictionary<int, TestCodeunit>();
            Walk(document.RootElement, found);
            return found.Values.OrderBy(c => c.Id).ToList();
        }
    }

    /// <summary>Codeunits sit at the top and inside each namespace, which nest.</summary>
    private static void Walk(JsonElement node, Dictionary<int, TestCodeunit> found)
    {
        if (node.ValueKind != JsonValueKind.Object) return;
        if (node.TryGetProperty("Codeunits", out var codeunits) && codeunits.ValueKind == JsonValueKind.Array)
        {
            foreach (var codeunit in codeunits.EnumerateArray())
            {
                if (codeunit.ValueKind != JsonValueKind.Object
                    || !codeunit.TryGetProperty("Id", out var idNode) || !idNode.TryGetInt32(out var id)
                    || !IsTest(codeunit))
                {
                    continue;
                }
                var name = codeunit.TryGetProperty("Name", out var nameNode) && nameNode.ValueKind == JsonValueKind.String ? nameNode.GetString() ?? string.Empty : string.Empty;
                found.TryAdd(id, new TestCodeunit(id, name));
            }
        }
        if (node.TryGetProperty("Namespaces", out var namespaces) && namespaces.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in namespaces.EnumerateArray()) Walk(child, found);
        }
    }

    private static bool IsTest(JsonElement codeunit)
    {
        if (!codeunit.TryGetProperty("Properties", out var properties) || properties.ValueKind != JsonValueKind.Array) return false;
        foreach (var property in properties.EnumerateArray())
        {
            if (property.ValueKind == JsonValueKind.Object
                && property.TryGetProperty("Name", out var name) && name.ValueKind == JsonValueKind.String
                && string.Equals(name.GetString(), "Subtype", StringComparison.OrdinalIgnoreCase)
                && property.TryGetProperty("Value", out var value) && value.ValueKind == JsonValueKind.String
                && string.Equals(value.GetString(), "Test", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
