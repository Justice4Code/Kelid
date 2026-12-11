using Kelid.Api.Accounts;
using Kelid.Api.Checkout.Funding;
using Kelid.Api.Gateway;
using Npgsql;
using NpgsqlTypes;

namespace Kelid.Api.Checkout;

internal sealed class CheckoutInvoiceStore(IConfiguration configuration, TimeProvider clock) : IAsyncDisposable
{
    private const string CreateSchema = """
        SELECT pg_advisory_xact_lock(651908172034540416);

        CREATE TABLE IF NOT EXISTS checkout_invoices (
            id uuid PRIMARY KEY,
            owner_id text NOT NULL,
            request_id uuid NOT NULL,
            authority text UNIQUE,
            quoted_usd numeric NOT NULL CHECK (quoted_usd >= 5),
            quoted_irr bigint NOT NULL CHECK (quoted_irr > 0),
            quoted_irr_per_usd numeric NOT NULL CHECK (quoted_irr_per_usd > 0),
            rate_observed_at timestamptz NOT NULL,
            quoted_at timestamptz NOT NULL,
            expires_at timestamptz NOT NULL CHECK (expires_at > quoted_at),
            uses_fallback_rate boolean NOT NULL,
            payment_reference text UNIQUE,
            received_irr bigint,
            verified_at timestamptz,
            credit_usd numeric CHECK (credit_usd IS NULL OR (credit_usd > 0 AND payment_reference IS NOT NULL)),
            credit_irr_per_usdc numeric,
            credit_trade_at timestamptz,
            UNIQUE (owner_id, request_id),
            CHECK (
                (payment_reference IS NULL AND received_irr IS NULL AND verified_at IS NULL) OR
                (authority IS NOT NULL AND payment_reference IS NOT NULL AND received_irr IS NOT NULL AND
                 received_irr = quoted_irr AND verified_at IS NOT NULL AND verified_at >= quoted_at)
            ),
            CHECK (
                (credit_irr_per_usdc IS NULL AND credit_trade_at IS NULL) OR
                (credit_usd IS NOT NULL AND credit_irr_per_usdc IS NOT NULL AND
                 credit_irr_per_usdc > 0 AND credit_trade_at IS NOT NULL)
            )
        );

        CREATE TABLE IF NOT EXISTS checkout_wallet_credits (
            invoice_id uuid PRIMARY KEY REFERENCES checkout_invoices(id),
            owner_id text NOT NULL,
            credit_usd numeric NOT NULL CHECK (credit_usd > 0),
            net_funding_usd numeric NOT NULL CHECK (net_funding_usd > 0),
            confirmed_by text NOT NULL,
            confirmed_at timestamptz NOT NULL
        );

        ALTER TABLE checkout_invoices ADD COLUMN IF NOT EXISTS automatic_funding_checked_at timestamptz;
        ALTER TABLE checkout_wallet_credits ADD COLUMN IF NOT EXISTS funding_source text NOT NULL DEFAULT 'manual'
            CHECK (funding_source IN ('manual', 'openrouter'));
        ALTER TABLE checkout_wallet_credits ADD COLUMN IF NOT EXISTS upstream_available_usd numeric;
        ALTER TABLE checkout_wallet_credits ADD COLUMN IF NOT EXISTS upstream_observed_at timestamptz;

        CREATE INDEX IF NOT EXISTS checkout_wallet_credits_owner_idx ON checkout_wallet_credits (owner_id);
        CREATE INDEX IF NOT EXISTS checkout_wallet_credits_recent_idx ON checkout_wallet_credits (confirmed_at DESC, invoice_id);
        CREATE INDEX IF NOT EXISTS checkout_invoices_verified_idx ON checkout_invoices (verified_at, id)
            WHERE payment_reference IS NOT NULL;
        CREATE INDEX IF NOT EXISTS checkout_invoices_owner_recent_idx ON checkout_invoices (owner_id, quoted_at DESC, id);

        CREATE TABLE IF NOT EXISTS checkout_fulfillment_alerts (
            invoice_id uuid NOT NULL REFERENCES checkout_invoices(id),
            channel text NOT NULL CHECK (channel IN ('telegram', 'email')),
            next_attempt_at timestamptz NOT NULL,
            attempt_count integer NOT NULL DEFAULT 0,
            lease_id uuid,
            lease_until timestamptz,
            delivered_at timestamptz,
            PRIMARY KEY (invoice_id, channel)
        );

        CREATE INDEX IF NOT EXISTS checkout_fulfillment_alerts_ready_idx
            ON checkout_fulfillment_alerts (channel, next_attempt_at, invoice_id) WHERE delivered_at IS NULL;

        INSERT INTO checkout_fulfillment_alerts (invoice_id, channel, next_attempt_at)
        SELECT i.id, channel.name, i.verified_at
        FROM checkout_invoices i
        CROSS JOIN (VALUES ('telegram'), ('email')) AS channel(name)
        WHERE i.payment_reference IS NOT NULL AND NOT EXISTS (
            SELECT 1 FROM checkout_wallet_credits c WHERE c.invoice_id = i.id
        )
        ON CONFLICT (invoice_id, channel) DO NOTHING;
        """;

