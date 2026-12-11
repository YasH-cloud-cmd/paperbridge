# PaperBridge for Windows

PaperPrint runs the shop dashboard, customer orders, payments and file access. PaperBridge runs on the Windows computer connected to the physical printer. It checks the driver and submits the document locally. PaperPrint orders and Bridge's Windows queue evidence are linked by an immutable attempt ID.

## Shopkeeper setup

1. Run **PaperBridge-Setup.exe** once under the Windows account you use at the shop. Setup installs one app with local printing and website connection, adds **PaperBridge** to your Desktop and includes its runtime.
2. Select **Start Bridge silently when I sign in to Windows** if you want background startup. You can change this later in **Settings**. The Desktop shortcut opens the installed app, including when it is already running in the notification area. Closing the window keeps it running. For an upgrade, use **Exit** from the notification area before running the newer installer. The upgrade preserves your printer settings, pairing and job records.
3. For a local job, use **Print documents**, add a file, select **Check file and printers**, choose the printer and select **Print selected file**. Check **Activity** for Windows acceptance.
4. For website jobs, verify the physical printer with a reference sheet and enable it for shop jobs. In Bridge, open **Settings** and select **Get pairing code**. Bridge checks the PaperPrint website for its public signing key automatically.
5. In your dashboard on **paperprint.app** or **paperprint.ink**, enter the code in the connection panel and click **Connect Bridge**. Status appears inside the dashboard. With the same paired browser profile and site, click **Connect Bridge** on later dashboard visits without entering a code again. Use a fresh code if you switch browser profiles or move to a domain that serves the dashboard independently. Chrome may show its own first-use permission prompt.

