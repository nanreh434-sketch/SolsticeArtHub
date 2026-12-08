# Railway deployment

Railway can host the app at a stable HTTPS domain. This project uses SQLite, so attach a Railway volume to the service at `/app/persistent` before relying on it for persistent data.

## Deploy

1. Push this project to a private GitHub repository and create a Railway project from that repository.
2. Let Railway build with the repository's `Dockerfile` and deploy the service.
3. Add a volume to the service mounted at `/app/persistent`.
4. Add these service variables in Railway:

   | Variable | Value |
   | --- | --- |
   | `SOLSTICE_DATA_DIR` | `/app/persistent` |
   | `PAYMENT_PROVIDER` | `xendit` |
   | `XENDIT_MODE` | `test` |
   | `XENDIT_PUBLIC_BASE_URL` | The Railway HTTPS domain, without a trailing slash |
   | `XENDIT_SECRET_KEY` | A Xendit development/test secret key, entered only in Railway |
   | `XENDIT_WEBHOOK_TOKEN` | The callback token configured in Xendit, entered only in Railway |

5. Generate or assign the Railway HTTPS domain, set it as `XENDIT_PUBLIC_BASE_URL`, and configure Xendit's Payment Session completed and expired webhook events to:

   ```text
   https://YOUR-RAILWAY-DOMAIN/api/payments/xendit/webhook
   ```

6. Redeploy after setting the variables. Verify `/api/health` returns `{"status":"ok","database":"sqlite"}` and `/api/payments/config` reports test mode and `configured: true`.

Railway supplies the listening `PORT`; the app binds to it automatically. HTTPS is terminated by Railway, while forwarded headers allow the app to recognize the original HTTPS request.

## Data and payment safety

The Railway volume stores both `data/solstice.db` and artist-uploaded images across deployments. A new volume starts empty and the app initializes a fresh database. Existing local accounts, orders, and uploaded images are **not** copied automatically; migrate them separately only after making a secure backup.

For local development, open `<project folder>\data\solstice.db` with a SQLite viewer such as DB Browser for SQLite. On Railway, when the documented volume is mounted at `/app/persistent`, the database file is `/app/persistent/data/solstice.db`. These are separate databases; local edits do not change production data.

Do not commit database files, uploaded customer data, payment keys, or callback tokens. Enter payment secrets only as Railway service variables. The current Xendit integration accepts development/test credentials only: test checkouts do not transfer money, reserve inventory while pending, release it if canceled or expired, and appear separately in the artist dashboard's test totals. Production payments and artist payouts are not enabled.
