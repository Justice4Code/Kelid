using System.Text;
using System.Text.Json.Nodes;

namespace Kelid.Api.Gateway;

internal static class SpeechGeneration
{
    public static GatewayRequestResult Read(JsonObject body, GatewayModel model)
    {
        if (model.Upstream.Speech is not { } settings)
            return new(Error: new(404, "This model is unavailable for speech generation.", "model_not_found", "model"));

        foreach (var field in body)
        {
            if (field.Key is not ("model" or "input" or "voice" or "response_format" or "speed" or "stream_format"))
                return Invalid("This parameter is unsupported.", field.Key);
        }

        if (Text(body["input"]) is not { } input || string.IsNullOrWhiteSpace(input))
            return Invalid("Provide the text to read.", "input");
        var characters = 0;
        foreach (var _ in input.EnumerateRunes())
            characters++;
        if (characters > settings.MaxInputCharacters)
            return Invalid($"Input must contain at most {settings.MaxInputCharacters} characters.", "input");

        if (Text(body["voice"]) is not { } voice || !settings.Voices.Contains(voice, StringComparer.Ordinal))
            return Invalid("Select a configured voice for this model.", "voice");

        var formats = settings.Formats.Length > 0 ? settings.Formats : ["mp3"];
        var format = body.ContainsKey("response_format") ? Text(body["response_format"]) : formats[0];
        if (format is null || !formats.Contains(format, StringComparer.Ordinal))
            return Invalid("Select a configured audio format for this model.", "response_format");

        if (body.TryGetPropertyValue("speed", out var speed) &&
            (speed is not JsonValue speedValue || !speedValue.TryGetValue<decimal>(out var rate) || rate is < 0.25m or > 4m))
            return Invalid("Speed must be between 0.25 and 4.", "speed");
        if (body.TryGetPropertyValue("stream_format", out var streamFormat) && Text(streamFormat) != "audio")
            return Invalid("The supported stream format is audio.", "stream_format");

        body["model"] = model.Upstream.ModelId;
        body["response_format"] = format;
        body.Remove("stream_format");
        return new(new GatewayRequest(model, GatewayOperation.Speech, body, false, false, 0, 0,
            SpeechCharacters: characters));
    }

    public static string MediaType(string format) => format switch
    {
        "mp3" => "audio/mpeg",
        "wav" => "audio/wav",
        "pcm" => "audio/pcm",
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    public static bool IsAudio(string format, string? contentType, ReadOnlySpan<byte> audio)
    {
        var matchesType = string.Equals(contentType, MediaType(format), StringComparison.OrdinalIgnoreCase);
        return format switch
        {
            "mp3" => (matchesType || contentType == "application/octet-stream") && HasMp3Frame(audio),
            "wav" => (matchesType || contentType is "audio/x-wav" or "application/octet-stream") &&
                audio.Length > 44 && audio.StartsWith("RIFF"u8) && audio[8..].StartsWith("WAVE"u8),
            "pcm" => matchesType && audio.Length > 0 && audio.Length % 2 == 0,
            _ => false
        };
    }

    private static bool HasMp3Frame(ReadOnlySpan<byte> audio)
    {
        if (audio.Length >= 10 && audio.StartsWith("ID3"u8))
        {
            var size = 0;
            foreach (var sizeByte in audio[6..10])
            {
                if (sizeByte > 127)
                    return false;
                size = (size << 7) | sizeByte;
            }
            var offset = 10 + size + (audio[3] == 4 && (audio[5] & 0x10) != 0 ? 10 : 0);
            if (offset >= audio.Length)
                return false;
            audio = audio[offset..];
        }
        return audio.Length > 4 && audio[0] == 0xff && (audio[1] & 0xe6) == 0xe2 &&
            (audio[1] & 0x18) != 0x08 && (audio[2] & 0xf0) != 0xf0 && (audio[2] & 0x0c) != 0x0c;
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static GatewayRequestResult Invalid(string message, string field) =>
        new(Error: new(400, message, "invalid_parameter", field));
}
