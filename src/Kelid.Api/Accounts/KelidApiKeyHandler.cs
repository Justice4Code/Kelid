using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Kelid.Api.Checkout;
using Kelid.Api.Gateway;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Kelid.Api.Accounts;

internal sealed class KelidApiKeyHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder,
    AccountStore accounts, CheckoutInvoiceStore database) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "KelidApiKey";
    public const string KeyIdClaim = "kelid_key_id";
    public const string TeamIdClaim = "kelid_team_id";
    public const string BillingAccountClaim = "kelid_billing_account_id";
    public const string BillingSubjectClaim = "kelid_billing_subject";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (AccountSecret.ParseHash(ReadCredential(), AccountSecret.ApiKeyPrefix) is not { } hash)
        {
            return AuthenticateResult.NoResult();
        }

        if (!database.IsConfigured)
            return AuthenticateResult.Fail("API key verification is unavailable.");

        GatewayKey? key;
        try
        {
            key = await accounts.FindActiveApiKeyAsync(hash, Context.RequestAborted);
        }
        catch (NpgsqlException exception) when (exception.IsTransient)
        {
            Logger.LogWarning("API key verification could not access PostgreSQL ({ExceptionType}).", exception.GetType().Name);
            return AuthenticateResult.Fail("API key verification is unavailable.");
        }

        if (key is null)
            return AuthenticateResult.Fail("Invalid or revoked API key.");

        var claims = new List<Claim>
        {
            new(KeyIdClaim, key.Id.ToString("D")),
            new(BillingAccountClaim, key.BillingAccountId.ToString("D")),
            new(BillingSubjectClaim, key.BillingSubject)
        };
        if (key.TeamId is { } team)
            claims.Add(new(TeamIdClaim, team.ToString("D")));

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = "Bearer";
        Response.Headers.CacheControl = "no-store";
        if (AnthropicMessages.IsEndpoint(Context))
            Response.Headers["request-id"] = Context.TraceIdentifier;
        return new GatewayError(401, "A valid Kelid API key is required.", "invalid_api_key")
            .ToResult(Context).ExecuteAsync(Context);
    }

    private string? ReadCredential()
    {
        var bearer = Request.Headers.Authorization;
        if (AnthropicMessages.IsEndpoint(Context) && Request.Headers.TryGetValue(AnthropicMessages.ApiKeyHeader, out var apiKey))
            return bearer.Count == 0 && apiKey.Count == 1 ? apiKey[0] : null;

        return bearer.Count == 1 && AuthenticationHeaderValue.TryParse(bearer[0], out var authorization) &&
            authorization.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ? authorization.Parameter : null;
    }
}
