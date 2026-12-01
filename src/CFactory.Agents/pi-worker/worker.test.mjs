import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { test } from "node:test";
import { classifyFailure, observeSession, providerFailure } from "./events.mjs";
import { createFactorySession, openModels } from "./session.mjs";
import { createWorkspace, workspaceTools } from "./workspace.mjs";

function fixture(t) {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), "cfactory-pi-"));
    t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
    const cwd = path.join(dir, "worktree");
    const agentDirectory = path.join(dir, "factory", "agent");
    fs.mkdirSync(cwd);
    fs.mkdirSync(agentDirectory, { recursive: true });
    return { dir, cwd, agentDirectory };
}

test("worktree tools read, search and edit regular UTF-8 files", t => {
    const { cwd } = fixture(t);
    const workspace = createWorkspace(cwd);
    workspace.write("src/a.txt", "fika 🍵\r\nandra raden\r\n");
    assert.match(workspace.read("src/a.txt"), /1: fika 🍵/);
    assert.match(workspace.search("andra"), /src\/a.txt:2: andra/);
    assert.match(workspace.list(".", "a.txt", true), /src\/a.txt/);
    assert.throws(() => workspace.edit("src/a.txt", "a", "o"), /exactly once/);
    workspace.edit("src/a.txt", "andra raden", "sista raden");
    assert.equal(fs.readFileSync(path.join(cwd, "src", "a.txt"), "utf8"), "fika 🍵\r\nsista raden\r\n");
    assert.doesNotThrow(() => workspace.write("src/a.txt", "replacement"));
});

test("traversal, absolute paths, metadata, alternate streams, special names and link escapes are refused", t => {
    const { dir, cwd, agentDirectory } = fixture(t);
    const outside = path.join(dir, "private");
    fs.mkdirSync(outside);
    fs.writeFileSync(path.join(outside, "auth.json"), "secret");
    fs.writeFileSync(path.join(cwd, ".git"), "gitdir: private");
    fs.writeFileSync(path.join(cwd, ".env.local"), "also secret");
    fs.symlinkSync(outside, path.join(cwd, "escape"), process.platform === "win32" ? "junction" : "dir");
    fs.linkSync(path.join(outside, "auth.json"), path.join(cwd, "hardlink.txt"));
    const workspace = createWorkspace(cwd, path.dirname(agentDirectory));
    for (const name of ["../private/auth.json", path.join(outside, "auth.json"),
        "C:\\auth.json", "\\\\server\\share\\file", "escape/auth.json", "hardlink.txt",
        ".git", ".gIt/config", ".pi/auth.json", ".claude/settings.json", ".env.local", "file.txt:other", "con.txt", ".git /file"]) {
        assert.throws(() => workspace.read(name), undefined, name);
        assert.throws(() => workspace.write(name, "overwritten"), undefined, name);
    }
    assert.equal(fs.readFileSync(path.join(outside, "auth.json"), "utf8"), "secret");
    assert.equal(workspace.search("secret"), "");
    assert.doesNotMatch(workspace.list(".", "", true), /escape|hardlink|\.git|\.env/);
    assert.throws(() => createWorkspace(path.dirname(agentDirectory), path.dirname(agentDirectory)), /Invalid/);
});

test("factory_check exists only for edit with a host callback and returns its diagnostic", async t => {
    const { cwd } = fixture(t);
    const check = async name => `result for ${name}`;
    for (const [profile, callback] of [["read", check], ["none", check], ["edit", undefined]])
        assert.ok(!workspaceTools(profile, cwd, undefined, callback).some(t => t.name === "factory_check"));
    const tool = workspaceTools("edit", cwd, undefined, check).find(t => t.name === "factory_check");
    assert.equal((await tool.execute("id", { name: "unit" })).content[0].text, "result for unit");
});

