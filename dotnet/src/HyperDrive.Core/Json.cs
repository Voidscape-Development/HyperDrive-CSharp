using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace HyperDrive.Core;

/// <summary>JSON as the program state, the settings and the web server use it.</summary>
public static class Json
{
    /// <summary>Non-ASCII written as is (like orjson), NaN and infinities never fail.</summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    public static readonly JsonSerializerOptions Indented = new(Options) { WriteIndented = true };

    public static string Serialize(JsonNode? node) => node?.ToJsonString(Options) ?? "null";

    /// <summary>A node for any value: a JsonNode as is, anything else serialized.</summary>
    public static JsonNode? ToNode(object? value) =>
        value as JsonNode ?? (value is null ? null : JsonSerializer.SerializeToNode(value, Options));

    /// <summary>Any JSON number as a double (GetValue&lt;double&gt;() fails on a node made from an
    /// int), or null for anything else.</summary>
    public static double? Number(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number
            ? double.Parse(v.ToJsonString(Options), System.Globalization.CultureInfo.InvariantCulture) : null;

    /// <summary>Python's bool() of a JSON value: false for null, false, 0, "", {} and [].</summary>
    public static bool Truthy(JsonNode? node) => node switch
    {
        null => false,
        JsonObject o => o.Count > 0,
        JsonArray a => a.Count > 0,
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.False or JsonValueKind.Null => false,
            JsonValueKind.String => v.GetValue<string>() != "",
            JsonValueKind.Number => Number(v) != 0,
            _ => true,
        },
        _ => true,
    };

    /// <summary>A JSON body or socket message as an object ({} when it isn't one).</summary>
    public static JsonObject ParseObject(string? text)
    {
        try { return string.IsNullOrEmpty(text) ? [] : JsonNode.Parse(text) as JsonObject ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>A message that may be a JSON string, or an object already.</summary>
    public static JsonObject ParseObject(JsonNode? message) => message switch
    {
        JsonObject o => o,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => ParseObject(v.GetValue<string>()),
        _ => [],
    };

    /// <summary>True if a and b are the same to whoever reads them as JSON, or as the
    /// exported files: 1, 1.0 and true aren't.</summary>
    public static bool SameValue(JsonNode? a, JsonNode? b) => (a, b) switch
    {
        (null, null) => true,
        (JsonObject x, JsonObject y) => x.Count == y.Count
            && x.All(p => y.TryGetPropertyValue(p.Key, out var v) && SameValue(p.Value, v)),
        (JsonArray x, JsonArray y) => x.Count == y.Count && x.Zip(y).All(p => SameValue(p.First, p.Second)),
        (JsonValue x, JsonValue y) => x.GetValueKind() == y.GetValueKind() && ScalarText(x) == ScalarText(y),
        _ => false,
    };

    static string ScalarText(JsonValue v) =>
        v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : NumberText(v);

    /// <summary>A number as Python writes it: floats always with a decimal point.</summary>
    static string NumberText(JsonValue v)
    {
        var text = v.ToJsonString(Options);
        if (v.TryGetValue(out JsonElement _)) return text;
        var isFloat = v.TryGetValue(out double _) || v.TryGetValue(out float _);
        return isFloat && !text.Any(c => c is '.' or 'e' or 'E' or 'N' or 'I') ? text + ".0" : text;
    }

    /// <summary>What Python's str() gives for the value: the text exported to out/.</summary>
    public static string PyText(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : PyRepr(node);

    static string PyRepr(JsonNode? node) => node switch
    {
        null => "None",
        JsonObject o => "{" + string.Join(", ", o.Select(p => PyString(p.Key) + ": " + PyRepr(p.Value))) + "}",
        JsonArray a => "[" + string.Join(", ", a.Select(PyRepr)) + "]",
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.True => "True",
            JsonValueKind.False => "False",
            JsonValueKind.String => PyString(v.GetValue<string>()),
            _ => NumberText(v),
        },
        _ => node.ToJsonString(Options),
    };

    static string PyString(string s)
    {
        var quote = s.Contains('\'') && !s.Contains('"') ? '"' : '\'';
        var b = new StringBuilder().Append(quote);
        foreach (var c in s)
            b.Append(c switch
            {
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ when c == quote => "\\" + c,
                _ => c.ToString(),
            });
        return b.Append(quote).ToString();
    }
}

/// <summary>Values at dotted paths ("score.1.team.1"), as DictHelper.py.</summary>
public static class JsonPath
{
    /// <summary>False when a key on the way is missing or its parent isn't an object.
    /// A key holding null is found, with null.</summary>
    public static bool TryGet(JsonNode? root, string key, out JsonNode? value)
    {
        value = root;
        foreach (var k in key.Split('.'))
            if (value is not JsonObject o || !o.TryGetPropertyValue(k, out value))
            {
                value = null;
                return false;
            }
        return true;
    }

    public static JsonNode? Get(JsonNode? root, string key, JsonNode? fallback = null) =>
        TryGet(root, key, out var value) ? value : fallback;

    /// <summary>Creates the objects on the way; a value on the way that isn't one is replaced.</summary>
    public static void Set(JsonObject root, string key, JsonNode? value)
    {
        var keys = key.Split('.');
        foreach (var k in keys[..^1])
        {
            if (root[k] is not JsonObject child) root[k] = child = [];
            root = child;
        }
        root[keys[^1]] = value;
    }

    /// <summary>Creates missing objects on the way; a value on the way that isn't one is left as is.</summary>
    public static void Unset(JsonObject root, string key)
    {
        var keys = key.Split('.');
        foreach (var k in keys[..^1])
        {
            if (!root.TryGetPropertyValue(k, out var child)) root[k] = child = new JsonObject();
            if (child is not JsonObject o) return;
            root = o;
        }
        root.Remove(keys[^1]);
    }
}
