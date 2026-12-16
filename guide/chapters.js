// Each chapter names a focus target and explains the current task. No callbacks.
export const chapters = {
  ownerA: [
    '#actor',
    'Separate Proposal and Approval',
    'The first approval belongs to a Safe owner. The operator cannot supply that signature.',
    'Choose Owner A under Preview Role. Check the saved operation before signing.',
  ],
  ownerB: [
    '#actor',
    'Collect the Second Approval',
    'The current approval counts once. Another owner must review the same operation.',
    'Choose Owner B under Preview Role.',
  ],
  sign: [
    '[data-tour-id="sign"]',
    'Review as a Safe Owner',
    'Each owner independently checks the saved operation and Safe nonce. A duplicate signature cannot satisfy quorum.',
    'Check the review and choose Simulate Owner Signature if the terms match.',
  ],
  clear: [
    '[data-tour-id="clear"]',
    'Resolve a Blocked Nonce',
    'An earlier proposal is using this Safe nonce. Inspect the Safe Queue to identify what is waiting.',
    'Cancel the earlier simulated operation before continuing.',
  ],
  login: [
    '[data-tour-id="login"]',
    'Follow a Treasury Transfer',
    'An operator proposes a transfer. Two owners approve it before execution.',
    'Choose Start Preview to begin as the operator.',
  ],
  draft: [
    '[data-tour-id="draft"]',
    'Propose a Supplier Transfer',
    'The operator chooses the amount. The proposal freezes the recipient and assigns the Safe nonce.',
    'Verify the supplier, network and amount, then choose Propose Transfer.',
  ],
  operator: [
    '#actor',
    'Return to Operations',
    'The operator can manage the queue and execute an approved transfer.',
    'Choose Operator under Preview Role.',
  ],
  execute: [
    '[data-tour-id="execute"]',
    'Execute With Quorum',
    'Both owners have signed the same proposal. Execution sends it for settlement.',
    'Verify both approvals and choose Execute Transfer.',
  ],
  read: [
    '[data-tour-id="read"]',
    'Check Settlement',
    'A submitted transfer can still be pending. Wait for confirmation before relying on the balance.',
    'Choose Check Settlement to read the supplier payment result.',
  ],
  receipt: [
    '[data-tour-id="receipt"]',
    'Read the Confirmed Receipt',
    'The transfer now has a confirmed supplier payment and Safe nonce.',
    'Open the receipt to verify the recorded result.',
  ],
  finish: [
    '[data-tour-id="close"]',
    'Verify the Outcome',
    'Inspect the confirmed details in this synthetic receipt. No real funds moved.',
    'Finish the tour, then close the receipt when you are ready.',
  ],
};
