# Native agent refactor

Baseline is Bridge `e21712828f4b0eab5e1aeda761a9beb6869e0d8f`. Website observations refer to the supplied source evidence for `8023de910784f86f7009b525f07f9241c4ea0c7b`. Deployed website freshness is unverified.

| Requirement | Verified source or reported symptom | Decision and compatibility risk | Regression evidence |
|---|---|---|---|
| Preserve V1 | Loopback and ShopProtocol sign and scope all accepted attempts | Freeze the adapter and wire shapes. Exercise signed commands over the actual listener before changing execution. | Windows self-test and unchanged overlay suite |
| Reduce dispatch delays | User reported slow printer selection and sending. PrintEngine enumerates and acquires a lane before reading files. | Cache resolved identities and separate workspace reservations from ordered spool entry. Missing or stale exact queues fail safely. | Inventory identity and destination-order fixtures |
| Responsive control | Loopback awaits every command. Preparation can take longer than health or status queries. | Keep a bounded preparation operation, one socket reader and serialized sends. Keep submit and cancel registration in receive order. | Correlated socket replies and preparation-only cancellation |
| No duplicate output | PrintLedger and SpoolWorker persist intent and the returned Windows ID. | Serialize cancellation against intent and retain worker isolation and unresolved holds. | Crash-boundary and alias tests |
| Quiet desktop | MainWindow currently constructs station resources and exposes local print workflow. | Start the station before constructing a window. Show status and explicit exceptional actions. Preserve legacy station records and permission gates. | Startup and window fixture checks |
| Faster physical output | Neither supplied document contains measured hardware latency. | Retain native driver validation, safe worker boundaries, software copy plans and synthetic timing evidence. | No physical performance claim without hardware measurements |
