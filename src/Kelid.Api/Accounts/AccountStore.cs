using Kelid.Api.Checkout;
using Npgsql;

namespace Kelid.Api.Accounts;

internal sealed partial class AccountStore(CheckoutInvoiceStore database, TimeProvider clock)
{
    internal const string Schema = """
        CREATE TABLE IF NOT EXISTS kelid_accounts (
            subject text PRIMARY KEY,
            id uuid NOT NULL UNIQUE,
            created_at timestamptz NOT NULL
        );

        CREATE TABLE IF NOT EXISTS kelid_teams (
            id uuid PRIMARY KEY,
            owner_subject text NOT NULL REFERENCES kelid_accounts(subject),
            name text NOT NULL,
            created_at timestamptz NOT NULL
        );
        CREATE INDEX IF NOT EXISTS kelid_teams_owner_idx ON kelid_teams (owner_subject);

        CREATE TABLE IF NOT EXISTS kelid_team_members (
            team_id uuid NOT NULL REFERENCES kelid_teams(id),
            subject text NOT NULL REFERENCES kelid_accounts(subject),
            joined_at timestamptz NOT NULL,
            removed_at timestamptz,
            PRIMARY KEY (team_id, subject)
        );
        CREATE INDEX IF NOT EXISTS kelid_team_members_subject_idx ON kelid_team_members (subject, team_id)
            WHERE removed_at IS NULL;

        CREATE TABLE IF NOT EXISTS kelid_team_invitations (
            id uuid PRIMARY KEY,
            team_id uuid NOT NULL REFERENCES kelid_teams(id),
            secret_hash bytea NOT NULL UNIQUE,
            created_at timestamptz NOT NULL,
            expires_at timestamptz NOT NULL,
            redeemed_at timestamptz,
            revoked_at timestamptz
        );
        CREATE INDEX IF NOT EXISTS kelid_team_invitations_team_idx ON kelid_team_invitations (team_id, created_at DESC);

        CREATE TABLE IF NOT EXISTS kelid_api_keys (
            id uuid PRIMARY KEY,
            team_id uuid REFERENCES kelid_teams(id),
            created_by text NOT NULL REFERENCES kelid_accounts(subject),
            name text NOT NULL,
            display_prefix text NOT NULL,
            secret_hash bytea NOT NULL UNIQUE,
            created_at timestamptz NOT NULL,
            revoked_at timestamptz
        );
        CREATE INDEX IF NOT EXISTS kelid_api_keys_creator_idx ON kelid_api_keys (created_by, created_at DESC);
        CREATE INDEX IF NOT EXISTS kelid_api_keys_team_idx ON kelid_api_keys (team_id, created_at DESC)
            WHERE team_id IS NOT NULL;
        """;

    private const string SelectTeam = """
        SELECT t.id, t.name, a.id, t.created_at, t.owner_subject = @subject
        FROM kelid_teams t LEFT JOIN kelid_team_members m
            ON m.team_id = t.id AND m.subject = @subject AND m.removed_at IS NULL
        JOIN kelid_accounts a ON a.subject = t.owner_subject
        """;

    public async Task<DeveloperAccount> GetAccountAsync(string subject, CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        await EnsureAccountAsync(connection, subject, token);
        await using var command = new NpgsqlCommand(
            "SELECT id, created_at FROM kelid_accounts WHERE subject = @subject;", connection);
        command.Parameters.AddWithValue("subject", subject);
        await using var row = await command.ExecuteReaderAsync(token);
        await row.ReadAsync(token);
        return new(row.GetGuid(0), row.GetFieldValue<DateTimeOffset>(1));
    }

    public async Task<Team> CreateTeamAsync(string subject, string name, CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        await EnsureAccountAsync(connection, subject, token);
        await using var command = new NpgsqlCommand("""
            INSERT INTO kelid_teams (id, owner_subject, name, created_at)
            SELECT @id, a.subject, @name, @at FROM kelid_accounts a WHERE a.subject = @subject
            RETURNING id, name, (SELECT id FROM kelid_accounts WHERE subject = @subject), created_at, true;
            """, connection);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("subject", subject);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("at", clock.GetUtcNow());
        await using var row = await command.ExecuteReaderAsync(token);
        await row.ReadAsync(token);
        return ReadTeam(row);
    }

