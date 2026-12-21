const names = new Set(['workspace_read', 'workspace_list', 'workspace_search', 'workspace_edit',
    'workspace_write', 'factory_check', 'factory_test_results']);
const progressEvents = new Set(['response.created', 'response.in_progress', 'response.output_item.added',
    'response.content_part.added', 'response.output_text.delta', 'response.function_call_arguments.delta',
    'response.reasoning_summary_text.delta', 'response.reasoning_text.delta', 'response.output_item.done',
    'response.completed']);

// One disposable runtime per worker. Observe the SDK callback, not the contents of
// assistant messages. Never wrap/consume the stream or change its abort signal.
export function startActivity(session, runtime, seconds, emit, now = () => performance.now(), output = process.stdout) {
    if (!Number.isInteger(seconds) || seconds < 1 || seconds > 2147483) return () => {};
    const active = new Map();
    let uncertain = false, closed = false, request, retry, lastProgress = -Infinity;
    let pending;
    function drain() {
        const latest = pending;
        pending = undefined;
        if (!closed && latest) emit(latest);
    }
    function send(message) {
        if (closed) return;
        if (!output.writableNeedDrain) return emit(message);
        // Never queue a writer per delta. Lose observations rather than manufacture
        // progress; a heartbeat cannot displace a pending phase transition.
        if (!pending) output.once('drain', drain);
        if (!pending || message.signal !== 'heartbeat') pending = message;
    }
    function phase(value, signal = 'phase') {
        send({ type: 'activity', signal, phase: value, retry, tools: uncertain ? undefined : [...active.values()] });
    }
    const original = runtime.streamSimple;
    runtime.streamSimple = function(model, context, options) {
        const current = request = {};
        lastProgress = -Infinity;
        phase('waiting');
        return original.call(this, model, context, { ...options, onProviderStreamEvent(data, ...args) {
            if (!closed && current === request && (progressEvents.has(data?.type)
                || (model?.api === 'openai-completions' && data?.object === 'chat.completion.chunk'))) {
                const time = now();
                if (time - lastProgress >= 250) {
                    lastProgress = time;
                    phase('streaming', 'progress');
                }
            }
            return options?.onProviderStreamEvent?.(data, ...args);
        } });
    };
    const unsubscribe = session.subscribe(event => {
        if (closed) return;
        switch (event.type) {
            case 'message_end':
                if (event.message?.role !== 'assistant') return;
                request = undefined;
                if (event.message.stopReason !== 'error') retry = undefined;
                phase(null);
                break;
            case 'auto_retry_start':
                request = undefined;
                retry = Number.isSafeInteger(event.attempt) && event.attempt > 0 ? event.attempt : undefined;
                phase('backoff');
                break;
            case 'tool_execution_start':
            case 'tool_execution_end': {
                const id = event.toolCallId;
                const start = event.type === 'tool_execution_start';
                if (uncertain || typeof id !== 'string' || !id || id.length > 256 || !names.has(event.toolName)
                    || (start ? active.has(id) || active.size >= 64 : active.get(id) !== event.toolName)) {
                    uncertain = true;
                    active.clear();
                } else if (start) active.set(id, event.toolName);
                else active.delete(id); // success, error or cancellation
                phase(active.size ? 'tools' : null);
                break;
            }
        }
    });
    const timer = setInterval(() => send({ type: 'activity', signal: 'heartbeat' }), seconds * 1000);
    return () => {
        if (closed) return;
        closed = true;
        clearInterval(timer);
        output.off('drain', drain);
        pending = request = undefined;
        active.clear();
        unsubscribe();
        runtime.streamSimple = original;
    };
}
