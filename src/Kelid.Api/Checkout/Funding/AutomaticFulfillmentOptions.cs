namespace Kelid.Api.Checkout.Funding;

internal sealed class AutomaticFulfillmentOptions
{
    public const string Section = "Checkout:OpenRouter";
    public bool AutomaticFulfillment { get; set; }
    public string? ManagementKey { get; set; }
    public decimal MinimumReserveUsd { get; set; }
}

internal static class AutomaticFulfillmentRegistration
{
    public static void AddAutomaticFulfillment(this IServiceCollection services)
    {
        services.AddOptions<AutomaticFulfillmentOptions>()
            .BindConfiguration(AutomaticFulfillmentOptions.Section)
            .Validate(options => options.MinimumReserveUsd >= 0m, "OpenRouter minimum reserve must be nonnegative.")
            .Validate(options => !options.AutomaticFulfillment ||
                (!string.IsNullOrWhiteSpace(options.ManagementKey) && !options.ManagementKey.Any(char.IsWhiteSpace)),
                "Automatic OpenRouter fulfillment requires a management key.")
            .ValidateOnStart();

        services.AddHttpClient(OpenRouterCreditsClient.ClientName, client =>
        {
            client.BaseAddress = new Uri("https://openrouter.ai/");
            client.Timeout = TimeSpan.FromSeconds(5);
            client.MaxResponseContentBufferSize = 64 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        });

        services.AddSingleton<OpenRouterCreditsClient>();
        services.AddHostedService<AutomaticFulfillmentWorker>();
    }
}
