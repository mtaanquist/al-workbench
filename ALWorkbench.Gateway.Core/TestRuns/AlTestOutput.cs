using System.Text.Json;
using ALWorkbench.Gateway.Contracts;

namespace ALWorkbench.Gateway.Core.TestRuns;

/// <summary>What <c>al runtests</c> printed, read: one entry per test method.</summary>
public sealed record AlTestSummary(IReadOnlyList<GatewayTestResult> Results);

/// <summary>
/// Reads the JSON <c>al runtests</c> prints: a summary object (<c>success</c>,
/// <c>passed</c>, <c>failed</c>, <c>skipped</c>, <c>total</c>) with one entry per method in
/// <c>results</c> (<c>codeunitId</c>, <c>methodName</c>, <c>status</c>, <c>output</c>,
/// <c>durationMs</c>). Names are matched ignoring case, and a status may come as its word
/// or its number, because the tool's own serializer settings are not documented.
/// </summary>
public static class AlTestOutput
{
    /// <summary>The summary, or null when the output holds none.</summary>
    public static AlTestSummary? Read(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        foreach (var candidate in Candidates(output))
        {
            try
            {
                using var document = JsonDocument.Parse(candidate);
                if (document.RootElement.ValueKind == JsonValueKind.Object && Property(document.RootElement, "results") is { ValueKind: JsonValueKind.Array } results)
                {
                    return new AlTestSummary(results.EnumerateArray().Select(ReadOne).OfType<GatewayTestResult>().ToList());
                }
            }
            catch (JsonException)
            {
                // Not this one; the tool may print lines before its JSON.
            }
        }
        return null;
    }

    /// <summary>The whole output first, then from each line that opens an object to the last closing brace.</summary>
    private static IEnumerable<string> Candidates(string output)
    {
        yield return output.Trim();
        var end = output.LastIndexOf('}');
        if (end < 0) yield break;
        var index = 0;
        while ((index = output.IndexOf('{', index)) >= 0 && index < end)
        {
            if (index == 0 || output[index - 1] == '\n') yield return output[index..(end + 1)];
            index++;
        }
    }

    private static GatewayTestResult? ReadOne(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var codeunit = Property(item, "codeunitId") is { ValueKind: JsonValueKind.Number } c && c.TryGetInt32(out var id) ? id : 0;
        var method = Property(item, "methodName") is { ValueKind: JsonValueKind.String } m ? m.GetString() ?? string.Empty : string.Empty;
        if (codeunit == 0 && method.Length == 0) return null;
        var status = Property(item, "status") switch
        {
            { ValueKind: JsonValueKind.String } s => s.GetString()?.ToLowerInvariant() switch
            {
                "passed" or "success" => GatewayTestStatuses.Passed,
                "skipped" => GatewayTestStatuses.Skipped,
                _ => GatewayTestStatuses.Failed,
            },
            // The enum's order: Passed, Failed, Skipped.
            { ValueKind: JsonValueKind.Number } n when n.TryGetInt32(out var number) => number switch
            {
                0 => GatewayTestStatuses.Passed,
                2 => GatewayTestStatuses.Skipped,
                _ => GatewayTestStatuses.Failed,
            },
            _ => GatewayTestStatuses.Failed,
        };
        var message = Property(item, "output") is { ValueKind: JsonValueKind.String } o ? o.GetString() : null;
        if (string.IsNullOrWhiteSpace(message)) message = null;
        else if (message.Length > GatewayRunTestsLimits.MaxMessageLength) message = message[..GatewayRunTestsLimits.MaxMessageLength];
        var duration = Property(item, "durationMs") is { ValueKind: JsonValueKind.Number } d && d.TryGetInt64(out var ms) ? ms : 0;
        return new GatewayTestResult
        {
            CodeunitId = codeunit,
            Method = method,
            Status = status,
            Message = message,
            DurationMs = Math.Max(0, duration),
        };
    }

    private static JsonElement? Property(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        }
        return null;
    }
}
