# Performance evidence

The Windows baseline and candidate use the same built-in one-page synthetic PDF, text, JPEG and PNG fixtures on the same PC. Each run records one cold invocation per format, including renderer process launch, file copying, digest calculation and thumbnail generation. These local fixture measurements exclude website grant time, printer dispatch and physical output. With one sample per workload, percentiles are not reported.

| One-page fixture | Baseline | Candidate |
|---|---:|---:|
| TXT | 1,027 ms | 1,005 ms |
| PNG | 687 ms | 693 ms |
| JPEG | 647 ms | 680 ms |
| PDF | 897 ms | 851 ms |

These single cold measurements do not establish a rendering improvement.

The candidate uses Level 4 installed queue enumeration and bounded Level 2 hydration away from command handling. A background refresh consumes spooler change flags and periodically resynchronizes. A preparation workspace does not hold a destination lane. The FIFO fixture shows that cancelling one reservation cannot let an alias pass an earlier active document. The socket fixture holds a signed preparation request while a health request completes.

The candidate includes redacted monotonic `PaperBridge-Native` EventSource stages for command handling, authorization, route lookup, adoption into the durable ledger, cache outcomes, transfer, hash verification, rendering, driver validation, destination wait, intent, StartDoc return, Windows job ID persistence, first page submission and settlement. A worker-local timing event has its own clock interval. It is not a physical first-sheet measurement.

No driver, physical printer or live website job was exercised in the benchmark. The renderer still prepares selected pages fully before native submission. Native copy counts and reused worker processes require physical fidelity and crash evidence before enabling them.

Windows API references: [EnumPrinters](https://learn.microsoft.com/en-us/windows/win32/printdocs/enumprinters) and [spooler change notifications](https://learn.microsoft.com/en-us/windows/win32/printdocs/findfirstprinterchangenotification).