test("SDK loads exactly the allowed tools and does not discover resources", async t => {
    const { cwd, agentDirectory } = fixture(t);
    const inert = { type: "oauth", access: "not-a-token", refresh: "not-a-token", expires: Date.now() + 60 * 60 * 1000 };
    fs.writeFileSync(path.join(agentDirectory, "auth.json"), JSON.stringify({ openai: inert }));
    // Profile files aren't read by the worker, except auth.json.
    fs.writeFileSync(path.join(agentDirectory, "models.json"), '{"providers":{"openai":{"baseUrl":"http://localhost:1"}}}');
    fs.writeFileSync(path.join(agentDirectory, "settings.json"), '{"defaultTools":["bash"]}');
    fs.writeFileSync(path.join(cwd, "AGENTS.md"), "DO-NOT-DISCOVER-ME");
    fs.mkdirSync(path.join(cwd, ".pi", "extensions"), { recursive: true });
    fs.writeFileSync(path.join(cwd, ".pi", "extensions", "unexpected.mjs"), 'throw new Error("DO-NOT-LOAD-ME");');

    const modelRuntime = await openModels(agentDirectory);
    const model = modelRuntime.getModels("openai")[0];
    assert.ok(model);
    assert.equal(model.provider, "openai");
    assert.match(model.baseUrl, /^https:\/\/api\.openai\.com\b/);
    for (const profile of ["none", "read", "edit"]) {
        const session = await createFactorySession({ modelRuntime, model, cwd, agentDirectory, profile });
        try {
            assert.deepEqual(session.getActiveToolNames().sort(), workspaceTools(profile, cwd).map(t => t.name).sort());
            assert.doesNotMatch(session.systemPrompt, /DO-NOT-DISCOVER-ME/);
        } finally { session.dispose(); }
    }
    const expected = spawnWorker({ command: "check", agentDirectory, models: [model.id] });
    assert.deepEqual(expected, { type: "result", success: true });
    assert.deepEqual(spawnWorker({ command: "check", agentDirectory, models: ["not-a-real-model"] }),
        { type: "result", success: false, error: "model", model: "not-a-real-model" });
});

function spawnWorker(request) {
    const processResult = spawnSync(process.execPath, [fileURLToPath(new URL("./worker.mjs", import.meta.url))],
    { input: JSON.stringify(request), encoding: "utf8", timeout: 15_000,
        env: { ...process.env, OPENAI_API_KEY: "not-a-real-api-key" } });
    assert.equal(processResult.status, 0);
    return JSON.parse(processResult.stdout);
}

test("missing OAuth and stored API keys are rejected even if an API key is in the environment", t => {
    const { agentDirectory } = fixture(t);
    const request = { command: "check", agentDirectory, models: ["gpt-test"] };
    for (const stored of [undefined, { openai: { type: "api_key", key: "!unexpected-command" } },
        { "openai-codex": { type: "oauth", access: "wrong-provider", refresh: "unused", expires: Date.now() } }]) {
        if (stored) fs.writeFileSync(path.join(agentDirectory, "auth.json"), JSON.stringify(stored));
        assert.deepEqual(spawnWorker(request), { type: "result", success: false, error: "auth" });
    }
});

test("a session executes its worktree tool then returns the final model message", async t => {
    const { cwd, agentDirectory } = fixture(t);
    fs.writeFileSync(path.join(agentDirectory, "auth.json"), JSON.stringify({
        openai: { type: "oauth", access: "inert", refresh: "inert", expires: Date.now() + 3600_000 },
    }));
    fs.writeFileSync(path.join(cwd, "status.txt"), "status=ready");
    const modelRuntime = await openModels(agentDirectory);
    const model = modelRuntime.getModels("openai")[0];
    modelRuntime.checkAuth = async () => ({ type: "oauth" });
    let calls = 0;
    // Stub the provider stream at the SDK boundary. No network or real credential is needed.
    modelRuntime.streamSimple = (_model, context) => {
        ++calls;
        if (calls === 2) {
            const toolResult = context.messages.findLast(message => message.role === "toolResult");
            assert.match(toolResult?.content[0].text, /status=ready/);
        }
        const message = {
            role: "assistant", api: model.api, provider: model.provider, model: model.id,
            responseId: String(calls), timestamp: Date.now(),
            stopReason: calls === 1 ? "toolUse" : "stop",
            usage: { input: 4, output: 2, cacheRead: 0, cacheWrite: 0, totalTokens: 6,
                cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, total: 0 } },
            content: calls === 1 ? [{ type: "toolCall", id: "first", name: "workspace_read", arguments: { path: "status.txt" } }]
                : [{ type: "text", text: '{"ready":true}' }],
        };
        return {
            async *[Symbol.asyncIterator]() {
                yield { type: "start", partial: message };
                if (calls === 2)
                    yield { type: "text_delta", contentIndex: 0, delta: message.content[0].text, partial: message };
                yield { type: "done", reason: message.stopReason, message };
            },
            async result() { return message; },
        };
    };

    const session = await createFactorySession({ modelRuntime, model, cwd, agentDirectory, profile: "read" });
    const output = [];
    const observer = observeSession(ev => output.push(ev));
    const unsubscribe = session.subscribe(observer.event);
    try {
        await session.prompt("Check status.txt");
        await session.waitForIdle();
        assert.equal(calls, 2, JSON.stringify(session.messages));
        assert.equal(observer.result(session.messages).finalText, '{"ready":true}');
        assert.equal(observer.result(session.messages).turns, 2);
        assert.ok(output.some(e => e.kind === "tool" && e.text === "workspace_read"));
    } finally {
        unsubscribe();
        session.dispose();
    }
});

