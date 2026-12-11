using Microsoft.Extensions.Options;

namespace Kelid.Api.Catalog;

internal static class ModelCatalog
{
    private const int PricePrecision = 8;

    public static void AddModelCatalog(this IServiceCollection services)
    {
        services.AddSingleton<IValidateOptions<CatalogOptions>, CatalogOptionsValidator>();
        services.AddOptions<CatalogOptions>()
            .BindConfiguration(CatalogOptions.SectionName, binder => binder.ErrorOnUnknownConfiguration = true)
            .ValidateOnStart();
    }

    public static void MapModelCatalog(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/catalog/models", GetModels);
    }

    private static IResult GetModels(string? language, IOptions<CatalogOptions> catalog, HttpResponse response)
    {
        var locale = language?.ToLowerInvariant() ?? "en";
        if (locale is not ("en" or "fa"))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                detail: "The language must be 'en' or 'fa'.");
        }

        var options = catalog.Value;
        var models = options.Models
            .Where(model => model.Published)
            .OrderBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
            .Select(model => new PublicModel(
                model.Id,
                locale == "fa" ? model.NameFa : model.NameEn,
                model.Capabilities,
                model.Rates.Select(rate => ToPublicRate(rate, model.DiscountRate, options.TaxRate)).ToArray()))
            .ToArray();

        response.Headers.ContentLanguage = locale;
        return Results.Ok(new CatalogResponse("USD", models));
    }

    private static PublicRate ToPublicRate(ModelRate rate, decimal discountRate, decimal taxRate)
    {
        return new PublicRate(rate.Unit!.Value, RetailRate(rate.ListPriceUsd!.Value, discountRate, taxRate));
    }

    internal static decimal RetailRate(decimal listPrice, decimal discountRate, decimal taxRate) =>
        decimal.Round(listPrice * (1 - discountRate) * (1 + taxRate), PricePrecision, MidpointRounding.AwayFromZero);

    private sealed record CatalogResponse(string Currency, PublicModel[] Models);
    private sealed record PublicModel(string Id, string Name, ModelCapability[] Capabilities, PublicRate[] Rates);
    private sealed record PublicRate(BillingUnit Unit, decimal PriceUsdIncludingTax);
}
