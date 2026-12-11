# V1 compatibility

The Lovable overlay is unchanged. The listener remains on IPv4 loopback port 17171 with subprotocol `paperprint.bridge.v1`, exact PaperPrint origins, the existing challenge and ES256 grant flow, and request IDs on responses. The printer ID still hashes the original Windows queue name, driver and port. Printer status and capabilities are based on observed Windows data.

All seven commands retain their V1 fields. Preparation and capability requests can finish out of order relative to health and status because the adapter correlates by request ID. Submit and cancel admission remain ordered on the socket. An accepted document is independent of the socket, remains subject to its start lease, and enters native submission only on the signed printer. The SQLite commit still precedes the acceptance reply.

The self-test uses an actual loopback socket and ephemeral test keys. It checks the signed job receipt against the installation public key, the original attempt ID and state, and the response to unauthorized submit/cancel. A signed preparation request remains responsive to health while its work waits and creates no print attempt. The unchanged adapter suite remains a separate browser-side fixture check. A deployed Lovable browser and physical printer remain external acceptance gates.

Existing registry consent, paths, DPAPI identity, settings schema, calibration records, ledger and restart reconciliation are retained. Printer permission remains explicitly granted on the Windows PC. Ordinary output uses the effective Windows driver mode without mandatory per-mode reference sheets. Reported qualified modes still come from actual saved matching adjustments.

Reassignment requires safe terminal cancellation of the previous attempt, followed by a new signed attempt for the newly selected printer. A preparation-only request retains its V1 behavior and has no durable attempt for `jobs.cancel` to cancel.
