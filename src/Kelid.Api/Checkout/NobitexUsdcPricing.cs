namespace Kelid.Api.Checkout;

internal static class NobitexUsdcPricing
{
    public static void AddNobitexUsdcPricing(this IServiceCollection services)
    {
        services.AddHttpClient(NobitexUsdcPriceClient.ClientName, (provider, client) =>
        {
            var configuration = provider.GetRequiredService<IConfiguration>();
            var baseUrl = configuration["Checkout:Nobitex:BaseUrl"] ?? "https://apiv2.nobitex.ir/";
            client.BaseAddress = new Uri(baseUrl, UriKind.Absolute);
            client.Timeout = TimeSpan.FromSeconds(5);
        });
        services.AddSingleton<NobitexUsdcPriceClient>();
    }

    public static void MapNobitexUsdcPricing(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/checkout/nobitex/usdc-price", GetPriceAsync);
    }

    private static async Task<IResult> GetPriceAsync(
        NobitexUsdcPriceClient pricing,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        response.Headers.CacheControl = "no-store";
        var price = await pricing.GetCurrentPriceAsync(cancellationToken);
        return price is null
            ? Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                detail: "No recent Nobitex USDC/IRR trade price is available.")
            : Results.Ok(price);
    }
}