    public async Task<IReadOnlyList<Team>> ListTeamsAsync(string subject, CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        await using var command = new NpgsqlCommand(SelectTeam + """

            WHERE t.owner_subject = @subject OR m.subject IS NOT NULL
            ORDER BY t.created_at, t.id;
            """, connection);
        command.Parameters.AddWithValue("subject", subject);
        await using var row = await command.ExecuteReaderAsync(token);
        var teams = new List<Team>();
        while (await row.ReadAsync(token))
            teams.Add(ReadTeam(row));
        return teams;
    }

    public async Task<Team?> FindTeamAsync(Guid id, string subject, CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        await using var command = new NpgsqlCommand(SelectTeam + """

            WHERE t.id = @id AND (t.owner_subject = @subject OR m.subject IS NOT NULL);
            """, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("subject", subject);
        await using var row = await command.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? ReadTeam(row) : null;
    }

    public async Task<bool> RenameTeamAsync(Guid id, string subject, string name, CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        await using var command = new NpgsqlCommand(
            "UPDATE kelid_teams SET name = @name WHERE id = @id AND owner_subject = @subject;", connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("subject", subject);
        command.Parameters.AddWithValue("name", name);
        return await command.ExecuteNonQueryAsync(token) == 1;
    }

    public async Task<IReadOnlyList<TeamMember>?> ListMembersAsync(Guid team, string subject, CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT a.id, m.joined_at FROM kelid_teams t
            LEFT JOIN kelid_team_members m ON m.team_id = t.id AND m.removed_at IS NULL
            LEFT JOIN kelid_accounts a ON a.subject = m.subject
            WHERE t.id = @team AND t.owner_subject = @subject
            ORDER BY m.joined_at, a.id;
            """, connection);
        command.Parameters.AddWithValue("team", team);
        command.Parameters.AddWithValue("subject", subject);
        await using var row = await command.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
            return null;

        var members = new List<TeamMember>();
        do
        {
            if (!row.IsDBNull(0))
                members.Add(new(row.GetGuid(0), row.GetFieldValue<DateTimeOffset>(1)));
        } while (await row.ReadAsync(token));
        return members;
    }

    public async Task<bool> RemoveMemberAsync(Guid team, string owner, Guid accountId, CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (await LockTeamAsync(connection, transaction, team, token) != owner)
            return false;

        await using var command = new NpgsqlCommand("""
            WITH removed AS (
                UPDATE kelid_team_members m
                SET removed_at = @at
                FROM kelid_accounts a
                WHERE m.team_id = @team AND a.id = @account AND a.subject = m.subject AND m.removed_at IS NULL
                RETURNING m.subject
            ), revoked AS (
                UPDATE kelid_api_keys SET revoked_at = @at
                WHERE team_id = @team AND revoked_at IS NULL AND created_by IN (SELECT subject FROM removed)
            )
            SELECT EXISTS (SELECT 1 FROM removed);
            """, connection, transaction);
        command.Parameters.AddWithValue("team", team);
        command.Parameters.AddWithValue("account", accountId);
        command.Parameters.AddWithValue("at", clock.GetUtcNow());
        var removed = await command.ExecuteScalarAsync(token) is true;
        await transaction.CommitAsync(token);
        return removed;
    }

    private async Task EnsureAccountAsync(NpgsqlConnection connection, string subject, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO kelid_accounts (subject, id, created_at) VALUES (@subject, @id, @at)
            ON CONFLICT (subject) DO NOTHING;
            """, connection);
        command.Parameters.AddWithValue("subject", subject);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("at", clock.GetUtcNow());
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task<string?> LockTeamAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid team, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(
            "SELECT owner_subject FROM kelid_teams WHERE id = @team FOR UPDATE;", connection, transaction);
        command.Parameters.AddWithValue("team", team);
        return (string?)await command.ExecuteScalarAsync(token);
    }

    private static Team ReadTeam(NpgsqlDataReader row) => new(
        row.GetGuid(0), row.GetString(1), row.GetGuid(2), row.GetFieldValue<DateTimeOffset>(3),
        row.GetBoolean(4) ? "owner" : "member");
}

internal sealed record DeveloperAccount(Guid Id, DateTimeOffset CreatedAtUtc);
internal sealed record Team(Guid Id, string Name, Guid OwnerAccountId, DateTimeOffset CreatedAtUtc, string Role);
internal sealed record TeamMember(Guid AccountId, DateTimeOffset JoinedAtUtc);
