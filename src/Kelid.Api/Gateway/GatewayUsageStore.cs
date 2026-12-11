using Kelid.Api.Checkout;
using Npgsql;
using NpgsqlTypes;

namespace Kelid.Api.Gateway;

internal sealed class GatewayUsageStore(CheckoutInvoiceStore database, TimeProvider clock)
{
    internal const string Schema = """
        CREATE TABLE IF NOT EXISTS kelid_model_requests (
            id uuid PRIMARY KEY,
            api_key_id uuid NOT NULL REFERENCES kelid_api_keys(id),
            billing_subject text NOT NULL REFERENCES kelid_accounts(subject),
            model_id text NOT NULL,
            operation text NOT NULL CONSTRAINT kelid_model_requests_operation_v4_check
                CHECK (operation IN ('chat', 'embeddings', 'image_generation', 'speech', 'rerank')),
            state text NOT NULL CHECK (state IN ('reserved', 'settled', 'released', 'review')),
            reserved_usd numeric NOT NULL CHECK (reserved_usd >= 0),
            charged_usd numeric CHECK (charged_usd >= 0 AND charged_usd <= reserved_usd),
            input_usd_per_million numeric NOT NULL,
            output_usd_per_million numeric NOT NULL,
            input_tokens bigint,
            output_tokens bigint,
            upstream_cost_usd numeric,
            upstream_id text,
            reconciled_by text,
            created_at timestamptz NOT NULL,
            completed_at timestamptz
        );
        CREATE INDEX IF NOT EXISTS kelid_model_requests_wallet_idx
            ON kelid_model_requests (billing_subject, created_at DESC)
            WHERE state <> 'released';
        ALTER TABLE kelid_model_requests ADD COLUMN IF NOT EXISTS reconciled_by text;
        ALTER TABLE kelid_model_requests ADD COLUMN IF NOT EXISTS api_format text NOT NULL DEFAULT 'openai'
            CHECK (api_format IN ('openai', 'anthropic'));
        ALTER TABLE kelid_model_requests ADD COLUMN IF NOT EXISTS image_unit_usd numeric CHECK (image_unit_usd >= 0);
        ALTER TABLE kelid_model_requests ADD COLUMN IF NOT EXISTS requested_images integer CHECK (requested_images > 0);
        ALTER TABLE kelid_model_requests ADD COLUMN IF NOT EXISTS generated_images integer
            CHECK (generated_images > 0 AND generated_images <= requested_images);
        ALTER TABLE kelid_model_requests ADD COLUMN IF NOT EXISTS speech_usd_per_million numeric CHECK (speech_usd_per_million >= 0);
        ALTER TABLE kelid_model_requests ADD COLUMN IF NOT EXISTS input_characters integer CHECK (input_characters > 0);
        DO $migration$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint WHERE conrelid = 'kelid_model_requests'::regclass
                    AND conname = 'kelid_model_requests_operation_v4_check'
            ) THEN
                ALTER TABLE kelid_model_requests DROP CONSTRAINT IF EXISTS kelid_model_requests_operation_check;
                ALTER TABLE kelid_model_requests DROP CONSTRAINT IF EXISTS kelid_model_requests_operation_v2_check;
                ALTER TABLE kelid_model_requests DROP CONSTRAINT IF EXISTS kelid_model_requests_operation_v3_check;
                ALTER TABLE kelid_model_requests ADD CONSTRAINT kelid_model_requests_operation_v4_check
                    CHECK (operation IN ('chat', 'embeddings', 'image_generation', 'speech', 'rerank'));
            END IF;
        END;
        $migration$;
        """;

    internal const string AvailableBalance = """
        (SELECT COALESCE(SUM(credit_usd), 0) FROM checkout_wallet_credits WHERE owner_id = @owner) -
        (SELECT COALESCE(SUM(COALESCE(charged_usd, reserved_usd)), 0)
            FROM kelid_model_requests WHERE billing_subject = @owner AND state <> 'released')
        """;

