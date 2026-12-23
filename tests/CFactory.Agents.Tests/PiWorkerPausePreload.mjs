// Test-only staged worker instrumentation; no production activation.
import fs from 'node:fs';
import { ModelRuntime } from '@earendil-works/pi-coding-agent';
import { startRequestInactivity } from './request-inactivity.mjs';

const marker = new URL('./pause-first.json', import.meta.url);
const first = !fs.existsSync(marker);
let now = 0, next = 0, lifecycle, signal, fired = 0;
const timers = new Map(), callbacks = [];
const clock = {
    now: () => now,
    setTimeout(fn, delay) { const id = ++next; timers.set(id, { fn, at: now + delay }); callbacks.push(fn); return id; },
    clearTimeout(id) { timers.delete(id); },
};
function snapshot(phase) {
    // Each phase is published once. Never replace a file the host may be reading on Windows.
    const name = first ? 'pause-first' : `pause-second-${phase}`;
    const temporary = new URL(`./${name}.tmp`, import.meta.url);
    const output = new URL(`./${name}.json`, import.meta.url);
    fs.writeFileSync(temporary, JSON.stringify({ phase, pid: process.pid, now, timers: timers.size,
        callbacks: callbacks.length, fired, state: lifecycle?.state, aborted: signal?.aborted }));
    fs.renameSync(temporary, output);
}
const original = ModelRuntime.prototype.streamSimple;
ModelRuntime.prototype.streamSimple = function(model, context, options) {
    if (model.provider !== 'openai' || model.api !== 'openai-responses' || lifecycle) throw Error('unexpected request');
    const controller = new AbortController();
    lifecycle = startRequestInactivity({ timeoutMs: 100, supported: true, controller, clock });
    return original.call(this, model, context, { ...options, signal: AbortSignal.any([options.signal, controller.signal]) });
};
globalThis.fetch = async (_url, init) => {
    signal = init.signal;
    if (first) return new Response(JSON.stringify({ error: { message: 'usage_limit_reached', type: 'invalid_request_error' } }),
        { status: 400, headers: { 'content-type': 'application/json' } });
    snapshot('active');
    let probed = false;
    const poll = setInterval(() => {
        if (!probed && fs.existsSync(new URL('./pause-probe', import.meta.url))) {
            now = 99;
            probed = true;
            snapshot('before-deadline');
        }
        if (!probed || !fs.existsSync(new URL('./pause-advance', import.meta.url))) return;
        clearInterval(poll);
        now = 100;
        for (const [id, timer] of [...timers]) if (timer.at <= now) { timers.delete(id); timer.fn(); fired++; }
        snapshot('advanced');
    }, 10);
    return new Promise((_resolve, reject) => {
        const abort = () => reject(Object.assign(new Error('aborted'), { name: 'AbortError' }));
        if (signal.aborted) abort(); else signal.addEventListener('abort', abort, { once: true });
    });
};
globalThis.__bridgeAttach = session => session.subscribe(event => {
    if (event.type === 'message_end' && event.message?.role === 'assistant') lifecycle?.complete();
});
process.on('exit', () => {
    if (first) {
        now = 1000;
        for (const callback of callbacks) { callback(); fired++; }
    }
    snapshot('exited');
});
