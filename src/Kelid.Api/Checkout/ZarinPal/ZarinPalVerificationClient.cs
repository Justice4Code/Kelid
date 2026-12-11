using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Kelid.Api.Checkout.ZarinPal;

internal sealed class ZarinPalVerificationClient(
    HttpClient client,
    IOptions<ZarinPalOptions> options,
    ILogger<ZarinPalVerificationClient> logger)
{
    public async Task<ZarinPalVerification> VerifyAsync(
        string invoiceAuthority,
        TopUpQuote invoiceQuote,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(invoiceAuthority);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(invoiceQuote.AmountIrr);

        if (options.Value.MerchantId is not { } merchantId)
            return new(ZarinPalVerificationStatus.Unavailable);

        try
        {
            using var response = await client.PostAsJsonAsync("/pg/v4/payment/verify.json", new
            {
                merchant_id = merchantId,
                authority = invoiceAuthority,
                amount = invoiceQuote.AmountIrr
            }, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                var envelope = await response.Content.ReadFromJsonAsync<VerificationEnvelope>(cancellationToken);
                return Interpret(envelope, invoiceQuote.AmountIrr);
            }

            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
            {
                var envelope = await response.Content.ReadFromJsonAsync<VerificationEnvelope>(cancellationToken);
                var code = ReadNegativeCode(envelope);
                if (code is not null)
                    return new(ZarinPalVerificationStatus.Rejected, code);
            }

            logger.LogWarning("ZarinPal verification returned HTTP {StatusCode}.", (int)response.StatusCode);
            return new(ZarinPalVerificationStatus.Unavailable);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException ||
            exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("ZarinPal verification failed with {ExceptionType}.", exception.GetType().Name);
            return new(ZarinPalVerificationStatus.Unavailable);
        }
    }

    private static ZarinPalVerification Interpret(VerificationEnvelope? envelope, long amountIrr)
    {
        var code = envelope is null ? null : ReadCode(envelope.Data);
        if (envelope is { Data: var data } && code is (100 or 101))
        {
            var reference = data.TryGetProperty("ref_id", out var value) ? ReadReference(value) : null;
            if (reference is null)
                return new(ZarinPalVerificationStatus.ReconciliationRequired, code);

            var status = code == 100
                ? ZarinPalVerificationStatus.Verified
                : ZarinPalVerificationStatus.AlreadyVerified;
            return new(status, code, reference, amountIrr);
        }

        var rejection = ReadNegativeCode(envelope);
        return rejection is not null
            ? new(ZarinPalVerificationStatus.Rejected, rejection)
            : new(ZarinPalVerificationStatus.Unavailable, code);
    }

    private static int? ReadNegativeCode(VerificationEnvelope? envelope)
    {
        if (envelope is null)
            return null;

        var code = ReadCode(envelope.Errors) ?? ReadCode(envelope.Data);
        return code < 0 ? code : null;
    }

    private static int? ReadCode(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty("code", out var code) &&
        code.ValueKind == JsonValueKind.Number &&
        code.TryGetInt32(out var number) ? number : null;

    private static string? ReadReference(JsonElement value)
    {
        if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
            return null;

        var reference = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        return long.TryParse(reference, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            ? number.ToString(CultureInfo.InvariantCulture)
            : null;
    }

    private sealed record VerificationEnvelope(JsonElement Data, JsonElement Errors);
}

internal enum ZarinPalVerificationStatus
{
    Verified,
    AlreadyVerified,
    Rejected,
    Unavailable,
    ReconciliationRequired
}

internal sealed record ZarinPalVerification(
    ZarinPalVerificationStatus Status,
    int? ProviderCode = null,
    string? ReferenceId = null,
    long? VerifiedAmountIrr = null);
