using System.Security.Claims;
using Kelid.Api.Checkout;
using Microsoft.AspNetCore.Authentication;
using Npgsql;

namespace Kelid.Api.Accounts;

internal static class DeveloperAccountEndpoints
{
    public static void AddDeveloperAccounts(this IServiceCollection services)
    {
        services.AddSingleton<AccountStore>();
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, KelidApiKeyHandler>(KelidApiKeyHandler.SchemeName, _ => { });
    }

    public static void MapDeveloperAccounts(this IEndpointRouteBuilder endpoints)
    {
        var management = endpoints.MapGroup("/api").RequireAuthorization(CheckoutEndpoints.CustomerPolicy);
        management.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            if (!context.HttpContext.RequestServices.GetRequiredService<CheckoutInvoiceStore>().IsConfigured)
                return Unavailable();

            try
            {
                return await next(context);
            }
            catch (NpgsqlException exception) when (exception.IsTransient)
            {
                return Unavailable();
            }
        });

        management.MapGet("/account", GetAccountAsync);
        management.MapGet("/teams", ListTeamsAsync);
        management.MapPost("/teams", CreateTeamAsync);
        management.MapGet("/teams/{id:guid}", GetTeamAsync);
        management.MapPatch("/teams/{id:guid}", RenameTeamAsync);
        management.MapGet("/teams/{id:guid}/members", ListMembersAsync);
        management.MapDelete("/teams/{id:guid}/members/{accountId:guid}", RemoveMemberAsync);
        management.MapGet("/teams/{id:guid}/invitations", ListInvitationsAsync);
        management.MapPost("/teams/{id:guid}/invitations", CreateInvitationAsync);
        management.MapDelete("/teams/{id:guid}/invitations/{invitationId:guid}", RevokeInvitationAsync);
        management.MapPost("/teams/join", JoinTeamAsync);
        management.MapGet("/api-keys", ListApiKeysAsync);
        management.MapPost("/api-keys", CreateApiKeyAsync);
        management.MapDelete("/api-keys/{id:guid}", RevokeApiKeyAsync);

        endpoints.MapGet("/api/access/whoami", (ClaimsPrincipal user, HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            return Results.Ok(new
            {
                ApiKeyId = user.FindFirstValue(KelidApiKeyHandler.KeyIdClaim),
                TeamId = user.FindFirstValue(KelidApiKeyHandler.TeamIdClaim),
                BillingAccountId = user.FindFirstValue(KelidApiKeyHandler.BillingAccountClaim)
            });
        }).RequireAuthorization(policy => policy.AddAuthenticationSchemes(KelidApiKeyHandler.SchemeName)
            .RequireAuthenticatedUser());
    }

    private static async Task<IResult> GetAccountAsync(
        ClaimsPrincipal user, AccountStore accounts, CheckoutInvoiceStore invoices, CancellationToken token)
    {
        var subject = Subject(user);
        var account = await accounts.GetAccountAsync(subject, token);
        var balance = await invoices.ReadWalletBalanceAsync(subject, token);
        return Results.Ok(new { account.Id, account.CreatedAtUtc, BalanceUsd = balance });
    }

    private static async Task<IResult> ListTeamsAsync(ClaimsPrincipal user, AccountStore accounts, CancellationToken token) =>
        Results.Ok(await accounts.ListTeamsAsync(Subject(user), token));

    private static async Task<IResult> CreateTeamAsync(
        TeamName request, ClaimsPrincipal user, AccountStore accounts, CancellationToken token)
    {
        if (!TryReadName(request.Name, out var name))
            return InvalidName();

        var team = await accounts.CreateTeamAsync(Subject(user), name, token);
        return Results.Created($"/api/teams/{team.Id:D}", team);
    }

    private static async Task<IResult> GetTeamAsync(Guid id, ClaimsPrincipal user, AccountStore accounts, CancellationToken token) =>
        await accounts.FindTeamAsync(id, Subject(user), token) is { } team ? Results.Ok(team) : Results.NotFound();

    private static async Task<IResult> RenameTeamAsync(
        Guid id, TeamName request, ClaimsPrincipal user, AccountStore accounts, CancellationToken token)
    {
        if (!TryReadName(request.Name, out var name))
            return InvalidName();

        return await accounts.RenameTeamAsync(id, Subject(user), name, token) ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> ListMembersAsync(Guid id, ClaimsPrincipal user, AccountStore accounts, CancellationToken token) =>
        await accounts.ListMembersAsync(id, Subject(user), token) is { } members ? Results.Ok(members) : Results.NotFound();

    private static async Task<IResult> RemoveMemberAsync(
        Guid id, Guid accountId, ClaimsPrincipal user, AccountStore accounts, CancellationToken token) =>
        await accounts.RemoveMemberAsync(id, Subject(user), accountId, token) ? Results.NoContent() : Results.NotFound();

    private static async Task<IResult> ListInvitationsAsync(
        Guid id, ClaimsPrincipal user, AccountStore accounts, CancellationToken token) =>
        await accounts.ListInvitationsAsync(id, Subject(user), token) is { } invitations
            ? Results.Ok(invitations)
            : Results.NotFound();

    private static async Task<IResult> CreateInvitationAsync(
        Guid id, ClaimsPrincipal user, AccountStore accounts, CancellationToken token) =>
        await accounts.CreateInvitationAsync(id, Subject(user), token) is { } invitation
            ? Results.Json(invitation, statusCode: StatusCodes.Status201Created)
            : Results.NotFound();

    private static async Task<IResult> RevokeInvitationAsync(
        Guid id, Guid invitationId, ClaimsPrincipal user, AccountStore accounts, CancellationToken token) =>
        await accounts.RevokeInvitationAsync(id, invitationId, Subject(user), token) ? Results.NoContent() : Results.NotFound();

    private static async Task<IResult> JoinTeamAsync(
        JoinTeam request, ClaimsPrincipal user, AccountStore accounts, CancellationToken token)
    {
        if (AccountSecret.ParseHash(request.Code?.Trim(), AccountSecret.InvitationPrefix) is not { } hash)
            return Results.BadRequest(new { Detail = "Enter a valid team invitation code." });

        return await accounts.JoinTeamAsync(Subject(user), hash, token) is { } team
            ? Results.Ok(team)
            : Results.NotFound(new { Detail = "This invitation is unavailable." });
    }

    private static async Task<IResult> ListApiKeysAsync(
        Guid? teamId, ClaimsPrincipal user, AccountStore accounts, CancellationToken token) =>
        await accounts.ListApiKeysAsync(Subject(user), teamId, token) is { } keys ? Results.Ok(keys) : Results.NotFound();

    private static async Task<IResult> CreateApiKeyAsync(
        CreateKey request, ClaimsPrincipal user, AccountStore accounts, CancellationToken token)
    {
        if (!TryReadName(request.Name, out var name))
            return InvalidName();

        return await accounts.CreateApiKeyAsync(Subject(user), request.TeamId, name, token) is { } key
            ? Results.Json(key, statusCode: StatusCodes.Status201Created)
            : Results.NotFound();
    }

    private static async Task<IResult> RevokeApiKeyAsync(
        Guid id, ClaimsPrincipal user, AccountStore accounts, CancellationToken token) =>
        await accounts.RevokeApiKeyAsync(id, Subject(user), token) ? Results.NoContent() : Results.NotFound();

    private static string Subject(ClaimsPrincipal user) => user.FindFirstValue("sub")!;

    private static bool TryReadName(string? submitted, out string name)
    {
        name = submitted?.Trim() ?? string.Empty;
        return name.Length is > 0 and <= 80 && !name.Any(char.IsControl);
    }

    private static IResult InvalidName() => Results.ValidationProblem(new Dictionary<string, string[]>
    {
        ["name"] = ["Enter a name between 1 and 80 characters without control characters."]
    });

    private static IResult Unavailable() =>
        Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: "The account database is unavailable.");

    private sealed record TeamName(string? Name);
    private sealed record JoinTeam(string? Code);
    private sealed record CreateKey(string? Name, Guid? TeamId);
}
