# PaperPrint Bridge local test build verification

The audit used the Operator Update Windows distribution, the existing Bridge source and staged adapter, and the PaperPrint contract at Lovable revision `630f970099d1c842b0ec3192f1a0e3dd26656354`. Website code changes are staged in `lovable-overlay/`.

## Changes and software evidence

| Area | Implemented | Verification and limits |
|---|---|---|
| Setup and lifecycle | Per-user setup, trusted public signer JSON, optional Windows Run registration at a stable path, silent tray mode, single-instance guard, automatic loopback startup, wake refresh, fixed-port conflict retry | Signer validation, backoff limits, loopback host and simulated bind conflict pass. Production install, upgrade, and reboot with Chrome pairing are pending on a separate counter account. The setup is unsigned. |
| Driver output | Named standard forms, job-scoped PrintTicket conflict checks, full DEVMODE round trip via DocumentProperties, effective ticket and GDI geometry checks | Fixture requires A3 even when A4 appears first, and rejects A4-only and anonymous A3 fixtures. Driver-specific forms, stock loaded in the printer, effective physical output, and driver substitutions on hardware remain **NOT VERIFIED**. Windows printing capabilities provide the named forms. Separate EnumForms comparison and vendor-specific tray/media checks remain open. |
| Calibration | One confirmed reference sheet per approved printer and driver revision, automatic geometry for ordinary jobs, saved measurements available in precision adjustment | Software regression detects stale revision and port verification. Physical placement, geometry fingerprinting across driver settings, and the guided correction verification cycle are pending. |
| Browser and receipts | Staged dashboard connection monitor, permission message, health and renewal, read-only reconciliation callback, signed receipt verification and ordered file sequencing | Five overlay tests and an authenticated Windows loopback test pass. A real Chrome integration harness, server-side approval claim, authoritative digest capture, preparation grant issuance, and a locally durable multi-document manifest are pending. |
| Preparation | A separate signed grant verifies, downloads, renders, plans and preflights. One encrypted in-memory slot holds up to 32 MiB for five minutes. Release requires the matching print grant and validates the driver again. | Encrypted cache intent and one-time consumption pass. A signed preparation grant is refused on the print command. Actual website-triggered preparation and approval-to-submission latency are pending. |
| Recovery | Durable attempt IDs and original Windows evidence, per-destination serialization and uncertain-job holds across aliases, bounded transient download retries before submission | Simulated restart preserves the Windows job ID and blocks both aliases while a separately mapped destination remains independent. Restart-before-submission remains a recorded failure requiring new authorization or reconciliation. Renewing expired file tickets, authorized selective reprints, jam/empty-tray monitoring and device-confirmed completion are pending. |
| Desktop | Overview, Printers, Activity and Settings with contextual print, calibration, recovery and support utilities | WPF navigation and 16 application renders pass at 850 × 600 device-independent pixels, using 100% and 150% render scales. Interactive keyboard and per-monitor scaling checks on a physical desktop are pending. |
| Local printing before pairing | Print documents opens first. Add or drop files, preview the first selected page, customize, check compatible physical queues and explicitly choose one before submission. | The extracted build verified local preview and sheet counts without a printer, that virtual and blocked queues are excluded from suggestions, and that candidates are ranked by queue depth. Selection and final printing on a physical printer remain **NOT VERIFIED**. |

## Performance

The extracted executable reported the following one-page local inspection times. They include file copying, digest calculation, renderer process launch and thumbnail generation.

| TXT | PNG | JPEG | PDF |
|---:|---:|---:|---:|
| 1,095 ms | 818 ms | 663 ms | 896 ms |

Approval-to-native-submission and physical paper-feed timing are **NOT VERIFIED**. See [extracted executable self-test](tests/evidence/local-print/self-test.txt).

## Counter acceptance still required

- **NOT VERIFIED** on the actual counter PC: install with a production signer, pair in authenticated Chrome, reboot and sign in, check silent startup and connection renewal, print from the website, then close and reopen Chrome and reconcile a live receipt.
- **NOT VERIFIED** on physical hardware: A3 output when the Windows default is A4, A3 rejection on an A4-only device, A4, A5, A6, Letter, Legal, Tabloid, photo and supported custom forms, color and grayscale, duplex, copies, ranges, paper jams, partial output, automatic placement and measured correction. The development PC exposed only virtual queues.
- **NOT VERIFIED** for the full website allowlist: DOCX still uses a separately installed LibreOffice dependency. WebP, HEIC and HEIF depend on installed Windows codecs and need qualification. PDF, JPEG, PNG and TXT preparation passed.
- Windows queue status and configured direct IPP reads remain available. Automatic telemetry discovery, SNMP, USB vendor telemetry and independently qualified device completion remain open. Spooler acceptance has its own status. QZ raw commands are outside the release scope.

## Release and cleanup

The verified Windows x64 local test ZIP has SHA-256 `0DBCEC5B0DA07112DB77810828FCAB0F1533DD18F51AE589D32D0AE8153B3AC5`. Its extracted application passed the self-test with an isolated loopback listener. The product endpoint remains `ws://127.0.0.1:17171/bridge/v1`. This bundle is for local testing before the shopkeeper distribution. Setup preserves the existing local SQLite and pairing folders.
