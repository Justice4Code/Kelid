# Kelid

Kelid is the repository for [AIGateway](docs/business/overview.md).

## Run the catalog API

Use the .NET 10 SDK. From the repository root in PowerShell, run:

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet run --project src/Kelid.Api --urls http://localhost:5080
```

In another terminal:

```powershell
Invoke-RestMethod 'http://localhost:5080/health'
Invoke-RestMethod 'http://localhost:5080/api/catalog/models?language=fa' |
    ConvertTo-Json -Depth 6
```

`GET /api/catalog/models` is public. It defaults to English and accepts
`language=en` or `language=fa`. It returns published models and their final USD
prices per billing unit. The API applies each model discount before tax, then
rounds the total to eight decimal places.

Development includes fictional models and sample prices. The production catalog
starts empty. Configure `Catalog:Models` with approved model IDs, localized names,
capabilities, and pre-tax retail list prices before publishing. See
[pricing and wallet rules](docs/business/pricing-and-wallet.md) for the open
decision about how to set retail list prices from upstream cost.

## Run the web catalog

Start the API on port 5080, then run these commands in a second terminal using
Node.js 26, Node.js 24.15+, or Node.js 22.22.3+:

```powershell
cd src/kelid-web
npm install
npm start
```

Open `http://localhost:4200`. The Angular development server proxies API requests
to the local .NET service. The production build is generated with
`npm run build` in `dist/kelid-web/browser`. Serve that directory and the
`/api` routes from the same origin.

## Preview a wallet top-up

`GET /api/checkout/top-up-quote?amountUsd=5` previews a USD top-up using the
latest completed Nobitex `USDCIRT` trade. Kelid prices one USD at one USDC
and rounds the charge up to a whole Iranian rial. The response includes
`amountIrr`, `amountToman`, the rate in both units, the trade timestamp,
and a 15-minute quote window. One toman equals ten rials.

The web catalog links to the same preview. Its top-up form accepts English,
Persian, and Arabic digits and shows prices in the selected unit, either
Iranian rial or toman.
The minimum is 5 USD and top-ups use cent precision. New quotes and invoices
require a recent Nobitex trade and return HTTP 503 while the price is unavailable.

## Read the Nobitex USDC price

`GET /api/checkout/nobitex/usdc-price` returns the latest completed Nobitex
`USDCIRT` trade as `irrPerUsdc`, `tomanPerUsdc`, and `tradedAtUtc`.
Kelid reuses a lookup for up to five seconds per API instance and
returns HTTP 503 if the price is unavailable or the trade is at least five
minutes old.

