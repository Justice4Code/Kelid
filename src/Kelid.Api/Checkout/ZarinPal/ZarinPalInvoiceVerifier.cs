namespace Kelid.Api.Checkout.ZarinPal;

internal sealed class ZarinPalInvoiceVerifier(
    CheckoutInvoiceStore invoices,
    ZarinPalVerificationClient gateway,
    TimeProvider clock)
{
    public async Task<InvoiceVerificationResult?> VerifyAsync(string authority, CancellationToken cancellationToken)
    {
        var invoice = await invoices.FindByAuthorityAsync(authority, cancellationToken);
        if (invoice is null)
            return null;

        if (invoice.Payment is not null)
            return new InvoiceVerificationResult(invoice, ZarinPalVerificationStatus.AlreadyVerified);

        var result = await gateway.VerifyAsync(authority, invoice.Quote, cancellationToken);
        if (result.ReferenceId is not { } referenceId || result.VerifiedAmountIrr is not { } receivedIrr)
            return new InvoiceVerificationResult(invoice, result.Status);

        var payment = new RecordedTopUpPayment(referenceId, new VerifiedTopUpPayment(receivedIrr, clock.GetUtcNow()));
        // A callback disconnect must not interrupt storage after the gateway confirms payment.
        var saved = await invoices.RecordPaymentAsync(invoice, payment, CancellationToken.None);
        return saved is not null
            ? new InvoiceVerificationResult(saved, result.Status)
            : new InvoiceVerificationResult(invoice, ZarinPalVerificationStatus.ReconciliationRequired);
    }
}

internal sealed record InvoiceVerificationResult(CheckoutInvoice Invoice, ZarinPalVerificationStatus Status);
