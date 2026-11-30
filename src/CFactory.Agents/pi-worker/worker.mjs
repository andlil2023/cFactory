import { readFileSync } from "node:fs";
import path from "node:path";
import { classifyFailure, observeSession } from "./events.mjs";

// stdin: one JSON object (check or run), then EOF. stdout: JSONL output events, then exactly one result.
// Never forward exception bodies, provider errors, tool arguments, or credential data.
const emit = message => process.stdout.write(JSON.stringify(message) + "\n");
const result = fields => emit({ type: "result", ...fields });
const reject = (error, extra) => result({ success: false, error, ...extra });
const modelId = id => typeof id === "string" && /^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$/.test(id);

async function main() {
    const [major, minor] = process.versions.node.split(".").map(Number);
    if (major < 22 || (major === 22 && minor < 19)) return reject("runtime");
    let request;
    try { request = JSON.parse(readFileSync(0, "utf8")); }
    catch { return reject("request"); }
    if (!request || typeof request.agentDirectory !== "string" || !path.isAbsolute(request.agentDirectory))
        return reject("request");
    const models = request.command === "check" ? request.models : request.command === "run" ? [request.model] : undefined;
    if (!Array.isArray(models) || models.length === 0 || !models.every(modelId)) return reject("request");

    delete process.env.OPENAI_API_KEY; // Defense in depth; the host also strips inherited credentials.
    const { createFactorySession, openModels, provider } = await import("./session.mjs");
    const modelRuntime = await openModels(request.agentDirectory);
    if (!modelRuntime) return reject("auth");
    for (const id of models)
        if (!modelRuntime.getModel(provider, id)) return reject("model", { model: id });
    if (request.command === "check") return result({ success: true });

    if (typeof request.workingDirectory !== "string" || !path.isAbsolute(request.workingDirectory)
        || typeof request.prompt !== "string" || !["none", "read", "edit"].includes(request.tools))
        return reject("request");
    let session;
    try {
        session = await createFactorySession({
            modelRuntime, model: modelRuntime.getModel(provider, request.model), cwd: request.workingDirectory,
            agentDirectory: request.agentDirectory, profile: request.tools,
        });
    } catch { return reject("workspace"); }
    const observer = observeSession(emit);
    const unsubscribe = session.subscribe(observer.event);
    try {
        emit({ type: "output", kind: "system", text: `Pi session started (openai/${request.model})` });
        await session.prompt(request.prompt, { expandPromptTemplates: false });
        await session.waitForIdle();
        result({ model: request.model, ...observer.result(session.messages) });
    } catch (error) {
        const failure = classifyFailure(error instanceof Error ? error.message : undefined);
        reject(failure.error, { model: request.model, limitResetsAt: failure.limitResetsAt });
    } finally {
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
}
