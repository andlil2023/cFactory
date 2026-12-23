import assert from 'node:assert/strict';
import { test } from 'node:test';
import { startRequestInactivity } from './request-inactivity.mjs';

function fakeClock() {
    let time = 0, id = 0;
    const pending = new Map(), callbacks = [];
    return {
        now: () => time,
        setTimeout(fn, delay) {
            const key = ++id;
            pending.set(key, { fn, at: time + delay });
            callbacks.push(fn);
            return key;
        },
        clearTimeout(key) { pending.delete(key); },
        advance(ms) {
            const end = time + ms;
            for (;;) {
                const next = [...pending.entries()].sort((a, b) => a[1].at - b[1].at)[0];
                if (!next || next[1].at > end) break;
                pending.delete(next[0]);
                time = next[1].at;
                next[1].fn();
            }
            time = end;
        },
        elapseWithoutDelivery(ms) { time += ms; },
        get count() { return pending.size; },
        callbacks
    };
}
function request(clock, options = {}) {
    const controller = options.controller ?? new AbortController();
    const lifecycle = startRequestInactivity({ timeoutMs: 100, supported: true, controller, clock, ...options });
    return { controller, lifecycle };
}

test('request-inactivity: confirmed progress resets only its request deadline', () => {
    const clock = fakeClock();
    const a = request(clock), b = request(clock);
    clock.advance(99);
    assert.equal(a.lifecycle.progress(), true);
    clock.advance(1);
    assert.equal(b.lifecycle.state, 'timed-out');
    assert.equal(b.controller.signal.aborted, true);
    assert.equal(a.controller.signal.aborted, false);
    clock.advance(98);
    assert.equal(a.lifecycle.state, 'active');
    clock.advance(1);
    assert.equal(a.lifecycle.state, 'timed-out');
    assert.equal(a.controller.signal.aborted, true);
    assert.equal(clock.count, 0);
});

test('request-inactivity: completion, disposal and external abort fence late timers and progress', () => {
    for (const ending of ['complete', 'dispose', 'abort']) {
        const clock = fakeClock(), { lifecycle, controller } = request(clock);
        let aborts = 0;
        controller.signal.addEventListener('abort', () => aborts++);
        const stale = clock.callbacks[0];
        if (ending === 'abort') controller.abort();
        else assert.equal(lifecycle[ending](), true);
        assert.equal(clock.count, 0);
        stale();
        assert.equal(lifecycle.progress(), false);
        assert.equal(lifecycle.complete(), false);
        assert.equal(lifecycle.dispose(), false);
        assert.equal(lifecycle.state, { complete: 'completed', dispose: 'disposed', abort: 'aborted' }[ending]);
        assert.equal(aborts, ending === 'abort' ? 1 : 0);
    }
});

test('request-inactivity: stale reset callback cannot cancel; timeout wins once', () => {
    const clock = fakeClock(), { lifecycle, controller } = request(clock);
    let aborts = 0;
    controller.signal.addEventListener('abort', () => aborts++);
    const stale = clock.callbacks[0];
    clock.advance(50);
    lifecycle.progress();
    clock.advance(50);
    stale();
    assert.equal(lifecycle.state, 'active');
    clock.advance(50);
    stale();
    assert.equal(lifecycle.state, 'timed-out');
    assert.equal(lifecycle.complete(), false);
    assert.equal(lifecycle.progress(), false);
    assert.equal(aborts, 1);
});

test('request-inactivity: progress at an already elapsed deadline cannot revive a request', () => {
    const clock = fakeClock(), { lifecycle, controller } = request(clock);
    clock.elapseWithoutDelivery(100);
    assert.equal(lifecycle.progress(), false);
    assert.equal(lifecycle.state, 'timed-out');
    assert.equal(controller.signal.aborted, true);
    assert.equal(clock.count, 0);
});

test('request-inactivity: zero and unsupported never schedule or abort; already aborted stays terminal', () => {
    for (const options of [{ timeoutMs: 0 }, { supported: false }]) {
        const clock = fakeClock(), { lifecycle, controller } = request(clock, options);
        clock.advance(1000);
        assert.equal(lifecycle.progress(), false);
        assert.equal(clock.count, 0);
        assert.equal(controller.signal.aborted, false);
        assert.equal(lifecycle.complete(), true);
    }
    const clock = fakeClock(), controller = new AbortController();
    controller.abort();
    const { lifecycle } = request(clock, { controller });
    assert.equal(lifecycle.state, 'aborted');
    assert.equal(clock.count, 0);
    assert.equal(lifecycle.complete(), false);
});

test('request-inactivity: invalid configuration is rejected', () => {
    const clock = fakeClock();
    for (const timeoutMs of [-1, 0.5, 2147483001, NaN])
        assert.throws(() => request(clock, { timeoutMs }), RangeError);
    assert.throws(() => request(clock, { supported: undefined }), TypeError);
    assert.throws(() => startRequestInactivity({ timeoutMs: 1, supported: true, clock }), TypeError);
});