The installer is unsigned and Windows SmartScreen may show a publisher warning. For broad distribution, the publisher should sign and timestamp the EXE. Chrome controls the initial loopback permission. Managed shop PCs can use an IT-administered Chrome policy scoped to the exact PaperPrint origin. [Chrome loopback permission guide](https://developer.chrome.com/docs/modern-web-guidance/guides/security/local-network-access)

## Minimum Lovable changes

### Deployment and connection

- Keep customer uploads, payment and ordinary order views in the existing PaperPrint application. Add one Bridge panel to the authenticated shopkeeper route with **Connect Bridge**, an inline status, a printer picker and an order action. Gate the new route behavior per shop while rolling it out.
- Bridge accepts the exact top-level HTTPS origins `https://paperprint.app` and `https://paperprint.ink`. The latter currently redirects to `paperprint.app`. Bridge listens on the printer PC's loopback URL `ws://127.0.0.1:17171/bridge/v1` whenever the app is running, including sign-in startup with consent. Add that endpoint to the existing CSP `connect-src` if required. Use `https://paperprint.app` as issuer and the active dashboard origin as the signed `origin` for both session and print commands. File tickets can use either approved domain when it serves the ticket directly over HTTPS.
- Add the staged files in the appendix to the matching paths. Render a status and an optional first-use code field inside the shop dashboard. Call `await connectPaperPrintFromClick(shopId, codeOrUndefined, onStatus, reconcile)` from the **Connect Bridge** button only. The returned object has `binding`, `connection` and `dispose()`. Save a verified binding under the active shop, pass its connection to order actions, dispose the object on disconnect, logout or unmount, and dispose any late result if the dashboard has already unmounted. Keep failures inline and use no on-mount connection attempt, browser window or application modal. Chrome manages permission for the first local connection.
- Configure the server secrets `PAPERBRIDGE_SIGNER_PRIVATE_KEY_B64` (Base64 of a dedicated P-256 PEM private key) and `PAPERBRIDGE_SIGNER_KEY_ID`. Deploy the included `GET /api/public/bridge-signer` route on the canonical origin. It derives and returns only the public SPKI key and its ID from those same secrets. Bridge loads and caches this trust configuration on the printer PC when it prepares the first pairing code. Keep the key stable while devices are enrolled and plan a coordinated update if rotating it. The production endpoint returned 404 during verification, so publishing that route is a release dependency.

### Dispatch and reconciliation

1. Add a durable claim to the existing backend for each eligible order document. Under a transaction, verify shop ownership, payment/approval, the assigned installation and printer, and the requested order transition. Persist a UUID attempt ID, immutable printer/options, source revision, expected page count, byte size and SHA-256 of the stored bytes. Use a unique constraint for a single dispatch claim per order item and output revision. Return the existing attempt when two tabs make the same request.
2. Issue a short-lived, shop- and attempt-scoped file ticket from the existing `/api/public/print-file/:ticket` route. Derive digests and options from server records. The client supplies a claim reference and the current authenticated session binding, not the file URL or authoritative print parameters. Maintain the storage object's byte identity for the whole lease.
3. Add authenticated server functions to mint `print` grants and, if needed, `prepare` or `cancelPrint` grants using the same ES256 signing format as the staged session signer. Validate the installation against the stored pairing. In the dashboard use `requestSignedBridgeCommand(connection, "jobs.submit", session => getGrantForPersistedAttempt(attemptId, session))` with a callback that returns the grant string. The helper binds the grant to the socket it sends on. A session change before transmission requires a fresh grant on the current session.
4. Verify each `signedReceipt` with the pinned installation public key and expected shop, installation and attempt ID. Persist monotonic revisions. On reconnect or an ambiguous response, query `jobs.get` before any reissue. Use the exact same attempt ID and intent when reissuing. `SentToWindows` means Windows accepted the job. `Confirmed` is physical output verified by the operator. `NeedsReview` requires reconciliation before replacing the attempt. Cancellation can leave output already spooled.
5. One attempt carries one document. The staged sequence helper dispatches documents in order and distinguishes spooler acceptance from physical completion. Persist progress and resume reconciliation when the dashboard returns. Connect customer notifications to the existing pickup/readiness flow after the full order is accounted for.

Read the [frame, grant and file-ticket contract](../PROTOCOL.md) for exact field names, sample JSON, validity windows and receipt verification. Loopback carries control messages and signed claims. The actual document travels directly from PaperPrint's existing HTTPS file-ticket route to the Windows app. Return raw bytes with an accurate length and avoid redirects, including canonical-host redirects. Each origin's grant must match the actual dashboard socket.

### Busy shops

- Keep the existing order backlog on the server and dispatch from one active dashboard session per station. Bridge admits up to 24 in-process jobs, serializes aliases of the same destination and can run two independent destinations. Keep dispatch below the local ceiling and start with one in-flight attempt per physical device. Refresh capabilities when the printer list or settings change.
- Treat `BRIDGE_BUSY` as backpressure. Use bounded jittered backoff and the original attempt. Batch UI updates and poll only active or recently changed attempts. Pause retries when Bridge is offline, a browser connection requires consent, or a printer needs attention.
- Preparation is optional. It uses one bounded encrypted in-memory slot and a separate grant, and can return busy. The signed print path handles cache misses. Production throughput depends on driver and printer speed, page complexity, file size and shop-network latency.
- Run a representative shift test on real shop equipment before rollout. Include A3 and A4 stock, duplex, offline recovery, two shops, two dashboard tabs, duplicate clicks, expired grants, interrupted downloads and an application restart. Measure spooler acceptance and actual paper feed separately.

## Supported local workflow and troubleshooting

- Local upload accepts up to 24 files of up to 100 MiB each. Select and print one file at a time. PDF, JPEG, PNG and TXT were exercised in the packaged self-test. Office formats use LibreOffice, and WebP, HEIC and HEIF depend on the installed Windows codecs. The maximum document page count is 500. The driver must support the selected form, tray and options.
- **No printer shown** means Bridge could not find a physical Windows queue. Add or check the device in Windows **Printers & scanners**, then refresh. Virtual queues are hidden.
- **Printer cannot print these settings** means the selected driver could not validate them. Confirm loaded stock, form, duplex support and tray. Use the printer verification flow for a shop-enabled queue.
- **Dashboard disconnected** means the browser cannot authenticate or reach the local listener. Check the tray app, exact website origin, approved local-network access, desktop signer and backend key ID. Bridge listens on Windows loopback port 17171.
- **Needs review** means a prior Windows submission may have reached the printer. Compare Activity and Recovery with physical output and the Windows spooler before any replacement.
- **Support evidence** includes installation ID, attempt ID, printer name, app state and receipt status. Keep pairing codes, grants, private keys and file tickets out of support messages.

The integration source is staged. Live Lovable wiring, the production signer, the physical printer matrix and busy-shop load acceptance are pending. The app can be tried locally before those dependencies are available.

## Lovable source files

The [overlay directory](../lovable-overlay) mirrors the website's `src/lib` and `src/routes` layout. Copy the files into the corresponding website paths and regenerate TanStack's route tree. The overlay supplies the public signer route, authenticated session issuance, browser connection and receipt helpers. Use the existing website database and private storage for order claims, print authorization, and file tickets.
