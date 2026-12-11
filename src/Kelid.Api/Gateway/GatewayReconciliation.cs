using System.Security.Claims;
using Kelid.Api.Checkout;
using Npgsql;

namespace Kelid.Api.Gateway;

internal static class GatewayReconciliation
{
    public static void MapGatewayReconciliation(this IEndpointRouteBuilder endpoints)
    {
        var management = endpoints.MapGroup("/api");
        management.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            if (!context.HttpContext.RequestServices.GetRequiredService<CheckoutInvoiceStore>().IsConfigured)
                return Results.Problem(statusCode: 503, detail: "The usage ledger is unavailable.");
            try
            {
                return await next(context);
            }
            catch (NpgsqlException) when (!context.HttpContext.RequestAborted.IsCancellationRequested)
            {
                return Results.Problem(statusCode: 503, detail: "The usage ledger is unavailable.");
            }
        });
        management.MapGet("/account/model-usage", ListCustomerUsageAsync).RequireAuthorization(CheckoutEndpoints.CustomerPolicy);
        management.MapGet("/checkout/model-requests/review", ListReviewAsync).RequireAuthorization(CheckoutEndpoints.OperatorPolicy);
        management.MapPost("/checkout/model-requests/{id:guid}/reconcile", ReconcileAsync)
            .RequireAuthorization(CheckoutEndpoints.OperatorPolicy);
    }

    private static async Task<IResult> ListCustomerUsageAsync(
        int? offset, int? limit, ClaimsPrincipal user, GatewayUsageStore usage, CancellationToken token)
    {
        if (!ValidPage(offset, limit)) return InvalidPage();
        var records = await usage.ListAsync(Subject(user), offset ?? 0, limit ?? 20, token);
        return Results.Ok(records.Select(entry => new
        {
            entry.Id, entry.ApiKeyId, entry.Model, entry.Operation, entry.ApiFormat, entry.State, entry.ReservedUsd,
            entry.ChargedUsd, entry.InputTokens, entry.OutputTokens, entry.CreatedAtUtc, entry.CompletedAtUtc
        }));
    }

    private static async Task<IResult> ListReviewAsync(
        int? offset, int? limit, GatewayUsageStore usage, CancellationToken token)
    {
        if (!ValidPage(offset, limit)) return InvalidPage();
        return Results.Ok(await usage.ListAsync(null, offset ?? 0, limit ?? 20, token));
    }

    private static async Task<IResult> ReconcileAsync(
        Guid id, ReconcileRequest request, ClaimsPrincipal user, GatewayUsageStore usage, CancellationToken token)
    {
        var release = request.Action == "release";
        if (!release && (request.Action != "settle" || request.InputTokens is null or < 0 ||
            request.OutputTokens is null or < 0))
            return Results.BadRequest(new { Detail = "Choose release, or settle with nonnegative input and output token counts." });

        return await usage.ReconcileAsync(id, Subject(user), release, release ? null : request.InputTokens,
            release ? null : request.OutputTokens, token)
            ? Results.NoContent()
            : Results.Conflict(new { Detail = "There is no reviewable hold at this amount." });
    }

    private static bool ValidPage(int? offset, int? limit) => offset is null or >= 0 && limit is null or (>= 1 and <= 100);
    private static IResult InvalidPage() =>
        Results.BadRequest(new { Detail = "Offset must be nonnegative and limit must be between 1 and 100." });
    private static string Subject(ClaimsPrincipal user) => user.FindFirstValue("sub")!;
    private sealed record ReconcileRequest(string? Action, long? InputTokens, long? OutputTokens);
}
