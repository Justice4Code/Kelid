using Npgsql;
using NpgsqlTypes;

namespace Kelid.Api.Accounts;

internal sealed partial class AccountStore
{
    private static readonly TimeSpan InvitationLifetime = TimeSpan.FromDays(7);
    private const string ApiKeyColumns = """
        k.id, k.team_id, k.name, k.display_prefix, k.created_at, k.revoked_at, a.id
        """;

    public async Task<NewTeamInvitation?> CreateInvitationAsync(Guid team, string owner, CancellationToken token)
    {
        var id = Guid.NewGuid();
        var secret = AccountSecret.Create(AccountSecret.InvitationPrefix);
        var now = clock.GetUtcNow();
        var expiry = now.Add(InvitationLifetime);
        await using var connection = await database.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            INSERT INTO kelid_team_invitations (id, team_id, secret_hash, created_at, expires_at)
            SELECT @id, id, @hash, @at, @expires FROM kelid_teams WHERE id = @team AND owner_subject = @subject;
            """, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("team", team);
        command.Parameters.AddWithValue("subject", owner);
        command.Parameters.AddWithValue("hash", secret.Hash);
        command.Parameters.AddWithValue("at", now);
        command.Parameters.AddWithValue("expires", expiry);
        return await command.ExecuteNonQueryAsync(token) == 1
            ? new(id, team, secret.Value, expiry)
            : null;
    }

    public async Task<IReadOnlyList<TeamInvitation>?> ListInvitationsAsync(Guid team, string owner, CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT i.id, i.created_at, i.expires_at, i.redeemed_at, i.revoked_at
            FROM kelid_teams t LEFT JOIN kelid_team_invitations i ON i.team_id = t.id
            WHERE t.id = @team AND t.owner_subject = @subject
            ORDER BY i.created_at DESC, i.id;
            """, connection);
        command.Parameters.AddWithValue("team", team);
        command.Parameters.AddWithValue("subject", owner);
        await using var row = await command.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
            return null;