test("only the final completed message is returned, and usage includes cache exactly once", () => {
    const output = [];
    const observer = observeSession(ev => output.push(ev));
    const first = { role: "assistant", responseId: "1", stopReason: "toolUse",
        usage: { input: 3, output: 4, cacheRead: 5, cacheWrite: 2, totalTokens: 14 }, content: [{ type: "text", text: "not the result" }] };
    const last = { role: "assistant", responseId: "2", stopReason: "stop",
        usage: { input: 10, output: 6, cacheRead: 20, cacheWrite: 0, totalTokens: 36 }, content: [{ type: "text", text: '{"approved":true}' }] };
    observer.event({ type: "message_update", assistantMessageEvent: { type: "text_delta", delta: "live" } });
    observer.event({ type: "tool_execution_start", toolName: "workspace_read", args: { path: "not logged" } });
    observer.event({ type: "message_end", message: first });
    observer.event({ type: "message_end", message: first });
    observer.event({ type: "message_end", message: last });
    assert.deepEqual(observer.result([first, last]), { success: true, finalText: '{"approved":true}',
        inputTokens: 40, outputTokens: 10, cacheReadTokens: 25, cacheWriteTokens: 2, turns: 2 });
    assert.equal(observer.result([first]).error, "incomplete");
    assert.equal(observer.result([{ ...last, stopReason: "length" }]).error, "incomplete");
    assert.deepEqual(output.map(e => e.text), ["live", "workspace_read"]);
});

test("a failed tool logs the reason the tool gave, on one bounded line", () => {
    const output = [];
    const observer = observeSession(ev => output.push(ev));
    const failed = text => observer.event({ type: "tool_execution_end", toolName: "workspace_edit", isError: true,
        result: { content: [{ type: "text", text }], details: {} } });
    failed("oldText must occur exactly once. Read the file and include enough surrounding text.");
    failed("first line\n  second line " + "x".repeat(600));
    observer.event({ type: "tool_execution_end", toolName: "workspace_read", isError: true, result: undefined });
    observer.event({ type: "tool_execution_end", toolName: "workspace_read", isError: false,
        result: { content: [{ type: "text", text: "not logged" }], details: {} } });
    assert.deepEqual(output.map(e => e.kind), ["error", "error", "error"]);
    assert.equal(output[0].text,
        "Tool could not complete the request: workspace_edit: oldText must occur exactly once. Read the file and include enough surrounding text.");
    assert.match(output[1].text, /^Tool could not complete the request: workspace_edit: first line second line x+…$/);
    assert.equal(output[1].text.length, "Tool could not complete the request: workspace_edit: ".length + 301);
    assert.equal(output[2].text, "Tool could not complete the request: workspace_read");
});

// A provider stream stub at the SDK boundary: fails `failures` times with `errorMessage`, then answers "done".
function flakyProvider(modelRuntime, model, failures, errorMessage) {
    const state = { calls: 0 };
    modelRuntime.checkAuth = async () => ({ type: "oauth" });
    modelRuntime.streamSimple = () => {
        const failed = ++state.calls <= failures;
        const message = {
            role: "assistant", api: model.api, provider: model.provider, model: model.id, timestamp: Date.now(),
            ...(failed ? { stopReason: "error", errorMessage, content: [] }
                : { responseId: String(state.calls), stopReason: "stop", content: [{ type: "text", text: "done" }] }),
            usage: { input: failed ? 0 : 4, output: failed ? 0 : 2, cacheRead: 0, cacheWrite: 0, totalTokens: failed ? 0 : 6,
                cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, total: 0 } },
        };
        return {
            async *[Symbol.asyncIterator]() {
                yield { type: "start", partial: message };
                yield failed ? { type: "error", reason: "error", error: message } : { type: "done", reason: "stop", message };
            },
            async result() { return message; },
        };
    };
    return state;
}

