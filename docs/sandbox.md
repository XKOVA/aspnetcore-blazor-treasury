# Workforce Sandbox Setup

The preview uses synthetic identities. Run these steps only with a dedicated sandbox workspace, a test directory and disposable test assets. Live compatibility is pending.

1. In [XKOVA Console](https://console.xkova.com/), choose your sandbox workspace. Register a dedicated workforce application with the `treasury` product scope, bound to a sandbox key that carries both the `workforce_auth` and `treasury` scopes. XKOVA refuses a key that lacks the application's product scope. Use the exact origin `https://localhost:7445` and login return `https://localhost:7445/login/return`. Enable fresh action authorization. Assign staff individually. Keep the workspace operator separate from the staff who can approve or execute actions.
2. Register a single-tenant **Web** application in [Microsoft Entra](https://entra.microsoft.com/). Register that login return and `https://localhost:7445/action/return`. Match the v2.0 tenant issuer and application GUID to the workforce trust. Configure the ID token to include auth_time. Require the methods and authentication context set by your workforce policy. If Entra cannot provide them, stop at the failed verification. Never relax the policy to complete a test.
3. In the [customer API reference](https://docs.xkova.com/), compare authorization for every operation you enable with the Console key preview. Use a sandbox credential for the registered application and a separate tenant queue reader limited to treasury.read. Do not substitute an owner key. Resolve pending approvals in the Console. Resource assignments and the signed-in human determine staff authority.
4. Use a dedicated SQL Server database with encrypted transport. The startup identity needs permission for the initial migration in dbo and application locks. Use a distinct, stable random vault key per installation. Protect the database backup and key separately. Losing either can strand uncertain work. Never clear the database to retry a transfer.

## Server Configuration

| Variable | Source and purpose | Sensitivity |
| --- | --- | --- |
| `TREASURY_MODE` | Set to `sandbox` only after configuration | Mode |
| `TREASURY_DATABASE` | SQL Server connection string for this installation | Secret |
| `TREASURY_VAULT_KEY` | Base64 of 32 cryptographically random bytes | Secret |
| `ENTRA_TENANT_ID`, `ENTRA_CLIENT_ID` | Directory and application GUIDs | Registration IDs |
| `ENTRA_CLIENT_SECRET` | Web application credential | Secret |
| `XKOVA_APPLICATION`, `XKOVA_WORKSPACE` | Workforce application and sandbox workspace IDs | Internal IDs |
| `XKOVA_WORKFORCE_KEY` | Registered workforce selector | Server only |
| `XKOVA_API_KEY`, `XKOVA_QUEUE_API_KEY` | Dedicated sandbox application and queue keys | Secrets |
| `XKOVA_CHAIN_REF` | Numeric EVM test chain reference from the supported network catalog | Network |
| `XKOVA_TREASURY_WALLET` | Assigned active Safe wallet ID | Internal ID |
| `XKOVA_ASSET_ID` | Stable asset ID on that wallet's test chain | Catalog ID |

Give the operator proposal and execution authority for the assigned wallet. Assign signing to two distinct active owners. Each signer needs a registered staff wallet. Use a viewer for read checks. Review an amount in decimal notation and a test recipient, submit the draft once, then use the returned transfer ID to review each signature. After quorum, execute explicitly. Refresh until the authoritative state is confirmed and compare its transaction hash with the test explorer.

See [signed webhook setup and retention](webhooks.md) for optional read-only event processing.
