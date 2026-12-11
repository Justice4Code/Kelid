using System.Text.Json.Nodes;
using Kelid.Api.Catalog;
using Microsoft.Extensions.Options;

namespace Kelid.Api.Gateway;

internal sealed class GatewayCatalog(IOptions<CatalogOptions> options)
{
    public IEnumerable<GatewayModel> Models => options.Value.Models
        .Where(model => model.Published && model.OpenRouter is not null)
        .Select(model => new GatewayModel(model.Id, model.OpenRouter!, model.Capabilities,
            Rate(model, BillingUnit.MillionInputTokens), Rate(model, BillingUnit.MillionOutputTokens),
            Rate(model, BillingUnit.Image), Rate(model, BillingUnit.MillionInputCharacters), Rate(model, BillingUnit.Request)));

    public GatewayModel? Find(string id) => Models.FirstOrDefault(model => model.Id.Equals(id, StringComparison.Ordinal));

    private decimal Rate(CatalogModel model, BillingUnit unit) =>
        ModelCatalog.RetailRate(model.Rates.FirstOrDefault(rate => rate.Unit == unit)?.ListPriceUsd ?? 0m,
            model.DiscountRate, options.Value.TaxRate);
}

internal sealed record GatewayModel(
    string Id, OpenRouterModelOptions Upstream, ModelCapability[] Capabilities,
    decimal InputUsdPerMillion, decimal OutputUsdPerMillion, decimal ImageUsd, decimal SpeechUsdPerMillion, decimal RequestUsd);

internal enum GatewayOperation { Chat, Embeddings, Messages, Images, Speech, Rerank }

