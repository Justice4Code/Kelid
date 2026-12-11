namespace Kelid.Api.Checkout;

internal sealed class TopUpCreditCalculator(NobitexUsdcPriceClient nobitex, CheckoutInvoiceStore invoices)
{
    public async Task<CheckoutInvoice> PricePaymentAsync(CheckoutInvoice invoice, CancellationToken token)
    {
        if (invoice.Payment is null || invoice.CreditUsd is not null)
            return invoice;

        var calculation = await CalculateAsync(invoice.Quote, invoice.Payment.Verification, token);
        return calculation is null ? invoice : await invoices.RecordCalculationAsync(invoice.Id, calculation, token);
    }

    // A null result means the verified payment needs a fresh rate before it can be priced.
    public async Task<TopUpCreditCalculation?> CalculateAsync(
        TopUpQuote invoiceQuote,
        VerifiedTopUpPayment payment,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(payment.ReceivedIrr);
        ArgumentOutOfRangeException.ThrowIfLessThan(payment.VerifiedAtUtc, invoiceQuote.QuotedAtUtc);

        if (payment.VerifiedAtUtc < invoiceQuote.ExpiresAtUtc)
            return new(invoiceQuote, payment, invoiceQuote.AmountUsd, null);

        var price = await nobitex.GetCurrentPriceAsync(cancellationToken);
        if (price is null)
            return null;

        // The expired-payment calculation credits one USD per USDC of equivalent value.
        var creditUsd = payment.ReceivedIrr / price.IrrPerUsdc;
        return new(invoiceQuote, payment, creditUsd, price);
    }
}

internal sealed record VerifiedTopUpPayment(long ReceivedIrr, DateTimeOffset VerifiedAtUtc);

internal sealed record TopUpCreditCalculation(
    TopUpQuote InvoiceQuote,
    VerifiedTopUpPayment Payment,
    decimal CreditUsd,
    NobitexUsdcPrice? RecalculationPrice);
