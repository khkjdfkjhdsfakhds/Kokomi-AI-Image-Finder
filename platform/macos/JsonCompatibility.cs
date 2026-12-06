using System;
using System.Collections.Generic;
using System.Text.Json;

// Keep the legacy public-field and untyped dictionary/array shapes used by the cache and API.
namespace System.Web.Script.Serialization;

internal sealed class JavaScriptSerializer
{
    public int MaxJsonLength { get; set; } = int.MaxValue;
    public int RecursionLimit { get; set; } = 200;

    public string Serialize(object value) => JsonSerializer.Serialize(value, FieldOptions);

    public T Deserialize<T>(string json)
    {
        json = StripBom(json);
        CheckLength(json);
        return JsonSerializer.Deserialize<T>(json, FieldOptions);
    }

    public object DeserializeObject(string json)
    {
        json = StripBom(json);
        CheckLength(json);
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = RecursionLimit });
        return ReadValue(document.RootElement);
    }

    private static string StripBom(string json)
    {
        if (json == null) throw new ArgumentNullException(nameof(json));
        return json.Length > 0 && json[0] == '\uFEFF' ? json.TrimStart('\uFEFF') : json;
    }

    private static readonly JsonSerializerOptions FieldOptions = new()
    {
        IncludeFields = true,
        PropertyNameCaseInsensitive = true,
        MaxDepth = 200,
        Encoder = Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private void CheckLength(string json)
    {
        if (json.Length > MaxJsonLength) throw new ArgumentException("JSON exceeds the configured length limit.");
    }

    private static object ReadValue(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                var fields = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var field in value.EnumerateObject()) fields[field.Name] = ReadValue(field.Value);
                return fields;
            case JsonValueKind.Array:
                var items = new object[value.GetArrayLength()];
                int index = 0;
                foreach (var item in value.EnumerateArray()) items[index++] = ReadValue(item);
                return items;
            case JsonValueKind.String: return value.GetString();
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.Number:
                if (value.TryGetInt32(out int small)) return small;
                if (value.TryGetInt64(out long whole)) return whole;
                if (value.TryGetDecimal(out decimal precise)) return precise;
                return value.GetDouble();
            default: return null;
        }
    }
}
