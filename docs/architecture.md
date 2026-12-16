# How the Starter Works

The Blazor view uses same-origin browser requests. The server holds provider tokens and SDK session material. Preview endpoints are isolated from sandbox credentials and start with a separate fictional session per browser context.

- [StaffIdentity](../src/Infrastructure/StaffIdentity.cs) checks application status and Entra discovery, binds PKCE and nonce to a one-use flow cookie, and checks the staff session. [Provider](../src/Infrastructure/Provider.cs) validates the signed ID token against the tenant registration and assurance policy.
- [StaffWork](../src/Infrastructure/StaffWork.cs) saves a versioned review per staff member. An application session cannot use another session’s grant. The action step requires a separate provider proof when requested by XKOVA. Hosted wallet setup or signing requires an explicit status check and continuation.
- [JourneyProduct](../src/Infrastructure/JourneyProduct.cs) reads current grants, chain and operation details through the SDK. [SafeReview](../src/Infrastructure/SafeReview.cs) checks typed fields and recomputes the digest before a signing request. Only a current server read establishes confirmation. The browser reads status on refresh. Optional [signed deliveries](webhooks.md) trigger independent observer reads.
- [RecordStore](../src/Infrastructure/RecordStore.cs) encrypts records using AES-GCM and authenticates their storage location. SQL Server serializes updates across instances. An uncertain dispatch is retained with the original key and blocks a new submission. Reconcile against the original request and queue. Automated receipt reconciliation remains open. Never create another operation to investigate a timeout.

Use a separate empty database named `treasury_tests` and the `TREASURY_TEST_SQLSERVER` connection variable for the optional SQL Server test. Run the README test command again. The suite checks concurrent access, restart state and key isolation. Never point tests at the app database.

## Returning From Entra

When the workforce API requests fresh proof, the server checks the `external_oidc` method, operation and review digest before redirecting. The browser sends the short-lived flow cookie on the return from Microsoft. The staff session cookie stays `SameSite=Strict`. A minimal page at `/action/return` submits an empty form to the same URL from the application origin. Only the POST from the configured origin can complete the proof. Keep both methods available and exclude callback query strings from access logs.

After signing back in, refresh before acting. The same staff member can close a completed receipt. A pending review requires fresh authorization. If signing was interrupted, reconcile the hosted result and Safe queue before taking another action.
