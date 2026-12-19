using System.Text.Json;

namespace Harness.Core.Commands;

/// <summary>
/// Strict reader of a command payload: required/optional typed fields and rejection of unknown fields.
/// Every problem becomes a Validation error that is returned to the model.
/// </summary>
public sealed class Payload
{
    private readonly JsonElement _root;
    private readonly HashSet<string> _known = new(StringComparer.Ordinal);

    /// <summary>The raw object; executors use it to build normalized payloads, never to skip validation.</summary>
    public JsonElement Root => _root;

    public Payload(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw HarnessException.Invalid("payload должен быть JSON-объектом.");
        _root = root;
    }

    public string Str(string name, int maxLength = 20000)
    {
        var value = OptStr(name, maxLength);
        return string.IsNullOrWhiteSpace(value) ? throw HarnessException.Invalid($"Поле {name} обязательно.") : value;
    }

    public string? OptStr(string name, int maxLength = 20000)
    {
        _known.Add(name);
        if (!_root.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
            return null;
        // Models often send a list of points where a text is expected (criteria, checks): lines of text are the same text.
        var s = v.ValueKind switch
        {
            JsonValueKind.String => v.GetString()!,
            JsonValueKind.Array or JsonValueKind.Object when AsLines(v) is { } lines => lines,
            _ => throw HarnessException.Invalid($"Поле {name} должно быть строкой."),
        };
        return s.Length > maxLength
            ? throw HarnessException.Invalid($"Поле {name} длиннее {maxLength} символов ({s.Length})." + (maxLength >= 4000
                ? " Большой текст передай артефактом (ShareArtifact), а здесь дай краткое содержание и artifactId." : ""))
            : s;
    }

    /// <summary>A list of points or a map "point: verdict" as plain lines; null when it holds anything but text.</summary>
    private static string? AsLines(JsonElement v)
    {
        static string? Scalar(JsonElement x) => x.ValueKind switch
        {
            JsonValueKind.String => x.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => x.GetRawText(),
            JsonValueKind.Array or JsonValueKind.Object => AsLines(x)?.Replace("\n", "; "),
            _ => null,
        };
        var lines = v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(Scalar).ToList()
            : v.EnumerateObject().Select(p => Scalar(p.Value) is { } value ? $"{p.Name}: {value}" : null).ToList();
        return lines.Any(l => l is null) ? null : string.Join("\n", lines);
    }

    /// <summary>
    /// Resolves a shortened identifier (a unique hex prefix of at least 8 characters, as people and models quote
    /// ids in text) among the objects visible to the agent. Null resolver or no unique match: a full GUID is required.
    /// </summary>
    public Func<string, Guid?>? ShortIds { get; init; }

    public Guid Id(string name) => ParseGuid(name, Str(name, 64));

    public Guid? OptId(string name) => OptStr(name, 64) is { } s ? ParseGuid(name, s) : null;

    private static readonly Dictionary<string, int> PriorityWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["lowest"] = -10, ["low"] = -5, ["normal"] = 0, ["medium"] = 0, ["high"] = 5, ["urgent"] = 8, ["critical"] = 10, ["highest"] = 10,
        ["низкий"] = -5, ["обычный"] = 0, ["средний"] = 0, ["нормальный"] = 0, ["высокий"] = 5, ["срочный"] = 8, ["критический"] = 10,
    };

    /// <summary>Priority -10..10; a word (low, high, срочный) or a number in a string is taken as meant, not rejected.</summary>
    public int OptPriority(string name)
    {
        _known.Add(name);
        if (!_root.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
            return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n is >= -10 and <= 10)
            return n;
        if (v.ValueKind == JsonValueKind.String && v.GetString() is { } text)
        {
            if (int.TryParse(text, out var parsed) && parsed is >= -10 and <= 10)
                return parsed;
            if (PriorityWords.TryGetValue(text.Trim(), out var word))
                return word;
        }
        throw HarnessException.Invalid($"Поле {name}: целое число -10..10 или слово low/normal/high/urgent.");
    }

    public int OptInt(string name, int fallback, int min, int max)
    {
        _known.Add(name);
        if (!_root.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
            return fallback;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var n) || n < min || n > max)
            throw HarnessException.Invalid($"Поле {name} должно быть целым числом {min}..{max}.");
        return n;
    }

    public long OptLong(string name, long fallback, long min, long max)
    {
        _known.Add(name);
        if (!_root.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
            return fallback;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out var n) || n < min || n > max)
            throw HarnessException.Invalid($"Поле {name} должно быть целым числом {min}..{max}.");
        return n;
    }

    public IReadOnlyList<string> OptStrings(string name, int maxCount, int maxLength = 1000)
    {
        _known.Add(name);
        if (!_root.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
            return [];
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() > maxCount)
            throw HarnessException.Invalid($"Поле {name} должно быть массивом строк (не более {maxCount}).");
        return v.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String && e.GetString()!.Length is > 0 and var n && n <= maxLength
            ? e.GetString()! : throw HarnessException.Invalid($"Поле {name} должно содержать непустые строки.")).ToList();
    }

    public IReadOnlyList<Guid> Ids(string name, int maxCount = 50)
    {
        _known.Add(name);
        if (!_root.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
            return [];
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() > maxCount)
            throw HarnessException.Invalid($"Поле {name} должно быть массивом идентификаторов (не более {maxCount}).");
        return v.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String
            ? ParseGuid(name, e.GetString()!)
            : throw HarnessException.Invalid($"Поле {name} должно содержать строки-идентификаторы.")).ToList();
    }

    public string Enum(string name, params string[] allowed)
    {
        var value = Str(name, 64);
        return allowed.Contains(value, StringComparer.Ordinal)
            ? value
            : throw HarnessException.Invalid($"Поле {name}: допустимо {string.Join(", ", allowed)}.");
    }

    /// <summary>Typed nested object or array; the options decide how strictly unknown members are treated.</summary>
    public T Obj<T>(string name, JsonSerializerOptions options)
    {
        _known.Add(name);
        if (!_root.TryGetProperty(name, out var v) || v.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            throw HarnessException.Invalid($"Поле {name} обязательно (объект или массив).");
        try
        {
            return v.Deserialize<T>(options) ?? throw HarnessException.Invalid($"Поле {name} пустое.");
        }
        catch (JsonException ex)
        {
            throw HarnessException.Invalid($"Поле {name} не соответствует схеме: {ex.Message}");
        }
    }

    public bool OptBool(string name, bool fallback)
    {
        _known.Add(name);
        if (!_root.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
            return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw HarnessException.Invalid($"Поле {name} должно быть true/false."),
        };
    }

    /// <summary>Call after reading all fields: unknown fields (for example a forged senderId) are rejected.</summary>
    public void NoOtherFields()
    {
        var extra = _root.EnumerateObject().Select(p => p.Name).FirstOrDefault(n => !_known.Contains(n));
        if (extra is not null)
            throw HarnessException.Invalid($"Неизвестное поле payload: {extra}.");
    }

    private Guid ParseGuid(string name, string s)
    {
        if (Guid.TryParse(s, out var g))
            return g;
        var prefix = s.Trim().ToLowerInvariant();
        if (prefix.Length >= 8 && prefix.All(c => char.IsAsciiHexDigit(c) || c == '-') && ShortIds?.Invoke(prefix) is { } found)
            return found;
        throw HarnessException.Invalid($"Поле {name} должно быть идентификатором (GUID) или однозначным началом идентификатора от 8 символов.");
    }
}
