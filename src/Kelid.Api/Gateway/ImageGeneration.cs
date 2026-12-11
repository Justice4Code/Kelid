using System.Buffers.Text;
using System.Text.Json.Nodes;
using Kelid.Api.Catalog;

namespace Kelid.Api.Gateway;

internal static class ImageGeneration
{
    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
    {
        "model", "prompt", "n", "size", "quality", "output_format", "response_format", "stream", "user"
    };

    public static GatewayRequestResult Read(JsonObject body, GatewayModel model)
    {
        if (model.Upstream.ImageGeneration is not { } settings)
            return new(Error: new(404, "This model is unavailable for image generation.", "model_not_found", "model"));

        foreach (var field in body)
        {
            if (!Fields.Contains(field.Key))
                return Invalid("This parameter is unsupported for image generation.", field.Key);
        }

        if (string.IsNullOrWhiteSpace(Text(body["prompt"])))
            return Invalid("Provide a text prompt.", "prompt");
        var count = 1;
        if (body.ContainsKey("n") &&
            (body["n"] is not JsonValue value || !value.TryGetValue(out count) || count < 1 || count > settings.MaxImages))
            return Invalid($"Select between 1 and {settings.MaxImages} images for this model.", "n");
        if (body.ContainsKey("stream") &&
            (body["stream"] is not JsonValue enabled || !enabled.TryGetValue<bool>(out var stream) || stream))
            return Invalid("This endpoint returns completed images in one response.", "stream");
        if (body.ContainsKey("response_format") && Text(body["response_format"]) is not ("b64_json" or "url"))
            return Invalid("Choose b64_json or url.", "response_format");
        if (body.ContainsKey("output_format") && Text(body["output_format"]) is not ("png" or "jpeg" or "webp"))
            return Invalid("Choose png, jpeg, or webp.", "output_format");
        if (!ApplyFixedSetting(body, "size", settings.Size))
            return Invalid("Use the configured image size or auto.", "size");
        if (!ApplyFixedSetting(body, "quality", settings.Quality))
            return Invalid("Use the configured image quality or auto.", "quality");

        body["model"] = model.Upstream.ModelId;
        body["n"] = count;
        body.Remove("stream");
        return new(new GatewayRequest(model, GatewayOperation.Images, body, false, false, 0, 0, count));
    }

    public static int? CountCompleted(JsonObject payload, GatewayRequest request)
    {
        if (payload["created"] is not JsonValue time || !time.TryGetValue<long>(out var created) || created < 0 ||
            payload["data"] is not JsonArray { Count: > 0 } images || images.Count > request.ImageLimit)
            return null;

        var allowUrls = Text(request.Body["response_format"]) == "url";
        foreach (var image in images)
        {
            if (image is not JsonObject item || !HasRasterImage(item, allowUrls))
                return null;
        }

        return images.Count;
    }

    private static bool HasRasterImage(JsonObject item, bool allowUrls)
    {
        if (item["media_type"] is not null && Text(item["media_type"]) is not ("image/png" or "image/jpeg" or "image/webp"))
            return false;

        var inline = Text(item["b64_json"]) is { Length: >= 16 } encoded && HasImageSignature(encoded) && Base64.IsValid(encoded);
        var remote = allowUrls && Uri.TryCreate(Text(item["url"]), UriKind.Absolute, out var url) &&
            url.Scheme == Uri.UriSchemeHttps && url.Host.Length > 0 && url.UserInfo.Length == 0;
        if (!inline) item.Remove("b64_json");
        if (!remote) item.Remove("url");
        return inline || remote;
    }

    private static bool HasImageSignature(string encoded)
    {
        Span<byte> header = stackalloc byte[12];
        if (!Convert.TryFromBase64Chars(encoded.AsSpan(0, 16), header, out var length) || length != header.Length)
            return false;

        return header.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            header.StartsWith(new byte[] { 255, 216, 255 }) ||
            (header.StartsWith("RIFF"u8) && header[8..].SequenceEqual("WEBP"u8));
    }

    private static bool ApplyFixedSetting(JsonObject body, string field, string? configured)
    {
        if (body.TryGetPropertyValue(field, out var supplied) &&
            (Text(supplied) is not { } actual || actual != "auto" && actual != configured))
            return false;

        body.Remove(field);
        if (configured is not null and not "auto")
            body[field] = configured;
        return true;
    }

    private static string? Text(JsonNode? item) =>
        item is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static GatewayRequestResult Invalid(string message, string field) =>
        new(Error: new(400, message, "invalid_parameter", field));
}
