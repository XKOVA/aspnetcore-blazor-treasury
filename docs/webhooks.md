# Signed Sandbox Deliveries

The optional endpoint accepts signed delivery hints at `POST /api/webhooks/xkova`. The default is off. The synthetic preview does not register it. Use the [sandbox setup](sandbox.md) first. The normal UI still reads the exact resource using the active session. Nothing in this inbox grants authority, updates a balance or confirms settlement.

## Set Up an Observer

Use a dedicated sandbox workspace, database and server encryption key. Choose a separate, expiring, read-only API key. Check its scopes and the authorizing statements for each read in the [customer API reference](https://docs.xkova.com/reference.html) against the Console key preview. Include only the workspace read and the following product reads.

Use treasury.read in the treasury scope for GetTreasuryTransferAsync. The observer checks the wallet and the configured test chain.

Set all three values on the server or omit all three.

| Setting | Purpose |
| --- | --- |
| `XKOVA_WEBHOOK_SECRET` | Secret signing material from the endpoint configuration. Use the exact text, never its display label. |
| `XKOVA_WEBHOOK_OBSERVER_API_KEY` | Secret sandbox credential for the observer. Keep it distinct from every other application key. |
| `XKOVA_WEBHOOK_TENANT_ID` | Identifier of the XKOVA tenant that owns the workspace. The Microsoft directory identifier belongs in the Entra settings. |

The server reads the configured workspace at startup and checks its tenant, identifier and sandbox type. It then applies [migration 002](../src/Migrations/002_events.sql). Use one database per installation. Keep the same server vault key across restarts. Never share the database with another application or environment.

## Register the Endpoint

Use the [webhook guide](https://docs.xkova.com/webhooks.html) and a dedicated sandbox endpoint. Subscribe only to these events.

- `treasury.transfer.cancelled`
- `treasury.transfer.drafted`
- `treasury.transfer.executed`
- `treasury.transfer.ready_to_execute`
- `treasury.transfer.signed`
- `treasury.transfer.confirmed`
- `treasury.transfer.failed`

XKOVA cannot reach localhost directly. For a real integration use an HTTPS ingress you control, restricted to this POST path. Forward the original uncompressed bytes, one UTF-8 JSON Content-Type and one `XKOVA-Webhook-Signature` unchanged. Preserve the local server’s TLS and localhost authority checks. Never forward cookies, browser sessions or staff credentials, expose other local routes, or disable certificate checks. The example does not create an ingress.

## Reconcile and Retain

- [The handler](../src/Infrastructure/EventEndpoint.cs) bounds input to 64 KiB, verifies the HMAC over raw bytes through the SDK, and validates the event envelope, type and workspace. Invalid signatures return 401. Invalid bindings return 400. A conflicting reuse of the same event ID returns 409.
- [The inbox](../src/Infrastructure/EventInbox.cs) saves an encrypted original body and signature for every accepted attempt. During the 30-day deduplication window an event ID maps to one immutable resource hint. Both writes commit before 202. Storage failures return 503 so the sender can retry.
- A SQL Server transaction lock serializes worker reads across instances. Each event causes a fresh SDK read. Reordered messages cannot overwrite a newer observation with event data. After a failed read the worker waits at least 15 seconds and honors longer SDK retry delays. After five failed attempts it sets the row aside. Inspect counts of rows with `attempts=5 AND observed=0` in `dbo.treasury_events_v1`. Check permissions, resource identity and availability before manual reconciliation. Do not resubmit a financial action to recover a notification.
- Encrypted receipts and observations expire after seven days. Event hints expire after 30 days. The enabled worker purges expired records on startup and hourly. If you disable the endpoint, arrange a separate retention schedule. Keep originals and keys private. Never log payloads, signatures or receipt data.

[Local tests](../tests/EventTests.cs) use synthetic signatures and a disposable database. They cover duplicate requests, missing or altered data, concurrency and observation recovery. Real XKOVA deliveries and key grants need independent sandbox acceptance.
