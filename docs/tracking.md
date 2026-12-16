# Team Treasury Status

Maintainers own [TR-01 through TR-04](implementation-plan.md). Local validation is in progress.

The preview covers proposal review, distinct owner approvals, nonce blocking, execution and receipt display. Independent typed-data vectors check the network, amount, address and calldata.

Live acceptance is pending for staff assignments, scoped reads, a blocked transfer, hosted owner signatures, execution and authoritative receipt.

See [compatibility evidence](compatibility.md) for the tested revision and outstanding checks.

The preview guide is available from the header. The local Chromium suite passed three guide cases on a separate preview server, including both viewport sizes, keyboard navigation, current-work recovery, missing controls and focus inside the receipt. Navigation leaves application actions to the user. See [the tour tests](../tests/browser/guide.spec.mjs). This evidence covers synthetic preview only.

The [optional webhook handler](webhooks.md) verifies signed raw bytes and records encrypted deliveries. Synthetic checks cover malformed deliveries and delayed acknowledgement. Qualify resource reads with a real sandbox observer key before enabling this feature for a live test.
