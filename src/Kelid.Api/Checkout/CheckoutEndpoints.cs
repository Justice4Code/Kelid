using System.Security.Claims;
using System.Globalization;
using System.Text.Json.Serialization;
using Kelid.Api.Checkout.ZarinPal;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Kelid.Api.Checkout;

internal static class CheckoutEndpoints
{
    internal const string CustomerPolicy = "CheckoutCustomer";
    internal const string OperatorPolicy = "CheckoutOperator";

    public static bool AddCheckoutIdentity(this IServiceCollection services, IConfiguration configuration)
    {
        var identity = configuration.GetSection("Checkout:Identity");
        var authority = identity["Authority"];
        var audience = identity["Audience"];
        if (string.IsNullOrWhiteSpace(authority) && string.IsNullOrWhiteSpace(audience))
            return false;
        if (!Uri.TryCreate(authority, UriKind.Absolute, out var issuer) || issuer.Scheme != Uri.UriSchemeHttps ||
            string.IsNullOrWhiteSpace(audience))
        {
            throw new InvalidOperationException("Checkout identity requires an HTTPS authority and an audience.");
        }

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.Authority = issuer.AbsoluteUri;
            options.Audience = audience;
            options.MapInboundClaims = false;
            options.TokenValidationParameters.RoleClaimType = identity["RoleClaim"] ?? "roles";
        });
        services.AddAuthorizationBuilder()
            .AddPolicy(CustomerPolicy, policy => policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => !string.IsNullOrWhiteSpace(context.User.FindFirstValue("sub"))))
            .AddPolicy(OperatorPolicy, policy => policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => !string.IsNullOrWhiteSpace(context.User.FindFirstValue("sub")))
                .RequireRole("checkout-operator"));
        return true;
    }

    public static void MapCheckout(this IEndpointRouteBuilder endpoints)
    {
        var checkout = endpoints.MapGroup("/api/checkout");
        checkout.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            if (!context.HttpContext.RequestServices.GetRequiredService<CheckoutInvoiceStore>().IsConfigured)
                return Unavailable("Checkout database is unavailable.");

            try
            {
                return await next(context);
            }
            catch (NpgsqlException exception) when (exception.IsTransient)
            {
                var logger = context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Kelid.Checkout");
                logger.LogWarning("PostgreSQL checkout operation failed with {ExceptionType}.", exception.GetType().Name);
                return Unavailable("Checkout database is temporarily unavailable.");
            }
        });
        checkout.MapPost("/invoices", StartInvoiceAsync).RequireAuthorization(CustomerPolicy);
        checkout.MapGet("/invoices", ListInvoicesAsync).RequireAuthorization(CustomerPolicy);
        checkout.MapGet("/invoices/{id:guid}", GetInvoiceAsync).RequireAuthorization(CustomerPolicy);
        checkout.MapPost("/invoices/{id:guid}/verify", CheckPaymentAsync).RequireAuthorization(CustomerPolicy);
        checkout.MapGet("/wallet", GetWalletAsync).RequireAuthorization(CustomerPolicy);
        checkout.MapGet("/zarinpal/callback", ConfirmPaymentAsync).AllowAnonymous();
        checkout.MapGet("/fulfillment-queue", GetFulfillmentQueueAsync).RequireAuthorization(OperatorPolicy);
        checkout.MapGet("/operations-summary", GetOperationsSummaryAsync).RequireAuthorization(OperatorPolicy);
        checkout.MapGet("/fulfilled-top-ups", GetFulfilledInvoicesAsync).RequireAuthorization(OperatorPolicy);
        checkout.MapPost("/invoices/{id:guid}/fulfill", FulfillAsync).RequireAuthorization(OperatorPolicy);
    }

    public static void MapCheckoutWebConfig(this IEndpointRouteBuilder endpoints, bool checkoutEnabled)
    {
        endpoints.MapGet("/api/checkout/web-config", (
            HttpResponse response, IConfiguration configuration, IOptions<ZarinPalOptions> gateway) =>
        {
            response.Headers.CacheControl = "no-store";
            var identity = configuration.GetSection("Checkout:Identity");
            var clientId = identity["WebClientId"];
            if (!checkoutEnabled || string.IsNullOrWhiteSpace(clientId) ||
                string.IsNullOrWhiteSpace(configuration.GetConnectionString("Checkout")) ||
                gateway.Value is not { MerchantId: not null, CallbackUrl: not null })
            {
                return Results.Ok(new { Enabled = false });
            }

            var scopes = identity["WebScope"]?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? ["profile"];
            return Results.Ok(new
            {
                Enabled = true,
                Authority = identity["Authority"],
                ClientId = clientId,
                Scope = string.Join(' ', scopes.Prepend("openid").Distinct(StringComparer.Ordinal))
            });
        });
    }

    private static async Task<IResult> StartInvoiceAsync(
        StartInvoice request, ClaimsPrincipal user, CheckoutInvoiceStore invoices, TopUpQuoteCalculator quotes,
        ZarinPalPaymentClient gateway, TimeProvider clock, CancellationToken token)
    {
        if (request.RequestId == Guid.Empty)
            return Results.BadRequest(new { detail = "A nonempty requestId is required." });

        var owner = Subject(user);
        var invoice = await invoices.FindByRequestAsync(owner, request.RequestId, token);
        if (invoice is null)
        {
            var quote = await quotes.CalculateAsync(request.AmountUsd, token);
            if (quote.Quote is null)
                return TopUpQuotes.QuoteProblem(quote);
            if (!gateway.CanStartPayment)
                return Unavailable("ZarinPal checkout is unavailable.");

            invoice = await invoices.ReserveAsync(owner, request.RequestId, quote.Quote, token);
        }

        if (invoice.Quote.AmountUsd != request.AmountUsd)
            return Results.Conflict(new { detail = "This request ID already belongs to a different amount." });
        if (invoice.Payment is not null)
            return Results.Ok(View(invoice, gateway, clock));
        if (clock.GetUtcNow() >= invoice.Quote.ExpiresAtUtc)
            return Results.Conflict(new { detail = "This invoice expired. Use a new request ID." });

        if (invoice.Authority is null)
        {
            invoice = await invoices.AttachAuthorityAsync(invoice.Id, (waiting, ct) =>
                clock.GetUtcNow() < waiting.Quote.ExpiresAtUtc
                    ? gateway.StartAsync(waiting, ct)
                    : Task.FromResult<string?>(null), token);
        }

        if (clock.GetUtcNow() >= invoice.Quote.ExpiresAtUtc)
            return Results.Conflict(new { detail = "This invoice expired. Use a new request ID." });

        return invoice.Authority is not null
            ? Results.Ok(View(invoice, gateway, clock))
            : Unavailable("ZarinPal could not start this payment. Retry with the same request ID.");
    }

    private static async Task<IResult> GetInvoiceAsync(
        Guid id, ClaimsPrincipal user, CheckoutInvoiceStore invoices, ZarinPalPaymentClient gateway,
        TimeProvider clock, CancellationToken token)
    {
        var invoice = await invoices.FindByIdAsync(id, token);
        return invoice?.OwnerId == Subject(user) ? Results.Ok(View(invoice, gateway, clock)) : Results.NotFound();
    }

    private static async Task<IResult> ListInvoicesAsync(
        int? offset, int? limit, ClaimsPrincipal user, CheckoutInvoiceStore invoices, ZarinPalPaymentClient gateway,
        TimeProvider clock, CancellationToken token)
    {
        if (offset is < 0 || limit is < 1 or > 100)
            return Results.BadRequest(new { detail = "Offset must be nonnegative and limit must be between 1 and 100." });

        var records = await invoices.ReadCustomerInvoicesAsync(Subject(user), offset ?? 0, limit ?? 20, token);
        return Results.Ok(records.Select(invoice => View(invoice, gateway, clock)));
    }

    private static async Task<IResult> GetWalletAsync(ClaimsPrincipal user, CheckoutInvoiceStore invoices, CancellationToken token)
    {
        var balance = await invoices.ReadWalletBalanceAsync(Subject(user), token);
        return Results.Ok(new { BalanceUsd = balance });
    }

    private static async Task<IResult> GetFulfillmentQueueAsync(
        int? offset, int? limit, CheckoutInvoiceStore invoices, ZarinPalPaymentClient gateway,
        TimeProvider clock, CancellationToken token)
    {
        if (offset is < 0 || limit is < 1 or > 100)
            return Results.BadRequest(new { detail = "Offset must be nonnegative and limit must be between 1 and 100." });

        var queue = await invoices.ReadFulfillmentQueueAsync(offset ?? 0, limit ?? 50, token);
        return Results.Ok(queue.Select(invoice => View(invoice, gateway, clock)));
    }

    private static async Task<IResult> GetOperationsSummaryAsync(CheckoutInvoiceStore invoices, CancellationToken token) =>
        Results.Ok(await invoices.ReadOperationsSummaryAsync(token));

    private static async Task<IResult> GetFulfilledInvoicesAsync(
        int? offset, int? limit, CheckoutInvoiceStore invoices, CancellationToken token)
    {
        if (offset is < 0 || limit is < 1 or > 100)
            return Results.BadRequest(new { detail = "Offset must be nonnegative and limit must be between 1 and 100." });

        var fulfilled = await invoices.ReadFulfilledInvoicesAsync(offset ?? 0, limit ?? 20, token);
        return Results.Ok(fulfilled.Select(invoice => new
        {
            invoice.Id,
            PaymentReference = invoice.Payment!.ReferenceId,
            ReceivedIrr = invoice.Payment.Verification.ReceivedIrr.ToString(CultureInfo.InvariantCulture),
            invoice.CreditUsd,
            invoice.Funding
        }));
    }

    private static async Task<IResult> ConfirmPaymentAsync(
        string? authority, string? status, HttpContext context, IConfiguration configuration,
        ZarinPalInvoiceVerifier verification, CheckoutInvoiceStore invoices, TopUpCreditCalculator calculator,
        CancellationToken token)
    {
        var browserReturn = !string.IsNullOrWhiteSpace(configuration["Checkout:Identity:WebClientId"]) &&
            context.Request.GetTypedHeaders().Accept?.Any(value =>
                value.MediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase) && value.Quality is null or > 0) == true;

        if (!ZarinPalPaymentClient.IsAuthority(authority))
            return browserReturn ? ReturnToWeb(context, null, "paymentNotConfirmed")
                : Results.BadRequest(new { detail = "The callback is missing a valid authority." });

        if (!string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase))
        {
            if (!browserReturn)
                return Results.Ok(new { Status = "paymentNotCompleted" });

            var invoice = await invoices.FindByAuthorityAsync(authority!, token);
            return ReturnToWeb(context, invoice?.Id, "paymentNotCompleted");
        }

        var result = await VerifyAndPriceAsync(authority!, verification, calculator, token);
        if (browserReturn)
            return ReturnToWeb(context, result?.Invoice.Id, CallbackStatus(result));
        if (result is null)
            return Results.NotFound();
        if (result.Status == ZarinPalVerificationStatus.Unavailable)
            return Unavailable("Payment verification is temporarily unavailable.");

        var body = new { Status = CallbackStatus(result) };
        return result.Status == ZarinPalVerificationStatus.ReconciliationRequired || result.Invoice.Payment is not null
            ? Results.Accepted(value: body)
            : Results.Ok(body);
    }

    private static async Task<IResult> CheckPaymentAsync(
        Guid id, ClaimsPrincipal user, ZarinPalInvoiceVerifier verification, CheckoutInvoiceStore invoices,
        TopUpCreditCalculator calculator, ZarinPalPaymentClient gateway, TimeProvider clock, CancellationToken token)
    {
        var invoice = await invoices.FindByIdAsync(id, token);
        if (invoice?.OwnerId != Subject(user))
            return Results.NotFound();
        if (invoice.Authority is null)
            return Results.Conflict(new { detail = "This invoice has no payment session." });

        var result = await VerifyAndPriceAsync(invoice.Authority, verification, calculator, token);
        if (result is null)
            return Results.NotFound();
        if (result.Status == ZarinPalVerificationStatus.Unavailable)
            return Unavailable("Payment verification is temporarily unavailable.");

        return Results.Ok(new { Status = CallbackStatus(result), Invoice = View(result.Invoice, gateway, clock) });
    }

    private static async Task<InvoiceVerificationResult?> VerifyAndPriceAsync(
        string authority, ZarinPalInvoiceVerifier verification, TopUpCreditCalculator calculator, CancellationToken token)
    {
        var result = await verification.VerifyAsync(authority, token);
        if (result?.Invoice.Payment is null)
            return result;

        var invoice = await calculator.PricePaymentAsync(result.Invoice, token);
        return result with { Invoice = invoice };
    }

    private static string CallbackStatus(InvoiceVerificationResult? result) => result?.Status switch
    {
        ZarinPalVerificationStatus.Unavailable => "verificationUnavailable",
        ZarinPalVerificationStatus.ReconciliationRequired => "reconciliationRequired",
        _ => result?.Invoice is { Payment: not null } invoice
            ? Status(invoice, expired: false)
            : "paymentNotConfirmed"
    };

    private static IResult ReturnToWeb(HttpContext context, Guid? invoiceId, string outcome)
    {
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        var invoiceQuery = invoiceId is { } id ? $"&invoice={id:D}" : string.Empty;
        return Results.LocalRedirect($"/?checkoutResult={outcome}{invoiceQuery}#top-up");
    }

    private static async Task<IResult> FulfillAsync(
        Guid id, FulfillInvoice request, ClaimsPrincipal user, CheckoutInvoiceStore invoices,
        TopUpCreditCalculator calculator, ZarinPalPaymentClient gateway, TimeProvider clock, CancellationToken token)
    {
        if (request.NetFundingUsd <= 0m)
            return Results.BadRequest(new { detail = "Net funding must be positive." });

        var invoice = await invoices.FindByIdAsync(id, token);
        if (invoice is null)
            return Results.NotFound();
        if (invoice.Payment is null)
            return Results.Conflict(new { detail = "This invoice has no recorded payment." });

        invoice = await calculator.PricePaymentAsync(invoice, token);
        if (invoice.CreditUsd is null)
            return Unavailable("A recent Nobitex price is required before fulfillment.");

        var saved = await invoices.PostWalletCreditAsync(id, request.NetFundingUsd, Subject(user), clock.GetUtcNow(), token);
        if (saved?.Funding?.NetFundingUsd != request.NetFundingUsd)
            return Results.Conflict(new { detail = "This invoice was already fulfilled with a different funding amount." });
        return Results.Ok(View(saved, gateway, clock));
    }

    private static object View(CheckoutInvoice invoice, ZarinPalPaymentClient gateway, TimeProvider clock)
    {
        var expired = clock.GetUtcNow() >= invoice.Quote.ExpiresAtUtc;
        return new
        {
            invoice.Id,
            invoice.Quote,
            Status = Status(invoice, expired),
            PaymentUrl = invoice is { Payment: null, Authority: { } authority } && !expired
                ? gateway.GetPaymentUrl(authority)
                : null,
            PaymentReference = invoice.Payment?.ReferenceId,
            ReceivedIrr = invoice.Payment?.Verification.ReceivedIrr,
            VerifiedAtUtc = invoice.Payment?.Verification.VerifiedAtUtc,
            invoice.CreditUsd,
            invoice.RecalculationPrice,
            FulfilledAtUtc = invoice.Funding?.ConfirmedAtUtc
        };
    }

    private static string Status(CheckoutInvoice invoice, bool expired)
    {
        if (invoice.Funding is not null) return "fulfilled";
        if (invoice.CreditUsd is not null) return "pendingFulfillment";
        if (invoice.Payment is not null) return "pendingExchangeRate";
        if (expired) return "expired";
        return invoice.Authority is null ? "awaitingGateway" : "awaitingPayment";
    }

    private static string Subject(ClaimsPrincipal user) => user.FindFirstValue("sub")!;

    private static IResult Unavailable(string detail) =>
        Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: detail);

    private sealed record StartInvoice(Guid RequestId, decimal AmountUsd);
    private sealed record FulfillInvoice(
        [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] decimal NetFundingUsd);
}
