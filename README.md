# PaperBridge

<img src="assets/paperbridge.png" alt="PaperBridge icon" width="56" height="56">

PaperBridge is the Windows companion app for PaperPrint. It accepts authorized jobs from the shop dashboard. PaperPrint owns orders, payment and private file storage. PaperBridge prepares files on the printer PC, validates print settings, submits to the Windows spooler and records the result.

## Add PaperBridge to the PaperPrint website

Use the [Lovable implementation guide](installer/SHOPKEEPER-README.md), [staged website files](lovable-overlay) and [wire protocol](PROTOCOL.md). Deploy the signer route, mount the connection controls in the authenticated shop dashboard and add a durable server-side claim per printable order document.

1. **Connect.** The shopkeeper clicks **Connect Bridge**. The browser opens `ws://127.0.0.1:17171/bridge/v1` with subprotocol `paperprint.bridge.v1`. Bridge accepts the two PaperPrint domains and their exact `www` aliases over HTTPS. Chrome may request local access on first use.
2. **Authenticate.** Bridge sends a challenge and its installation public key. PaperPrint verifies shop ownership and returns a short-lived ES256 grant bound to the shop, installation, socket origin and challenge. First pairing also requires the one-time code shown in Bridge. The browser verifies Bridge's signed proof and pins the installation identity.
3. **Transfer.** The authenticated browser sends a signed print grant over loopback. The grant carries settings and a short-lived file ticket. The Windows app downloads the raw bytes directly from the PaperPrint HTTPS ticket route, then verifies byte count and SHA-256 before rendering.
4. **Print and reconcile.** Bridge checks the physical printer and effective driver settings, persists an immutable attempt ID and submits the selected sheets. The dashboard verifies each signed receipt. On reconnect or timeout it looks up the same attempt via `jobs.get`. Windows acceptance and physical confirmation are separate states.

The Lovable integration is staged. The live deployment needs the signer endpoint, dashboard wiring, order claims and real printer acceptance before rollout.

## Set up for shop operation

