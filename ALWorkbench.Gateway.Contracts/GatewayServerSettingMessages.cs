using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ALWorkbench.Gateway.Contracts;

/// <summary>
/// The parameters of a <c>change-server-setting</c> command (#1796): the tier, the setting's
/// key, the value AL Workbench showed the person (<see cref="Expected"/>), the value to set,
/// and whether to restart the tier afterwards. The gateway changes nothing when the tier's
/// value is no longer <see cref="Expected"/>, when its policy file does not name the key under
/// the tier's <c>change_settings</c>, or when the key or the value holds a secret. See
/// <c>.design/on-prem-gateway.md</c>, "Changing server settings, as built".
/// </summary>
public sealed record GatewayServerSettingParameters
{
    public const string KeyParameter = "key";
    public const string ExpectedParameter = "expected";
    public const string ValueParameter = "value";
    public const string RestartParameter = "restart";

    /// <summary>The longest value AL Workbench sends; the same limit the inventory cuts values at.</summary>
    public const int MaxValueChars = GatewayInventoryLimits.MaxTextChars;

    /// <summary>The longest key; Business Central's are well under this.</summary>
    public const int MaxKeyChars = 100;

    public string Machine { get; init; } = string.Empty;

    public string Instance { get; init; } = string.Empty;

    public string Key { get; init; } = string.Empty;

    /// <summary>The value as AL Workbench last read it, empty for an empty setting.</summary>
    public string Expected { get; init; } = string.Empty;

    /// <summary>The value to set, empty to clear it.</summary>
    public string Value { get; init; } = string.Empty;

    /// <summary>Restart the tier afterwards, so the change takes effect. Off unless asked.</summary>
    public bool Restart { get; init; }

    public JsonObject ToParameters() => new()
    {
        [GatewayCommandParameters.Machine] = Machine,
        [GatewayCommandParameters.Instance] = Instance,
        [KeyParameter] = Key,
        [ExpectedParameter] = Expected,
        [ValueParameter] = Value,
        [RestartParameter] = Restart,
    };

    /// <summary>
    /// The key, expected value, new value and restart flag of a command, or why they cannot
    /// be read. The values may be empty strings but must be strings: a missing or mistyped one
    /// refuses the command rather than reading as empty, so a malformed command never clears a
    /// setting.
    /// </summary>
    public static GatewayServerSettingParameters? From(JsonObject? parameters, out string? problem)
    {
        parameters ??= new JsonObject();
        string? found = null;
        string? Text(string name, bool allowEmpty)
        {
            if (parameters[name] is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
            {
                found ??= $"The command's '{name}' is missing or is not text.";
                return null;
            }
            var text = value.GetValue<string>();
            if (!allowEmpty && string.IsNullOrWhiteSpace(text))
            {
                found ??= $"The command's '{name}' is empty.";
                return null;
            }
            return text;
        }
        var machine = Text(GatewayCommandParameters.Machine, allowEmpty: false);
        var instance = Text(GatewayCommandParameters.Instance, allowEmpty: false);
        var key = Text(KeyParameter, allowEmpty: false);
        var expected = Text(ExpectedParameter, allowEmpty: true);
        var value = Text(ValueParameter, allowEmpty: true);
        var restart = false;
        if (parameters[RestartParameter] is { } restartNode)
        {
            if (restartNode.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
            {
                found ??= "The command says whether to restart the service tier in a form the gateway does not read.";
            }
            else
            {
                restart = restartNode.GetValue<bool>();
            }
        }
        problem = found;
        if (problem is not null || machine is null || instance is null || key is null || expected is null || value is null) return null;
        problem = Problem(key, value) ?? Problem(key, expected);
        if (problem is not null) return null;
        return new GatewayServerSettingParameters
        {
            Machine = machine.Trim(),
            Instance = instance.Trim(),
            Key = key.Trim(),
            Expected = expected,
            Value = value,
            Restart = restart,
        };
    }

    /// <summary>
    /// Why <paramref name="value"/> cannot be set on <paramref name="key"/>, or null. Both
    /// sides apply it: a key is letters and digits only (Business Central's keys are
    /// PascalCase words), a value is one line with no space at either end, and neither may hold a secret.
    /// </summary>
    public static string? Problem(string key, string value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        var trimmed = key.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxKeyChars || !trimmed.All(char.IsAsciiLetterOrDigit) || !char.IsAsciiLetter(trimmed[0]))
        {
            return $"'{Cap(trimmed)}' is not the name of a server setting.";
        }
        // Shorter than the inventory's cap, so a value set here can be shown whole and changed again.
        if (value.Length >= MaxValueChars)
        {
            return $"The value must be shorter than {MaxValueChars} characters.";
        }
        if (value.Any(char.IsControl))
        {
            return "The value must be one line of text.";
        }
        // The inventory trims what it reads, so such a value would never match what is shown.
        if (value.Length > 0 && (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1])))
        {
            return "The value must not start or end with a space.";
        }
        if (GatewayServerSettingSecrets.IsSecret(trimmed))
        {
            return $"{trimmed} holds a secret, and AL Workbench never changes secrets.";
        }
        if (GatewayServerSettingSecrets.IsSecret(trimmed, value))
        {
            return "The value looks like it holds a password or a key, and AL Workbench never sends secrets to a service tier.";
        }
        return null;
    }

    private static string Cap(string text) => text.Length > 60 ? text[..60] + "..." : text;
}

/// <summary>How a <c>change-server-setting</c> command went (#1796).</summary>
public sealed record GatewayServerSettingResult
{
    public const int CurrentSchema = 1;

    [JsonPropertyName("schema")]
    public int Schema { get; init; } = CurrentSchema;

    [JsonPropertyName("key")]
    public string Key { get; init; } = string.Empty;

    /// <summary>The value the tier had before, as the gateway read it just before changing it.</summary>
    [JsonPropertyName("before")]
    public string? Before { get; init; }

    /// <summary>The value the tier has now, read back after the change (or the one it kept).</summary>
    [JsonPropertyName("after")]
    public string? After { get; init; }

    /// <summary>True when the setting was written.</summary>
    [JsonPropertyName("changed")]
    public bool Changed { get; init; }

    /// <summary>
    /// True when nothing was written because the tier's value was no longer the one AL
    /// Workbench showed; <see cref="Before"/> carries the value found.
    /// </summary>
    [JsonPropertyName("conflict")]
    public bool Conflict { get; init; }

    /// <summary>How the restart went, when one was asked for and the setting was written.</summary>
    [JsonPropertyName("restart")]
    public GatewayServiceTierResult? Restart { get; init; }

    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public JsonObject ToJson() => JsonSerializer.SerializeToNode(this, Options)!.AsObject();

    /// <summary>Reads a result back; null when it is not one.</summary>
    public static GatewayServerSettingResult? FromJson(JsonObject? result)
    {
        if (result is null) return null;
        try
        {
            return result.Deserialize<GatewayServerSettingResult>(Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