    private const string SelectInvoice = """
        SELECT i.id, i.owner_id, i.authority, i.quoted_usd, i.quoted_irr, i.quoted_irr_per_usd,
            i.rate_observed_at, i.quoted_at, i.expires_at, i.uses_fallback_rate,
            i.payment_reference, i.received_irr, i.verified_at, i.credit_usd, i.credit_irr_per_usdc,
            i.credit_trade_at, c.net_funding_usd, c.confirmed_by, c.confirmed_at,
            c.funding_source, c.upstream_available_usd, c.upstream_observed_at
        FROM checkout_invoices i LEFT JOIN checkout_wallet_credits c ON c.invoice_id = i.id
        """;

    private readonly NpgsqlDataSource? database = configuration.GetConnectionString("Checkout") is { Length: > 0 } connectionString
        ? NpgsqlDataSource.Create(connectionString)
        : null;
    private readonly SemaphoreSlim schemaLock = new(1, 1);
    private volatile bool schemaReady;

    public bool IsConfigured => database is not null;

    public Task<CheckoutInvoice?> FindByIdAsync(Guid id, CancellationToken token) =>
        FindAsync("i.id = @key", id, token);

    public Task<CheckoutInvoice?> FindByAuthorityAsync(string authority, CancellationToken token) =>
        FindAsync("i.authority = @key", authority, token);

