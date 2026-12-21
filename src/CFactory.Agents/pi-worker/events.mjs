export function classifyFailure(message, now = Date.now()) {
    const text = typeof message === "string" ? message : "";
    if (/\b(?:invalid_grant|invalid_api_key|token_expired|invalid_refresh_token|unauthorized)\b|(?:^|\()401\b|provider is not configured|authentication failed|no api key/i.test(text))
        return { error: "auth" };
    if (/\b(?:model_not_found|unsupported_model|model_not_available|unsupported_country_region_territory)\b|(?:^|\()404\b/i.test(text))
        return { error: "model" };
    if (/insufficient_quota|workspace.*usage limit|workplace_individual_usage_limit|quota exceeded|out of budget|no available balance|billing/i.test(text))
        return { error: "quota" };
    if (/rate_limit_exceeded|subscription_sharing_usage_limit_exceeded|\busage_limit_reached\b|(?:^|\()429\b/i.test(text)) {
        const absolute = /"(?:resets_at|reset_at)"\s*:\s*(\d{1,13})/.exec(text);
        const relative = /"(?:retry_after|resets_in_seconds)"\s*:\s*(\d{1,9})/.exec(text);
        const when = absolute ? Number(absolute[1]) * (absolute[1].length > 10 ? 1 : 1000)
            : relative ? now + Number(relative[1]) * 1000 : 0;
        return { error: "rate-limit", ...(when > now ? { limitResetsAt: new Date(when).toISOString() } : {}) };
    }
    return { error: "provider" };
}

// Why a provider request failed, as one line of at most 300 characters. Credentials, long opaque values, e-mail
// addresses and local paths are replaced, so the line is safe in the run log.
export function providerFailure(message) {
    const text = (typeof message === "string" ? message : "").replace(/\s+/g, " ").trim()
        .replace(/\bBearer\s+\S+/gi, "Bearer <redacted>")
        .replace(/\b(?:eyJ|sk-)[\w.-]{8,}/g, "<redacted>")
        .replace(/[\w.+-]+@[\w-]+(?:\.[\w-]+)+/g, "<email>")
        .replace(/(?:[A-Za-z]:\\|\\\\|\/(?:Users|home)\/)[^\s"'<>]+/g, "<path>")
        .replace(/[\w+/=-]{40,}/g, "<redacted>");
    return (text.length <= 300 ? text : text.slice(0, 300) + "…").toWellFormed();
}

// Why a tool failed, as one line of at most 300 characters; "" when the result carries no text.
function toolFailure(result) {
    const content = Array.isArray(result?.content) ? result.content : [];
    const text = content.filter(c => c?.type === "text" && typeof c.text === "string").map(c => c.text).join(" ")
        .replace(/\s+/g, " ").trim();
    return (text.length <= 300 ? text : text.slice(0, 300) + "…").toWellFormed();
}

export function observeSession(emit, provider = "OpenAI") {
    let pending = "";
    let lastLogAt = -Infinity;
    const seen = new Set();
    const usage = { inputTokens: 0, outputTokens: 0, turns: 0 };
    let failureLogged = false;
    function flush() {
        if (!pending) return;
        emit({ type: "output", kind: "text", text: pending.toWellFormed() });
        pending = "";
        lastLogAt = Date.now();
    }
    function event(ev) {
        if (ev.type === "message_update" && ev.assistantMessageEvent.type === "text_delta") {
            const delta = ev.assistantMessageEvent.delta;
            pending += delta;
            if (pending.length >= 512 || delta.includes("\n") || Date.now() - lastLogAt >= 150) flush();
        } else if (ev.type === "tool_execution_start") {
            flush();
            emit({ type: "output", kind: "tool", text: ev.toolName });
        } else if (ev.type === "tool_execution_end" && ev.isError) {
            // The tools already keep native errors and absolute paths out of their messages (see workspace.mjs).
            const reason = toolFailure(ev.result);
            const outcome = ev.result?.details?.outcome;
            emit({ type: "output", kind: "error", ...(outcome === "lookup-miss" || outcome === "edit-denied" ? { toolOutcome: outcome } : {}),
                text: "Tool could not complete the request: " + ev.toolName + (reason ? ": " + reason : "") });
        } else if (ev.type === "auto_retry_start") {
            flush();
            const reason = providerFailure(ev.errorMessage);
            emit({ type: "output", kind: "error", text: `${provider} request failed, retry ${ev.attempt} of ${ev.maxAttempts} in `
                + `${Math.round(ev.delayMs / 1000)} s` + (reason ? ": " + reason : "") });
        } else if (ev.type === "message_end" && ev.message.role === "assistant") {
            flush();
            const { usage: u, stopReason, responseId } = ev.message;
            if (responseId && seen.has(responseId)) return;
            if (!u || (u.totalTokens === 0 && (stopReason === "error" || stopReason === "aborted"))) return;
            if (responseId) seen.add(responseId);
            usage.turns++;
            // Pi's input excludes cached tokens. cFactory's input includes them, like its Claude runner.
            usage.inputTokens += (u.input ?? 0) + (u.cacheRead ?? 0) + (u.cacheWrite ?? 0);
            usage.outputTokens += u.output ?? 0;
            if (Number.isInteger(u.cacheRead)) usage.cacheReadTokens = (usage.cacheReadTokens ?? 0) + u.cacheRead;
            if (Number.isInteger(u.cacheWrite)) usage.cacheWriteTokens = (usage.cacheWriteTokens ?? 0) + u.cacheWrite;
        }
    }
    function result(messages) {
        flush();
        const last = messages.findLast(m => m.role === "assistant");
        if (last?.stopReason === "error") {
            logFailure(last.errorMessage);
            return { success: false, ...usage, ...classifyFailure(last.errorMessage) };
        }
        if (last?.stopReason !== "stop") return { success: false, ...usage, error: "incomplete" };
        const finalText = last.content.filter(c => c.type === "text").map(c => c.text).join("\n").toWellFormed();
        return finalText.trim() ? { success: true, ...usage, finalText } : { success: false, ...usage, error: "incomplete" };
    }
    // The reason the run ends on, once: the host only gets the failure class.
    function logFailure(message) {
        if (failureLogged) return;
        failureLogged = true;
        const reason = providerFailure(message);
        if (reason) emit({ type: "output", kind: "error", text: `${provider} request failed: ` + reason });
    }
    return { event, result, logFailure };
}
