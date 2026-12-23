// Standalone lifecycle experiment. Nothing in the worker imports this module.
// A caller must create one instance per supported provider request and call
// progress only for confirmed provider progress, not heartbeats or tool work.
export function startRequestInactivity({ timeoutMs, supported, controller, clock }) {
    if (!Number.isInteger(timeoutMs) || timeoutMs < 0 || timeoutMs > 2147483000)
        throw new RangeError('timeoutMs must be a whole number between 0 and 2147483000');
    if (typeof supported !== 'boolean') throw new TypeError('supported must be boolean');
    if (!controller?.signal || typeof controller.abort !== 'function')
        throw new TypeError('an AbortController is required');
    if (!clock || typeof clock.now !== 'function' || typeof clock.setTimeout !== 'function'
        || typeof clock.clearTimeout !== 'function') throw new TypeError('a clock is required');

    let state = 'active', timer, generation = 0, deadline;
    function clear() {
        generation++;
        if (timer !== undefined) clock.clearTimeout(timer);
        timer = undefined;
    }
    function finish(next) {
        if (state !== 'active') return false;
        state = next;
        clear();
        controller.signal.removeEventListener('abort', onAbort);
        return true;
    }
    function onAbort() { finish('aborted'); }
    function expire() {
        if (finish('timed-out')) controller.abort();
    }
    function arm() {
        clear();
        const current = generation;
        const tick = () => {
            if (state !== 'active' || current !== generation) return;
            const remaining = deadline - clock.now();
            if (remaining > 0) timer = clock.setTimeout(tick, remaining);
            else expire();
        };
        timer = clock.setTimeout(tick, Math.max(0, deadline - clock.now()));
    }
    const enabled = supported && timeoutMs > 0;
    if (controller.signal.aborted) state = 'aborted';
    else {
        controller.signal.addEventListener('abort', onAbort, { once: true });
        if (enabled) {
            deadline = clock.now() + timeoutMs;
            arm();
        }
    }
    return {
        get state() { return state; },
        progress() {
            if (state !== 'active' || !enabled) return false;
            const now = clock.now();
            if (now >= deadline) { expire(); return false; }
            deadline = now + timeoutMs;
            arm();
            return true;
        },
        complete() { return finish('completed'); },
        dispose() { return finish('disposed'); }
    };
}