internal sealed record GatewayRequest(
    GatewayModel Model, GatewayOperation Operation, JsonObject Body, bool Stream, bool IncludeUsage,
    long InputLimit, int OutputLimit, int ImageLimit = 0, int SpeechCharacters = 0)
{
    private static readonly HashSet<string> ChatFields = new(StringComparer.Ordinal)
    {
        "model", "messages", "stream", "stream_options", "max_tokens", "max_completion_tokens", "n",
        "temperature", "top_p", "stop", "frequency_penalty", "presence_penalty", "seed", "response_format",
        "tools", "tool_choice", "parallel_tool_calls", "logprobs", "top_logprobs", "logit_bias", "reasoning_effort", "user"
    };

    private static readonly HashSet<string> EmbeddingFields = new(StringComparer.Ordinal)
    {
        "model", "input", "encoding_format", "dimensions", "user"
    };

    public decimal InputUsdPerMillion => Operation is GatewayOperation.Chat or GatewayOperation.Messages or GatewayOperation.Embeddings
        ? Model.InputUsdPerMillion : 0m;
    public decimal OutputUsdPerMillion => Operation is GatewayOperation.Chat or GatewayOperation.Messages ? Model.OutputUsdPerMillion : 0m;
    public decimal ReservedUsd => Operation switch
    {
        GatewayOperation.Speech => decimal.Round(SpeechCharacters / 1_000_000m * Model.SpeechUsdPerMillion, 8, MidpointRounding.AwayFromZero),
        GatewayOperation.Rerank => Model.RequestUsd,
        _ => Price(InputLimit, OutputLimit, ImageLimit)
    };

    private decimal Price(long inputTokens, long outputTokens, int images = 0) => decimal.Round(
        inputTokens / 1_000_000m * InputUsdPerMillion + outputTokens / 1_000_000m * OutputUsdPerMillion + images * Model.ImageUsd,
        8, MidpointRounding.AwayFromZero);

    public decimal? Charge(GatewayMetering? usage)
    {
        if (Operation == GatewayOperation.Images)
            return usage?.Images is > 0 and var count && count <= ImageLimit ? Price(0, 0, count) : null;
        if (Operation == GatewayOperation.Speech)
            return usage?.SpeechCharacters == SpeechCharacters ? ReservedUsd : null;
        if (Operation == GatewayOperation.Rerank)
            return usage is { } ? ReservedUsd : null;

        return usage is { InputTokens: { } input, OutputTokens: { } output } && input <= InputLimit && output <= OutputLimit
            ? Price(input, output)
            : null;
    }

    public static GatewayRequestResult Read(JsonObject body, GatewayCatalog catalog, GatewayOperation operation)
    {
        if (body["model"] is not JsonValue idNode || !idNode.TryGetValue<string>(out var id) || string.IsNullOrWhiteSpace(id))
            return Invalid("Select a model.", "model");

        var model = catalog.Find(id);
        var capability = operation switch
        {
            GatewayOperation.Embeddings => ModelCapability.Embeddings,
            GatewayOperation.Images => ModelCapability.Image,
            GatewayOperation.Speech => ModelCapability.Speech,
            GatewayOperation.Rerank => ModelCapability.Reranking,
            _ => ModelCapability.Text
        };
        if (model is null || !model.Capabilities.Contains(capability))
            return new(Error: new(404, "This model is unavailable for the requested endpoint.", "model_not_found", "model"));

        if (operation == GatewayOperation.Messages)
            return AnthropicMessages.Read(body, model);
        if (operation == GatewayOperation.Images)
            return ImageGeneration.Read(body, model);
        if (operation == GatewayOperation.Speech)
            return SpeechGeneration.Read(body, model);
        if (operation == GatewayOperation.Rerank)
            return Reranking.Read(body, model);

        var allowed = operation == GatewayOperation.Chat ? ChatFields : EmbeddingFields;
        foreach (var field in body)
        {
            if (!allowed.Contains(field.Key))
                return Invalid("This parameter is unsupported.", field.Key);
        }

        body["model"] = model.Upstream.ModelId;
        if (operation == GatewayOperation.Embeddings)
        {
            var count = CountEmbeddingInputs(body["input"], model.Upstream.MaxInputTokens);
            return count > 0
                ? new(new GatewayRequest(model, operation, body, false, false, (long)model.Upstream.MaxInputTokens * count, 0))
                : Invalid("Provide text, token IDs, or a batch of at most 16 inputs.", "input");
        }

        if (body["messages"] is not JsonArray { Count: > 0 } messages || !messages.All(IsTextMessage))
            return Invalid("Provide text messages for chat completions.", "messages");
        if (body.ContainsKey("tools") && (body["tools"] is not JsonArray tools || !tools.All(IsFunction)))
            return Invalid("The only supported tool type is function.", "tools");

        if (body.ContainsKey("n") && (body["n"] is not JsonValue choiceCount ||
            !choiceCount.TryGetValue<int>(out var n) || n != 1))
            return Invalid("Only one completion is supported.", "n");

        var stream = false;
        if (body.ContainsKey("stream") &&
            (body["stream"] is not JsonValue streamValue || !streamValue.TryGetValue(out stream)))
            return Invalid("The stream parameter must be a boolean.", "stream");
        if (stream && !model.Capabilities.Contains(ModelCapability.Streaming))
            return Invalid("This model does not support streaming.", "stream");

        var includeUsage = false;
        if (body.ContainsKey("stream_options"))
        {
            if (!stream || body["stream_options"] is not JsonObject streamOptions ||
                streamOptions.Any(option => option.Key != "include_usage") ||
                (streamOptions.ContainsKey("include_usage") &&
                    (streamOptions["include_usage"] is not JsonValue usageValue || !usageValue.TryGetValue(out includeUsage))))
            {
                return Invalid("The only supported stream option is include_usage.", "stream_options");
            }
        }

        var outputLimit = Math.Min(1_024, model.Upstream.MaxOutputTokens);
        var hasModernLimit = body.ContainsKey("max_completion_tokens");
        var hasLegacyLimit = body.ContainsKey("max_tokens");
        var limitField = hasModernLimit ? "max_completion_tokens" : "max_tokens";
        if (hasModernLimit && hasLegacyLimit)
            return Invalid("Specify only one completion token limit.", "max_completion_tokens");
        if ((hasModernLimit || hasLegacyLimit) &&
            (body[limitField] is not JsonValue limit || !limit.TryGetValue(out outputLimit) ||
                outputLimit <= 0 || outputLimit > model.Upstream.MaxOutputTokens))
            return Invalid($"The completion token limit must be between 1 and {model.Upstream.MaxOutputTokens}.", limitField);

        body.Remove("n");
        body.Remove("max_tokens");
        body["max_completion_tokens"] = outputLimit;
        body["provider"] = new JsonObject { ["require_parameters"] = true };
        if (stream)
            body["stream_options"] = new JsonObject { ["include_usage"] = true };

        return new(new GatewayRequest(model, operation, body, stream, includeUsage, model.Upstream.MaxInputTokens, outputLimit));
    }

    private static bool IsTextMessage(JsonNode? item)
    {
        if (item is not JsonObject message || message["role"] is not JsonValue roleNode ||
            !roleNode.TryGetValue<string>(out var role) ||
            role is not ("developer" or "system" or "user" or "assistant" or "tool") ||
            message.Any(field => field.Key is not ("role" or "content" or "name" or "tool_calls" or "tool_call_id" or "refusal")))
            return false;

        return message["content"] switch
        {
            JsonValue text => text.TryGetValue<string>(out _),
            JsonArray parts => parts.All(IsTextPart),
            null => role == "assistant" && message["tool_calls"] is JsonArray { Count: > 0 },
            _ => false
        };
    }

    private static bool IsTextPart(JsonNode? item) =>
        item is JsonObject part && part["type"] is JsonValue type &&
        type.TryGetValue<string>(out var value) && value == "text" && IsText(part["text"]) &&
        part.All(field => field.Key is "type" or "text");

    private static bool IsFunction(JsonNode? item) =>
        item is JsonObject tool && tool["type"] is JsonValue type &&
        type.TryGetValue<string>(out var value) && value == "function" && tool["function"] is JsonObject;

    private static int CountEmbeddingInputs(JsonNode? input, int tokenLimit) => input switch
    {
        JsonArray { Count: > 0 and <= 16 } batch when batch.All(IsText) => batch.Count,
        JsonArray tokens when IsTokenArray(tokens, tokenLimit) => 1,
        JsonArray { Count: > 0 and <= 16 } batch when batch.All(item => IsTokenArray(item, tokenLimit)) => batch.Count,
        _ => IsText(input) ? 1 : 0
    };

    private static bool IsTokenArray(JsonNode? input, int limit) =>
        input is JsonArray { Count: > 0 } tokens && tokens.Count <= limit &&
        tokens.All(item => item is JsonValue token && token.TryGetValue<int>(out var id) && id >= 0);

    private static bool IsText(JsonNode? value) =>
        value is JsonValue node && node.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text);

    private static GatewayRequestResult Invalid(string message, string field) =>
        new(Error: new(400, message, "invalid_parameter", field));
}

internal sealed record GatewayRequestResult(GatewayRequest? Request = null, GatewayError? Error = null);

internal sealed record GatewayError(int Status, string Message, string Code, string? Param = null)
{
    public object Body => new
    {
        error = new
        {
            message = Message,
            type = Status switch
            {
                401 => "authentication_error",
                402 => "insufficient_quota",
                429 => "rate_limit_error",
                >= 500 => "api_error",
                _ => "invalid_request_error"
            },
            param = Param,
            code = Code
        }
    };

    public IResult ToResult(HttpContext? context = null) =>
        context is not null && AnthropicMessages.IsEndpoint(context)
            ? Results.Json(AnthropicMessages.Error(this, context), statusCode: Status)
            : Results.Json(Body, statusCode: Status);
}
