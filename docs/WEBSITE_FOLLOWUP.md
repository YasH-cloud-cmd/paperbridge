# PaperPrint website follow-up

These items are deferred while website work is paused. Observations refer to supplied source evidence for `8023de910784f86f7009b525f07f9241c4ea0c7b`. The deployed revision was not verified.

1. The inspected dashboard still calls QZ through `PrinterContext` and its printer test action. Wire the existing PaperBridge connection, printer discovery, grant issuance and print dispatch into the authorized shop dashboard. Preserve user-triggered connection and browser consent.
2. Use current `printers.list` and `printers.capabilities` evidence alongside the website's routing choices. Capabilities describe driver options and can age. Preserve shop-selected routing, operator enablement, existing pickup policy and order status handling.
3. Persist a durable document-level claim before dispatch. Use the selected printer and immutable attempt ID when signing. Distinguish order state from Bridge attempts and original Windows job IDs. An order can contain several document attempts.
4. For queued reassignment, cancel using `jobs.cancel` and inspect the signed state via `jobs.get`. Issue a new printer-bound attempt only after the prior attempt reaches a safe pre-submission terminal state. Pause and reconcile any attempt with possible output.
5. Keep signing and file access on the server. The observed future signer reads storage to hash the document. Measure that separately from desktop download. Preserve existing file tickets and never treat possession of a ticket as print approval. If wiring `jobs.prepare`, issue a separate valid grant under the existing contract.
6. Verify signed receipts and monotonic revisions. `SentToWindows` is Windows acceptance. Physical completion needs real evidence. Lost replies, reconnects and held aliases require reconciliation before a replacement attempt.

See [wire protocol](../PROTOCOL.md) for exact commands and the [unchanged adapter](../lovable-overlay) for the staged browser contract.
