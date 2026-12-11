# PaperBridge release outputs

- After every change, review the PaperBridge directory and sort new files into their existing source, test, integration, or release folders. Remove obsolete generated files, duplicate outputs, and temporary build material from the project before handoff.
- When creating a replacement release, build it in a fresh directory and extract the new archive into a fresh release folder. Verify that `PaperBridge.exe` and its supporting files are present, then run the self-test from the extracted folder.
- After verification, move superseded generated release ZIPs, extracted release folders, and intermediate build outputs to the Windows Recycle Bin. Keep only the current verified archive and its ready-to-run extracted folder in `artifacts/`.
- Apply cleanup only to confirmed generated outputs in the PaperBridge workspace. Preserve source, documentation, project references, and user data.
- If a superseded executable is running or still registered for startup, report the exact release that remains and complete its cleanup once it is safe to retire.
