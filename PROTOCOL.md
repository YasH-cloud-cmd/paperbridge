# PaperPrint shop integration

The website owns payments, order approval, file tickets, printer selection, and the decision to notify customers. A paired install validates and submits the authorized settings to the exact Windows queue. The app binds to `127.0.0.1:17171` under `/bridge/v1`. Existing browser Local Network Access permission and an exact CSP connection rule may be required.

Send one UTF-8 JSON envelope per WebSocket text message, with fields `v: 1`, `type`, `requestId` (UUID string), and `body` (object). Responses echo the request ID. The bridge's opening `hello` includes its fresh `challenge`, `installationId`, `installationPublicKey` (base64url SPKI), and `keyFingerprint` (base64url SHA-256 of SPKI) when signing is configured.

## Pair and authenticate

Send `authenticate` with `body.grant`, a compact ES256 JWS with the configured `kid`. Every grant includes `iss`, `aud`, `iat`, `exp`, `jti`, `kind`, `installationId`, `shopId`, `origin`, `keyFingerprint`, and `browserChallenge`. Use `https://paperprint.app` as issuer and the actual dashboard origin for `origin`. Bridge permits the exact dashboard origins `https://paperprint.app`, `https://paperprint.ink`, `https://www.paperprint.app`, and `https://www.paperprint.ink`. Authentication and subsequent grants must match the origin of the connected socket. File tickets are restricted to the two apex origins and must resolve directly without redirects. The audience is `paperprint.bridge.v1`. Use Unix seconds and a lifetime of at most two minutes. `jti` and IDs are UUID strings. The browser challenge is 32 random bytes encoded in base64url.

An authentication grant also includes the bridge's `challenge` from `hello`. For initial setup use `kind=pair` and add `pairingHash` and `shopLabel`. The pairing hash is base64url SHA-256 of the displayed code's UTF-8 bytes. The Windows operator authorizes pairing by explicitly generating the one-time code. Bridge consumes the code after matching a valid signed grant and keeps an existing installation linked to its original shop. A fresh code can link a new browser profile for that same shop. Subsequent authentication uses `kind=session`. Verify the bridge's `authenticated` proof against the locally pinned installation public key. The [browser adapter](lovable-overlay/src/lib/bridge-client.ts) shows the canonical proof encoding.

## Commands after pairing

| Command | Body | Result |
|---|---|---|
| `bridge.health` | `{}` | Whether paused and available document extensions |
| `printers.list` | `{}` | Physical queue IDs, enablement, maintenance, job counts and Windows status evidence |
| `printers.capabilities` | `{printerId}` | Driver options and forms, locally calibrated modes, last separately sourced IPP report when available |
| `jobs.submit` | `{grant}` | Durable local acceptance or current status for the same immutable attempt |
| `jobs.prepare` | `{grant}` | Local preflight and cache state for a separately authorized attempt |
| `jobs.get` | `{attemptId}` | Shop-scoped signed status and Windows segment evidence |
| `jobs.cancel` | `{grant}` | Request to stop active preparation or further submission. Already spooled output may continue |

The job signer must use server-authoritative order, file, payment, and shop information. Create `kind=print` with all common grant fields except the one-time authentication `challenge`. Add `attemptId`, `orderId`, `printerId`, `startBy`, `file`, and `options`. The print grant must reference the current authenticated browser challenge. A receipt never confirms physical output merely because Windows accepted a job.

```json
{
  "file": {
    "originUrl": "https://paperprint.app/api/public/print-file/<64-lowercase-hex-ticket>.pdf",
    "extension": ".pdf",
    "pageCount": 8,
    "length": 24097,
    "sha256": "<64-lowercase-hex-digest>"
  },
  "options": {
    "mode": {
      "widthUm": 210000,
      "heightUm": 297000,
      "orientation": "portrait",
      "ink": "mono",
      "binding": "longEdge",
      "scale": "fit"
    },
    "copies": 2,
    "range": "1-5, 8",
    "colourRanges": "",
    "duplexRanges": ""
  }
}
```

