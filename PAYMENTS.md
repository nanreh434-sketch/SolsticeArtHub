# Checkout and payment modes

Cash on delivery is disabled. Card details are never collected or stored by Solstice Art Hub.

## Xendit test checkout

Xendit is the default provider. Use a development/test secret key only while `XENDIT_MODE=test`. Create a new test secret key in the Xendit dashboard, then open **Terminal > New Terminal** in VS Code and run this command. It works from either Command Prompt or PowerShell:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File ".\start-xendit-test.ps1"
```

The script asks for the test secret key and webhook token in hidden prompts, then asks for a public HTTPS URL. Paste each value only when prompted; the terminal will not display secret input. It keeps the app running in that terminal so startup errors stay visible. Never put a key in source code or share it in chat.

The checkout sends the selected card or GCash method to Xendit. Test payments do not move real money, reserve or reduce artwork stock, count as real sales, or allow fulfillment. Artist dashboards keep test amounts separate from actual earnings.

Xendit requires HTTPS return URLs, and webhook delivery requires a public URL. A local `http://127.0.0.1:5080` address is not sufficient; expose the local app through a temporary HTTPS tunnel or deploy it to a stable HTTPS host such as Railway, then use that URL for the Xendit public base URL. See [RAILWAY.md](./RAILWAY.md) for deployment instructions. In the Xendit dashboard, configure the Payment Session completed and expired events to:

```text
https://your-public-host/api/payments/xendit/webhook
```

Set the same callback verification token in the Xendit dashboard and server environment variable. The app verifies the callback token and matches the provider session, reference, order total, and currency before confirming a payment. Browser redirects are not proof of payment.

Only Xendit development/test credentials are supported by this integration. Production keys and live payments are intentionally not enabled. Payments are not artist payouts; net earnings are marketplace accounting only.

## Local demo checkout

To use the no-payment simulator instead of Xendit, set `PAYMENT_PROVIDER=demo`. Choose card or GCash, then simulate completion or cancel it on the demo checkout page. No payment is taken, stock is unchanged, and demo orders are excluded from artist sales and fulfillment.

## Stock and expired checkouts

Live unpaid orders reserve stock. Stock is released only after the provider confirms that a checkout expired; canceled or still-processing sessions are not treated as unpaid cancellations. Test and demo orders never reserve inventory.

## Commission and artist accounting

The commission rate is selected when an order is created and saved against each order item, so later policy changes do not alter existing sales:

| Print size | Artwork price below ₱1,000 | Artwork price at least ₱1,000 |
| --- | ---: | ---: |
| 18 x 24 cm | 10% | 12% |
| 30 x 40 cm | 12% | 15% |
| 50 x 70 cm | 15% | 20% |

The artist dashboard shows real paid gross sales, the platform commission, and the artist's net earnings. Paid Xendit test transactions appear in a separate test-mode section and in their fulfillment rows with a clear test-only label; they are not real earnings or payouts and cannot be fulfilled. Demo transactions remain excluded from financial totals. Existing SQLite databases receive additive payment-mode migrations when the app starts. The legacy `orders.payment_method` field remains unchanged; the actual card or GCash method is stored in `payment_transactions`.

Xendit references: [Payment Sessions](https://docs.xendit.co/docs/payment-sessions-overview), [Create a session](https://docs.xendit.co/apidocs/create-session), [Get a session](https://docs.xendit.co/apidocs/get-session), [Cancel a session](https://docs.xendit.co/apidocs/cancel-session), and [Webhook authentication](https://docs.xendit.co/docs/handling-webhooks).
