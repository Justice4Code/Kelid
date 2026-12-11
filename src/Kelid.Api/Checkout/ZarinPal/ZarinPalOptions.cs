using System.Net.Http.Headers;
using Microsoft.Extensions.Options;

namespace Kelid.Api.Checkout.ZarinPal;

internal sealed class ZarinPalOptions
{
    public const string SectionName = "Checkout:ZarinPal";

    public string? MerchantId { get; set; }
    public bool Sandbox { get; set; } = true;
    public Uri? CallbackUrl { get; set; }
}

internal static class ZarinPalRegistration
{
    public static void AddZarinPal(this IServiceCollection services)
    {
        services.AddOptions<ZarinPalOptions>()
            .BindConfiguration(ZarinPalOptions.SectionName)
            .Validate(options => options.MerchantId is null || Guid.TryParseExact(options.MerchantId, "D", out _),
                "Checkout:ZarinPal:MerchantId must be a UUID.")
            .Validate(options => options.CallbackUrl is null ||
                (options.CallbackUrl.IsAbsoluteUri && options.CallbackUrl.Scheme == Uri.UriSchemeHttps &&
                 options.CallbackUrl.Query.Length == 0 && options.CallbackUrl.Fragment.Length == 0),
                "Checkout:ZarinPal:CallbackUrl must be an absolute HTTPS URL without a query string or fragment.")
            .ValidateOnStart();

        services.AddHttpClient("ZarinPal", (provider, client) =>
        {
            var options = provider.GetRequiredService<IOptions<ZarinPalOptions>>().Value;
            client.BaseAddress = new Uri(options.Sandbox
                ? "https://sandbox.zarinpal.com/"
                : "https://payment.zarinpal.com/");
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            client.Timeout = TimeSpan.FromSeconds(10);
            client.MaxResponseContentBufferSize = 64 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        })
            .AddTypedClient<ZarinPalVerificationClient>()
            .AddTypedClient<ZarinPalPaymentClient>();
    }
}
