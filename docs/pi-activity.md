# Pi execution activity

The host requests activity on Pi **run** messages, not readiness checks. Install the host and worker together with `install.ps1`. An old host sends no interval and gets no activity records; an old worker ignores the new field. Missing observations mean unknown, not a stalled model or a running search. This is transient telemetry, not persisted history, a watchdog or a retry policy.

Set `pi.heartbeatIntervalSeconds` in the factory configuration to an integer from 1 through 2147483 (default 15). This keeps the millisecond delay in Node's timer range. Shorter intervals increase pipe traffic; longer intervals delay liveness observations. A heartbeat means the session's event loop could emit a tick. Startup before the session is ready, a blocked event loop and pipe backpressure can all delay observations. Silence does not prove a provider failure.

`RunScheduler.PiActivities.GetSnapshot(executionId)` looks up the dispatch by host-assigned ID in that scheduler, not by a worker-supplied key. No slot means no live dispatch. All-null fields mean no evidence yet. Host receipt times use the scheduler's clock; they are not provider timestamps.

| Observation | Interpretation |
|---|---|
| `waiting` | The isolated session entered `modelRuntime.streamSimple`. This is not proof of transport dispatch, connectivity or progress. |
| `streaming` | Pi 1.7.0's `onProviderStreamEvent` supplied a recognized Responses event such as creation, an output item, a text, reasoning or function argument delta, or completion; for `openai-completions`, a `chat.completion.chunk` also counts. Only the event type or object is inspected. The first observation and at most one per 250 ms thereafter update `LastProgressAt`. Unsupported events do not count. |
| `backoff` | The SDK reported `auto_retry_start`. `RetryAttempt` is the observed one-based retry number, retained through the next invocation and cleared on success. Null is not a measured zero. |
| `tools` | Active calls are correlated privately by ID. The snapshot contains allowlisted names, including duplicates for concurrent calls. Any end removes its call regardless of success, failure or cancellation. An empty list means no calls tracked; null means unknown. Invalid, duplicate or unmatched correlation, IDs over 256 code units or more than 64 simultaneous calls make the tool list unknown for the rest of the session. |
| Heartbeat | Only `LastHeartbeatAt` advances. `PhaseStartedAt` changes on a phase change and clears when the phase becomes unknown. A new wait can retain progress from an earlier request; these are execution-level observations. |

The reporter keeps only one pending update under backpressure. Intermediate observations can be lost. Tool arguments, results, IDs, provider bodies and private reasoning are not activity fields. Activity never enters the public output callback, execution history or policy journal. Existing output, verification, usage and diagnostic paths are separate. The worker stops the timer and unsubscribes before its result; late activity cannot change the completed slot. All dispatch exits remove the slot, including operator cancellation. Restart does not recover activity.

## Reserved inactivity setting

`pi.inactivityTimeoutSeconds` is a whole number from 0 to 2,147,483 seconds, defaulting to **120**; zero is the reserved disable value. It is reserved for request inactivity cancellation and has **no runtime effect yet**, including at its default. Changing it does not enable or tune cancellation today. WD-05 owns activation and recovery. It is separate from the dashboard's passive provider-silence warning below.

The standalone request-inactivity lifecycle is an experiment, not imported by the worker. Its fake-clock tests exercise per-request progress resets, timeout, cancellation, disposal and stale callbacks; test-only composition connects it to a synthetic Responses session. This does not establish a production watchdog, retry or recovery policy, nor support for other provider modes. See the [worker gate](pi-worker-gate.md) for the transport evidence and its limits.

## Dashboard warnings

While a Pi execution is live, expand **Executions** to see phase, phase elapsed time, last confirmed progress, retry number, active tool count and worker liveness. Phase elapsed time is separate from execution duration, and retries are separate from task attempts. When the host is running verification on that execution, the row shows the verification phase instead. Missing observations or an older factory or worker are shown as unknown.

Set `pi.providerSilenceWarningSeconds` to a positive whole number of seconds (default **60** when omitted). Zero, negative and non-integer values are rejected. Increase it if quiet requests are common. The warning appears at or after the configured threshold while the current request is observed waiting or streaming with no active tools. It counts from the phase start or the last confirmed provider progress, whichever is later. Confirmed progress restarts the interval; request end clears it. A heartbeat or ordinary log output does not restart it. Tool work, factory verification, pause, backoff and unknown activity do not qualify. Ending the row or run, navigating away or losing the factory connection invalidates its live display.

Liveness is separate: no heartbeat means **Unknown**. A confirmed heartbeat remains **Responsive** until its age reaches **three times** the configured heartbeat interval; at that boundary it becomes **Stale**. The ages use host observation time, not the browser clock or SignalR keepalive. For example, with defaults, a worker sending regular heartbeats can remain responsive while its provider request shows a silence warning after 60 seconds. A stale heartbeat can indicate a blocked or dead worker, but it does not prove either. A verification command timeout is a separate enforced command limit; a dashboard warning does not prove network delivery or provider failure and does not change scheduling, retries or timeouts.

For synthetic coverage run the [named worker gate](pi-worker-gate.md), `dotnet test tests/CFactory.Host.Tests --filter FullyQualifiedName~PiExecutionActivityTests` and `dotnet test tests/CFactory.Dashboard.Tests --filter FullyQualifiedName~RunDetailActivityTests`. The worker tests intercept fetch or hold synthetic streams; they do not prove network-level timeout or abort semantics.
