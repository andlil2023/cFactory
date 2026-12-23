// Loaded only by the staged cross-process test, never by the installed worker.
import fs from 'node:fs';
import { ModelRuntime } from '@earendil-works/pi-coding-agent';
import { startRequestInactivity } from './request-inactivity.mjs';

let now = 0, next = 0, dispatches = 0, fired = 0, current;
const timers = new Map(), callbacks = [], lifecycles = [], signals = [];
const clock = {
    now: () => now,
    setTimeout(fn, delay) { const id = ++next; timers.set(id, { fn, at: now + delay }); callbacks.push(fn); return id; },
    clearTimeout(id) { timers.delete(id); },
};
const snapshot = phase => {
    const temporary = new URL('./bridge-observation.tmp', import.meta.url);
    fs.writeFileSync(temporary, JSON.stringify({
        phase, now, timers: timers.size, callbacks: callbacks.length, fired, states: lifecycles.map(item => item.state),
        aborted: signals.map(signal => signal.aborted), dispatches,
    }));
    fs.renameSync(temporary, new URL('./bridge-observation.json', import.meta.url));
};
const original = ModelRuntime.prototype.streamSimple;
ModelRuntime.prototype.streamSimple = function(model, context, options) {
    if (model.provider !== 'openai' || model.api !== 'openai-responses') throw new Error('unexpected model');
    const controller = new AbortController();
    current = startRequestInactivity({ timeoutMs: 100, supported: true, controller, clock });
    lifecycles.push(current);
    return original.call(this, model, context, { ...options, signal: AbortSignal.any([options.signal, controller.signal]) });
};
globalThis.fetch = async (_url, init) => {
    signals.push(init.signal);
    const first = ++dispatches === 1;
    if (dispatches > 2) throw new Error('unexpected dispatch');
    if (!first && !String(init.body).includes('unit: passed')) throw new Error('missing host quick-check diagnostic');
    const item = first
        ? { id: 'fc_test', type: 'function_call', call_id: 'call_test', name: 'factory_check', arguments: '{"name":"unit"}', status: 'completed' }
        : { id: 'msg_test', type: 'message', role: 'assistant', status: 'completed', content: [{ type: 'output_text', text: 'done', annotations: [] }] };
    const events = [
        { type: 'response.created', response: { id: `resp_${dispatches}` } },
        { type: 'response.output_item.added', output_index: 0, item: first ? { ...item, arguments: '' } : { ...item, content: [] } },
        { type: 'response.output_item.done', output_index: 0, item },
        { type: 'response.completed', response: { id: `resp_${dispatches}`, status: 'completed', output: [item], usage: { input_tokens: 1, output_tokens: 1, total_tokens: 2 } } },
    ];
    return new Response(events.map(event => `data: ${JSON.stringify(event)}\n\n`).join('') + 'data: [DONE]\n\n', {
        status: 200, headers: { 'content-type': 'text/event-stream' },
    });
};
globalThis.__bridgeAttach = session => {
    session.subscribe(event => {
        if (event.type === 'message_end' && event.message?.role === 'assistant') current?.complete();
        if (event.type === 'tool_execution_start' && event.toolName === 'factory_check') {
            const handshake = new URL('./bridge-advance-clock', import.meta.url);
            const poll = setInterval(() => {
                if (!fs.existsSync(handshake)) return;
                clearInterval(poll);
                now += 1000;
                for (const callback of callbacks) { callback(); fired++; }
                snapshot('held');
            }, 10);
        }
        if (event.type === 'tool_execution_end' && event.toolName === 'factory_check') snapshot('released');
        if (event.type === 'agent_end') snapshot('finished');
    });
};
