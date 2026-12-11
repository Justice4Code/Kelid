using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace Kelid.Api.Checkout.Funding;

internal sealed class OpenRouterCreditsClient(
    IHttpClientFactory clients,
    IOptions<AutomaticFulfillmentOptions> options,
    TimeProvider clock,
    ILogger<OpenRouterCreditsClient> logger)
{
    public const string ClientName = "OpenRouterCheckoutCredits";

    public async Task<OpenRouterBalance?> ReadAsync(CancellationToken token)
    {
        using var client = clients.CreateClient(ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/credits");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Value.ManagementKey);

        try
        {
            using var response = await client.SendAsync(request, token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("OpenRouter credits lookup returned HTTP {StatusCode}.", (int)response.StatusCode);
                return null;
            }

            var result = await response.Content.ReadFromJsonAsync<CreditsResponse>(token);
            if (result?.Data is not { TotalCredits: >= 0m and var credits, TotalUsage: >= 0m and var used })
            {
                logger.LogWarning("OpenRouter credits lookup returned an incomplete balance.");
                return null;
            }

            return new(Math.Max(0m, credits - used), clock.GetUtcNow());
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException ||
            exception is OperationCanceledException && !token.IsCancellationRequested)
        {
            logger.LogWarning("OpenRouter credits lookup failed ({ExceptionType}).", exception.GetType().Name);
            return null;
        }
    }

    private sealed record CreditsResponse(CreditsData? Data);
    private sealed record CreditsData(
        [property: JsonPropertyName("total_credits")] decimal? TotalCredits,
        [property: JsonPropertyName("total_usage")] decimal? TotalUsage);
}

internal sealed record OpenRouterBalance(decimal AvailableUsd, DateTimeOffset ObservedAtUtc)
{
    private static readonly TimeSpan MaximumAge = TimeSpan.FromSeconds(30);

    public bool IsFreshAt(DateTimeOffset now) => now >= ObservedAtUtc && now - ObservedAtUtc < MaximumAge;
}
