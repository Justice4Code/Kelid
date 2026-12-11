using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kelid.Api.Accounts;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Kelid.Api.Gateway;

internal sealed class GatewayOptions
{
    public string? ApiKey { get; set; }
}

internal static class OpenAiGateway
{
    private const int MaxBodyBytes = 1_048_576;

    public static void AddOpenAiGateway(this IServiceCollection services)
    {
        services.AddOptions<GatewayOptions>()
            .BindConfiguration("Gateway:OpenRouter")
            .Validate(options => options.ApiKey is null ||
                (!string.IsNullOrWhiteSpace(options.ApiKey) && !options.ApiKey.Any(char.IsWhiteSpace)),
                "The OpenRouter inference key must be a nonempty bearer token.")
            .ValidateOnStart();

        services.AddHttpClient(GatewayRelay.ClientName, http =>
        {
            http.BaseAddress = new Uri("https://openrouter.ai/");
            http.Timeout = Timeout.InfiniteTimeSpan;
        })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            })
            .RedactLoggedHeaders(["Authorization"]);
        services.AddSingleton<GatewayCatalog>();
        services.AddSingleton<GatewayUsageStore>();
        services.AddSingleton<GatewayRelay>();
    }

    public static void MapOpenAiGateway(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/v1").RequireAuthorization(policy =>
            policy.AddAuthenticationSchemes(KelidApiKeyHandler.SchemeName).RequireAuthenticatedUser());
        api.MapGet("/models", (GatewayCatalog catalog, HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            return Results.Ok(new { @object = "list", data = catalog.Models.Select(PublicModel) });
        });
        api.MapGet("/models/{**modelId}", (string modelId, GatewayCatalog catalog, HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            var model = catalog.Find(Uri.UnescapeDataString(modelId));
            return model is not null ? Results.Ok(PublicModel(model))
                : new GatewayError(404, "This model is unavailable.", "model_not_found", "model").ToResult();
        });
        api.MapPost("/chat/completions", (HttpContext context, GatewayCatalog catalog, GatewayRelay relay) =>
            ForwardAsync(context, catalog, relay, GatewayOperation.Chat));
        api.MapPost("/embeddings", (HttpContext context, GatewayCatalog catalog, GatewayRelay relay) =>
            ForwardAsync(context, catalog, relay, GatewayOperation.Embeddings));
        api.MapPost("/messages", (HttpContext context, GatewayCatalog catalog, GatewayRelay relay) =>
            ForwardAsync(context, catalog, relay, GatewayOperation.Messages))
            .WithMetadata(new AnthropicMessages());
        api.MapPost("/images/generations", (HttpContext context, GatewayCatalog catalog, GatewayRelay relay) =>
            ForwardAsync(context, catalog, relay, GatewayOperation.Images));
        api.MapPost("/audio/speech", (HttpContext context, GatewayCatalog catalog, GatewayRelay relay) =>
            ForwardAsync(context, catalog, relay, GatewayOperation.Speech));
        api.MapPost("/rerank", (HttpContext context, GatewayCatalog catalog, GatewayRelay relay) =>
            ForwardAsync(context, catalog, relay, GatewayOperation.Rerank));
        endpoints.MapGatewayReconciliation();
    }

    private static object PublicModel(GatewayModel model) =>
        new { id = model.Id, @object = "model", created = 0, owned_by = "kelid" };

    private static async Task ForwardAsync(
        HttpContext context, GatewayCatalog catalog, GatewayRelay relay, GatewayOperation operation)
    {
        context.Response.Headers.CacheControl = "no-store";
        var request = context.Request;
        if (operation == GatewayOperation.Messages)
        {
            context.Response.Headers["request-id"] = context.TraceIdentifier;
            if (AnthropicMessages.ValidateHeaders(request) is { } headerError)
            {
                await headerError.ToResult(context).ExecuteAsync(context);
                return;
            }
        }
        if (request.ContentLength > MaxBodyBytes)
        {
            await new GatewayError(413, "Request body exceeds 1 MiB.", "request_too_large").ToResult(context).ExecuteAsync(context);
            return;
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size &&
            (size.MaxRequestBodySize is null || size.MaxRequestBodySize > MaxBodyBytes))
            size.MaxRequestBodySize = MaxBodyBytes;

        GatewayRequestResult validation;
        try
        {
            var body = await JsonNode.ParseAsync(request.Body, cancellationToken: context.RequestAborted);
            validation = body is JsonObject objectBody
                ? GatewayRequest.Read(objectBody, catalog, operation)
                : new(Error: new(400, "Provide a JSON request object.", "invalid_json"));
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == 413)
        {
            validation = new(Error: new(413, "Request body exceeds 1 MiB.", "request_too_large"));
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            validation = new(Error: new(400, "The request body is not valid JSON.", "invalid_json"));
        }

        if (validation.Error is { } error)
        {
            await error.ToResult(context).ExecuteAsync(context);
            return;
        }

        var key = Guid.Parse(context.User.FindFirstValue(KelidApiKeyHandler.KeyIdClaim)!);
        var owner = context.User.FindFirstValue(KelidApiKeyHandler.BillingSubjectClaim)!;
        try
        {
            await relay.SendAsync(context, validation.Request!, key, owner);
        }
        catch (NpgsqlException) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
        {
            await new GatewayError(503, "The wallet is temporarily unavailable.", "wallet_unavailable").ToResult(context).ExecuteAsync(context);
        }
    }
}