    public async Task<CheckoutInvoice?> FindByRequestAsync(string owner, Guid requestId, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var command = new NpgsqlCommand(SelectInvoice + "\nWHERE i.owner_id = @owner AND i.request_id = @request;", connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("request", requestId);
        return await ReadInvoiceAsync(command, token);
    }

    public async Task<CheckoutInvoice> ReserveAsync(string owner, Guid requestId, TopUpQuote quote, CancellationToken token)
    {
        await using (var connection = await OpenAsync(token))
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO checkout_invoices (
                    id, owner_id, request_id, quoted_usd, quoted_irr, quoted_irr_per_usd,
                    rate_observed_at, quoted_at, expires_at, uses_fallback_rate
                ) VALUES (
                    @id, @owner, @request, @quotedUsd, @quotedIrr, @rate,
                    @rateObservedAt, @quotedAt, @expiresAt, @usesFallbackRate
                ) ON CONFLICT (owner_id, request_id) DO NOTHING;
                """, connection);
            command.Parameters.AddWithValue("id", Guid.NewGuid());
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("request", requestId);
            command.Parameters.AddWithValue("quotedUsd", quote.AmountUsd);
            command.Parameters.AddWithValue("quotedIrr", quote.AmountIrr);
            command.Parameters.AddWithValue("rate", quote.IrrPerUsd);
            command.Parameters.AddWithValue("rateObservedAt", quote.RateObservedAtUtc.ToUniversalTime());
            command.Parameters.AddWithValue("quotedAt", quote.QuotedAtUtc.ToUniversalTime());
            command.Parameters.AddWithValue("expiresAt", quote.ExpiresAtUtc.ToUniversalTime());
            command.Parameters.AddWithValue("usesFallbackRate", quote.UsesFallbackRate);
            await command.ExecuteNonQueryAsync(token);
        }

        return await FindByRequestAsync(owner, requestId, token)
            ?? throw new InvalidOperationException("The invoice reservation could not be loaded.");
    }

    public async Task<CheckoutInvoice> AttachAuthorityAsync(
        Guid invoiceId, Func<CheckoutInvoice, CancellationToken, Task<string?>> startPayment, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var select = new NpgsqlCommand(SelectInvoice + "\nWHERE i.id = @id FOR UPDATE OF i;", connection, transaction);
        select.Parameters.AddWithValue("id", invoiceId);
        var invoice = await ReadInvoiceAsync(select, token)
            ?? throw new InvalidOperationException("The invoice reservation could not be loaded.");
        if (invoice.Authority is not null)
            return invoice;

        // A second request waits for the first authority to be saved before it can call ZarinPal.
        var authority = await startPayment(invoice, token);
        if (authority is null)
            return invoice;

        await using var update = new NpgsqlCommand("UPDATE checkout_invoices SET authority = @authority WHERE id = @id;", connection, transaction);
        update.Parameters.AddWithValue("id", invoiceId);
        update.Parameters.AddWithValue("authority", authority);
        await update.ExecuteNonQueryAsync(CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
        return invoice with { Authority = authority };
    }

    public async Task<CheckoutInvoice?> RecordPaymentAsync(CheckoutInvoice invoice, RecordedTopUpPayment payment, CancellationToken token)
    {
        try
        {
            await using var connection = await OpenAsync(token);
            await using var command = new NpgsqlCommand("""
                WITH saved AS (
                    UPDATE checkout_invoices
                    SET payment_reference = @reference, received_irr = @receivedIrr, verified_at = @verifiedAt
                    WHERE id = @id AND quoted_irr = @receivedIrr AND payment_reference IS NULL
                        AND quoted_at <= @verifiedAt
                    RETURNING id, verified_at
                )
                INSERT INTO checkout_fulfillment_alerts (invoice_id, channel, next_attempt_at)
                SELECT saved.id, channel.name, saved.verified_at FROM saved
                CROSS JOIN (VALUES ('telegram'), ('email')) AS channel(name);
                """, connection);
            command.Parameters.AddWithValue("id", invoice.Id);
            command.Parameters.AddWithValue("reference", payment.ReferenceId);
            command.Parameters.AddWithValue("receivedIrr", payment.Verification.ReceivedIrr);
            command.Parameters.AddWithValue("verifiedAt", payment.Verification.VerifiedAtUtc.ToUniversalTime());
            await command.ExecuteNonQueryAsync(token);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return null;
        }

        var stored = await FindByIdAsync(invoice.Id, token);
        return stored?.Payment?.ReferenceId == payment.ReferenceId ? stored : null;
    }

    public async Task<CheckoutInvoice> RecordCalculationAsync(
        Guid id, TopUpCreditCalculation calculation, CancellationToken token)
    {
        await using (var connection = await OpenAsync(token))
        {
            await using var command = new NpgsqlCommand("""
                UPDATE checkout_invoices
                SET credit_usd = @credit, credit_irr_per_usdc = @rate, credit_trade_at = @tradeAt
                WHERE id = @id AND payment_reference IS NOT NULL AND credit_usd IS NULL;
                """, connection);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("credit", calculation.CreditUsd);
            command.Parameters.AddWithValue("rate", NpgsqlDbType.Numeric, (object?)calculation.RecalculationPrice?.IrrPerUsdc ?? DBNull.Value);
            command.Parameters.AddWithValue("tradeAt", NpgsqlDbType.TimestampTz,
                (object?)calculation.RecalculationPrice?.TradedAtUtc.ToUniversalTime() ?? DBNull.Value);
            await command.ExecuteNonQueryAsync(token);
        }

        return await FindByIdAsync(id, token) ?? throw new InvalidOperationException("The priced invoice could not be loaded.");
    }

    public async Task<CheckoutInvoice?> PostWalletCreditAsync(
        Guid id, decimal netFundingUsd, string operatorId, DateTimeOffset confirmedAtUtc, CancellationToken token)
    {
        await WriteWalletCreditAsync(id, netFundingUsd, operatorId, confirmedAtUtc, null, 0m, token);

        return await FindByIdAsync(id, token);
    }

    public Task<bool> AllocateOpenRouterCreditAsync(
        Guid id, OpenRouterBalance balance, decimal reserveUsd, DateTimeOffset confirmedAtUtc, CancellationToken token) =>
        WriteWalletCreditAsync(id, null, "openrouter-prefunded", confirmedAtUtc, balance, reserveUsd, token);

    private async Task<bool> WriteWalletCreditAsync(
        Guid id, decimal? manualFundingUsd, string confirmedBy, DateTimeOffset confirmedAtUtc,
        OpenRouterBalance? balance, decimal reserveUsd, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        // All wallet credit postings share this lock. The INSERT reads the latest commitments after acquiring it.
        await using (var allocationLock = new NpgsqlCommand("SELECT pg_advisory_xact_lock(651908172034540417);", connection, transaction))
            await allocationLock.ExecuteNonQueryAsync(token);

        if (balance is not null && !balance.IsFreshAt(clock.GetUtcNow()))
            return false;

        await using var command = new NpgsqlCommand("""
            INSERT INTO checkout_wallet_credits (
                invoice_id, owner_id, credit_usd, net_funding_usd, confirmed_by, confirmed_at,
                funding_source, upstream_available_usd, upstream_observed_at
            )
            SELECT i.id, i.owner_id, i.credit_usd, COALESCE(@manualFunding, i.credit_usd),
                @operator, @confirmedAt, @source, @upstreamAvailable, @upstreamObservedAt
            FROM checkout_invoices i
            WHERE i.id = @id AND i.payment_reference IS NOT NULL AND i.credit_usd IS NOT NULL
                AND (@upstreamAvailable IS NULL OR i.credit_usd + @reserveUsd + (
                    SELECT COALESCE(SUM(GREATEST(credit_usd, net_funding_usd)), 0) FROM checkout_wallet_credits
                ) <= @upstreamAvailable)
            ON CONFLICT (invoice_id) DO NOTHING;
            """, connection, transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("manualFunding", NpgsqlDbType.Numeric, (object?)manualFundingUsd ?? DBNull.Value);
        command.Parameters.AddWithValue("operator", confirmedBy);
        command.Parameters.AddWithValue("confirmedAt", confirmedAtUtc.ToUniversalTime());
        command.Parameters.AddWithValue("source", balance is null ? "manual" : "openrouter");
        command.Parameters.AddWithValue("reserveUsd", reserveUsd);
        command.Parameters.AddWithValue("upstreamAvailable", NpgsqlDbType.Numeric, (object?)balance?.AvailableUsd ?? DBNull.Value);
        command.Parameters.AddWithValue("upstreamObservedAt", NpgsqlDbType.TimestampTz,
            (object?)balance?.ObservedAtUtc.ToUniversalTime() ?? DBNull.Value);
        var inserted = await command.ExecuteNonQueryAsync(token) == 1;
        await transaction.CommitAsync(token);
        return inserted;
    }

    public async Task<decimal> ReadWalletBalanceAsync(string owner, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var command = new NpgsqlCommand("SELECT " + GatewayUsageStore.AvailableBalance + ";", connection);
        command.Parameters.AddWithValue("owner", owner);
        return (decimal)(await command.ExecuteScalarAsync(token))!;
    }

    public async Task<CheckoutOperationsSummary> ReadOperationsSummaryAsync(CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT COUNT(*),
                COUNT(*) FILTER (WHERE c.invoice_id IS NULL),
                COUNT(*) FILTER (WHERE c.invoice_id IS NULL AND i.credit_usd IS NULL),
                COUNT(c.invoice_id),
                COALESCE(SUM(i.received_irr), 0)::text,
                COALESCE(SUM(c.credit_usd), 0),
                COALESCE(SUM(c.net_funding_usd), 0)
            FROM checkout_invoices i
            LEFT JOIN checkout_wallet_credits c ON c.invoice_id = i.id
            WHERE i.payment_reference IS NOT NULL;
            """, connection);
        await using var row = await command.ExecuteReaderAsync(token);
        await row.ReadAsync(token);
        return new(row.GetInt64(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3),
            row.GetString(4), row.GetDecimal(5), row.GetDecimal(6));
    }

