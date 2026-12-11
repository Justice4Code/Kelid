using Kelid.Api.Checkout.Funding;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Kelid.Api.Checkout.Alerts;

internal sealed class FulfillmentAlertStore(CheckoutInvoiceStore invoices, IOptions<AutomaticFulfillmentOptions> funding)
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan AutomaticCheckWindow = TimeSpan.FromMinutes(2);

    public async Task<FulfillmentAlert?> ClaimAsync(AlertChannel channel, DateTimeOffset now, CancellationToken token)
    {
        await using var connection = await invoices.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            WITH ready AS (
                SELECT a.invoice_id, i.received_irr
                FROM checkout_fulfillment_alerts a
                JOIN checkout_invoices i ON i.id = a.invoice_id
                WHERE a.channel = @channel AND a.delivered_at IS NULL AND a.next_attempt_at <= @now
                    AND (a.lease_until IS NULL OR a.lease_until <= @now)
                    AND (NOT @waitForAutomatic OR i.automatic_funding_checked_at IS NOT NULL OR i.verified_at <= @waitUntil)
                    AND NOT EXISTS (SELECT 1 FROM checkout_wallet_credits c WHERE c.invoice_id = a.invoice_id)
                ORDER BY a.next_attempt_at, a.invoice_id
                LIMIT 1 FOR UPDATE OF a SKIP LOCKED
            )
            UPDATE checkout_fulfillment_alerts a
            SET lease_id = @leaseId, lease_until = @leaseUntil, attempt_count = attempt_count + 1
            FROM ready WHERE a.invoice_id = ready.invoice_id AND a.channel = @channel
            RETURNING a.invoice_id, a.attempt_count, ready.received_irr;
            """, connection);
        var leaseId = Guid.NewGuid();
        command.Parameters.AddWithValue("channel", ChannelName(channel));
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        command.Parameters.AddWithValue("waitForAutomatic", funding.Value.AutomaticFulfillment);
        command.Parameters.AddWithValue("waitUntil", now.Subtract(AutomaticCheckWindow).ToUniversalTime());
        command.Parameters.AddWithValue("leaseId", leaseId);
        command.Parameters.AddWithValue("leaseUntil", now.Add(LeaseDuration).ToUniversalTime());
        await using var row = await command.ExecuteReaderAsync(token);
        return await row.ReadAsync(token)
            ? new FulfillmentAlert(row.GetGuid(0), channel, leaseId, row.GetInt32(1), row.GetInt64(2))
            : null;
    }

    public async Task CompleteAsync(
        FulfillmentAlert alert, bool delivered, DateTimeOffset at, CancellationToken token)
    {
        await using var connection = await invoices.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            UPDATE checkout_fulfillment_alerts
            SET lease_id = NULL, lease_until = NULL,
                delivered_at = CASE WHEN @delivered THEN @at ELSE NULL END,
                next_attempt_at = @at
            WHERE invoice_id = @invoiceId AND channel = @channel AND lease_id = @leaseId;
            """, connection);
        command.Parameters.AddWithValue("invoiceId", alert.InvoiceId);
        command.Parameters.AddWithValue("channel", ChannelName(alert.Channel));
        command.Parameters.AddWithValue("leaseId", alert.LeaseId);
        command.Parameters.AddWithValue("delivered", delivered);
        command.Parameters.AddWithValue("at", at.ToUniversalTime());
        await command.ExecuteNonQueryAsync(token);
    }

    private static string ChannelName(AlertChannel channel) => channel.ToString().ToLowerInvariant();
}

internal enum AlertChannel { Telegram, Email }

internal sealed record FulfillmentAlert(Guid InvoiceId, AlertChannel Channel, Guid LeaseId, int AttemptCount, long ReceivedIrr);
