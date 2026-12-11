# PaperBridge

<img src="assets/paperbridge.png" alt="PaperBridge icon" width="56" height="56">

PaperBridge is the Windows companion app for PaperPrint. It prints local documents and accepts authorized jobs from the shop dashboard. PaperPrint owns orders, payment and private file storage. PaperBridge prepares files on the printer PC, validates print settings, submits to the Windows spooler and records the result.

## Add PaperBridge to the PaperPrint website

Use the [Lovable implementation guide](installer/SHOPKEEPER-README.md), [staged website files](lovable-overlay) and [wire protocol](PROTOCOL.md). Deploy the signer route, mount the connection controls in the authenticated shop dashboard and add a durable server-side claim per printable order document.

1. **Connect.** The shopkeeper clicks **Connect Bridge**. The browser opens `ws://127.0.0.1:17171/bridge/v1` with subprotocol `paperprint.bridge.v1`. Bridge accepts the exact top-level HTTPS origins `paperprint.app` and `paperprint.ink`. Chrome may request local access on first use.
2. **Authenticate.** Bridge sends a challenge and its installation public key. PaperPrint verifies shop ownership and returns a short-lived ES256 grant bound to the shop, installation, socket origin and challenge. First pairing also requires the one-time code shown in Bridge. The browser verifies Bridge's signed proof and pins the installation identity.
3. **Transfer.** The authenticated browser sends a signed print grant over loopback. The grant carries settings and a short-lived file ticket. The Windows app downloads the raw bytes directly from the PaperPrint HTTPS ticket route, then verifies byte count and SHA-256 before rendering.
4. **Print and reconcile.** Bridge checks the physical printer and effective driver settings, persists an immutable attempt ID and submits the selected sheets. The dashboard verifies each signed receipt. On reconnect or timeout it looks up the same attempt via `jobs.get`. Windows acceptance and physical confirmation are separate states.

The Lovable integration is staged. The live deployment needs the signer endpoint, dashboard wiring, order claims and real printer acceptance before rollout.

## Try local printing before pairing

Open `PaperBridge.exe` from the extracted local test folder. **Print documents** opens first. Local printing works without website setup, sign-in, or a shop-enabled printer.

1. Choose **Add files** or drop documents on the **Files** card. Select one file to customize. You can add up to 24 files, at up to 100 MiB per file. The Print button submits the selected file.
2. Choose paper, colour, sides, copies and pages. Open mixed page settings for per-page overrides, or advanced options for orientation, scaling, tray and resolution.
3. Choose **Check file and printers**. Bridge renders a first-selected-page preview and reports the selected pages, sheets and blank duplex backs. This check works without a physical printer.
4. Use the suggested printer or select another checked printer. The suggestion uses the current job settings and prefers a compatible queue with fewer jobs reported by Windows. Bridge validates the Windows driver configuration. Load the selected stock at the device before printing.
5. Choose **Print selected file**, then check **Activity**. If no physical printers appear, use **Add a printer in Windows** and refresh the Printers screen. Bridge hides recognized virtual queues from both lists. The Windows queues themselves remain installed.

## Set up for shop operation