        var invitations = new List<TeamInvitation>();
        do
        {
            if (!row.IsDBNull(0))
                invitations.Add(new(row.GetGuid(0), row.GetFieldValue<DateTimeOffset>(1),
                    row.GetFieldValue<DateTimeOffset>(2), ReadTimestamp(row, 3), ReadTimestamp(row, 4)));
        } while (await row.ReadAsync(token));
        return invitations;
    }

    public async Task<bool> RevokeInvitationAsync(Guid team, Guid invitation, string owner, CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            UPDATE kelid_team_invitations i SET revoked_at = COALESCE(i.revoked_at, @at)
            FROM kelid_teams t WHERE i.id = @id AND i.team_id = t.id AND t.id = @team
                AND t.owner_subject = @subject AND i.redeemed_at IS NULL;
            """, connection);
        command.Parameters.AddWithValue("id", invitation);
        command.Parameters.AddWithValue("team", team);
        command.Parameters.AddWithValue("subject", owner);
        command.Parameters.AddWithValue("at", clock.GetUtcNow());
        return await command.ExecuteNonQueryAsync(token) == 1;
    }

    public async Task<Team?> JoinTeamAsync(string subject, byte[] hash, CancellationToken token)
    {
        Guid team;
        await using (var connection = await database.OpenAsync(token))
        {
            await EnsureAccountAsync(connection, subject, token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            await using (var find = new NpgsqlCommand("""
                SELECT t.id FROM kelid_team_invitations i JOIN kelid_teams t ON t.id = i.team_id
                WHERE i.secret_hash = @hash AND i.revoked_at IS NULL AND i.redeemed_at IS NULL
                    AND i.expires_at > @at AND t.owner_subject <> @subject
                FOR UPDATE OF t;
                """, connection, transaction))
            {
                find.Parameters.AddWithValue("hash", hash);
                find.Parameters.AddWithValue("subject", subject);
                find.Parameters.AddWithValue("at", clock.GetUtcNow());
                if (await find.ExecuteScalarAsync(token) is not Guid id)
                    return null;

                team = id;
            }

            await using var join = new NpgsqlCommand("""
                WITH redeemed AS (
                    UPDATE kelid_team_invitations i SET redeemed_at = @at
                    WHERE i.secret_hash = @hash AND i.revoked_at IS NULL AND i.redeemed_at IS NULL AND i.expires_at > @at
                        AND NOT EXISTS (SELECT 1 FROM kelid_team_members m
                            WHERE m.team_id = i.team_id AND m.subject = @subject AND m.removed_at IS NULL)
                    RETURNING i.team_id
                )
                INSERT INTO kelid_team_members (team_id, subject, joined_at)
                SELECT team_id, @subject, @at FROM redeemed
                ON CONFLICT (team_id, subject) DO UPDATE SET joined_at = excluded.joined_at, removed_at = NULL;
                """, connection, transaction);
            join.Parameters.AddWithValue("hash", hash);
            join.Parameters.AddWithValue("subject", subject);
            join.Parameters.AddWithValue("at", clock.GetUtcNow());
            if (await join.ExecuteNonQueryAsync(token) != 1)
                return null;

            await transaction.CommitAsync(token);
        }

        return await FindTeamAsync(team, subject, token);
    }

    public async Task<NewApiKey?> CreateApiKeyAsync(string subject, Guid? team, string name, CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        await EnsureAccountAsync(connection, subject, token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (team is { } teamId)
        {
            var owner = await LockTeamAsync(connection, transaction, teamId, token);
            if (owner is null)
                return null;
            if (owner != subject)
            {
                await using var member = new NpgsqlCommand("""
                    SELECT EXISTS (SELECT 1 FROM kelid_team_members
                        WHERE team_id = @team AND subject = @subject AND removed_at IS NULL);
                    """, connection, transaction);
                member.Parameters.AddWithValue("team", teamId);
                member.Parameters.AddWithValue("subject", subject);
                if (await member.ExecuteScalarAsync(token) is not true)
                    return null;
            }
        }

        var id = Guid.NewGuid();
        var secret = AccountSecret.Create(AccountSecret.ApiKeyPrefix);
        var prefix = secret.Value[..(AccountSecret.ApiKeyPrefix.Length + 8)];
        var now = clock.GetUtcNow();
        await using var command = new NpgsqlCommand("""
            INSERT INTO kelid_api_keys (id, team_id, created_by, name, display_prefix, secret_hash, created_at)
            VALUES (@id, @team, @subject, @name, @prefix, @hash, @at)
            RETURNING (SELECT id FROM kelid_accounts WHERE subject = @subject);
            """, connection, transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("team", NpgsqlDbType.Uuid, (object?)team ?? DBNull.Value);
        command.Parameters.AddWithValue("subject", subject);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("prefix", prefix);
        command.Parameters.AddWithValue("hash", secret.Hash);
        command.Parameters.AddWithValue("at", now);
        var creator = (Guid)(await command.ExecuteScalarAsync(token))!;
        await transaction.CommitAsync(token);
        return new(new ApiKey(id, team, name, prefix, now, null, creator), secret.Value);
    }

    public async Task<IReadOnlyList<ApiKey>?> ListApiKeysAsync(string subject, Guid? team, CancellationToken token)
    {
        if (team is { } teamId && await FindTeamAsync(teamId, subject, token) is null)
            return null;

        await using var connection = await database.OpenAsync(token);
        await using var command = new NpgsqlCommand("SELECT " + ApiKeyColumns + """

            FROM kelid_api_keys k JOIN kelid_accounts a ON a.subject = k.created_by
            LEFT JOIN kelid_teams t ON t.id = k.team_id
            WHERE (@team IS NULL AND k.team_id IS NULL AND k.created_by = @subject)
                OR (k.team_id = @team AND (t.owner_subject = @subject OR (
                    k.created_by = @subject AND EXISTS (SELECT 1 FROM kelid_team_members m
                        WHERE m.team_id = t.id AND m.subject = @subject AND m.removed_at IS NULL)
                )))
            ORDER BY k.created_at DESC, k.id;
            """, connection);
        command.Parameters.AddWithValue("team", NpgsqlDbType.Uuid, (object?)team ?? DBNull.Value);
        command.Parameters.AddWithValue("subject", subject);
        await using var row = await command.ExecuteReaderAsync(token);
        var keys = new List<ApiKey>();
        while (await row.ReadAsync(token))
            keys.Add(new(row.GetGuid(0), row.IsDBNull(1) ? null : row.GetGuid(1), row.GetString(2), row.GetString(3),
                row.GetFieldValue<DateTimeOffset>(4), ReadTimestamp(row, 5), row.GetGuid(6)));
        return keys;
    }

    public async Task<bool> RevokeApiKeyAsync(Guid id, string subject, CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            UPDATE kelid_api_keys k SET revoked_at = COALESCE(k.revoked_at, @at)
            WHERE k.id = @id AND (k.created_by = @subject OR EXISTS (
                SELECT 1 FROM kelid_teams t WHERE t.id = k.team_id AND t.owner_subject = @subject
            ));
            """, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("subject", subject);
        command.Parameters.AddWithValue("at", clock.GetUtcNow());
        return await command.ExecuteNonQueryAsync(token) == 1;
    }

    public async Task<GatewayKey?> FindActiveApiKeyAsync(byte[] hash, CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT k.id, k.team_id, billing.id, billing.subject
            FROM kelid_api_keys k LEFT JOIN kelid_teams t ON t.id = k.team_id
            JOIN kelid_accounts billing ON billing.subject = COALESCE(t.owner_subject, k.created_by)
            WHERE k.secret_hash = @hash AND k.revoked_at IS NULL AND (
                k.team_id IS NULL OR t.owner_subject = k.created_by OR EXISTS (
                    SELECT 1 FROM kelid_team_members m
                    WHERE m.team_id = t.id AND m.subject = k.created_by AND m.removed_at IS NULL
                )
            );
            """, connection);
        command.Parameters.AddWithValue("hash", hash);
        await using var row = await command.ExecuteReaderAsync(token);
        return await row.ReadAsync(token)
            ? new(row.GetGuid(0), row.IsDBNull(1) ? null : row.GetGuid(1), row.GetGuid(2), row.GetString(3))
            : null;
    }

    private static DateTimeOffset? ReadTimestamp(NpgsqlDataReader row, int ordinal) =>
        row.IsDBNull(ordinal) ? null : row.GetFieldValue<DateTimeOffset>(ordinal);
}

internal sealed record TeamInvitation(
    Guid Id, DateTimeOffset CreatedAtUtc, DateTimeOffset ExpiresAtUtc, DateTimeOffset? RedeemedAtUtc, DateTimeOffset? RevokedAtUtc);
internal sealed class NewTeamInvitation(Guid id, Guid teamId, string code, DateTimeOffset expiresAtUtc)
{
    public Guid Id { get; } = id;
    public Guid TeamId { get; } = teamId;
    public string Code { get; } = code;
    public DateTimeOffset ExpiresAtUtc { get; } = expiresAtUtc;
}

internal sealed record ApiKey(
    Guid Id, Guid? TeamId, string Name, string Prefix, DateTimeOffset CreatedAtUtc, DateTimeOffset? RevokedAtUtc,
    Guid CreatedByAccountId);
internal sealed class NewApiKey(ApiKey key, string secret)
{
    public ApiKey Key { get; } = key;
    public string Secret { get; } = secret;
}

internal sealed record GatewayKey(Guid Id, Guid? TeamId, Guid BillingAccountId, string BillingSubject);
