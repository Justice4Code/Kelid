using System.Globalization;
using System.Text.Json;

namespace Kelid.Api.Checkout;

internal sealed class NobitexUsdcPriceClient(
    IHttpClientFactory httpClientFactory,
    TimeProvider clock,
    IHostApplicationLifetime lifetime,
    ILogger<NobitexUsdcPriceClient> logger) : IDisposable
{
    public const string ClientName = "Nobitex";
    public const string Market = "USDCIRT";
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaximumTradeAge = TimeSpan.FromMinutes(5);
    private readonly SemaphoreSlim refreshLock = new(1, 1);
    private NobitexUsdcPrice? cachedPrice;
    private DateTimeOffset refreshAtUtc;

    public async Task<NobitexUsdcPrice?> GetCurrentPriceAsync(CancellationToken cancellationToken)
    {
        await refreshLock.WaitAsync(cancellationToken);
        try
        {
            if (clock.GetUtcNow() >= refreshAtUtc)
            {
                cachedPrice = await FetchPriceAsync(lifetime.ApplicationStopping);
                refreshAtUtc = clock.GetUtcNow().Add(RefreshInterval);
            }

            var now = clock.GetUtcNow();
            return cachedPrice is { } price &&
                price.TradedAtUtc <= now && now - price.TradedAtUtc < MaximumTradeAge
                ? price
                : null;
        }
        finally
        {
            refreshLock.Release();
        }
    }

    private async Task<NobitexUsdcPrice?> FetchPriceAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var client = httpClientFactory.CreateClient(ClientName);
            var response = await client.GetFromJsonAsync<TradeResponse>($"/v2/trades/{Market}", cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (response is not { Status: "ok", Trades.Length: > 0 })
                return null;

            var trade = response.Trades.MaxBy(trade => trade?.Time);
            var now = clock.GetUtcNow();
            if (trade?.Time is not { } tradeTime ||
                tradeTime > now.ToUnixTimeMilliseconds() ||
                tradeTime <= now.Subtract(MaximumTradeAge).ToUnixTimeMilliseconds() ||
                !decimal.TryParse(trade.Price, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var price) ||
                price <= 0m)
            {
                return null;
            }

            return new NobitexUsdcPrice(Market, price, DateTimeOffset.FromUnixTimeMilliseconds(tradeTime));
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException ||
            exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Could not fetch the Nobitex {Market} trade price.", Market);
            return null;
        }
    }

    public void Dispose() => refreshLock.Dispose();

    private sealed record TradeResponse(string? Status, Trade?[]? Trades);
    private sealed record Trade(long? Time, string? Price);
}

internal sealed record NobitexUsdcPrice(string Market, decimal IrrPerUsdc, DateTimeOffset TradedAtUtc)
{
    public decimal TomanPerUsdc => IrrPerUsdc / 10m;
}