Download the Windows x64 installer from the [latest GitHub release](https://github.com/YasH-cloud-cmd/paperbridge/releases/latest).

Run `PaperBridge-Setup.exe` once under the designated Windows counter account. Setup installs the self-contained app to `%LOCALAPPDATA%\Programs\PaperPrint Bridge` and creates the **PaperBridge** Desktop shortcut. Select the sign-in checkbox to register the installed path for silent background startup. Closing the window leaves Bridge in the notification area. Exit Bridge from the notification area before installing an upgrade. Installation preserves the data directory, pairing, printer settings and SQLite records.

Use **Settings** to generate a one-time pairing code. Bridge obtains a public P-256 signing key from `https://paperprint.app/api/public/bridge-signer` when needed. The PaperPrint server keeps the private key. Enter the code in the published dashboard and click **Connect Bridge**. The website pairing flow and public-key route ship in the staged overlay.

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

The local renderer supports PDF, JPEG, PNG, and TXT. It also accepts BMP, GIF, TIFF, WebP, HEIC, and HEIF supported by the installed Windows imaging codecs. TIFF renders all frames as pages. GIF uses the first frame. PDF input must be unlocked. Text is paginated from UTF-8 or a Unicode byte order mark.

DOCX and the non-macro XLSX, PPTX, ODT, ODS, ODP, and RTF formats become available when LibreOffice is installed under Program Files. The worker converts them locally to PDF. The bridge rejects Office packages with executable, embedded, or externally linked content where its package validation detects them. Export such files to PDF for manual inspection. Word-format pagination still depends on LibreOffice fonts and conversion fidelity. The web job must carry the authoritative expected page count.

Select A4, A3, A5, A6, Letter, Legal, Tabloid, 4 × 6 photo, or custom dimensions. Actual support comes from the selected driver and its effective device context. Colour, grayscale, single-sided, long-edge, and short-edge duplex are verified against the driver. Bridge preserves copy boundaries, physical duplex pairs, page ranges, and colour/duplex runs. TXT follows PaperPrint's UTF-8 billing layout of 90 UTF-16 code units and 55 lines per page. Fit, actual size, and explicit fill/crop are available. A requested driver substitution stops the job before submission. QZ-compatible arbitrary raw commands and general device I/O are outside this document-printing protocol.

The scheduler permits two active print destinations. Windows queue aliases with the same port share a lane. The overview reports live ledger totals, and the print queue can refresh evidence for its original Windows jobs.

### Calibration and device information

1. Select a printer in **Printers** and choose **Verify print output**. Set the intended stock and tray, then print a reference sheet. Duplex prints label the front and back.
2. Check paper size, alignment and borders. Select **Looks correct** when reviewing the reference sheet. Enable the verified printer for the shop in **Printers**.
3. Ordinary shop jobs use effective driver geometry. Existing saved corrections apply when their settings match. If placement needs adjustment, open **Precision adjustment** to record ruler measurements and offsets. A driver revision or port change requires new verification before shop printing.

Printer discovery shows Windows reports with source and age. **Printers** can query a specific private LAN IPP/IPPS printer address for ready media, state reasons, and reported supply levels. Unknown supply fields and unreadable levels stay unavailable. USB vendor telemetry and SNMP are not part of this build. The app has no independently qualified device completion provider. For both local and shop jobs, **Confirmed** requires operator verification.

### Browser connection

Bridge automatically listens at `ws://127.0.0.1:17171/bridge/v1`. It accepts `https://paperprint.app` and `https://paperprint.ink` with subprotocol `paperprint.bridge.v1`. **Settings** shows an authenticated connection, pairing status, or the fixed-port conflict and retry interval. Bridge becomes ready to authenticate when the operator first gets a pairing code and the published HTTPS signer route is available.

Bridge caches the public signing key in its per-user data directory. Environment variables remain a portable development fallback. A locally generated two-minute code and a valid server grant bind the installation to the active shop. The [Lovable overlay](lovable-overlay) uses the existing Supabase authentication middleware. The engine verifies the SHA-256 and length of authorized files from the pinned HTTPS ticket route before rendering. Printer telemetry goes directly to the configured local printer. Preparation uses a temporary workspace protected by the Windows user's ACL. A separate preparation grant can retain up to 32 MiB of encrypted rendered pages in memory for up to five minutes. Only a matching print grant can create a print job.

[The Bridge protocol](PROTOCOL.md) documents grants and signed receipts. The staged adapter adds dashboard connection monitoring, session renewal and a receipt reconciliation callback. Before cutover, wire the adapter into the authenticated dashboard and implement the backend approval claim, trusted digest capture and separate preparation grant issuance. At pinned revision `630f970099d1c842b0ec3192f1a0e3dd26656354`, the order status trigger overwrites new timeline metadata on status changes. A transactional claim must save its merged metadata in the same transaction and exclude internal metadata from the customer timeline.

### Verification and release scope

See [release verification](REMEDIATION.md) for software checks and outstanding acceptance tests. Physical print compatibility, production Chrome permissions, and device-confirmed completion require a reference installation. This bundle is unsigned.

Build the installer on Windows with the .NET 10 SDK and run the staged website tests with Node.js 22.18 or later:

```powershell
.\installer\Build-Setup.ps1
node --test .\tests\bridge-overlay.test.mjs
```

The build prints the installer path and SHA-256 after testing the extracted payload. To rerun the packaged Windows self-test:

```powershell
$report = Join-Path $env:TEMP 'paperbridge-self-test.txt'
$setup = Resolve-Path .\PaperBridge-Setup.exe
$test = Start-Process $setup -ArgumentList '--verify', ('"' + $report + '"') -PassThru -Wait
Get-Content -LiteralPath $report
$test.ExitCode
```