Download `PaperBridge-Setup.exe` for Windows x64 from [GitHub Releases](https://github.com/YasH-cloud-cmd/paperbridge/releases).

Run `PaperBridge-Setup.exe` once under the designated Windows counter account. Setup installs the self-contained app to `%LOCALAPPDATA%\Programs\PaperPrint Bridge` and creates the **PaperBridge** Desktop shortcut. Select the sign-in checkbox to register the installed path for silent background startup. Closing the window leaves Bridge in the notification area. Exit Bridge from the notification area before installing an upgrade. Installation preserves the data directory, pairing, printer settings and SQLite records.

Use **Get pairing code** in the status window. Enable the intended physical queues once under **Diagnostics → Printer access**. Choose the actual printer for each order on the website. Bridge obtains a public P-256 signing key from `https://paperprint.app/api/public/bridge-signer` when needed. The PaperPrint server keeps the private key. Enter the code in the published dashboard and click **Connect Bridge**. The website pairing flow and public-key route ship in the staged overlay.

**SentToWindows** records spooler acceptance. For interrupted jobs, use **Recovery centre** to inspect original Windows job IDs and record the physical outcome. An interruption after submission intent holds the physical destination across its aliases and Bridge restarts.

## Project layout

| Folder | Contents |
|---|---|
| `src/Desktop` | WPF window, navigation, print forms, and recovery controls |
| `src/Printing` | Document preparation, print settings, and sheet planning |
| `src/Windows` | Printer discovery, native output, calibration, workers, and IPP status |
| `src/Storage` | SQLite job ledger and station settings |
| `src/Bridge` | Loopback server, shop pairing, and WebSocket commands |
| `assets` | Window, tray, installer, and repository icon |
| `installer` | Installer launcher, build script, and Lovable implementation guide |
| `tests` | Built-in Windows verification checks |
| `lovable-overlay` | Staged Lovable pairing files |

### Formats and printer options

The local renderer supports PDF, JPEG, PNG, and TXT. It also accepts BMP, GIF, TIFF, WebP, HEIC, and HEIF supported by the installed Windows imaging codecs. TIFF renders all frames as pages. GIF uses the first frame. PDF input must be unlocked. Local TXT accepts UTF-8 and UTF-16 with a little-endian or big-endian byte-order mark. PaperPrint orders require UTF-8 TXT, with or without its byte-order mark.

Office documents require PDF export before printing. Ask the sender for a PDF. Automatic Office conversion is disabled until a patched converter and its child processes are verified to run with network access denied and filesystem access limited to the converter and its job workspace. [LibreOffice security advisories](https://www.libreoffice.org/security/) · [Windows AppContainer isolation](https://learn.microsoft.com/en-us/windows/win32/secauthz/appcontainer-isolation)

Select A4, A3, A5, A6, Letter, Legal, Tabloid, 4 × 6 photo, or custom dimensions. Actual support comes from the selected driver and its effective device context. Colour, grayscale, single-sided, long-edge, and short-edge duplex are verified against the driver. Bridge preserves copy boundaries, physical duplex pairs, page ranges, and colour/duplex runs. TXT follows PaperPrint's UTF-8 billing layout of 90 UTF-16 code units and 55 lines per page. Fit, actual size, and explicit fill/crop are available. A requested driver substitution stops the job before submission. QZ-compatible arbitrary raw commands and general device I/O are outside this document-printing protocol.

The scheduler permits two active print destinations. Windows queue aliases with the same port share a lane. The overview reports live ledger totals, and the print queue can refresh evidence for its original Windows jobs.

### Automatic paper and tray selection

For dashboard orders, PaperPrint selects the Windows queue and authorizes the paper size, colour, duplex settings, pages and copies. The shopkeeper loads that stock in the selected printer. PaperBridge submits only to the authorized queue. In **Printer access → Paper and tray routing**, **Use mapped trays for PaperPrint orders** opts that queue into using an exact-size tray mapping when the order leaves the tray unspecified. Orders without a matching mapping use Windows source selection. A required setting changed or rejected by the driver blocks submission. PDF page sizes never change the stock requested by a dashboard order.

For optional local mixed-size printing:

1. Open **Diagnostics → Printer access**, select the physical queue and expand **Paper and tray routing**.
2. Map each paper size to the Windows source that holds it. For a custom form, enter the short and long edges in millimetres.
3. Enable **Mixed PDF sizes** and use **Print documents → Check file and printers** to review paper, trays, sheets and blank duplex backs before printing.

Mixed-size local printing uses the PDF MediaBox for stock and keeps page order, collated copies and duplex boundaries. Each size needs its own loaded source. Standalone custom jobs can be configured in **Print documents**. The existing PaperPrint dashboard orders use one stock size per document.

### Calibration and device information

Ordinary shop jobs validate the effective Windows driver mode. Saved corrections apply only when the queue, driver, port, revision and mode match. Printer access diagnostics retain optional reference-sheet checks and precision correction.

Printer discovery shows Windows reports with source and age. **Job evidence** shows timestamped Windows queue faults and status from matching original jobs. The signed `jobs.get` receipt also carries these observations for the dashboard to use. A reported printed or removed Windows job does not verify physical output. For both local and shop jobs, **Confirmed** requires operator verification. **Printers** can separately query a configured private LAN IPP/IPPS device for ready media, state reasons, and available supply readings.

### Browser connection

Bridge automatically listens at `ws://127.0.0.1:17171/bridge/v1`. It accepts `https://paperprint.app`, `https://paperprint.ink`, `https://www.paperprint.app`, and `https://www.paperprint.ink` with subprotocol `paperprint.bridge.v1`. Grants must bind the exact connected origin and use the canonical issuer `https://paperprint.app`. The live aliases redirect to `paperprint.app`, so existing deployments use its canonical flow. A deployment that begins serving a dashboard directly on a `www` origin also needs a website client and signer that authorize that origin. **Settings** shows the connection or pairing status. The canonical public signer fetch waits up to 15 seconds during first-time setup.

Bridge caches the public signing key in its per-user data directory. Environment variables remain a portable development fallback. A locally generated two-minute code and a valid server grant bind the installation to the active shop. The [Lovable overlay](lovable-overlay) uses the existing Supabase authentication middleware. The engine verifies the SHA-256 and length of authorized files before rendering and validates all print segments before Windows submission. Temporary workspaces are restricted to the Windows user. Bridge deletes its raw working copy after rendering and deletes rendered pages after their final spool submission. The prepared cache holds at most four encrypted entries of 32 MiB each, with a 64 MiB total, within the original lease. These controls reduce local retention. Storage-media sanitization and the Windows spooler's retention are separate concerns.

[The Bridge protocol](PROTOCOL.md) documents grants and signed receipts. The staged adapter adds dashboard connection monitoring, session renewal and a receipt reconciliation callback. Before cutover, wire the adapter into the authenticated dashboard and implement the backend approval claim, trusted digest capture and separate preparation grant issuance. At pinned revision `630f970099d1c842b0ec3192f1a0e3dd26656354`, the order status trigger overwrites new timeline metadata on status changes. A transactional claim must save its merged metadata in the same transaction and exclude internal metadata from the customer timeline.

### Verification and release scope

See [candidate verification](docs/VERIFICATION_REPORT.md), [V1 compatibility](docs/COMPATIBILITY_REPORT.md) and [performance evidence](docs/PERFORMANCE_REPORT.md) for software checks and outstanding acceptance tests. Physical print compatibility, production Chrome permissions, and device-confirmed completion require a reference installation. Builds without a publisher's certificate are unsigned.

The Windows x64 installer includes the .NET 10 LTS runtime. Shop PCs do not need a separate SDK or runtime install. Build on Windows with the .NET 10 SDK and run the staged website tests with Node.js 22.18 or later. [.NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core)

```powershell
.\installer\Build-Setup.ps1
node --test .\tests\bridge-overlay.test.mjs
```

For a signed build, supply `-SigningCertificateThumbprint` for a trusted code-signing certificate in the current user's Windows certificate store and `-TimestampUrl` for its HTTPS RFC 3161 service. Install Windows SDK SignTool and add it to PATH, or provide its path with `-SignTool`. The build signs the application executable and DLL before packaging, signs the installer, and requires a valid timestamp and signature for each. SmartScreen evaluates publisher and download reputation independently. [SignTool documentation](https://learn.microsoft.com/en-us/windows/desktop/SecCrypto/signtool) · [SmartScreen reputation](https://learn.microsoft.com/windows/apps/package-and-deploy/smartscreen-reputation)

The build prints the installer path and SHA-256 after testing the extracted payload. To rerun the packaged Windows self-test:

```powershell
$report = Join-Path $env:TEMP 'paperbridge-self-test.txt'
$setup = Resolve-Path .\PaperBridge-Setup.exe
$test = Start-Process $setup -ArgumentList '--verify', ('"' + $report + '"') -PassThru -Wait
Get-Content -LiteralPath $report
$test.ExitCode
```
