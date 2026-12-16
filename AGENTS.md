# Team Treasury Contributor Guide

Read the [README](README.md), [plan](docs/implementation-plan.md) and [tracking](docs/tracking.md). Run the README checks and test database recovery before release. Keep the app independently installable and secrets out of examples, assets, logs, browser state and Git.

Isolate preview rules in src/Domain, server-only SDK calls and durable stores in src/Infrastructure and Blazor UI in src/Components. Only the authenticated XKOVA session determines identity and authority. Keep member and workforce flows separate. Check Safe, network, digest, operation and nonce before every hosted signing ceremony. No local signing, impersonation or replay of uncertain writes. Never equate a redirect, approval or execution acknowledgment with confirmation.

Run `npm ci --ignore-scripts` and `npm run build` before the .NET build. Keep the TourKit guide preview-only. Only a chapter identifier goes from the Blazor view into the guide. Use in-memory storage and explicit user action at every handoff. Never include form values, recorder, analytics or automatic submissions. Run `npm test` for both isolated preview suites. Review the generated licenses when dependencies change.