Use `portrait` or `landscape`, `mono` or `colour`, `simplex`, `longEdge` or `shortEdge`, and `fit`, `actual` or `fill`. Empty page range means all pages. Empty override strings use the base mode. An explicit duplex override uses long-edge when the base mode is simplex. `startBy` is an absolute Unix time no more than 30 minutes ahead. One signed attempt carries one document. A multi-file order coordinator should track each file attempt and settle the order only when all intended output is verified.

The signed paper dimensions apply to all selected pages in the document. If the signed request omits the tray, a queue can opt into using its exact-size mapped source. With no applicable mapping the selected Windows queue handles source selection. PDF-driven mixed media applies only to local desktop files.

Use the `documentExtensions` from `bridge.health` for renderer availability. Office files return `OFFICE_PDF_REQUIRED` before download and print admission. Request a PDF and use the normal approval workflow with its actual page count and digest. Dashboard TXT must be valid UTF-8 with an optional UTF-8 byte-order mark. Unsupported text encodings return `INVALID_TEXT_ENCODING` during preparation or in the signed failure receipt before Windows submission.

For cancellation use `kind=cancelPrint` with common fields and `attemptId` only. A cancellation can stop additional work, but it cannot prove that any already-spooled sheets were recalled.

For pre-approval preparation use `kind=prepare` with the same fields as a print grant, replacing `startBy` with `prepareUntil` (absolute Unix seconds, at most five minutes ahead). Use the same attempt ID and immutable intent for the eventual print grant. Preparation verifies the authorized file and settings and can return `Prepared`, `Busy`, `Unavailable` or `PageCountMismatch`. It cannot write a print attempt or call StartDoc. The bounded in-memory cache holds encrypted rendered pages and is lost on restart. A missing, expired or oversized cache entry follows normal signed print preparation. Native settings are validated again on release.

The status body includes `signedReceipt` as base64url JSON bytes, a dot, and a base64url IEEE P1363 ES256 signature. Verify the exact bytes with the pairing public key, and check the shop, installation, attempt, and revision against the persisted claim. The signed JSON has the authoritative status fields. `SentToWindows` is spooler acceptance. `NeedsReview` is an uncertain outcome. `Confirmed` means an operator verified the output. Poll `jobs.get` after reconnecting or when the previous submit response was lost. A valid retry uses the exact same attempt, document digest and settings. Never create a new attempt solely because the previous response was lost.

The optional `windowsSpooler` field in the signed status contains a timestamped observation for a recently monitored attempt. It can include queue issues such as paper jam, paper out, offline or door open, plus Windows status and reported pages printed for up to 32 original segments. Bridge matches each segment by its marker and, where recorded, its Windows job identifier. `NotObserved`, `Printed` and `Deleted` are Windows observations, with physical output unconfirmed. Use the observation timestamp and stale flag for display. Keep the existing ledger state and pickup confirmation rules.

For staged dashboard integration, use `toBridgeOptions(item.settings, item.pages, item.selectedPages)` in the server-side grant construction. Call `connectPaperPrintFromClick` from the Connect Bridge button and dispose it on disconnect, logout or when leaving the dashboard. Its reconciliation callback should use read-only `jobs.get` calls for persisted attempt IDs and pass `signedReceipt` to `verifyBridgeJobReceipt` with the previously pinned installation key and minimum known revision. The manager correlates responses, checks connection health, and renews the session before expiry when idle. Submissions are sent once. A rendered document with different pagination stays before the Windows boundary and reports `PAGE_COUNT_MISMATCH` in the signed status. The V1 limit is 500 rendered pages per document. Align website eligibility and error messages with this limit before deployment.

The site's informational sheet count pools duplex pages. Mixed-colour or mixed-duplex jobs may use more sheets because runs split at a page gap or a mode change, inserting a blank back where necessary. The bridge preserves these boundaries without changing the charge.
