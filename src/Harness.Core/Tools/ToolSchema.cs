using System.Text.Json;

namespace Harness.Core.Tools;

/// <summary>
/// Validator for the small JSON Schema subset used by <see cref="ToolCatalog"/>: object with
/// additionalProperties=false, required, string/integer/boolean/array, length, range, enum, maxItems.
/// Anything outside the subset is rejected, so a schema typo can never widen what a model may send.
/// </summary>
public static class ToolSchema
{
    public static void Validate(JsonElement schema, JsonElement value) => Check(schema, value, "аргументы");

    private static void Check(JsonElement schema, JsonElement value, string at)
    {
        switch (schema.GetProperty("type").GetString())
        {
            case "object":
                if (value.ValueKind != JsonValueKind.Object)
                    throw Fail(at, "ожидается объект");
                var properties = schema.GetProperty("properties");
                foreach (var field in value.EnumerateObject())
                {
                    if (!properties.TryGetProperty(field.Name, out var fieldSchema))
                        throw Fail(at, $"неизвестное поле {Short(field.Name)}");
                    if (field.Value.ValueKind != JsonValueKind.Null)
                        Check(fieldSchema, field.Value, field.Name);
                }
                if (schema.TryGetProperty("required", out var required))
                    foreach (var name in required.EnumerateArray().Select(r => r.GetString()!))
                        if (!value.TryGetProperty(name, out var present) || present.ValueKind == JsonValueKind.Null)
                            throw Fail(at, $"поле {name} обязательно");
                break;
            case "string":
                if (value.ValueKind != JsonValueKind.String)
                    throw Fail(at, "ожидается строка");
                var text = value.GetString()!;
                if (schema.TryGetProperty("minLength", out var min) && text.Length < min.GetInt32()
                    || schema.TryGetProperty("maxLength", out var max) && text.Length > max.GetInt32())
                    throw Fail(at, "недопустимая длина строки");
                if (schema.TryGetProperty("enum", out var allowed) && allowed.EnumerateArray().All(a => a.GetString() != text))
                    throw Fail(at, "значение не из допустимого списка");
                break;
            case "integer":
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number))
                    throw Fail(at, "ожидается целое число");
                if (schema.TryGetProperty("minimum", out var low) && number < low.GetInt64()
                    || schema.TryGetProperty("maximum", out var high) && number > high.GetInt64())
                    throw Fail(at, "число вне допустимого диапазона");
                break;
            case "boolean":
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw Fail(at, "ожидается true/false");
                break;
            case "array":
                if (value.ValueKind != JsonValueKind.Array)
                    throw Fail(at, "ожидается массив");
                if (schema.TryGetProperty("maxItems", out var maxItems) && value.GetArrayLength() > maxItems.GetInt32())
                    throw Fail(at, "слишком много элементов");
                var items = schema.GetProperty("items");
                foreach (var item in value.EnumerateArray())
                    Check(items, item, at);
                break;
            default:
                throw new InvalidOperationException("Схема инструмента вне поддерживаемого подмножества.");
        }
    }

    private static HarnessException Fail(string at, string what) => HarnessException.Invalid($"Неверные аргументы инструмента ({at}): {what}.");

    private static string Short(string s) => s.Length > 60 ? s[..60] : s;
}
