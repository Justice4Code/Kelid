namespace Kelid.Api.Checkout;

internal static class TopUpQuotes
{
    public static void AddTopUpQuotes(this IServiceCollection services)
    {
        services.AddSingleton<TopUpQuoteCalculator>();
    }

    public static void MapTopUpQuotes(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/checkout/top-up-quote", GetQuoteAsync);
    }

    private static async Task<IResult> GetQuoteAsync(
        decimal? amountUsd,
        TopUpQuoteCalculator calculator,
        HttpResponse response,
        CancellationToken token)
    {
        response.Headers.CacheControl = "no-store";
        var result = await calculator.CalculateAsync(amountUsd, token);
        return result.Quote is { } quote ? Results.Ok(quote) : QuoteProblem(result);
    }

    public static IResult QuoteProblem(TopUpQuoteResult result)
    {
        return result.RateUnavailable
            ? Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                detail: "No recent Nobitex USDC/IRR trade price is available.")
            : Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["amountUsd"] = [result.AmountError!]
            });
    }
}

internal sealed class TopUpQuoteCalculator(NobitexUsdcPriceClient nobitex, TimeProvider clock)
{
    private const decimal MinimumUsd = 5m;
    private static readonly TimeSpan QuoteLifetime = TimeSpan.FromMinutes(15);
    private const string AmountTooLarge = "The converted amount is too large.";

    public async Task<TopUpQuoteResult> CalculateAsync(decimal? amountUsd, CancellationToken token)
    {
        if (amountUsd is not { } amount || amount < MinimumUsd || decimal.Round(amount, 2) != amount)
            return new(AmountError: "Enter at least 5 USD with no more than two decimal places.");

        var price = await nobitex.GetCurrentPriceAsync(token);
        if (price is null)
            return new(RateUnavailable: true);

        // A checkout USD is priced at one USDC, in rials.
        var irrPerUsd = price.IrrPerUsdc;
        if (irrPerUsd >= 1m && amount > long.MaxValue / irrPerUsd)
            return new(AmountError: AmountTooLarge);

        var amountIrr = decimal.Ceiling(amount * irrPerUsd);
        if (amountIrr > long.MaxValue)
            return new(AmountError: AmountTooLarge);

        var now = clock.GetUtcNow();
        return new(new TopUpQuote(
            amount,
            (long)amountIrr,
            irrPerUsd,
            price.TradedAtUtc,
            now,
            now.Add(QuoteLifetime),
            UsesFallbackRate: false));
    }
}

internal sealed record TopUpQuoteResult(TopUpQuote? Quote = null, string? AmountError = null, bool RateUnavailable = false);

internal sealed record TopUpQuote(
    decimal AmountUsd,
    long AmountIrr,
    decimal IrrPerUsd,
    DateTimeOffset RateObservedAtUtc,
    DateTimeOffset QuotedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    bool UsesFallbackRate)
{
    public decimal AmountToman => AmountIrr / 10m;
    public decimal TomanPerUsd => IrrPerUsd / 10m;
}
