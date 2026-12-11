using Microsoft.Extensions.Options;

namespace Kelid.Api.Checkout.Funding;

internal sealed class AutomaticFulfillmentWorker(
    CheckoutInvoiceStore invoices,
    TopUpCreditCalculator calculator,
    OpenRouterCreditsClient openRouter,
    IOptions<AutomaticFulfillmentOptions> options,
    TimeProvider clock,
    ILogger<AutomaticFulfillmentWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private const int BatchSize = 10;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.AutomaticFulfillment)
            return;
        if (!invoices.IsConfigured)
        {
            logger.LogWarning("Automatic OpenRouter fulfillment requires the PostgreSQL checkout connection string.");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessPendingAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Automatic OpenRouter fulfillment failed ({ExceptionType}).", exception.GetType().Name);
            }

            await Task.Delay(Interval, clock, stoppingToken);
        }
    }

    internal async Task ProcessPendingAsync(CancellationToken token)
    {
        var pending = await invoices.ReadAutomaticFundingQueueAsync(clock.GetUtcNow().Subtract(Interval), BatchSize, token);
        if (pending.Count == 0)
            return;

        var balance = await openRouter.ReadAsync(token);
        foreach (var invoice in pending)
        {
            var priced = await calculator.PricePaymentAsync(invoice, token);
            var now = clock.GetUtcNow();
            if (priced.CreditUsd is not null && balance?.IsFreshAt(now) == true &&
                await invoices.AllocateOpenRouterCreditAsync(invoice.Id, balance, options.Value.MinimumReserveUsd, now, token))
            {
                logger.LogInformation("Allocated existing OpenRouter credits for checkout invoice {InvoiceId}.", invoice.Id);
                continue;
            }

            await invoices.MarkAutomaticFundingCheckedAsync(invoice.Id, now, token);
        }
    }
}
