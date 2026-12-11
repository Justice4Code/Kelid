using System.Net.Sockets;
using System.Text.Json;
using MailKit;
using MailKit.Security;
using Microsoft.Extensions.Options;

namespace Kelid.Api.Checkout.Alerts;

internal sealed class FulfillmentAlertWorker(
    CheckoutInvoiceStore invoices,
    FulfillmentAlertStore alerts,
    FulfillmentAlertSender sender,
    IOptions<FulfillmentAlertOptions> options,
    TimeProvider clock,
    ILogger<FulfillmentAlertWorker> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ActiveInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(20);

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var channels = new List<AlertChannel>();
        if (options.Value.Telegram.Enabled) channels.Add(AlertChannel.Telegram);
        if (options.Value.Email.Enabled) channels.Add(AlertChannel.Email);
        if (channels.Count == 0) return Task.CompletedTask;

        if (!invoices.IsConfigured)
        {
            logger.LogWarning("Fulfillment alerts require the PostgreSQL checkout connection string.");
            return Task.CompletedTask;
        }

        return Task.WhenAll(channels.Select(channel => ProcessChannelAsync(channel, stoppingToken)));
    }

    private async Task ProcessChannelAsync(AlertChannel channel, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var worked = false;
            try
            {
                if (await alerts.ClaimAsync(channel, clock.GetUtcNow(), stoppingToken) is { } alert)
                {
                    await DeliverAsync(alert, stoppingToken);
                    worked = true;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Fulfillment alert worker failed on {Channel} ({ExceptionType}).",
                    channel, exception.GetType().Name);
            }

            await Task.Delay(worked ? ActiveInterval : PollInterval, clock, stoppingToken);
        }
    }

    private async Task DeliverAsync(FulfillmentAlert alert, CancellationToken stoppingToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(DeliveryTimeout);
        AlertDeliveryResult result;
        string? failureType = null;
        try
        {
            result = await sender.SendAsync(alert, timeout.Token);
        }
        catch (Exception exception) when (exception is HttpRequestException or SocketException or IOException or
            JsonException or ProtocolException or CommandException or ServiceNotConnectedException or
            ServiceNotAuthenticatedException or
            MailKit.Security.AuthenticationException or SslHandshakeException or NotSupportedException ||
            exception is OperationCanceledException && !stoppingToken.IsCancellationRequested)
        {
            // Transport errors can contain bot tokens, server details, or SMTP addresses.
            failureType = exception.GetType().Name;
            result = new(false);
        }

        var now = clock.GetUtcNow();
        if (result.Delivered)
        {
            await alerts.CompleteAsync(alert, true, now, CancellationToken.None);
            return;
        }

        var delay = TimeSpan.FromSeconds(30 * Math.Pow(2, Math.Clamp(alert.AttemptCount - 1, 0, 7)));
        if (result.RetryAfter > delay)
            delay = result.RetryAfter.Value;
        var retryAt = now.Add(delay);
        await alerts.CompleteAsync(alert, false, retryAt, stoppingToken);
        logger.LogWarning(
            "Fulfillment alert for {InvoiceId} on {Channel} did not receive confirmation. HTTP status {HttpStatus}, error {FailureType}. Retrying at {RetryAtUtc}.",
            alert.InvoiceId, alert.Channel, result.HttpStatus, failureType, retryAt);
    }
}
