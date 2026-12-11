using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Kelid.Api.Gateway;

internal sealed class AnthropicMessages
{
    public const string ApiVersion = "2023-06-01";
    public const string ApiKeyHeader = "x-api-key";

    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
    {
        "model", "max_tokens", "messages", "stream", "system", "tools", "tool_choice",
        "stop_sequences", "temperature", "top_p", "top_k", "metadata", "output_config"
    };

    public static bool IsEndpoint(HttpContext context) =>
        context.GetEndpoint()?.Metadata.GetMetadata<AnthropicMessages>() is not null;

    public static GatewayError? ValidateHeaders(HttpRequest request)
    {
        if (request.Headers.TryGetValue("anthropic-version", out var version) &&
            (version.Count != 1 || version[0] != ApiVersion))
            return new(400, $"Use Anthropic API version {ApiVersion}.", "invalid_version");

        if (request.Headers.ContainsKey("anthropic-beta"))
            return new(400, "Anthropic beta features are unsupported.", "unsupported_beta");

        return null;
    }

    public static GatewayRequestResult Read(JsonObject body, GatewayModel model)
    {
        foreach (var field in body)
        {
            if (!Fields.Contains(field.Key))
                return Invalid("This parameter is unsupported.", field.Key);
        }

        if (body["max_tokens"] is not JsonValue max || !max.TryGetValue<int>(out var limit) ||
            limit <= 0 || limit > model.Upstream.MaxOutputTokens)
            return Invalid($"max_tokens must be between 1 and {model.Upstream.MaxOutputTokens}.", "max_tokens");

        if (body["messages"] is not JsonArray { Count: > 0 } messages || !messages.All(IsMessage))
            return Invalid("Provide user or assistant messages with text or client tool blocks.", "messages");

        if (body.ContainsKey("system") && !IsTextOrBlocks(body["system"]))
            return Invalid("Provide system text or text blocks.", "system");

        if (body.ContainsKey("tools") && (body["tools"] is not JsonArray tools || !tools.All(IsCustomTool)))
            return Invalid("Only client-side custom tools are supported.", "tools");

        var stream = false;
        if (body.ContainsKey("stream") &&
            (body["stream"] is not JsonValue streamValue || !streamValue.TryGetValue(out stream)))
            return Invalid("The stream parameter must be a boolean.", "stream");
        if (stream && !model.Capabilities.Contains(Catalog.ModelCapability.Streaming))
            return Invalid("This model does not support streaming.", "stream");

        body["model"] = model.Upstream.ModelId;
        body["provider"] = new JsonObject { ["require_parameters"] = true };
        return new(new GatewayRequest(model, GatewayOperation.Messages, body, stream, true, model.Upstream.MaxInputTokens, limit));
    }

    public static MessageError Error(GatewayError error, HttpContext context) =>
        new("error", new ErrorDetails(error.Status switch
        {
            401 => "authentication_error",
            402 => "billing_error",
            403 => "permission_error",
            404 => "not_found_error",
            413 => "request_too_large",
            429 => "rate_limit_error",
            503 or 529 => "overloaded_error",
            >= 500 => "api_error",
            _ => "invalid_request_error"
        }, error.Message), context.Response.Headers["request-id"].FirstOrDefault() ?? context.TraceIdentifier);

    private static GatewayRequestResult Invalid(string message, string field) =>
        new(Error: new(400, message, "invalid_parameter", field));

    private static bool IsMessage(JsonNode? item) =>
        item is JsonObject message && Text(message["role"]) is ("user" or "assistant") &&
        message.All(field => field.Key is "role" or "content") &&
        (Text(message["content"]) is not null ||
            message["content"] is JsonArray { Count: > 0 } content && content.All(IsClientBlock));

    private static bool IsClientBlock(JsonNode? item) =>
        item is JsonObject block && Text(block["type"]) switch
        {
            "text" => IsTextBlock(block),
            "tool_use" => Text(block["id"]) is not null && Text(block["name"]) is not null && block["input"] is JsonObject,
            "tool_result" => Text(block["tool_use_id"]) is not null &&
                (!block.ContainsKey("content") || IsTextOrBlocks(block["content"])),
            _ => false
        };

    private static bool IsCustomTool(JsonNode? item) =>
        item is JsonObject tool && (!tool.ContainsKey("type") || Text(tool["type"]) == "custom") &&
        !string.IsNullOrWhiteSpace(Text(tool["name"])) && tool["input_schema"] is JsonObject;

    private static bool IsTextOrBlocks(JsonNode? item) =>
        Text(item) is not null || item is JsonArray blocks && blocks.All(IsTextBlock);

    private static bool IsTextBlock(JsonNode? item) =>
        item is JsonObject block && Text(block["type"]) == "text" && Text(block["text"]) is not null &&
        block.All(field => field.Key is "type" or "text" or "cache_control");

    internal static string? Text(JsonNode? item) =>
        item is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    internal sealed record MessageError(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("error")] ErrorDetails Error,
        [property: JsonPropertyName("request_id")] string RequestId);

    internal sealed record ErrorDetails(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("message")] string Message);
}