async function runFlaky(t, failures, errorMessage) {
    const { cwd, agentDirectory } = fixture(t);
    fs.writeFileSync(path.join(agentDirectory, "auth.json"), JSON.stringify({
        openai: { type: "oauth", access: "inert", refresh: "inert", expires: Date.now() + 3600_000 },
    }));
    const modelRuntime = await openModels(agentDirectory);
    const model = modelRuntime.getModels("openai")[0];
    const state = flakyProvider(modelRuntime, model, failures, errorMessage);
    const session = await createFactorySession({ modelRuntime, model, cwd, agentDirectory, profile: "none", retryBaseDelayMs: 1 });
    const output = [];
    const observer = observeSession(ev => output.push(ev));
    const unsubscribe = session.subscribe(observer.event);
    try {
        await session.prompt("Answer");
        await session.waitForIdle();
        return { calls: state.calls, result: observer.result(session.messages), errors: output.filter(e => e.kind === "error").map(e => e.text) };
    } finally {
        unsubscribe();
        session.dispose();
    }
}

test("a provider request that fails for a passing reason is run again, and each failure is logged", async t => {
    const run = await runFlaky(t, 2, "OpenAI API error (502): Bad Gateway");
    assert.equal(run.calls, 3);
    assert.deepEqual(run.result, { success: true, finalText: "done", inputTokens: 4, outputTokens: 2, cacheReadTokens: 0, cacheWriteTokens: 0, turns: 1 });
    assert.deepEqual(run.errors, [
        "OpenAI request failed, retry 1 of 3 in 0 s: OpenAI API error (502): Bad Gateway",
        "OpenAI request failed, retry 2 of 3 in 0 s: OpenAI API error (502): Bad Gateway",
    ]);
});

test("a provider request that keeps failing ends the step after three retries with the reason logged once", async t => {
    const run = await runFlaky(t, 99, "read ECONNRESET");
    assert.equal(run.calls, 4);
    assert.equal(run.result.error, "provider");
    assert.equal(run.errors.length, 4);
    assert.equal(run.errors.at(-1), "OpenAI request failed: read ECONNRESET");
});

test("a failure that a retry cannot cure is not run again", async t => {
    const run = await runFlaky(t, 99, "OpenAI API error (401): token_expired");
    assert.equal(run.calls, 1);
    assert.equal(run.result.error, "auth");
    assert.deepEqual(run.errors, ["OpenAI request failed: OpenAI API error (401): token_expired"]);
});

test("the logged provider reason is one bounded line without credentials, e-mail addresses or local paths", () => {
    assert.equal(providerFailure("OpenAI API error (502):\n  Bad Gateway"), "OpenAI API error (502): Bad Gateway");
    assert.equal(providerFailure("401 Authorization: Bearer abc.def-123 rejected"), "401 Authorization: Bearer <redacted> rejected");
    assert.equal(providerFailure("bad key sk-proj-abcdefgh12345678 for someone@example.com"), "bad key <redacted> for <email>");
    assert.equal(providerFailure("token eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJl expired"), "token <redacted> expired");
    assert.equal(providerFailure("ENOENT: C:\\Users\\someone\\auth.json and /home/someone/.pi/auth.json"), "ENOENT: <path> and <path>");
    assert.equal(providerFailure("opaque " + "a".repeat(64)), "opaque <redacted>");
    assert.equal(providerFailure("request req_0123456789abcdef failed"), "request req_0123456789abcdef failed");
    assert.equal(providerFailure("x".repeat(20) + " " + "y ".repeat(400)).length, 301);
    assert.equal(providerFailure(undefined), "");
});

test("rate limits are distinct from authentication and exhausted quota", () => {
    assert.deepEqual(classifyFailure('OpenAI API error (429): {"code":"rate_limit_exceeded","retry_after":60}', 0),
        { error: "rate-limit", limitResetsAt: "1970-01-01T00:01:00.000Z" });
    assert.deepEqual(classifyFailure("OpenAI API error (429): insufficient_quota"), { error: "quota" });
    assert.deepEqual(classifyFailure("OpenAI API error (401): expired"), { error: "auth" });
    assert.deepEqual(classifyFailure("OpenAI API error (429): subscription_sharing_workplace_individual_usage_limit_exceeded"), { error: "quota" });
    assert.deepEqual(classifyFailure("OpenAI API error (404): model_not_found"), { error: "model" });
});
