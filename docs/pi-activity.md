# Pi execution activity

The host requests activity on Pi **run** messages, not readiness checks. Install the host and worker together with `install.ps1`. An old host sends no interval and gets no activity records; an old worker ignores the new field. Missing observations mean unknown, not a stalled model or a running search. This is transient worker-to-host telemetry, not a dashboard, watchdog or retry policy.

Set `pi.heartbeatIntervalSeconds` in the factory configuration to an integer from 1 through 2147483 (default 15). This keeps the millisecond delay in Node's timer range. Shorter intervals increase pipe traffic; longer intervals delay liveness observations. A heartbeat means the session's event loop could emit a tick. Startup before the session is ready, a blocked event loop and pipe backpressure can all delay observations. Silence does not prove a provider failure.

`RunScheduler.PiActivities.GetSnapshot(executionId)` looks up the dispatch by host-assigned ID in that scheduler, not by a worker-supplied key. No slot means no live dispatch. All-null fields mean no evidence yet. Host receipt times use the scheduler's clock; they are not provider timestamps.

| Observation | Interpretation |
|---|---|
| `waiting` | The isolated session entered `modelRuntime.streamSimple`. This is not proof of transport dispatch, connectivity or progress. |
| `streaming` | Pi 1.7.0's `onProviderStreamEvent` supplied a recognized Responses event such as creation, an output item, a text, reasoning or function argument delta, or completion. Only the event type is inspected. The first observation and at most one per 250 ms thereafter update `LastProgressAt`. Unsupported events do not count. |
| `backoff` | The SDK reported `auto_retry_start`. `RetryAttempt` is the observed one-based retry number, retained through the next invocation and cleared on success. Null is not a measured zero. |
| `tools` | Active calls are correlated privately by ID. The snapshot contains allowlisted names, including duplicates for concurrent calls. Any end removes its call regardless of success, failure or cancellation. An empty list means no calls tracked; null means unknown. Invalid, duplicate or unmatched correlation, IDs over 256 code units or more than 64 simultaneous calls make the tool list unknown for the rest of the session. |
| Heartbeat | Only `LastHeartbeatAt` advances. `PhaseStartedAt` changes on a phase change and clears when the phase becomes unknown. A new wait can retain progress from an earlier request; these are execution-level observations. |

The reporter keeps only one pending update under backpressure. Intermediate observations can be lost. Tool arguments, results, IDs, provider bodies and private reasoning are not activity fields. Activity never enters the public output callback, execution history or policy journal. Existing output, verification, usage and diagnostic paths are separate. The worker stops the timer and unsubscribes before its result; late activity cannot change the completed slot. All dispatch exits remove the slot, including operator cancellation. Restart does not recover activity.

For synthetic coverage run the [named worker gate](pi-worker-gate.md) and `dotnet test tests/CFactory.Host.Tests --filter FullyQualifiedName~PiExecutionActivityTests`. The SDK test holds a synthetic stream at the runtime boundary; it does not prove network-level timeout or abort semantics.
