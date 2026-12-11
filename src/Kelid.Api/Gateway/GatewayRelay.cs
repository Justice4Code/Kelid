using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Kelid.Api.Gateway;

internal sealed class GatewayRelay(
    IHttpClientFactory clients, IOptions<GatewayOptions> options, GatewayUsageStore wallet,
    IHostApplicationLifetime lifetime, ILogger<GatewayRelay> logger)
{
    public const string ClientName = "OpenRouterInference";
    private const int MaxUpstreamBytes = 16 * 1024 * 1024;
    private static readonly GatewayError UpstreamUnavailable =
        new(502, "The model provider could not complete the request.", "upstream_error");
    private static readonly GatewayError MissingUsage =
        new(502, "The model provider did not report usable token counts. The wallet hold is awaiting review.", "usage_unavailable");

    public async Task SendAsync(HttpContext context, GatewayRequest request, Guid key, string owner)
    {
        if (options.Value.ApiKey is not { } apiKey)
        {
            await new GatewayError(503, "Model inference is currently unavailable.", "gateway_unavailable").ToResult(context).ExecuteAsync(context);
            return;
        }

        var id = await wallet.ReserveAsync(key, owner, request, context.RequestAborted);
        if (id is null)
        {
            await new GatewayError(402, "The wallet cannot cover this request.", "insufficient_quota").ToResult(context).ExecuteAsync(context);
            return;
        }

        context.Response.Headers["X-Request-Id"] = id.Value.ToString("D");
        if (request.Operation == GatewayOperation.Messages)
            context.Response.Headers["request-id"] = id.Value.ToString("D");
        var completion = new RequestCompletion(id.Value);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        using var clientDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, context.RequestAborted);

        try
        {
            if (context.RequestAborted.IsCancellationRequested)
            {
                completion.State = "released";
                return;
            }

            using var client = clients.CreateClient(ClientName);
            using var outgoing = new HttpRequestMessage(HttpMethod.Post, request.Operation switch
            {
                GatewayOperation.Messages => "/api/v1/messages",
                GatewayOperation.Embeddings => "/api/v1/embeddings",
                GatewayOperation.Images => "/api/v1/images",
                GatewayOperation.Speech => "/api/v1/audio/speech",
                GatewayOperation.Rerank => "/api/v1/rerank",
                _ => "/api/v1/chat/completions"
            });
            outgoing.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            var speechFormat = request.Operation == GatewayOperation.Speech ? request.Body["response_format"]!.GetValue<string>() : null;
            outgoing.Headers.Accept.ParseAdd(speechFormat is not null ? SpeechGeneration.MediaType(speechFormat)
                : request.Stream ? "text/event-stream" : "application/json");
            outgoing.Content = JsonContent.Create(request.Body);
            using var upstream = await client.SendAsync(outgoing, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!upstream.IsSuccessStatusCode)
            {
                var status = (int)upstream.StatusCode;
                if (status is 400 or 401 or 402 or 403 or 404 or 413 or 422 or 429)
                    completion.State = "released";

                await WriteErrorAsync(context, ProviderError(status, request.Operation), clientDeadline.Token);
                return;
            }

            if (speechFormat is not null)
                await RelaySpeechAsync(context, upstream, request, speechFormat, completion, deadline.Token, clientDeadline.Token);
            else if (request.Stream)
                await RelayStreamAsync(context, upstream.Content, request, completion, deadline.Token, clientDeadline.Token);
            else
                await RelayJsonAsync(context, upstream.Content, request, completion, deadline.Token, clientDeadline.Token);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or ArgumentException or
            OperationCanceledException or NpgsqlException)
        {
            logger.LogWarning("Model request {RequestId} ended with {ExceptionType}.", id, exception.GetType().Name);
            if (!context.RequestAborted.IsCancellationRequested && !completion.Settled)
            {
                var error = deadline.IsCancellationRequested
                    ? new GatewayError(504, "The model provider timed out.", "upstream_timeout")
                    : UpstreamUnavailable;
                await WriteErrorAsync(context, error, context.RequestAborted);
            }
        }
        finally
        {
            if (!completion.Settled)
            {
                using var finishTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    await wallet.FinishAsync(completion.Id, completion.State, null, completion.Usage,
                        completion.UpstreamId, finishTimeout.Token);
                }
                catch (Exception exception) when (exception is NpgsqlException or OperationCanceledException)
                {
                    logger.LogWarning("Unable to finalize wallet hold for model request {RequestId}.", completion.Id);
                }
            }
        }
    }

    private async Task RelaySpeechAsync(
        HttpContext context, HttpResponseMessage upstream, GatewayRequest request, string format,
        RequestCompletion completion, CancellationToken upstreamToken, CancellationToken clientToken)
    {
        if (upstream.Headers.TryGetValues("X-Generation-Id", out var ids) &&
            ids.FirstOrDefault() is { Length: > 0 and <= 256 } generationId)
            completion.UpstreamId = generationId;

        var content = upstream.Content;
        await content.LoadIntoBufferAsync(MaxUpstreamBytes, upstreamToken);
        var audio = await content.ReadAsByteArrayAsync(upstreamToken);
        if (upstream.StatusCode != System.Net.HttpStatusCode.OK ||
            !SpeechGeneration.IsAudio(format, content.Headers.ContentType?.MediaType, audio))
        {
            await WriteErrorAsync(context,
                new GatewayError(502, "The model provider did not return verifiable audio. The wallet hold is awaiting review.",
                    "speech_result_unavailable"), clientToken);
            return;
        }

        completion.Usage = new(null, null, null, SpeechCharacters: request.SpeechCharacters);
        if (await SettleAsync(request, completion) && !clientToken.IsCancellationRequested)
        {
            context.Response.ContentType = SpeechGeneration.MediaType(format);
            context.Response.ContentLength = audio.Length;
            await context.Response.Body.WriteAsync(audio, clientToken);
        }
    }

    private async Task RelayJsonAsync(
        HttpContext context, HttpContent content, GatewayRequest request, RequestCompletion completion,
        CancellationToken upstreamToken, CancellationToken clientToken)
    {
        await content.LoadIntoBufferAsync(MaxUpstreamBytes, upstreamToken);
        var payload = await content.ReadFromJsonAsync<JsonObject>(upstreamToken);
        if (payload is null)
        {
            await WriteErrorAsync(context, UpstreamUnavailable, clientToken);
            return;
        }

        CaptureUsage(payload, request, completion);
        if (payload["error"] is not null || (request.Operation == GatewayOperation.Messages &&
            (AnthropicMessages.Text(payload["type"]) != "message" || payload["content"] is not JsonArray)))
        {
            await WriteErrorAsync(context, UpstreamUnavailable, clientToken);
            return;
        }
        if (!await SettleAsync(request, completion))
        {
            await WriteErrorAsync(context, request.Operation switch
            {
                GatewayOperation.Images => new(502, "The model provider did not return verifiable images. The wallet hold is awaiting review.", "image_result_unavailable"),
                GatewayOperation.Rerank => new(502, "The model provider did not return verifiable rankings. The wallet hold is awaiting review.", "rerank_result_unavailable"),
                _ => MissingUsage
            }, clientToken);
            return;
        }

        if (!clientToken.IsCancellationRequested)
            await context.Response.WriteAsJsonAsync(payload, clientToken);
    }

    private async Task RelayStreamAsync(
        HttpContext context, HttpContent content, GatewayRequest request, RequestCompletion completion,
        CancellationToken upstreamToken, CancellationToken clientToken)
    {
        if (!string.Equals(content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            await WriteErrorAsync(context, UpstreamUnavailable, clientToken);
            return;
        }

        context.Response.ContentType = "text/event-stream";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        await using var stream = await content.ReadAsStreamAsync(upstreamToken);
        using var reader = new StreamReader(stream);
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(upstreamToken) is { } line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                data.AppendLine(line[5..].TrimStart(' '));
                if (data.Length > MaxUpstreamBytes)
                    throw new InvalidDataException("Upstream event exceeds the gateway size limit.");
                continue;
            }

            if (line.Length != 0 || data.Length == 0)
                continue;

            var frame = data.ToString().TrimEnd('\r', '\n');
            data.Clear();
            if (frame == "[DONE]")
            {
                if (request.Operation != GatewayOperation.Messages && await SettleAsync(request, completion))
                    await WriteEventAsync(context, "[DONE]", clientToken);
                else
                    await WriteErrorAsync(context, MissingUsage, clientToken);
                return;
            }

            if (JsonNode.Parse(frame) is not JsonObject payload)
            {
                await WriteErrorAsync(context, UpstreamUnavailable, clientToken);
                return;
            }

            if (request.Operation == GatewayOperation.Messages)
            {
                if (await RelayMessageEventAsync(context, request, completion, payload, clientToken))
                    return;
                continue;
            }

            CaptureUsage(payload, request, completion);
            if (payload["error"] is not null)
            {
                await WriteErrorAsync(context, UpstreamUnavailable, clientToken);
                return;
            }
            if (!request.IncludeUsage)
            {
                if (payload.Remove("usage") && payload["choices"] is JsonArray { Count: 0 })
                    continue;
            }

            await WriteEventAsync(context, payload.ToJsonString(), clientToken);
        }

        await WriteErrorAsync(context, UpstreamUnavailable, clientToken);
    }

    private async Task<bool> RelayMessageEventAsync(
        HttpContext context, GatewayRequest request, RequestCompletion completion, JsonObject payload, CancellationToken token)
    {
        var type = AnthropicMessages.Text(payload["type"]);
        if (string.IsNullOrEmpty(type) || !type.All(character => char.IsAsciiLetterOrDigit(character) || character == '_') ||
            type == "error" || payload["error"] is not null)
        {
            await WriteErrorAsync(context, UpstreamUnavailable, token);
            return true;
        }

        if (type == "message_start")
        {
            if (completion.MessageStarted || payload["message"] is not JsonObject message)
            {
                await WriteErrorAsync(context, UpstreamUnavailable, token);
                return true;
            }
            completion.MessageStarted = true;
            CaptureUsage(message, request, completion);
        }
        else
        {
            if (!completion.MessageStarted && type != "ping")
            {
                await WriteErrorAsync(context, UpstreamUnavailable, token);
                return true;
            }
            var terminalUsage = type == "message_delta";
            CaptureUsage(payload, request, completion, terminalUsage);
        }

        if (type == "message_stop")
        {
            if (completion.MessageStarted && completion.MessageOutputReported && await SettleAsync(request, completion))
                await WriteEventAsync(context, payload.ToJsonString(), token, type);
            else
                await WriteErrorAsync(context, MissingUsage, token);
            return true;
        }

        await WriteEventAsync(context, payload.ToJsonString(), token, type);
        return false;
    }

    private static void CaptureUsage(
        JsonObject payload, GatewayRequest request, RequestCompletion completion, bool finalMessageUsage = false)
    {
        if (payload["id"] is JsonValue id && id.TryGetValue<string>(out var value) && value is { Length: > 0 and <= 200 })
            completion.UpstreamId = value;
        var usage = payload["usage"] as JsonObject;
        var cost = usage?["cost"] is JsonValue costValue && costValue.TryGetValue<decimal>(out var total) && total >= 0m
            ? (decimal?)total : null;
        if (request.Operation == GatewayOperation.Images)
        {
            completion.Usage = new(Count(usage?["prompt_tokens"]), Count(usage?["completion_tokens"]),
                cost, ImageGeneration.CountCompleted(payload, request));
        }
        else if (request.Operation == GatewayOperation.Rerank)
        {
            if (Reranking.HasResults(payload, request))
                completion.Usage = new(Count(usage?["total_tokens"]), null, cost);
        }
        else if (usage is not null)
        {
            if (request.Operation == GatewayOperation.Messages)
            {
                if (finalMessageUsage && Count(usage["output_tokens"]) is not null)
                    completion.MessageOutputReported = true;
                completion.Usage = completion.MessageTokens.Record(usage, cost);
            }
            else
            {
                var input = Count(usage["prompt_tokens"]);
                var output = request.Operation == GatewayOperation.Embeddings ? 0 : Count(usage["completion_tokens"]);
                if (input is { } inputTokens && output is { } outputTokens)
                    completion.Usage = new(inputTokens, outputTokens, cost);
            }
        }

        usage?.Remove("cost");
        usage?.Remove("cost_details");

        if (payload.ContainsKey("model"))
            payload["model"] = request.Model.Id;
        payload.Remove("provider");
        payload.Remove("openrouter_metadata");
    }

    private static long? Count(JsonNode? value) =>
        value is JsonValue number && number.TryGetValue<long>(out var count) && count >= 0 ? count : null;

    private async Task<bool> SettleAsync(GatewayRequest request, RequestCompletion completion)
    {
        if (request.Charge(completion.Usage) is not { } amount)
            return false;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await wallet.FinishAsync(completion.Id, "settled", amount,
            completion.Usage, completion.UpstreamId, timeout.Token);
        completion.Settled = true;
        return true;
    }

    private static GatewayError ProviderError(int status, GatewayOperation operation) => status switch
    {
        400 or 413 or 422 => new(400, "The model rejected this request.", "invalid_request"),
        429 => new(429, "The model provider is rate limiting requests.", "rate_limit_exceeded"),
        503 or 529 when operation == GatewayOperation.Messages => new(status, "The model provider is overloaded.", "upstream_overloaded"),
        _ => UpstreamUnavailable
    };

    private static async Task WriteErrorAsync(HttpContext context, GatewayError error, CancellationToken token)
    {
        if (token.IsCancellationRequested) return;
        if (context.Response.HasStarted)
        {
            if (AnthropicMessages.IsEndpoint(context))
                await WriteEventAsync(context, JsonSerializer.Serialize(AnthropicMessages.Error(error, context)), token, "error");
            else
                await WriteEventAsync(context, JsonSerializer.Serialize(error.Body), token);
            return;
        }

        context.Response.ContentType = null;
        context.Response.Headers.Remove("X-Accel-Buffering");
        await error.ToResult(context).ExecuteAsync(context);
    }

    private static async Task WriteEventAsync(HttpContext context, string data, CancellationToken token, string? eventName = null)
    {
        // Continue reading the provider for billing even if the client drops its stream.
        if (token.IsCancellationRequested) return;
        try
        {
            var eventPrefix = eventName is null ? string.Empty : $"event: {eventName}\n";
            await context.Response.WriteAsync($"{eventPrefix}data: {data}\n\n", token);
            await context.Response.Body.FlushAsync(token);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
        catch (IOException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
    }

    private sealed class RequestCompletion(Guid id)
    {
        public Guid Id { get; } = id;
        public string State { get; set; } = "review";
        public GatewayMetering? Usage { get; set; }
        public string? UpstreamId { get; set; }
        public bool Settled { get; set; }
        public bool MessageStarted { get; set; }
        public bool MessageOutputReported { get; set; }
        public AnthropicUsage MessageTokens { get; } = new();
    }

    private sealed class AnthropicUsage
    {
        private long? input;
        private long? output;
        private long? cacheWrite = 0;
        private long? cacheRead = 0;
        private decimal? cost;

        public GatewayMetering? Record(JsonObject usage, decimal? upstreamCost)
        {
            input = Latest(usage, "input_tokens", input);
            output = Latest(usage, "output_tokens", output);
            cacheWrite = Latest(usage, "cache_creation_input_tokens", cacheWrite);
            cacheRead = Latest(usage, "cache_read_input_tokens", cacheRead);
            cost = upstreamCost ?? cost;

            if (input is not { } nativeInput || output is not { } nativeOutput ||
                cacheWrite is not { } created || cacheRead is not { } read)
                return null;

            var inputTotal = (decimal)nativeInput + created + read;
            return inputTotal <= long.MaxValue ? new((long)inputTotal, nativeOutput, cost) : null;
        }

        private static long? Latest(JsonObject usage, string name, long? prior) =>
            usage[name] is { } value ? Count(value) : prior;
    }
}
