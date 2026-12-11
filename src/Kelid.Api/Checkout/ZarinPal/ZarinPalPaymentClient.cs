using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Kelid.Api.Checkout.ZarinPal;

internal sealed class ZarinPalPaymentClient(
    HttpClient client,
    IOptions<ZarinPalOptions> options,
    ILogger<ZarinPalPaymentClient> logger)
{
    public bool CanStartPayment => options.Value is { MerchantId: not null, CallbackUrl: not null };

    public async Task<string?> StartAsync(CheckoutInvoice invoice, CancellationToken token)
    {
        if (options.Value is not { MerchantId: { } merchantId, CallbackUrl: { } callback })
            return null;

        try
        {
            using var response = await client.PostAsJsonAsync("/pg/v4/payment/request.json", new
            {
                merchant_id = merchantId,
                amount = invoice.Quote.AmountIrr,
                currency = "IRR",
                callback_url = callback.AbsoluteUri,
                description = "Kelid wallet top-up",
                metadata = new { order_id = invoice.Id.ToString("D") }
            }, token);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<PaymentReply>(token);
            var data = result?.Data;
            return data is { Code: 100, Authority: { } authority } && IsAuthority(authority) ? authority : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException ||
            exception is OperationCanceledException && !token.IsCancellationRequested)
        {
            logger.LogWarning("ZarinPal payment creation failed with {ExceptionType}.", exception.GetType().Name);
            return null;
        }
    }

    public Uri GetPaymentUrl(string authority) => new(client.BaseAddress!, "/pg/StartPay/" + authority);

    public static bool IsAuthority(string? authority) =>
        authority is { Length: 36 } && authority[0] is 'A' or 'S' && authority.All(char.IsAsciiLetterOrDigit);

    private sealed record PaymentReply(PaymentData? Data);
    private sealed record PaymentData(int Code, string? Authority);
}
