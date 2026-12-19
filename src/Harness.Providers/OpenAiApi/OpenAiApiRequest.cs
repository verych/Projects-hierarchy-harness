using System.Text.Json;
using System.Text.Json.Nodes;
using Harness.Core.Providers;

namespace Harness.Providers.OpenAiApi;

/// <summary>Builds the chat/completions body from the logical context. Default settings are simply omitted.</summary>
public static class OpenAiApiRequest
{
    public static string Build(ProviderTurnRequest r, OpenAiApiSettings s, IReadOnlyList<JsonNode>? turn = null, JsonArray? tools = null)
    {
        var messages = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = r.SystemPrompt } };
        foreach (var m in r.Messages)
            messages.Add(new JsonObject { ["role"] = m.Role == "assistant" ? "assistant" : "user", ["content"] = m.Content });
        foreach (var m in turn ?? [])
            messages.Add(m.DeepClone());

        var body = new JsonObject
        {
            ["model"] = string.IsNullOrWhiteSpace(r.ModelId) ? s.Model : r.ModelId,
            ["messages"] = messages,
            ["stream"] = true,
            ["stream_options"] = new JsonObject { ["include_usage"] = true },
        };
        body["response_format"] = s.StructuredMode == "json_schema" && !string.IsNullOrWhiteSpace(r.ResponseSchemaJson)
            ? new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = "agent_response", ["schema"] = JsonNode.Parse(r.ResponseSchemaJson) },
            }
            : new JsonObject { ["type"] = "json_object" };
        if (tools is { Count: > 0 })
        {
            body["tools"] = tools.DeepClone();
            body["tool_choice"] = "auto";
        }
        if (r.Settings.Temperature is { } t)
            body["temperature"] = t;
        if (r.Settings.MaxOutputTokens is { } max)
            body["max_tokens"] = max;
        return body.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }
}
