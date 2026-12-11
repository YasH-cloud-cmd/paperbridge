# Verification report

Baseline source `e21712828f4b0eab5e1aeda761a9beb6869e0d8f`. Candidate work is on `codex/paperbridge-native-minimal`. Tests ran on the local Windows development PC with the existing self-contained .NET 10 build and Node.js.

| Check | Evidence |
|---|---|
| Baseline installer | Existing Build-Setup script published, extracted and self-tested the x64 payload with exit code 0 |
| Candidate installer | Same Build-Setup script, fresh x64 archive extraction, verified executable and runtime, installer payload self-test exit code 0 |
| Unchanged website overlay | `node --test tests/bridge-overlay.test.mjs` passed all seven cases |
| Native V1 boundary | Windows self-test exercises loopback authentication, signed receipt verification, command rejection and fixture admission |
| Responsive control and FIFO | Signed preparation fixture allowed health before completion and a signed cancel returned V1 `JOB_UNAVAILABLE` for preparation-only work. FIFO reservations barred a later matching alias from bypassing an earlier attempt. |
| UI | Status surface rendered at 100%, 150% and 200%, diagnostics navigation passed and the host constructed without a window. This was a render fixture. Interactive keyboard and Windows sign-in were not repeated. |
| Hardware availability | Windows listed Microsoft Print to PDF and OneNote, both virtual |

The supported paper map remains A4, A3, A5 and Legal, with native named-form and effective geometry checks. Synthetic cases cover media and duplex planning. A3 output from an A4-default printer, real trays/duplex/colour, physical copies, shop permissions in Chrome, real signed production file tickets, firmware, fault recovery on actual printers, and shop peak load remain unverified.

The normal startup registration still runs after user sign-in. Crash supervision, pre-login printing, automatic restart resumption and first-sheet detection are not implemented. Unsupported or ambiguous conditions retain existing safe failure or review behavior. The packaged installer is unsigned.

Build command on Windows was `installer/Build-Setup.ps1 -DotNet <installed .NET 10 SDK> -OutputDirectory <fresh temporary directory>`. Candidate installer SHA-256 is `94A1456B707A3F80B2D4A22E1C6E47BD4EB3AD547D20BF1348500C6F1EAD20FE`. See [candidate self-test output](../tests/evidence/native-agent-self-test.txt).

Driver discovery and profile lookups are bounded but still call installed providers. A stuck provider can occupy a slot until it unwinds. Native rendering and spool workers retain their process limits. Real device and provider hangs, notification loss, remote UNC queues, upgrade/uninstall, concurrent production clients and a deployed browser still need a field run. No new uninstaller or automatic updater ships in this candidate.