    public async Task<Guid?> ReserveAsync(
        Guid apiKeyId, string owner, GatewayRequest request, CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using (var walletLock = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended(@owner, 429138517));", connection, transaction))
        {
            walletLock.Parameters.AddWithValue("owner", owner);
            await walletLock.ExecuteNonQueryAsync(token);
        }

        var id = Guid.NewGuid();
        await using var command = new NpgsqlCommand("""
            INSERT INTO kelid_model_requests (
                id, api_key_id, billing_subject, model_id, operation, state, reserved_usd,
                input_usd_per_million, output_usd_per_million, created_at, api_format, image_unit_usd, requested_images,
                speech_usd_per_million, input_characters
            )
            SELECT @id, k.id, @owner, @model, @operation, 'reserved', @reserved, @inputRate, @outputRate, @at, @format,
                @imageRate, @imageLimit, @speechRate, @characters
            FROM kelid_api_keys k WHERE k.id = @key AND k.revoked_at IS NULL AND (
            """ + AvailableBalance + """
            ) >= @reserved RETURNING id;
            """, connection, transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("key", apiKeyId);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("model", request.Model.Id);
        command.Parameters.AddWithValue("operation", request.Operation switch
        {
            GatewayOperation.Embeddings => "embeddings",
            GatewayOperation.Images => "image_generation",
            GatewayOperation.Speech => "speech",
            GatewayOperation.Rerank => "rerank",
            _ => "chat"
        });
        command.Parameters.AddWithValue("format", request.Operation == GatewayOperation.Messages ? "anthropic" : "openai");
        command.Parameters.AddWithValue("reserved", request.ReservedUsd);
        command.Parameters.AddWithValue("inputRate", request.InputUsdPerMillion);
        command.Parameters.AddWithValue("outputRate", request.OutputUsdPerMillion);
        command.Parameters.AddWithValue("imageRate", NpgsqlDbType.Numeric, request.ImageLimit > 0 ? request.Model.ImageUsd : DBNull.Value);
        command.Parameters.AddWithValue("imageLimit", NpgsqlDbType.Integer, request.ImageLimit > 0 ? request.ImageLimit : DBNull.Value);
        command.Parameters.AddWithValue("speechRate", NpgsqlDbType.Numeric,
            request.SpeechCharacters > 0 ? request.Model.SpeechUsdPerMillion : DBNull.Value);
        command.Parameters.AddWithValue("characters", NpgsqlDbType.Integer,
            request.SpeechCharacters > 0 ? request.SpeechCharacters : DBNull.Value);
        command.Parameters.AddWithValue("at", clock.GetUtcNow());
        var inserted = (Guid?)await command.ExecuteScalarAsync(token);
        await transaction.CommitAsync(token);
        return inserted;
    }

    public async Task FinishAsync(
        Guid id, string state, decimal? charge, GatewayMetering? usage, string? upstreamId, CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            UPDATE kelid_model_requests SET state = @state, charged_usd = @charge,
                input_tokens = @input, output_tokens = @output, generated_images = @images, upstream_cost_usd = @cost,
                upstream_id = @upstream, completed_at = @at
            WHERE id = @id AND state = 'reserved';
            """, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("state", state);
        command.Parameters.AddWithValue("charge", NpgsqlDbType.Numeric, (object?)charge ?? DBNull.Value);
        command.Parameters.AddWithValue("input", NpgsqlDbType.Bigint, (object?)usage?.InputTokens ?? DBNull.Value);
        command.Parameters.AddWithValue("output", NpgsqlDbType.Bigint, (object?)usage?.OutputTokens ?? DBNull.Value);
        command.Parameters.AddWithValue("images", NpgsqlDbType.Integer, (object?)usage?.Images ?? DBNull.Value);
        command.Parameters.AddWithValue("cost", NpgsqlDbType.Numeric, (object?)usage?.UpstreamCostUsd ?? DBNull.Value);
        command.Parameters.AddWithValue("upstream", NpgsqlDbType.Text, (object?)upstreamId ?? DBNull.Value);
        command.Parameters.AddWithValue("at", clock.GetUtcNow());
        await command.ExecuteNonQueryAsync(token);
    }

    public async Task<IReadOnlyList<UsageEntry>> ListAsync(string? owner, int offset, int limit, CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT id, api_key_id, model_id, operation, state, reserved_usd, charged_usd,
                input_tokens, output_tokens, upstream_id, created_at, completed_at, upstream_cost_usd, api_format,
                image_unit_usd, requested_images, generated_images, speech_usd_per_million, input_characters
            FROM kelid_model_requests
            WHERE (@owner IS NOT NULL AND billing_subject = @owner) OR
                (@owner IS NULL AND (state = 'review' OR (state = 'reserved' AND created_at <= @cutoff)))
            ORDER BY created_at DESC, id OFFSET @offset LIMIT @limit;
            """, connection);
        command.Parameters.AddWithValue("owner", NpgsqlDbType.Text, (object?)owner ?? DBNull.Value);
        command.Parameters.AddWithValue("cutoff", clock.GetUtcNow().AddMinutes(-5));
        command.Parameters.AddWithValue("offset", offset);
        command.Parameters.AddWithValue("limit", limit);
        await using var row = await command.ExecuteReaderAsync(token);
        var entries = new List<UsageEntry>();
        while (await row.ReadAsync(token))
        {
            entries.Add(new(row.GetGuid(0), row.GetGuid(1), row.GetString(2), row.GetString(3), row.GetString(4),
                row.GetDecimal(5), row.IsDBNull(6) ? null : row.GetDecimal(6), row.IsDBNull(7) ? null : row.GetInt64(7),
                row.IsDBNull(8) ? null : row.GetInt64(8), row.IsDBNull(9) ? null : row.GetString(9),
                row.GetFieldValue<DateTimeOffset>(10), row.IsDBNull(11) ? null : row.GetFieldValue<DateTimeOffset>(11),
                row.IsDBNull(12) ? null : row.GetDecimal(12), row.GetString(13),
                row.IsDBNull(14) ? null : row.GetDecimal(14), row.IsDBNull(15) ? null : row.GetInt32(15),
                row.IsDBNull(16) ? null : row.GetInt32(16), row.IsDBNull(17) ? null : row.GetDecimal(17),
                row.IsDBNull(18) ? null : row.GetInt32(18)));
        }

        return entries;
    }