The API uses the public [Nobitex trades endpoint](https://github.com/nobitex/docs-api/blob/master/source/includes/_market_data.md#لیست-معاملات).
For local integration testing, set `Checkout__Nobitex__BaseUrl` to a mock server
that serves `/v2/trades/USDCIRT`.

The internal checkout calculator accepts the invoice quote and a verified
payment. Before expiration it uses the quoted USD credit. At or after
expiration it divides the received IRR by the latest Nobitex IRR-per-USDC
price, valuing one USDC at one USD for this calculation. It returns the
original quote, payment details, and any recalculation price and trade
timestamp. If the required price is unavailable, the calculation can be
retried. Payment verification and wallet fulfillment are separate steps.

## Run checkout with PostgreSQL

Configure these values on the API server. Keep the connection string and
merchant UUID in server-side configuration.

| Environment variable | Value |
| --- | --- |
| `ConnectionStrings__Checkout` | PostgreSQL connection string for the checkout database |
| `Checkout__Identity__Authority` | HTTPS OpenID Connect authority |
| `Checkout__Identity__Audience` | Expected audience for checkout access tokens |
| `Checkout__Identity__RoleClaim` | Optional claim for operator roles, defaults to `roles` |
| `Checkout__Identity__WebClientId` | OIDC public client ID for Angular checkout |
| `Checkout__Identity__WebScope` | Space-separated sign-in and API scopes for the web client. Kelid includes `openid` and defaults to `profile`. |
| `Checkout__ZarinPal__MerchantId` | ZarinPal merchant UUID |
| `Checkout__ZarinPal__CallbackUrl` | Public HTTPS URL ending in `/api/checkout/zarinpal/callback` |
| `Checkout__ZarinPal__Sandbox` | Defaults to `true`. Use a separate database for production with `false`. |

Kelid creates the checkout tables on first use. The database role needs
permission to create tables in its configured schema. ZarinPal receives
invoice amounts in whole rials. Use a patched .NET 10 runtime, version
10.0.16 or later, for deployment.

1. Send `POST /api/checkout/invoices` with a bearer access token and a JSON
   body containing `requestId` (a client-generated UUID) and `amountUsd`.
   The invoice fixes the Nobitex rate at creation. Open the returned
   `paymentUrl` and reuse the same request ID when retrying the same top-up amount.
2. ZarinPal sends the browser to `GET /api/checkout/zarinpal/callback`. Kelid verifies the
   authority against the stored invoice and saves the reference, amount, and
   first recorded verification time. An expired invoice uses the Nobitex
   price, and a verified payment can wait for a fresh rate.
3. Use `GET /api/checkout/invoices/{id}` for the status, payment reference,
   USD credit, and any recalculation price. Use `GET /api/checkout/wallet`
   for the signed-in subject's posted credit balance.
   The signed-in customer can list their invoices with
   `GET /api/checkout/invoices` and retry verification with
   `POST /api/checkout/invoices/{id}/verify`.
4. Operators can use `GET /api/checkout/fulfillment-queue` to see verified
   payments awaiting a rate or funding. The queue accepts `offset` and `limit`.
   For manual funding, an operator sends
   `POST /api/checkout/invoices/{id}/fulfill` with `netFundingUsd` and an
   access token containing the `checkout-operator` role. Kelid saves the net
   funding separately and posts the gross wallet credit once per invoice.

With a web client ID configured, the Angular top-up screen supports customer
sign-in, invoices, payment history, and wallet balance. Register
`https://<web-host>/auth/callback` with the identity provider as a redirect URI
for an authorization-code client using PKCE. The provider must allow the web
origin to call its discovery and token endpoints. Configure it to issue access
tokens for the checkout audience and serve `/auth/callback` with the Angular
`index.html`. Use the same public origin for the Angular app and the ZarinPal
callback. Browser callbacks return to the top-up screen, and JSON clients can
continue to consume the callback result. The public quote preview remains
available when web checkout is disabled.

## Manage developer accounts and API keys

The management API uses the configured OIDC provider and PostgreSQL.
`GET /api/account` returns the signed-in account ID and USD wallet balance.
Management requests use the account's OIDC access token.

| Route | Action |
| --- | --- |
| `GET /api/teams`, `POST /api/teams` | List teams and create a team with `name` |
| `GET /api/teams/{id}`, `PATCH /api/teams/{id}` | Read a team or rename it as owner |
| `GET /api/teams/{id}/members`, `DELETE /api/teams/{id}/members/{accountId}` | List and remove team members as owner |
| `GET /api/teams/{id}/invitations`, `POST /api/teams/{id}/invitations` | List invitation metadata and issue an invitation as owner |
| `DELETE /api/teams/{id}/invitations/{invitationId}`, `POST /api/teams/join` | Revoke an invitation as owner or join by submitting its `code` |
| `GET /api/api-keys`, `POST /api/api-keys` | List or create personal keys. Use `teamId` to select a team and send `name` when creating a key. |
| `DELETE /api/api-keys/{id}` | Revoke a key you created or any key for a team you own |

Invitation codes expire after seven days and can be redeemed once. Team
members can manage their own keys. Team owners can manage every key for
their team. Removing a member revokes the team keys that member created.

The API shows an invitation code or API key secret only in its creation
response. Send a Kelid API key as the bearer token to
`GET /api/access/whoami` to verify its key ID, team ID, and billing account.
Team keys resolve to the team owner's billing account.

## Use the OpenAI-compatible model gateway

Use the Kelid API key with your client's base URL set to `https://<kelid-host>/v1`.
Kelid supports `GET /v1/models`, `GET /v1/models/{id}`,
`POST /v1/chat/completions`, and `POST /v1/embeddings`. Chat accepts text
and function tools and supports streaming for models marked `Streaming`.
Embeddings accept text or token IDs, individually or in batches of up to 16.
Set `Gateway__OpenRouter__ApiKey` to a server-side OpenRouter inference key.
This key is separate from the management key used for funding.

For each published model available through the gateway, configure
`Catalog:Models:<index>:OpenRouter:ModelId` to its exact upstream model slug.
Set `MaxInputTokens` to the maximum prompt-token count the upstream model can
accept, including its message and tool formatting. For chat, also set
`MaxOutputTokens` to the supported maximum completion-token count. Chat
requires catalog input and output token rates. Embeddings require an input
token rate. The gateway applies the same discount and tax as the public
catalog. OpenRouter documents its [chat completions](https://openrouter.ai/docs/api/api-reference/chat/send-chat-completion-request)
and [embeddings](https://openrouter.ai/docs/api/api-reference/embeddings/submit-an-embedding-request).

Before calling the model, Kelid reserves the maximum retail cost for the
request's token limits. The wallet shows the amount available to spend after
reserves. When the provider reports usage, Kelid charges for the reported
tokens and releases the rest. The customer can inspect the ledger at
`GET /api/account/model-usage`. Model responses include `X-Request-Id` for
reconciliation. If usage cannot be confirmed, the hold remains in the
operator review queue. Operators can use
`GET /api/checkout/model-requests/review` and
`POST /api/checkout/model-requests/{id}/reconcile` with
`{ "action": "release" }` or a `settle` action with `inputTokens`
and `outputTokens` confirmed against provider records.

## Use the Anthropic-compatible Messages API

Send `POST /v1/messages` with `x-api-key` set to a Kelid API key and
`anthropic-version: 2023-06-01`. Anthropic SDKs use `https://<kelid-host>`
as their base URL. Clients using a bearer token can send the Kelid key as
`Authorization: Bearer`. Use the Kelid catalog model ID, a `max_tokens` value
within that model's configured limit, and user or assistant messages.

The endpoint supports text, a text system prompt, and client-side custom
tools. Set `stream: true` for Anthropic events on models with streaming enabled.
Kelid forwards the request using the [OpenRouter Messages API](https://openrouter.ai/docs/api/api-reference/anthropic-messages/create-messages?explorer=true).
Wallet reconciliation uses the final reported token usage, including cache
reads and writes in the catalog input rate. The usage ledger marks these
requests with `apiFormat: "anthropic"`.

## Generate images

Send `POST /v1/images/generations` with a Kelid API key, a published
`model`, and a text `prompt`. Use `n` to request multiple images within the
model's limit. The response includes completed images in `data`. Inline
`b64_json` is the default. Use `response_format: "url"` for a signed
download URL, with inline image data as a possible fallback.

Enable the route for a catalog model by adding the `Image` capability, an
`Image` retail rate, and an `OpenRouter:ImageGeneration` section alongside
the upstream model ID. `MaxImages` defaults to one. The optional fixed
`Size` and `Quality` settings make the configured price apply to a single
output profile. Kelid reserves the price of all requested images and bills
for the completed images returned by the
[OpenRouter Images API](https://openrouter.ai/docs/guides/overview/multimodal/image-generation).
For image holds in the review queue, an operator can settle with
`{ "action": "settle", "generatedImages": 1 }`.

## Generate speech

Send `POST /v1/audio/speech` with a Kelid API key, the catalog `model` ID,
plain-text `input`, and a configured `voice`. Use `response_format` to
choose an available format. Kelid returns the audio bytes after settling
the wallet charge.

Enable the route for a text-to-speech model that OpenRouter bills per input
character. Add the `Speech` capability, a `MillionInputCharacters` rate, and
an `OpenRouter:Speech` section with the approved upstream `Voices`.
`MaxInputCharacters` defaults to 4,096. `Formats` accepts `mp3`, `wav`, and
`pcm` as supported by the model. The first configured format is the default.
Omit `Formats` to use MP3. See the [OpenRouter speech guide](https://openrouter.ai/docs/guides/overview/multimodal/tts)
for model voices and codecs.

Kelid counts Unicode code points in the submitted text and reserves the
resulting retail charge before sending the request. The ledger records the
count and rate. If the audio cannot be verified, the wallet hold goes to
review. After confirming the generation, an operator can settle with
`{ "action": "settle", "inputCharacters": 123 }`, using the count on the hold.

## Rerank search results

Run `dotnet test tests/Kelid.Api.Tests` from the repository root to check
rerank input limits and response validation without a database or API key.
To include the wallet integration test, set `KELID_TEST_POSTGRES` to an
Npgsql connection string for a disposable PostgreSQL database before running
the same command. The test creates and drops its own schema and skips when
the variable is unset.

Send `POST /v1/rerank` with a Kelid API key, a catalog `model` ID, a
`query`, and up to 32 text `documents`. Keep the query within 2,048
characters and the combined text within 16,000. Use `top_n` to limit the
results. Each entry contains the original document index and relevance score.

Enable the route with the `Reranking` capability, an OpenRouter model ID,
and a flat `Request` rate that covers the allowed input size. Kelid reserves
the rate before routing and charges it after validating the ranking.
Operators can settle a confirmed rerank hold with
`{ "action": "settle", "confirmedRequest": true }`. See the
[OpenRouter rerank API](https://openrouter.ai/docs/api/api-reference/rerank/submit-a-rerank-request).

## Review checkout operations

The Angular header also shows **Checkout operations** for signed-in users
with the `checkout-operator` role. Operators can review verified payments,
record the USD already funded upstream, and see the resulting wallet credit
and payment reference in **Fulfilled top-ups**. The report totals cover all
recorded checkout activity. They show verified IRR receipts, posted USD
credit, and confirmed net funding. Usage revenue, fees, and realized margin
require their own transaction records.

For reconciliation, operator access tokens can call
`GET /api/checkout/operations-summary` and
`GET /api/checkout/fulfilled-top-ups?offset=0&limit=20`. IRR totals and
fulfilled payment amounts are returned as whole-number strings to preserve
precision.

## Fulfill top-ups from existing OpenRouter credit

| Environment variable | Value |
| --- | --- |
| `Checkout__OpenRouter__AutomaticFulfillment` | Set to `true` to allocate prefunded OpenRouter credit automatically |
| `Checkout__OpenRouter__ManagementKey` | Server-side management key for the OpenRouter account backing this checkout database |
| `Checkout__OpenRouter__MinimumReserveUsd` | Optional unallocated USD buffer, defaults to zero |

The worker checks verified, unfulfilled invoices every 30 seconds. It reads
the [OpenRouter credit balance](https://openrouter.ai/docs/api/api-reference/credits/get-credits)
and posts the customer credit once when the account can cover the full USD
amount, existing commitments, and the configured reserve. PostgreSQL
serializes the capacity calculation across workers and manual fulfillment.
The history shows the funding source and the observed OpenRouter balance.

The allocation uses already purchased OpenRouter credit. Use an account
backing this checkout database so commitments can be reconciled against
that balance. Until usage debits are tracked, existing commitments stay
reserved in the calculation. An unavailable or insufficient balance leaves
the payment in the operator queue. When automation is enabled, new alerts
wait for the first check or up to two minutes if the worker is unavailable.

## Send operations alerts

Kelid queues an alert for each channel when a ZarinPal payment is verified.
The worker sends alerts for invoices still awaiting fulfillment. Configure
either channel or both on the API server.

| Environment variable | Value |
| --- | --- |
| `Checkout__Alerts__Telegram__BotToken` | Telegram bot token |
| `Checkout__Alerts__Telegram__ChatId` | Operations chat ID or channel username |
| `Checkout__Alerts__Email__Host` | SMTP hostname |
| `Checkout__Alerts__Email__Port` | SMTP port, defaults to `587` |
| `Checkout__Alerts__Email__UseImplicitTls` | Defaults to STARTTLS. Set to `true` for implicit TLS, typically on port `465`. |
| `Checkout__Alerts__Email__From` | SMTP sender address |
| `Checkout__Alerts__Email__To` | Operations mailbox or distribution list |
| `Checkout__Alerts__Email__Username`, `Checkout__Alerts__Email__Password` | SMTP credentials when required |
| `Checkout__Alerts__OperationsUrl` | Optional HTTPS link to the operations dashboard |

PostgreSQL keeps one delivery record per invoice and channel. The worker
retries delivery after transport errors. If a provider accepts an alert
and its acknowledgement is lost, the retry may send the alert again.
Keep the bot token and SMTP credentials in server-side secret storage.