    public Task<IReadOnlyList<CheckoutInvoice>> ReadFulfillmentQueueAsync(int offset, int limit, CancellationToken token) =>
        ReadInvoicesAsync("""

            WHERE i.payment_reference IS NOT NULL AND c.invoice_id IS NULL
            ORDER BY i.verified_at, i.id OFFSET @offset LIMIT @limit;
            """, null, offset, limit, token);

    public Task<IReadOnlyList<CheckoutInvoice>> ReadAutomaticFundingQueueAsync(
        DateTimeOffset checkedBefore, int limit, CancellationToken token) =>
        ReadInvoicesAsync("""

            WHERE i.payment_reference IS NOT NULL AND c.invoice_id IS NULL
                AND (i.automatic_funding_checked_at IS NULL OR i.automatic_funding_checked_at <= @checkedBefore)
            ORDER BY i.automatic_funding_checked_at NULLS FIRST, i.verified_at, i.id OFFSET @offset LIMIT @limit;
            """, null, 0, limit, token, checkedBefore);

    public async Task MarkAutomaticFundingCheckedAsync(Guid id, DateTimeOffset at, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            UPDATE checkout_invoices
            SET automatic_funding_checked_at = GREATEST(automatic_funding_checked_at, @at)
            WHERE id = @id;
            """, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("at", at.ToUniversalTime());
        await command.ExecuteNonQueryAsync(token);
    }

    public Task<IReadOnlyList<CheckoutInvoice>> ReadCustomerInvoicesAsync(string owner, int offset, int limit, CancellationToken token) =>
        ReadInvoicesAsync("""

            WHERE i.owner_id = @owner
            ORDER BY i.quoted_at DESC, i.id OFFSET @offset LIMIT @limit;
            """, owner, offset, limit, token);

    public Task<IReadOnlyList<CheckoutInvoice>> ReadFulfilledInvoicesAsync(int offset, int limit, CancellationToken token) =>
        ReadInvoicesAsync("""

            WHERE c.invoice_id IS NOT NULL
            ORDER BY c.confirmed_at DESC, i.id OFFSET @offset LIMIT @limit;
            """, null, offset, limit, token);

    private async Task<IReadOnlyList<CheckoutInvoice>> ReadInvoicesAsync(
        string query, string? owner, int offset, int limit, CancellationToken token, DateTimeOffset? checkedBefore = null)
    {
        await using var connection = await OpenAsync(token);
        await using var command = new NpgsqlCommand(SelectInvoice + query, connection);
        if (owner is not null)
            command.Parameters.AddWithValue("owner", owner);
        if (checkedBefore is { } time)
            command.Parameters.AddWithValue("checkedBefore", time.ToUniversalTime());
        command.Parameters.AddWithValue("offset", offset);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(token);
        var invoices = new List<CheckoutInvoice>();
        while (await reader.ReadAsync(token))
            invoices.Add(ReadInvoice(reader));

        return invoices;
    }

    private async Task<CheckoutInvoice?> FindAsync(string predicate, object key, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var command = new NpgsqlCommand(SelectInvoice + "\nWHERE " + predicate + ";", connection);
        command.Parameters.AddWithValue("key", key);
        return await ReadInvoiceAsync(command, token);
    }

    private static async Task<CheckoutInvoice?> ReadInvoiceAsync(NpgsqlCommand command, CancellationToken token)
    {
        await using var row = await command.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? ReadInvoice(row) : null;
    }

    private static CheckoutInvoice ReadInvoice(NpgsqlDataReader row)
    {
        var quote = new TopUpQuote(row.GetDecimal(3), row.GetInt64(4), row.GetDecimal(5),
            row.GetFieldValue<DateTimeOffset>(6), row.GetFieldValue<DateTimeOffset>(7),
            row.GetFieldValue<DateTimeOffset>(8), row.GetBoolean(9));
        var payment = row.IsDBNull(10)
            ? null
            : new RecordedTopUpPayment(row.GetString(10), new(row.GetInt64(11), row.GetFieldValue<DateTimeOffset>(12)));
        var creditUsd = row.IsDBNull(13) ? (decimal?)null : row.GetDecimal(13);
        var rate = row.IsDBNull(14) ? null : new NobitexUsdcPrice(
            NobitexUsdcPriceClient.Market, row.GetDecimal(14), row.GetFieldValue<DateTimeOffset>(15));
        var funding = row.IsDBNull(16) ? null : new WalletFunding(
            row.GetDecimal(16), row.GetString(17), row.GetFieldValue<DateTimeOffset>(18), row.GetString(19),
            row.IsDBNull(20) ? null : row.GetDecimal(20),
            row.IsDBNull(21) ? null : row.GetFieldValue<DateTimeOffset>(21));
        return new CheckoutInvoice(row.GetGuid(0), row.GetString(1), row.IsDBNull(2) ? null : row.GetString(2),
            quote, payment, creditUsd, rate, funding);
    }

    internal async Task<NpgsqlConnection> OpenAsync(CancellationToken token)
    {
        if (database is null)
            throw new InvalidOperationException("ConnectionStrings:Checkout is required.");

        var connection = await database.OpenConnectionAsync(token);
        try
        {
            if (!schemaReady)
            {
                await schemaLock.WaitAsync(token);
                try
                {
                    if (!schemaReady)
                    {
                        await using var transaction = await connection.BeginTransactionAsync(token);
                        await using var command = new NpgsqlCommand(
                            CreateSchema + "\n" + AccountStore.Schema + "\n" + GatewayUsageStore.Schema, connection, transaction);
                        await command.ExecuteNonQueryAsync(token);
                        await transaction.CommitAsync(token);
                        schemaReady = true;
                    }
                }
                finally
                {
                    schemaLock.Release();
                }
            }

            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        schemaLock.Dispose();
        if (database is not null)
            await database.DisposeAsync();
    }
}

internal sealed record CheckoutInvoice(
    Guid Id, string OwnerId, string? Authority, TopUpQuote Quote, RecordedTopUpPayment? Payment,
    decimal? CreditUsd, NobitexUsdcPrice? RecalculationPrice, WalletFunding? Funding);

internal sealed record RecordedTopUpPayment(string ReferenceId, VerifiedTopUpPayment Verification);

internal sealed record WalletFunding(
    decimal NetFundingUsd, string ConfirmedBy, DateTimeOffset ConfirmedAtUtc, string FundingSource,
    decimal? UpstreamAvailableUsd, DateTimeOffset? UpstreamObservedAtUtc);

internal sealed record CheckoutOperationsSummary(
    long VerifiedTopUps, long PendingTopUps, long PendingExchangeRate, long FulfilledTopUps,
    string ReceivedIrr, decimal PostedCreditUsd, decimal NetFundingUsd);
