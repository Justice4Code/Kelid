using System.Text.Json;
using System.Text.Json.Serialization;
using Kelid.Api.Accounts;
using Kelid.Api.Catalog;
using Kelid.Api.Checkout;
using Kelid.Api.Checkout.Alerts;
using Kelid.Api.Checkout.Funding;
using Kelid.Api.Checkout.ZarinPal;
using Kelid.Api.Gateway;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));
builder.Services.AddHealthChecks();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddModelCatalog();
builder.Services.AddTopUpQuotes();
builder.Services.AddNobitexUsdcPricing();
builder.Services.AddSingleton<TopUpCreditCalculator>();
builder.Services.AddSingleton<CheckoutInvoiceStore>();
builder.Services.AddAutomaticFulfillment();
builder.Services.AddFulfillmentAlerts();
builder.Services.AddZarinPal();
builder.Services.AddTransient<ZarinPalInvoiceVerifier>();
var checkoutEnabled = builder.Services.AddCheckoutIdentity(builder.Configuration);
if (checkoutEnabled)
{
    builder.Services.AddDeveloperAccounts();
    builder.Services.AddOpenAiGateway();
}

var app = builder.Build();

app.MapHealthChecks("/health");
app.MapModelCatalog();
app.MapTopUpQuotes();
app.MapNobitexUsdcPricing();
app.MapCheckoutWebConfig(checkoutEnabled);
if (checkoutEnabled)
{
    app.UseAuthentication();
    app.UseAuthorization();
    app.MapCheckout();
    app.MapDeveloperAccounts();
    app.MapOpenAiGateway();
}

app.Run();
