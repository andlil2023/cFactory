import { createInterface } from "node:readline";
import path from "node:path";
import { classifyFailure, observeSession } from "./events.mjs";
import { startActivity } from "./activity.mjs";

// First stdin line is the request; optional subsequent lines are host-owned quick-check replies.
const input = createInterface({ input: process.stdin, crlfDelay: Infinity });
const lines = input[Symbol.asyncIterator]();
// Never forward exception bodies, tool arguments, or credential data. A provider error is logged as one bounded
// line with credentials and local paths removed (see providerFailure in events.mjs).
const emit = message => process.stdout.write(JSON.stringify(message) + "\n");
const result = fields => emit({ type: "result", ...fields });
const reject = (error, extra) => result({ success: false, error, ...extra });
const modelId = id => typeof id === "string" && /^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$/.test(id);

function validLocalProvider(local) {
    const port = typeof local.baseUrl === "string" && /^http:\/\/127\.0\.0\.1:([1-9]\d{0,4})\/v1$/.exec(local.baseUrl);
    return port && Number(port[1]) <= 65535
        && typeof local.name === "string" && /^local-[A-Za-z0-9._-]{1,60}$/.test(local.name) && modelId(local.model)
        && Number.isSafeInteger(local.contextWindow) && Number.isSafeInteger(local.maxTokens)
        && local.maxTokens > 0 && local.maxTokens < local.contextWindow;
}

async function main() {
    const [major, minor] = process.versions.node.split(".").map(Number);
    if (major < 22 || (major === 22 && minor < 19)) return reject("runtime");
    let request;
    try { request = JSON.parse((await lines.next()).value); }
    catch { return reject("request"); }
    if (!request || typeof request.agentDirectory !== "string" || !path.isAbsolute(request.agentDirectory))
        return reject("request");
    const models = request.command === "check" ? request.models : request.command === "run" ? [request.model] : undefined;
    if (!Array.isArray(models) || models.length === 0) return reject("request");
    const local = request.localProvider;
    if (local != null) {
        if (!validLocalProvider(local) || !models.every(id => id === `${local.name}/${local.model}`)) return reject("request");
        // The OpenAI client also accepts custom headers and organization IDs from the environment.
        for (const key of Object.keys(process.env))
            if (/^(?:OPENAI_|(?:HTTPS?|ALL)_PROXY$)/i.test(key)) delete process.env[key];
    } else if (!models.every(modelId)) return reject("request");

    delete process.env.OPENAI_API_KEY; // Defense in depth; the host also strips inherited credentials.
    const { createFactorySession, openModels, openLocalModels, provider } = await import("./session.mjs");
    const modelRuntime = local ? await openLocalModels(local) : await openModels(request.agentDirectory);
    if (!modelRuntime) return reject("auth");
    let model;
    for (const id of models) {
        model = modelRuntime.getModel(local?.name ?? provider, local?.model ?? id);
        if (!model) return reject("model", { model: id });
    }
    if (request.command === "check") return result({ success: true });

    if (typeof request.workingDirectory !== "string" || !path.isAbsolute(request.workingDirectory)
        || typeof request.prompt !== "string" || !["none", "read", "edit"].includes(request.tools))
        return reject("request");
    let busy = false;
    const check = request.tools === "edit" && Array.isArray(request.checks) && request.checks.length ? async (name, filter, changes) => {
        if (!request.checks.includes(name)) return "Unknown check.";
        if (busy) return "A check is already running.";
        busy = true;
        try {
            emit({ type: "check", text: name, filter, changes }); // JSON omits an undefined filter.
            return JSON.parse((await lines.next()).value).diagnostic;
        } finally { busy = false; }
    } : undefined;
    const testResults = request.tools === "read" && request.testResults === true ? async (identity, offset) => {
        if (busy) return '{"status":"busy"}';
        busy = true;
        try {
            emit({ type: "test-results", identity, offset });
            return JSON.parse((await lines.next()).value).evidence;
        } finally { busy = false; }
    } : undefined;
    let session;
    try {
        session = await createFactorySession({
            modelRuntime, model, cwd: request.workingDirectory,
            agentDirectory: request.agentDirectory, profile: request.tools, check, testResults,
        });
    } catch { return reject("workspace"); }
    const observer = observeSession(emit, local?.name);
    const unsubscribe = session.subscribe(observer.event);
    const stopActivity = startActivity(session, modelRuntime, request.heartbeatIntervalSeconds, emit);
    try {
        emit({ type: "output", kind: "system", text: `Pi session started (${model.provider}/${model.id})` });
        await session.prompt(request.prompt, { expandPromptTemplates: false });
        await session.waitForIdle();
        stopActivity();
        result({ model: request.model, ...observer.result(session.messages) });
    } catch (error) {
        stopActivity();
        const message = error instanceof Error ? error.message : undefined;
        observer.logFailure(message);
        const failure = classifyFailure(message);
        reject(failure.error, { model: request.model, limitResetsAt: failure.limitResetsAt });
    } finally {
        stopActivity();
        unsubscribe();
        session.dispose();
        await modelRuntime.settleCredentialWrites();
    }
}

try {
    await main();
} catch {
    // Includes a missing/incompatible SDK dependency. No raw errors go into factory logs.
    process.exitCode = 1;
} finally {
    input.close();
    process.stdin.destroy();
}
