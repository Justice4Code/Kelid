using System.Globalization;
using System.Net;
using System.Text.Json.Serialization;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Kelid.Api.Checkout.Alerts;

internal sealed class FulfillmentAlertSender(
    IHttpClientFactory clients,
    Func<SmtpClient> createSmtpClient,
    IOptions<FulfillmentAlertOptions> options,
    TimeProvider clock)
{
    public const string TelegramClient = "TelegramFulfillmentAlerts";

    public Task<AlertDeliveryResult> SendAsync(FulfillmentAlert alert, CancellationToken token)
    {
        var amount = alert.ReceivedIrr.ToString("N0", CultureInfo.InvariantCulture);
        var text = $"Kelid top-up awaiting fulfillment\nInvoice: {alert.InvoiceId:D}\nPayment received: {amount} IRR";
        if (options.Value.OperationsUrl is { } operations)
            text += $"\nCheckout operations: {operations.AbsoluteUri}";

        return alert.Channel == AlertChannel.Telegram
            ? SendTelegramAsync(text, token)
            : SendEmailAsync(alert.InvoiceId, text, token);
    }

    private async Task<AlertDeliveryResult> SendTelegramAsync(string text, CancellationToken token)
    {
        var settings = options.Value.Telegram;
        using var client = clients.CreateClient(TelegramClient);
        using var response = await client.PostAsJsonAsync($"/bot{settings.BotToken}/sendMessage", new
        {
            chat_id = settings.ChatId,
            text,
            link_preview_options = new { is_disabled = true }
        }, token);

        if (response.IsSuccessStatusCode)
        {
            var message = await response.Content.ReadFromJsonAsync<TelegramReply>(token);
            return new(message?.Ok == true);
        }

        var retryHeader = response.Headers.RetryAfter;
        var retryAfter = retryHeader?.Delta ?? retryHeader?.Date - clock.GetUtcNow();
        if (response.StatusCode == HttpStatusCode.TooManyRequests && retryAfter is null &&
            string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            var limit = await response.Content.ReadFromJsonAsync<TelegramReply>(token);
            if (limit?.Parameters?.RetryAfter is > 0 and var seconds)
                retryAfter = TimeSpan.FromSeconds(seconds);
        }

        return new(false, retryAfter, (int)response.StatusCode);
    }

    private async Task<AlertDeliveryResult> SendEmailAsync(Guid invoiceId, string text, CancellationToken token)
    {
        var settings = options.Value.Email;
        var sender = MailboxAddress.Parse(settings.From!);
        using var message = new MimeMessage
        {
            Subject = "Kelid top-up awaiting fulfillment",
            MessageId = $"kelid-fulfillment-{invoiceId:N}@{sender.Domain}",
            Body = new TextPart("plain") { Text = text }
        };
        message.From.Add(sender);
        message.To.Add(MailboxAddress.Parse(settings.To!));

        using var smtp = createSmtpClient();
        await smtp.ConnectAsync(settings.Host!, settings.Port,
            settings.UseImplicitTls ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, token);
        if (settings.Username is { } username)
            await smtp.AuthenticateAsync(username, settings.Password!, token);

        var result = await smtp.SendAsync(new SendRequest(message), token);
        return new(result.AcceptedRecipients.Count == 1);
    }

    private sealed record TelegramReply(bool Ok, TelegramParameters? Parameters);
    private sealed record TelegramParameters([property: JsonPropertyName("retry_after")] int RetryAfter);
}

internal sealed record AlertDeliveryResult(bool Delivered, TimeSpan? RetryAfter = null, int? HttpStatus = null);
