using Kelid.Api.Checkout;
using Kelid.Api.Gateway;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Kelid.Api.Tests;

public class WalletTests
{
    private sealed class PostgresFactAttribute : FactAttribute
    {
        public PostgresFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("KELID_TEST_POSTGRES")))
                Skip = "Set KELID_TEST_POSTGRES to a disposable PostgreSQL database.";
        }
    }

    [PostgresFact]
    public async Task RerankReservesOnceReleasesAndSettlesAtTheFlatRate()
    {
        var schema = "wallet_" + Guid.NewGuid().ToString("N");
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("KELID_TEST_POSTGRES"))
        {
            Pooling = false,
            SearchPath = schema
        };
        await using var admin = new NpgsqlConnection(settings.ConnectionString);
        await admin.OpenAsync();
        await using var ddl = admin.CreateCommand();
        ddl.CommandText = $"CREATE SCHEMA {schema}";
        await ddl.ExecuteNonQueryAsync();
        try
        {
            var config = new ConfigurationManager { ["ConnectionStrings:Checkout"] = settings.ConnectionString };
            await using var database = new CheckoutInvoiceStore(config, TimeProvider.System);
            var wallet = new GatewayUsageStore(database, TimeProvider.System);
            var key = Guid.NewGuid();
            await using (var connection = await database.OpenAsync(default))
            {
                await using var seed = new NpgsqlCommand("""
                    INSERT INTO kelid_accounts (subject,id,created_at) VALUES ('owner',gen_random_uuid(),now());
                    INSERT INTO kelid_api_keys (id,created_by,name,display_prefix,secret_hash,created_at)
                        VALUES (@key,'owner','test','test','test',now());
                    WITH invoice AS (
                        INSERT INTO checkout_invoices (id,owner_id,request_id,quoted_usd,quoted_irr,
                            quoted_irr_per_usd,rate_observed_at,quoted_at,expires_at,uses_fallback_rate)
                        VALUES (gen_random_uuid(),'owner',gen_random_uuid(),5,500,100,now(),now(),now()+interval '1 hour',false)
                        RETURNING id
                    )
                    INSERT INTO checkout_wallet_credits (invoice_id,owner_id,credit_usd,net_funding_usd,confirmed_by,confirmed_at)
                        SELECT id,'owner',5,5,'test',now() FROM invoice;
                    """, connection);
                seed.Parameters.AddWithValue("key", key);
                await seed.ExecuteNonQueryAsync();
            }

            var model = new GatewayModel("local", new(), [], 0, 0, 0, 0, 5m);
            var request = new GatewayRequest(model, GatewayOperation.Rerank, new(), false, false, 0, 0);
            Task<Guid?> Reserve() => wallet.ReserveAsync(key, "owner", request, default);

            var attempts = await Task.WhenAll(Reserve(), Reserve());
            var held = Assert.Single(attempts, id => id.HasValue)!.Value;
            await wallet.FinishAsync(held, "released", null, null, null, default);

            var next = Assert.IsType<Guid>(await Reserve());
            var usage = new GatewayMetering(123, null, 0.02m);
            await wallet.FinishAsync(next, "settled", request.Charge(usage), usage, "provider", default);
            await wallet.FinishAsync(next, "released", null, null, null, default);

            var rows = await wallet.ListAsync("owner", 0, 10, default);
            Assert.Equal(2, rows.Count);
            var settled = Assert.Single(rows, row => row.State == "settled");
            Assert.Equal(next, settled.Id);
            Assert.Equal(5m, settled.ChargedUsd);
            Assert.Equal(0.02m, settled.UpstreamCostUsd);
            Assert.Null(await Reserve());
        }
        finally
        {
            ddl.CommandText = $"DROP SCHEMA {schema} CASCADE";
            await ddl.ExecuteNonQueryAsync();
        }
    }
}
