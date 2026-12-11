# Pricing and wallet rules

## Model pricing

| Rule | Business requirement |
| --- | --- |
| Upstream cost | Maintain the cost for each model and billable unit. Show customers the applicable retail price and unit in the public catalog. |
| Default margin | Use a configurable default of 30%. |
| Discounts | Apply a model discount to the full pre-tax consumption price for that model. |
| Tax | Apply the configured 10% tax after the model discount. |
| Usage charges | Charge for actual metered consumption and retain enough pricing and usage detail to explain the debit. |

For example, a pre-tax consumption price of $1.00 with a 10% model discount becomes $0.90. Applying the configured 10% tax yields $0.99.

The margin calculation needs an explicit choice between a target gross margin and a markup on cost. The policy also needs to specify which payment or conversion costs are deducted from upstream funding and how those costs relate to the configured usage tax.

## Wallet

- Maintain wallet balances in USD, with a minimum top-up of $5.
- Show customers their gross USD credit and the status of each top-up.
- Allow spending through eligible API usage. Disable withdrawals.
- Once a top-up is fulfilled, credit it once. Keep a record of each top-up and usage debit so the balance can be reconciled.
- Keep the customer credit and the upstream funding amount as distinct transaction amounts so administrators can reconcile gross sales, costs, and net provider funding.
