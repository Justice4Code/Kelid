# Payment and fulfillment

## Checkout and exchange rates

1. The customer chooses a top-up of at least $5. AIGateway generates an invoice for payment through ZarinPal with a 15-minute validity window.
2. Price new quotes and invoices using the latest completed Nobitex USDC/IRR trade, valuing one USDC at one USD. Let the customer choose whether to see amounts in rials or tomans and send whole rials to ZarinPal. Wait for a recent Nobitex trade when the price is unavailable.
3. Use the saved invoice quote for timely payments. For a payment verified at or after expiration, recalculate the USD credit using the current Nobitex USDC price and show the recalculation notice in the customer panel.
4. Record the quote used, its timestamp, the quoted and received payment amounts, and the USD credit issued. Keep IRR and displayed currency units explicit.

ZarinPal is the customer checkout channel for the current scope. USDC and Nobitex apply to the conversion and funding workflow. Direct customer USDC checkout remains open for a future decision.

## Funding and fulfillment

- Verify the payment and associate it with the original invoice.
- If upstream funding is available through the normal operating flow, fulfill the top-up and make the gross USD credit available to the customer.
- If OpenRouter requires manual funding, keep the verified payment pending until an administrator confirms fulfillment. Notify the operations team through Telegram, email, and the admin panel.
- Record the net amount committed to OpenRouter and close the pending item only after fulfillment is confirmed. Repeated payment callbacks or fulfillment retries must leave the customer with one wallet credit per paid invoice.

## Reporting

The admin panel tracks gross sales, pending and fulfilled top-ups, model usage revenue, upstream costs, payment and conversion costs, and realized margin. Finance and operations can reconcile these figures against payment references, wallet entries, and upstream funding records.