    public async Task<bool> ReconcileAsync(
        Guid id, string operatorSubject, bool release, long? inputTokens, long? outputTokens, int? images, int? characters, bool confirmedRequest,
        CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            WITH candidate AS (
                SELECT id, CASE operation
                    WHEN 'image_generation' THEN @images * image_unit_usd
                    WHEN 'speech' THEN reserved_usd
                    WHEN 'rerank' THEN reserved_usd
                    ELSE ROUND(@input / 1000000::numeric * input_usd_per_million +
                        @output / 1000000::numeric * output_usd_per_million, 8)
                    END AS actual
                FROM kelid_model_requests WHERE id = @id
            )
            UPDATE kelid_model_requests r
            SET state = CASE WHEN @release THEN 'released' ELSE 'settled' END,
                charged_usd = CASE WHEN @release THEN NULL ELSE c.actual END,
                input_tokens = COALESCE(@input, r.input_tokens), output_tokens = COALESCE(@output, r.output_tokens),
                generated_images = COALESCE(@images, r.generated_images),
                reconciled_by = @operator, completed_at = @at
            FROM candidate c WHERE r.id = c.id
                AND (r.state = 'review' OR (r.state = 'reserved' AND r.created_at <= @cutoff))
                AND (@release OR (c.actual <= r.reserved_usd AND (
                    CASE r.operation
                        WHEN 'image_generation' THEN @images <= r.requested_images
                        WHEN 'speech' THEN @characters = r.input_characters
                        WHEN 'rerank' THEN @confirmedRequest
                        ELSE @input IS NOT NULL AND @output IS NOT NULL
                    END
                )));
            """, connection);
        var now = clock.GetUtcNow();
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("operator", operatorSubject);
        command.Parameters.AddWithValue("at", now);
        command.Parameters.AddWithValue("cutoff", now.AddMinutes(-5));
        command.Parameters.AddWithValue("release", release);
        command.Parameters.AddWithValue("input", NpgsqlDbType.Bigint, (object?)inputTokens ?? DBNull.Value);
        command.Parameters.AddWithValue("output", NpgsqlDbType.Bigint, (object?)outputTokens ?? DBNull.Value);
        command.Parameters.AddWithValue("images", NpgsqlDbType.Integer, (object?)images ?? DBNull.Value);
        command.Parameters.AddWithValue("characters", NpgsqlDbType.Integer, (object?)characters ?? DBNull.Value);
        command.Parameters.AddWithValue("confirmedRequest", confirmedRequest);
        return await command.ExecuteNonQueryAsync(token) == 1;
    }
}

internal sealed record GatewayMetering(
    long? InputTokens, long? OutputTokens, decimal? UpstreamCostUsd, int? Images = null, int? SpeechCharacters = null);

internal sealed record UsageEntry(
    Guid Id, Guid ApiKeyId, string Model, string Operation, string State, decimal ReservedUsd,
    decimal? ChargedUsd, long? InputTokens, long? OutputTokens, string? UpstreamId, DateTimeOffset CreatedAtUtc,
    DateTimeOffset? CompletedAtUtc, decimal? UpstreamCostUsd, string ApiFormat,
    decimal? ImageUnitUsd, int? RequestedImages, int? GeneratedImages, decimal? SpeechUsdPerMillion, int? InputCharacters);
