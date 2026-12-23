import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import { createServer } from "node:http";
import childProcess from "node:child_process";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { test } from "node:test";
import { EventEmitter, once } from "node:events";
import { startActivity } from "./activity.mjs";
import { startRequestInactivity } from "./request-inactivity.mjs";
import { classifyFailure, observeSession, providerFailure } from "./events.mjs";
import { createFactorySession, oauthCredentials, openLocalModels, openModels } from "./session.mjs";
import { createWorkspace, workspaceTools } from "./workspace.mjs";

function supportsRequestInactivity(model) {
    return model?.provider === "openai" && model?.api === "openai-responses";
}

function fixture(t) {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), "cfactory-pi-"));
    t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
    const cwd = path.join(dir, "worktree");
    const agentDirectory = path.join(dir, "factory", "agent");
    fs.mkdirSync(cwd);
    fs.mkdirSync(agentDirectory, { recursive: true });
    return { dir, cwd, agentDirectory };
}

test("edit provenance keeps the session original, drops reverts and excludes carry-over", t => {
    const { cwd } = fixture(t);
    fs.writeFileSync(path.join(cwd, "OwnedTests.cs"), "original");
    const workspace = createWorkspace(cwd);
    workspace.edit("OwnedTests.cs", "original", "first");
    const first = workspace.changes()[0];
    workspace.edit("OwnedTests.cs", "first", "second");
    assert.equal(workspace.changes()[0].original, first.original);
    assert.notEqual(workspace.changes()[0].current, first.current);
    assert.deepEqual(createWorkspace(cwd).changes(), []);
    workspace.write("OwnedTests.cs", "original");
    assert.deepEqual(workspace.changes(), []);
    workspace.write("NewTests.cs", "new");
    assert.equal(workspace.changes()[0].original, null);
});

test("existing test sources resist blind replacement and destructive edits before truncation", async t => {
    const { cwd } = fixture(t);
    const tools = workspaceTools("edit", cwd);
    const write = tools.find(t => t.name === "workspace_write");
    const edit = tools.find(t => t.name === "workspace_edit");
    for (const name of ["tests/Unit/Checks.cs", "src/LookupTests.cs", "src/worker.test.mjs", "specs/Feature.ts", "src/test_order.py"]) {
        const file = path.join(cwd, name);
        fs.mkdirSync(path.dirname(file), { recursive: true });
        const original = "assert(value);\n".repeat(40);
        fs.writeFileSync(file, original);
        for (const content of ["", " \r\n", "// replaced", "a".repeat(800)]) {
            const result = await write.execute("w", { path: name, content });
            assert.equal(result.details.outcome, "edit-denied");
            assert.equal(fs.readFileSync(file, "utf8"), original);
        }
        for (const newText of ["", "\r\n", "// stub"]) {
            const result = await edit.execute("e", { path: name, oldText: original, newText });
            assert.equal(result.details.outcome, "edit-denied");
            assert.equal(fs.readFileSync(file, "utf8"), original);
        }
    }
    const w = createWorkspace(cwd);
    const name = "tests/Unit/Checks.cs";
    const current = fs.readFileSync(path.join(cwd, name), "utf8");
    assert.throws(() => w.write(name, ""), /workspace_edit/);
    assert.deepEqual(w.changes(), []);
    const shorter = current.slice(0, current.length * 0.75);
    w.edit(name, current, shorter);
    assert.throws(() => w.edit(name, shorter, current.slice(0, current.length * 0.4)), /truncate/);
    assert.equal(fs.readFileSync(path.join(cwd, name), "utf8"), shorter);
    w.write(name, current);
    assert.deepEqual(w.changes(), []);
});

test("factory_check sends internal edits without exposing a model provenance parameter", async t => {
    const { cwd } = fixture(t);
    const calls = [];
    const tools = workspaceTools("edit", cwd, undefined, (...args) => { calls.push(args); return "ok"; });
    await tools.find(t => t.name === "workspace_write").execute("1", { path: "OwnedTests.cs", content: "class OwnedTests {}" });
    const check = tools.find(t => t.name === "factory_check");
    await check.execute("2", { name: "changed" });
    assert.equal(calls[0][2][0].path, "OwnedTests.cs");
    assert.equal(calls[0][2][0].current.length, 64);
    assert.equal(check.parameters.properties.changes, undefined);
    await assert.rejects(() => check.execute("3", { name: "changed", changes: [] }), /configured check/);
});

test("provenance overflow fails closed", t => {
    const { cwd } = fixture(t);
    const workspace = createWorkspace(cwd);
    for (let i = 0; i < 129; i++) workspace.write(`File${i}.cs`, "text");
    assert.equal(workspace.changes(), null);
});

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

test("a multi-line edit written with LF endings matches a CRLF file and keeps its CRLF endings", t => {
    const { cwd } = fixture(t);
    const file = path.join(cwd, "Tests.cs");
    fs.writeFileSync(file, "class T\r\n{\r\n    void A() {}\r\n    void B() {}\r\n}\r\n");
    const workspace = createWorkspace(cwd);
    workspace.edit("Tests.cs", "    void A() {}\n    void B() {}\n", "    void A() {}\n    void B() {}\n    void C() {}\n");
    assert.equal(fs.readFileSync(file, "utf8"), "class T\r\n{\r\n    void A() {}\r\n    void B() {}\r\n    void C() {}\r\n}\r\n");
    // Exact CRLF text still matches as written.
    workspace.edit("Tests.cs", "void C() {}\r\n}", "void D() {}\r\n}");
    assert.equal(fs.readFileSync(file, "utf8"), "class T\r\n{\r\n    void A() {}\r\n    void B() {}\r\n    void D() {}\r\n}\r\n");
});

test("a line-ending-tolerant edit still requires exactly one occurrence", t => {
    const { cwd } = fixture(t);
    const file = path.join(cwd, "Twice.cs");
    const original = "a\r\nb\r\na\r\nb\r\n";
    fs.writeFileSync(file, original);
    const workspace = createWorkspace(cwd);
    assert.throws(() => workspace.edit("Twice.cs", "a\nb", "c\nd"), /exactly once/);
    assert.throws(() => workspace.edit("Twice.cs", "x\ny", "c\nd"), /exactly once/);
    assert.equal(fs.readFileSync(file, "utf8"), original);
});

test("an LF file is edited exactly as before", t => {
    const { cwd } = fixture(t);
    const file = path.join(cwd, "Lf.cs");
    fs.writeFileSync(file, "one\ntwo\nthree\n");
    createWorkspace(cwd).edit("Lf.cs", "one\ntwo\n", "one\n2\n");
    assert.equal(fs.readFileSync(file, "utf8"), "one\n2\nthree\n");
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

test("search selects files, recursively searches directories and reports valid misses", async t => {
    const { cwd } = fixture(t);
    fs.mkdirSync(path.join(cwd, "src", "nested"), { recursive: true });
    fs.mkdirSync(path.join(cwd, "src", "node_modules"));
    fs.writeFileSync(path.join(cwd, "src", "a.txt"), "first\nA.B\naxb");
    fs.writeFileSync(path.join(cwd, "src", "sibling.txt"), "A.B");
    fs.writeFileSync(path.join(cwd, "src", "nested", "hit.txt"), "A.B");
    fs.writeFileSync(path.join(cwd, "src", "node_modules", "skip.txt"), "A.B");
    fs.writeFileSync(path.join(cwd, "outside.txt"), "A.B");
    const workspace = createWorkspace(cwd);
    assert.equal(workspace.search("a.b", "src/a.txt"), "src/a.txt:2: A.B");
    const directory = workspace.search("a.b", "src").split("\n").sort();
    assert.deepEqual(directory, ["src/a.txt:2: A.B", "src/nested/hit.txt:1: A.B", "src/sibling.txt:1: A.B"].sort());
    assert.deepEqual(workspace.search("a.b").split("\n").sort(), workspace.search("a.b", ".").split("\n").sort());
    assert.ok(workspace.search("a.b").includes("outside.txt:1: A.B"));
    const tool = workspaceTools("read", cwd).find(t => t.name === "workspace_search");
    for (const name of ["src/a.txt", "src"]) {
        assert.equal(workspace.search("absent", name), "");
        assert.equal((await tool.execute("id", { query: "absent", path: name })).content[0].text, "(no matches)");
    }
    assert.equal((await tool.execute("id", { query: "a.b", path: "src/a.txt" })).content[0].text, "src/a.txt:2: A.B");
    const missing = await tool.execute("id", { query: "x", path: "missing" });
    assert.equal(missing.isError, true);
    assert.match(missing.content[0].text, /Path does not exist/);
    await assert.rejects(tool.execute("id", { query: "x", path: ".git" }), /not an allowed/);
});

test("root searches reject a file replacing the worktree directory", async t => {
    const { dir, cwd } = fixture(t);
    const workspace = createWorkspace(cwd);
    const tool = workspaceTools("read", cwd).find(t => t.name === "workspace_search");
    fs.renameSync(cwd, path.join(dir, "moved"));
    fs.writeFileSync(cwd, "replacement secret");
    assert.throws(() => workspace.search("secret"));
    assert.throws(() => workspace.search("secret", "."));
    await assert.rejects(tool.execute("id", { query: "secret" }), /directory is required/i);
    await assert.rejects(tool.execute("id", { query: "secret", path: "." }), /directory is required/i);
    fs.unlinkSync(cwd);
    await assert.rejects(tool.execute("id", { query: "secret" }), /does not exist/i);
    fs.symlinkSync(path.join(dir, "moved"), cwd, process.platform === "win32" ? "junction" : "dir");
    for (const args of [{}, { path: "." }])
        await assert.rejects(tool.execute("id", { query: "secret", ...args }), /links.*not allowed/i);
});

test("search rejects a named directory replaced after classification", async t => {
    const { cwd, dir } = fixture(t);
    const folder = path.join(fs.realpathSync.native(cwd), "folder");
    const outside = path.join(dir, "outside");
    fs.mkdirSync(folder);
    fs.mkdirSync(outside);
    const tool = workspaceTools("read", cwd).find(t => t.name === "workspace_search");
    const original = fs.statSync;
    let replaced = false;
    const mock = t.mock.method(fs, "statSync", function (name, ...args) {
        const result = original.call(this, name, ...args);
        if (name === folder && !replaced) {
            replaced = true;
            fs.renameSync(folder, path.join(cwd, "moved"));
            fs.symlinkSync(outside, folder, process.platform === "win32" ? "junction" : "dir");
        }
        return result;
    });
    try {
        await assert.rejects(tool.execute("id", { query: "absent", path: "folder" }), /links.*not allowed|search root changed/i);
        assert.ok(replaced);
    } finally { mock.mock.restore(); }
});

test("search reports safe requested-root failures through the tool", async t => {
    const { cwd } = fixture(t);
    fs.mkdirSync(path.join(cwd, "folder"));
    fs.writeFileSync(path.join(cwd, "file"), "contents-secret");
    const canonical = fs.realpathSync.native(cwd);
    const tool = workspaceTools("read", cwd).find(t => t.name === "workspace_search");
    async function rejects(args, expected) {
        await assert.rejects(tool.execute("id", { query: "contents-secret", ...args }), error => {
            assert.match(error.message, expected);
            for (const secret of [cwd, canonical, "native-secret", "contents-secret"])
                assert.ok(!error.message.includes(secret), error.message);
            assert.notEqual(error.message, "Could not complete the worktree operation.");
            return true;
        });
    }
    const missing = await tool.execute("id", { query: "contents-secret", path: "missing-private-path" });
    assert.deepEqual(missing, { isError: true, content: [{ type: "text", text: "Path does not exist." }], details: { outcome: "lookup-miss" } });
    await rejects({ path: ".git" }, /not an allowed/i);
    await rejects({ path: "file/child" }, /non-directory parent/i);
    for (const [method, target, arg] of [["openSync", "file", "file"], ["opendirSync", "folder", "folder"], ["statSync", "file", "file"], ["lstatSync", "folder", "folder"]]) {
        const original = fs[method];
        let calls = 0;
        const mock = t.mock.method(fs, method, function (name, ...args) {
            if (name === path.join(canonical, target)) {
                calls++;
                throw Object.assign(new Error(`native-secret ${cwd} contents-secret`), { code: "EACCES" });
            }
            return original.call(this, name, ...args);
        });
        try {
            await rejects({ path: arg }, /cannot access.*check.*readability/i);
            assert.ok(calls > 0, `${method} stub was not reached`);
        } finally { mock.mock.restore(); }
    }
    for (const [code, expected] of [["ENOENT", /does not exist/i], ["ENOTDIR", /directory is required/i]]) {
        const original = fs.opendirSync;
        let calls = 0;
        const mock = t.mock.method(fs, "opendirSync", function (name, ...args) {
            if (name === path.join(canonical, "folder")) {
                calls++;
                throw Object.assign(new Error(`native-secret ${cwd} contents-secret`), { code });
            }
            return original.call(this, name, ...args);
        });
        try {
            await rejects({ path: "folder" }, expected);
            assert.ok(calls > 0);
        } finally { mock.mock.restore(); }
    }
});

test("search probes only starting directory traversal and tolerates a long probe path", { skip: process.platform === "win32" }, async t => {
    const { cwd } = fixture(t);
    fs.mkdirSync(path.join(cwd, "folder"));
    const canonical = fs.realpathSync.native(cwd);
    const workspace = createWorkspace(cwd);
    const tools = workspaceTools("read", cwd);
    const search = tools.find(t => t.name === "workspace_search");
    const list = tools.find(t => t.name === "workspace_list");
    const original = fs.statSync;
    let mode = "success";
    const probes = [];
    const spawn = childProcess.spawnSync;
    t.mock.method(childProcess, "spawnSync", (...args) => mode === "denied-fallback"
        ? { error: Object.assign(new Error("denied"), { code: "EACCES" }) } : spawn(...args));
    const mock = t.mock.method(fs, "statSync", function (name, ...args) {
        if (typeof name === "string" && name.endsWith("/.")) {
            if (/^\/(?:proc\/self\/fd|dev\/fd)\/\d+\/\.$/.test(name)) {
                throw Object.assign(new Error("descriptor filesystem unavailable"), { code: "ENOENT" });
            } else {
                probes.push(name);
                if (mode !== "success") throw Object.assign(new Error(`native-secret ${cwd}`), { code: mode === "denied-fallback" ? "ENAMETOOLONG" : mode });
            }
        }
        return original.call(this, name, ...args);
    });
    try {
        for (const [args, target] of [[{ path: "folder" }, path.join(canonical, "folder")], [{}, canonical], [{ path: "." }, canonical]]) {
            for (mode of ["success", "ENAMETOOLONG", "EACCES"]) {
                probes.length = 0;
                if (mode === "EACCES") {
                    await assert.rejects(search.execute("id", { query: "absent", ...args }), error => {
                        assert.match(error.message, /cannot access.*check.*readability/i);
                        assert.ok(!error.message.includes(cwd) && !error.message.includes("native-secret"));
                        return true;
                    });
                } else {
                    assert.equal((await search.execute("id", { query: "absent", ...args })).content[0].text, "(no matches)");
                }
                assert.deepEqual(probes, [target + "/."]);
            }
        }
        mode = "denied-fallback";
        await assert.rejects(search.execute("id", { query: "absent", path: "folder" }), error => {
            assert.match(error.message, /cannot access.*readability/i);
            assert.ok(!error.message.includes(cwd) && !error.message.includes("native-secret"));
            return true;
        });
        probes.length = 0;
        await list.execute("id", { recursive: true });
        assert.deepEqual(probes, []);
        mode = "success";
        assert.equal(workspace.search("absent", "folder"), "");
    } finally { mock.mock.restore(); }

    const open = fs.opendirSync;
    const openMock = t.mock.method(fs, "opendirSync", function (name, ...args) {
        if (name === path.join(canonical, "folder"))
            throw Object.assign(new Error(`native-secret ${cwd}`), { code: "ENAMETOOLONG" });
        return open.call(this, name, ...args);
    });
    try {
        await assert.rejects(search.execute("id", { query: "absent", path: "folder" }), /cannot access.*readability/i);
    } finally { openMock.mock.restore(); }
});

test("search distinguishes root stream failures from child lookup failures", async t => {
    const { cwd } = fixture(t);
    fs.mkdirSync(path.join(cwd, "folder"));
    const root = path.join(fs.realpathSync.native(cwd), "folder");
    const search = workspaceTools("read", cwd).find(t => t.name === "workspace_search");
    const original = fs.opendirSync;
    let failure;
    let closed = 0;
    const mock = t.mock.method(fs, "opendirSync", function (name, ...args) {
        const directory = original.call(this, name, ...args);
        if (name !== root) return directory;
        return {
            readSync() { throw failure; },
            closeSync() { closed++; directory.closeSync(); },
        };
    });
    try {
        for (const [code, syscall, errorPath, expected] of [
            ["EACCES", "scandir", root, /cannot access.*check.*readability/i],
            ["EACCES", "readdir", root, /cannot access.*check.*readability/i],
            ["EACCES", "readdir", undefined, /cannot access.*check.*readability/i],
            ["EACCES", "scandir", path.join(root, "child-secret"), /^Could not complete the worktree operation\.$/],
            ["ENOENT", "lstat", path.join(root, "child-secret"), /^Could not complete the worktree operation\.$/],
            ["ENOENT", undefined, undefined, /^Could not complete the worktree operation\.$/],
        ]) {
            failure = Object.assign(new Error(`native-secret ${cwd} child-secret`), { code, syscall, path: errorPath });
            await assert.rejects(search.execute("id", { query: "x", path: "folder" }), error => {
                assert.match(error.message, expected);
                assert.doesNotMatch(error.message, /native-secret|child-secret/);
                assert.ok(!error.message.includes(cwd));
                return true;
            });
        }
        assert.equal(closed, 6);
        assert.ok(fs.statSync(root).isDirectory());
    } finally { mock.mock.restore(); }
});

test("file search rejects a parent replaced during open before reading", { skip: process.platform === "win32" }, t => {
    const { dir, cwd } = fixture(t);
    fs.mkdirSync(path.join(cwd, "folder"));
    fs.mkdirSync(path.join(dir, "outside"));
    fs.writeFileSync(path.join(cwd, "folder", "file"), "inside");
    fs.writeFileSync(path.join(dir, "outside", "file"), "outside secret");
    const workspace = createWorkspace(cwd);
    let openFlags;
    const original = fs.openSync;
    const mock = t.mock.method(fs, "openSync", function (name, flags, ...args) {
        if (name === path.join(fs.realpathSync.native(cwd), "folder", "file")) {
            openFlags = flags;
            fs.renameSync(path.join(cwd, "folder"), path.join(cwd, "moved"));
            fs.symlinkSync(path.join(dir, "outside"), path.join(cwd, "folder"));
        }
        return original.call(this, name, flags, ...args);
    });
    try {
        assert.throws(() => workspace.search("secret", "folder/file"), /Search target changed|Links and special files/);
        assert.ok(openFlags & fs.constants.O_NONBLOCK);
    }
    finally { mock.mock.restore(); }
});

test("explicit search checks opened file identity before reading on every platform", async t => {
    const { cwd } = fixture(t);
    fs.writeFileSync(path.join(cwd, "target"), "sample");
    const search = workspaceTools("read", cwd).find(tool => tool.name === "workspace_search");
    const fstat = fs.fstatSync;
    t.mock.method(fs, "fstatSync", (...args) => {
        const stats = fstat(...args);
        if (typeof stats.ino === "bigint") stats.ino += 1n;
        return stats;
    });
    const read = t.mock.method(fs, "readSync");
    await assert.rejects(search.execute("id", { query: "sample", path: "target" }), /Search target changed/);
    assert.equal(read.mock.callCount(), 0);
});

test("explicit file search retains text restrictions and output limits", t => {
    const { dir, cwd } = fixture(t);
    const workspace = createWorkspace(cwd);
    fs.writeFileSync(path.join(dir, "outside"), "secret");
    fs.linkSync(path.join(dir, "outside"), path.join(cwd, "hardlink"));
    fs.symlinkSync(dir, path.join(cwd, "escape"), process.platform === "win32" ? "junction" : "dir");
    fs.writeFileSync(path.join(cwd, ".env"), "secret");
    fs.writeFileSync(path.join(cwd, "binary"), Buffer.from([0xff]));
    fs.writeFileSync(path.join(cwd, "nultext"), "secret\0text");
    fs.writeFileSync(path.join(cwd, "large"), Buffer.alloc(2 * 1024 * 1024 + 1, 65));
    for (const name of ["../outside", "escape/outside", "hardlink", ".env", "binary", "nultext", "large"])
        assert.throws(() => workspace.search("secret", name), undefined, name);
    fs.writeFileSync(path.join(cwd, "hits"), Array(101).fill("match " + "x".repeat(500)).join("\n"));
    const result = workspace.search("match", "hits");
    assert.ok(result.endsWith("\n[output truncated]"));
    assert.equal(result.split("\n")[0], "hits:1: " + ("match " + "x".repeat(500)).slice(0, 400));
    fs.writeFileSync(path.join(cwd, "hits"), Array(101).fill("match").join("\n"));
    const limited = workspace.search("match", "hits");
    assert.equal(limited.split("\n").length, 101);
    assert.ok(limited.endsWith("hits:100: match\n[search limited]"));
});

test("factory_check exists only for edit with a host callback and returns its diagnostic", async t => {
    const { cwd } = fixture(t);
    const calls = [];
    const diagnostic = "unit: failed\nregression failed";
    const check = async (name, filter) => { calls.push([name, filter]); return diagnostic; };
    for (const [profile, callback] of [["read", check], ["none", check], ["edit", undefined]])
        assert.ok(!workspaceTools(profile, cwd, undefined, callback).some(t => t.name === "factory_check"));
    const tools = workspaceTools("edit", cwd, undefined, check);
    assert.deepEqual(tools.map(t => t.name), ["workspace_read", "workspace_list", "workspace_search",
        "workspace_edit", "workspace_write", "factory_check"]);
    const tool = tools.find(t => t.name === "factory_check");
    const filters = [undefined, "FullyQualifiedName~Suite.New_Regression2", "FullyQualifiedName=Suite.New_Regression2"];
    for (const filter of filters) {
        const input = filter === undefined ? { name: "unit" } : { name: "unit", filter };
        assert.equal((await tool.execute("id", input)).content[0].text, diagnostic);
    }
    for (const input of [{}, { name: "unit", project: "Other.csproj" }, { name: "unit", args: [] }])
        await assert.rejects(() => tool.execute("id", input), /configured check name/);
    for (const filter of [undefined, null, 2, "", "FullyQualifiedName~", "FullyQualifiedName=Extra\n",
        "FullyQualifiedName=One|FullyQualifiedName=Two", "FullyQualifiedName=" + "A".repeat(238)])
        await assert.rejects(() => tool.execute("id", { name: "unit", filter }), /Use FullyQualifiedName/);
    assert.deepEqual(calls, filters.map(filter => ["unit", filter]));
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
    const expected = spawnWorker({ command: "check", agentDirectory, models: [model.id], localProvider: null });
    assert.deepEqual(expected, { type: "result", success: true });
    assert.deepEqual(spawnWorker({ command: "check", agentDirectory, models: ["not-a-real-model"] }),
        { type: "result", success: false, error: "model", model: "not-a-real-model" });
});

test("production OAuth session sends the stored access token through the real Responses transport", { timeout: 10000 }, async t => {
    const { cwd, agentDirectory } = fixture(t);
    const access = "synthetic-oauth-access";
    fs.writeFileSync(path.join(agentDirectory, "auth.json"), JSON.stringify({
        openai: { type: "oauth", access, refresh: "synthetic-refresh", expires: Date.now() + 3600_000 },
    }));
    const requests = [];
    let controller;
    const streamReady = new Promise(resolve => { controller = resolve; });
    const originalFetch = globalThis.fetch;
    // All provider fetches terminate here, regardless of destination.
    globalThis.fetch = async (input, init) => {
        const request = new Request(input, init);
        requests.push({ url: request.url, authorization: request.headers.get("authorization"),
            body: await request.json() });
        const item = { id: "msg_test", type: "message", role: "assistant", status: "completed",
            content: [{ type: "output_text", text: "Synthetic response", annotations: [] }] };
        const events = [
            { type: "response.created", response: { id: "resp_test" } },
            { type: "response.output_item.added", output_index: 0, item: { ...item, content: [] } },
            { type: "response.output_text.delta", output_index: 0, delta: "Synthetic response" },
            { type: "response.output_item.done", output_index: 0, item },
            { type: "response.completed", response: { id: "resp_test", status: "completed", output: [item],
                usage: { input_tokens: 4, output_tokens: 2, total_tokens: 6 } } },
        ];
        const encoder = new TextEncoder();
        return new Response(new ReadableStream({ start(stream) {
            stream.enqueue(encoder.encode(`data: ${JSON.stringify(events[0])}\n\n`));
            controller(() => {
                stream.enqueue(encoder.encode(events.slice(1).map(event => `data: ${JSON.stringify(event)}\n\n`).join("") + "data: [DONE]\n\n"));
                stream.close();
            });
        } }), { status: 200, headers: { "content-type": "text/event-stream" } });
    };
    t.after(() => { globalThis.fetch = originalFetch; });
    const modelRuntime = await openModels(agentDirectory);
    const model = modelRuntime.getModels("openai").find(candidate => candidate.api === "openai-responses");
    assert.ok(model, "pinned SDK must offer an OpenAI Responses model");
    const session = await createFactorySession({ modelRuntime, model, cwd, agentDirectory, profile: "none" });
    const activity = [];
    let time = 0, firstProgress;
    const progress = new Promise(resolve => { firstProgress = resolve; });
    const stop = startActivity(session, modelRuntime, 15, record => {
        activity.push(record);
        if (record.signal === "progress") firstProgress();
    }, () => time += 300);
    try {
        const prompt = session.prompt("Synthetic prompt", { expandPromptTemplates: false });
        const finishStream = await streamReady;
        await progress;
        assert.equal(requests.length, 1);
        assert.deepEqual(activity.map(record => [record.signal, record.phase]), [["phase", "waiting"], ["progress", "streaming"]]);
        // Only response.created has arrived: this progress cannot be a text delta.
        finishStream();
        await prompt;
        await session.waitForIdle();
        assert.equal(requests.length, 1);
        assert.equal(requests[0].url, "https://api.openai.com/v1/responses");
        assert.equal(requests[0].authorization, `Bearer ${access}`);
        assert.equal(requests[0].body.model, model.id);
        assert.equal(requests[0].body.stream, true);
        assert.match(JSON.stringify(requests[0].body.input), /Synthetic prompt/);
        const last = session.messages.at(-1);
        assert.equal(last.role, "assistant");
        assert.equal(last.stopReason, "stop");
        assert.equal(last.content.find(part => part.type === "text")?.text, "Synthetic response");
        assert.ok(activity.filter(record => record.signal === "progress").length > 1);
    } finally {
        stop();
        session.dispose();
        await modelRuntime.settleCredentialWrites();
    }
});

test("production OAuth session abort reaches an outstanding Responses transport", { timeout: 10000 }, async t => {
    const { cwd, agentDirectory } = fixture(t);
    fs.writeFileSync(path.join(agentDirectory, "auth.json"), JSON.stringify({
        openai: { type: "oauth", access: "synthetic-access", refresh: "synthetic-refresh", expires: Date.now() + 3600_000 },
    }));
    let dispatches = 0, aborted = false, dispatched;
    const pending = new Promise(resolve => { dispatched = resolve; });
    const originalFetch = globalThis.fetch;
    globalThis.fetch = (_input, init) => {
        dispatches++;
        const signal = init.signal;
        dispatched(signal);
        return new Promise((_resolve, reject) => {
            const abort = () => { aborted = true; reject(Object.assign(new Error("aborted"), { name: "AbortError" })); };
            if (signal.aborted) abort();
            else signal.addEventListener("abort", abort, { once: true });
        });
    };
    t.after(() => { globalThis.fetch = originalFetch; });
    const modelRuntime = await openModels(agentDirectory);
    const model = modelRuntime.getModels("openai").find(candidate => candidate.api === "openai-responses");
    assert.ok(model);
    const session = await createFactorySession({ modelRuntime, model, cwd, agentDirectory, profile: "none" });
    const records = [];
    const stop = startActivity(session, modelRuntime, 15, record => records.push(record));
    try {
        const prompt = session.prompt("Synthetic prompt", { expandPromptTemplates: false });
        const signal = await pending;
        assert.equal(dispatches, 1);
        assert.equal(signal.aborted, false);
        assert.ok(records.some(record => record.phase === "waiting"));
        await session.abort();
        await prompt;
        await session.waitForIdle();
        assert.equal(signal.aborted, true);
        assert.equal(aborted, true);
        assert.equal(dispatches, 1);
        assert.equal(session.messages.at(-1).stopReason, "aborted");
    } finally {
        stop();
        session.dispose();
        await modelRuntime.settleCredentialWrites();
    }
});

test("request-inactivity: real Responses session transport times out, resets, cancels and disposes", { timeout: 10000 }, async t => {
    const { cwd, agentDirectory } = fixture(t);
    fs.writeFileSync(path.join(agentDirectory, "auth.json"), JSON.stringify({
        openai: { type: "oauth", access: "synthetic-access", refresh: "synthetic-refresh", expires: Date.now() + 3600_000 },
    }));
    const originalFetch = globalThis.fetch;
    t.after(() => { globalThis.fetch = originalFetch; });
    const runtime = await openModels(agentDirectory);
    const model = runtime.getModels("openai").find(candidate => candidate.api === "openai-responses");
    assert.ok(model);
    try {
        for (const scenario of ["pre-response", "midstream", "cancel", "dispose"]) {
            let now = 0, id = 0;
            const timers = new Map();
            const clock = {
                now: () => now,
                setTimeout(fn, delay) { const key = ++id; timers.set(key, { fn, at: now + delay }); return key; },
                clearTimeout(key) { timers.delete(key); },
                advance(ms) {
                    const end = now + ms;
                    for (;;) {
                        const next = [...timers.entries()].sort((a, b) => a[1].at - b[1].at)[0];
                        if (!next || next[1].at > end) break;
                        timers.delete(next[0]); now = next[1].at; next[1].fn();
                    }
                    now = end;
                },
            };
            let dispatched, gotProgress, transportAborts = 0, dispatchCount = 0;
            const pending = new Promise(resolve => { dispatched = resolve; });
            const progress = new Promise(resolve => { gotProgress = resolve; });
            globalThis.fetch = (_input, init) => {
                dispatchCount++;
                const signal = init.signal;
                if (scenario === "midstream") {
                    return Promise.resolve(new Response(new ReadableStream({ start(stream) {
                        signal.addEventListener("abort", () => {
                            transportAborts++;
                            stream.error(Object.assign(new Error("aborted"), { name: "AbortError" }));
                        }, { once: true });
                        stream.enqueue(new TextEncoder().encode('data: {"type":"response.created","response":{"id":"resp_test"}}\n\n'));
                        dispatched(signal);
                    } }), { status: 200, headers: { "content-type": "text/event-stream" } }));
                }
                dispatched(signal);
                return new Promise((_resolve, reject) => {
                    const abort = () => { transportAborts++; reject(Object.assign(new Error("aborted"), { name: "AbortError" })); };
                    if (signal.aborted) abort(); else signal.addEventListener("abort", abort, { once: true });
                });
            };
            const session = await createFactorySession({ modelRuntime: runtime, model, cwd, agentDirectory, profile: "none" });
            const original = runtime.streamSimple;
            let lifecycle, removeAbortListener = () => {};
            // Test-only composition at the same per-request SDK boundary used by activity.mjs.
            runtime.streamSimple = function(requestModel, context, options) {
                const controller = new AbortController();
                lifecycle = startRequestInactivity({ timeoutMs: 100, supported: supportsRequestInactivity(requestModel), controller, clock });
                const onAbort = () => controller.abort();
                if (options?.signal?.aborted) onAbort();
                else options?.signal?.addEventListener("abort", onAbort, { once: true });
                removeAbortListener = () => options?.signal?.removeEventListener("abort", onAbort);
                const signal = options?.signal ? AbortSignal.any([options.signal, controller.signal]) : controller.signal;
                return original.call(this, requestModel, context, { ...options, signal, onProviderStreamEvent(event, ...args) {
                    if (event?.type === "response.created") { lifecycle.progress(); gotProgress(); }
                    return options?.onProviderStreamEvent?.(event, ...args);
                } });
            };
            let heartbeat;
            const intervalMock = t.mock.method(globalThis, "setInterval", fn => { heartbeat = fn; return 12345; });
            const clearMock = t.mock.method(globalThis, "clearInterval", () => {});
            const activity = [];
            const stopActivity = startActivity(session, runtime, 1, record => activity.push(record), () => clock.now());
            const unsubscribe = session.subscribe(event => {
                if (event.type === "message_end" && event.message?.role === "assistant") {
                    lifecycle?.complete();
                    removeAbortListener();
                }
            });
            try {
                const prompt = session.prompt("Synthetic prompt", { expandPromptTemplates: false });
                const signal = await pending;
                assert.equal(dispatchCount, 1);
                assert.equal(lifecycle.state, "active");
                if (scenario === "midstream") {
                    clock.advance(90);
                    heartbeat();
                    heartbeat();
                    assert.equal(activity.filter(record => record.signal === "heartbeat").length, 2);
                    await progress;
                    clock.advance(10);
                    assert.equal(signal.aborted, false, "provider progress reset the request deadline");
                    clock.advance(90);
                } else if (scenario === "pre-response") {
                    clock.advance(90);
                    heartbeat();
                    heartbeat();
                    assert.equal(activity.filter(record => record.signal === "heartbeat").length, 2);
                    clock.advance(10);
                }
                else if (scenario === "cancel") await session.abort();
                else {
                    assert.equal(lifecycle.dispose(), true);
                    removeAbortListener();
                    clock.advance(1000);
                    assert.equal(signal.aborted, false);
                    assert.equal(timers.size, 0);
                    await session.abort();
                }
                await prompt;
                await session.waitForIdle();
                assert.equal(signal.aborted, true);
                assert.equal(transportAborts, 1);
                assert.equal(dispatchCount, 1);
                assert.equal(lifecycle.state, scenario === "dispose" ? "disposed" : scenario === "cancel" ? "aborted" : "timed-out");
                assert.equal(timers.size, 0);
                assert.equal(session.messages.at(-1).stopReason, "aborted");
            } finally {
                stopActivity();
                intervalMock.mock.restore();
                clearMock.mock.restore();
                unsubscribe();
                removeAbortListener();
                lifecycle?.dispose();
                runtime.streamSimple = original;
                session.dispose();
            }
        }
    } finally { await runtime.settleCredentialWrites(); }
});

test("request-inactivity: composed Responses completion and error isolate requests", { timeout: 10000 }, async t => {
    const { cwd, agentDirectory } = fixture(t);
    fs.writeFileSync(path.join(agentDirectory, "auth.json"), JSON.stringify({
        openai: { type: "oauth", access: "synthetic-access", refresh: "synthetic-refresh", expires: Date.now() + 3600_000 },
    }));
    const originalFetch = globalThis.fetch;
    t.after(() => { globalThis.fetch = originalFetch; });
    const runtime = await openModels(agentDirectory);
    const model = runtime.getModels("openai").find(candidate => candidate.api === "openai-responses");
    assert.ok(model);
    try {
        for (const outcome of ["success", "error"]) {
            let now = 0, id = 0;
            const timers = new Map(), callbacks = [];
            const clock = {
                now: () => now,
                setTimeout(fn, delay) { const key = ++id; timers.set(key, { fn, at: now + delay }); callbacks.push(fn); return key; },
                clearTimeout(key) { timers.delete(key); },
                advance(ms) {
                    const end = now + ms;
                    for (;;) {
                        const next = [...timers.entries()].sort((a, b) => a[1].at - b[1].at)[0];
                        if (!next || next[1].at > end) break;
                        timers.delete(next[0]); now = next[1].at; next[1].fn();
                    }
                    now = end;
                },
            };
            let dispatchCount = 0, secondDispatch;
            const secondReady = new Promise(resolve => { secondDispatch = resolve; });
            const signals = [];
            globalThis.fetch = (_input, init) => {
                const signal = init.signal;
                signals.push(signal);
                if (++dispatchCount === 2) {
                    secondDispatch(signal);
                    return new Promise((_resolve, reject) => {
                        const abort = () => reject(Object.assign(new Error("aborted"), { name: "AbortError" }));
                        if (signal.aborted) abort(); else signal.addEventListener("abort", abort, { once: true });
                    });
                }
                if (outcome === "error") return Promise.resolve(new Response(JSON.stringify({ error: { message: "synthetic failure", type: "invalid_request_error" } }), {
                    status: 400, headers: { "content-type": "application/json" },
                }));
                const item = { id: "msg_test", type: "message", role: "assistant", status: "completed",
                    content: [{ type: "output_text", text: "done", annotations: [] }] };
                const events = [
                    { type: "response.created", response: { id: "resp_test" } },
                    { type: "response.output_item.added", output_index: 0, item: { ...item, content: [] } },
                    { type: "response.output_text.delta", output_index: 0, delta: "done" },
                    { type: "response.output_item.done", output_index: 0, item },
                    { type: "response.completed", response: { id: "resp_test", status: "completed", output: [item], usage: { input_tokens: 1, output_tokens: 1, total_tokens: 2 } } },
                ];
                return Promise.resolve(new Response(events.map(event => `data: ${JSON.stringify(event)}\n\n`).join("") + "data: [DONE]\n\n", {
                    status: 200, headers: { "content-type": "text/event-stream" },
                }));
            };
            const session = await createFactorySession({ modelRuntime: runtime, model, cwd, agentDirectory, profile: "none" });
            const original = runtime.streamSimple, lifecycles = [];
            let current;
            // Test-only mode selection at the actual SDK request boundary; no production activation.
            runtime.streamSimple = function(requestModel, context, options) {
                const controller = new AbortController();
                const supported = supportsRequestInactivity(requestModel);
                const lifecycle = startRequestInactivity({ timeoutMs: 100, supported, controller, clock });
                lifecycles.push(lifecycle);
                current = lifecycle;
                return original.call(this, requestModel, context, { ...options,
                    signal: options?.signal ? AbortSignal.any([options.signal, controller.signal]) : controller.signal,
                    onProviderStreamEvent(event, ...args) {
                        if (event?.type === "response.created") lifecycle.progress();
                        return options?.onProviderStreamEvent?.(event, ...args);
                    },
                });
            };
            const unsubscribe = session.subscribe(event => {
                if (event.type === "message_end" && event.message?.role === "assistant") current?.complete();
            });
            try {
                await session.prompt("First request", { expandPromptTemplates: false });
                await session.waitForIdle();
                assert.equal(dispatchCount, 1);
                assert.equal(session.messages.at(-1).stopReason, outcome === "error" ? "error" : "stop");
                assert.equal(lifecycles[0].state, "completed");
                assert.equal(timers.size, 0, "assistant completion must clear the request timer");
                const stale = [...callbacks];
                // Simulate unrelated tool work or retry backoff outside any request.
                clock.advance(1000);
                assert.equal(signals[0].aborted, false);
                assert.equal(timers.size, 0);
                const prompt = session.prompt("Second request", { expandPromptTemplates: false });
                const signal = await secondReady;
                assert.equal(lifecycles.length, 2);
                assert.equal(lifecycles[1].state, "active");
                for (const callback of stale) callback();
                assert.equal(signal.aborted, false, "stale first-request callbacks must not abort the next transport");
                assert.equal(lifecycles[1].state, "active");
                assert.equal(timers.size, 1, "the next request retains its own timer");
                clock.advance(100);
                assert.equal(signal.aborted, true, "the next request's own deadline still works");
                assert.equal(lifecycles[1].state, "timed-out");
                await prompt;
                await session.waitForIdle();
                assert.equal(timers.size, 0);
                assert.equal(dispatchCount, 2);
            } finally {
                unsubscribe();
                for (const lifecycle of lifecycles) lifecycle.dispose();
                runtime.streamSimple = original;
                session.dispose();
            }
        }
    } finally { await runtime.settleCredentialWrites(); }
});

test("request-inactivity: SDK factory_check execution outlasts the request deadline", { timeout: 10000 }, async t => {
    const { cwd, agentDirectory } = fixture(t);
    fs.writeFileSync(path.join(agentDirectory, "auth.json"), JSON.stringify({
        openai: { type: "oauth", access: "synthetic-access", refresh: "synthetic-refresh", expires: Date.now() + 3600_000 },
    }));
    let now = 0, id = 0, dispatches = 0, entered, release;
    const timers = new Map(), callbacks = [], signals = [], lifecycles = [], events = [];
    const clock = {
        now: () => now,
        setTimeout(fn, delay) { const key = ++id; timers.set(key, { fn, at: now + delay }); callbacks.push(fn); return key; },
        clearTimeout(key) { timers.delete(key); },
        advance(ms) {
            now += ms;
            for (const [key, timer] of [...timers]) if (timer.at <= now) { timers.delete(key); timer.fn(); }
        },
    };
    const toolEntered = new Promise(resolve => { entered = resolve; });
    const toolRelease = new Promise(resolve => { release = resolve; });
    const oldFetch = globalThis.fetch;
    globalThis.fetch = async (_input, init) => {
        signals.push(init.signal);
        const first = ++dispatches === 1;
        const item = first
            ? { id: "fc_test", type: "function_call", call_id: "call_test", name: "factory_check", arguments: '{"name":"unit"}', status: "completed" }
            : { id: "msg_test", type: "message", role: "assistant", status: "completed", content: [{ type: "output_text", text: "done", annotations: [] }] };
        const streamEvents = [
            { type: "response.created", response: { id: `resp_${dispatches}` } },
            { type: "response.output_item.added", output_index: 0, item: first ? { ...item, arguments: "" } : { ...item, content: [] } },
            { type: "response.output_item.done", output_index: 0, item },
            { type: "response.completed", response: { id: `resp_${dispatches}`, status: "completed", output: [item], usage: { input_tokens: 1, output_tokens: 1, total_tokens: 2 } } },
        ];
        return new Response(streamEvents.map(event => `data: ${JSON.stringify(event)}\n\n`).join("") + "data: [DONE]\n\n", {
            status: 200, headers: { "content-type": "text/event-stream" },
        });
    };
    const runtime = await openModels(agentDirectory);
    const model = runtime.getModels("openai").find(candidate => supportsRequestInactivity(candidate));
    assert.ok(model);
    // The callback is a controlled stand-in for the host verification bridge, not a host integration test.
    const session = await createFactorySession({ modelRuntime: runtime, model, cwd, agentDirectory, profile: "edit",
        check: async name => { entered(name); await toolRelease; return "verification complete"; } });
    const original = runtime.streamSimple;
    let current;
    runtime.streamSimple = function(requestModel, context, options) {
        const controller = new AbortController();
        current = startRequestInactivity({ timeoutMs: 100, supported: supportsRequestInactivity(requestModel), controller, clock });
        lifecycles.push(current);
        return original.call(this, requestModel, context, { ...options, signal: AbortSignal.any([options.signal, controller.signal]) });
    };
    const unsubscribe = session.subscribe(event => {
        events.push(event.type);
        if (event.type === "message_end" && event.message?.role === "assistant") current?.complete();
    });
    try {
        const prompt = session.prompt("Run the unit check", { expandPromptTemplates: false });
        assert.equal(await toolEntered, "unit");
        assert.ok(events.includes("tool_execution_start"));
        assert.ok(!events.includes("tool_execution_end"));
        assert.equal(dispatches, 1);
        assert.equal(lifecycles[0].state, "completed");
        assert.equal(timers.size, 0);
        clock.advance(1000);
        for (const callback of callbacks) callback();
        assert.equal(timers.size, 0, "no request timer while the SDK tool is held");
        assert.equal(signals[0].aborted, false);
        assert.ok(!events.includes("tool_execution_end"), "tool remains in execution past the deadline");
        release();
        await prompt;
        await session.waitForIdle();
        assert.ok(events.includes("tool_execution_end"));
        assert.equal(dispatches, 2);
        assert.equal(lifecycles[1].state, "completed");
        assert.equal(timers.size, 0);
        assert.equal(signals[1].aborted, false);
    } finally {
        release();
        unsubscribe();
        for (const lifecycle of lifecycles) lifecycle.dispose();
        runtime.streamSimple = original;
        globalThis.fetch = oldFetch;
        session.dispose();
        await runtime.settleCredentialWrites();
    }
});

test("request-inactivity: actual local completions session remains unsupported", { timeout: 10000 }, async t => {
    const { cwd, agentDirectory } = fixture(t);
    const runtime = await openLocalModels({ name: "local-test", baseUrl: "http://127.0.0.1:12345/v1", model: "local-model", contextWindow: 4096, maxTokens: 256 });
    const model = runtime.getModels("local-test")[0];
    assert.equal(model.provider, "local-test");
    assert.equal(model.api, "openai-completions");
    const session = await createFactorySession({ modelRuntime: runtime, model, cwd, agentDirectory, profile: "none" });
    let dispatch, scheduled = 0, lifecycle;
    const ready = new Promise(resolve => { dispatch = resolve; });
    const oldFetch = globalThis.fetch, original = runtime.streamSimple;
    globalThis.fetch = (_url, init) => {
        dispatch(init.signal);
        return new Promise((_resolve, reject) => {
            const abort = () => reject(Object.assign(new Error("aborted"), { name: "AbortError" }));
            if (init.signal.aborted) abort(); else init.signal.addEventListener("abort", abort, { once: true });
        });
    };
    const clock = { now: () => 1000, setTimeout() { scheduled++; }, clearTimeout() {} };
    runtime.streamSimple = function(requestModel, context, options) {
        assert.equal(requestModel.provider, model.provider);
        assert.equal(requestModel.api, model.api);
        const controller = new AbortController();
        lifecycle = startRequestInactivity({ timeoutMs: 100, supported: supportsRequestInactivity(requestModel), controller, clock });
        return original.call(this, requestModel, context, { ...options, signal: AbortSignal.any([options.signal, controller.signal]) });
    };
    try {
        const prompt = session.prompt("local request", { expandPromptTemplates: false });
        const signal = await ready;
        assert.equal(scheduled, 0);
        assert.equal(lifecycle.progress(), false);
        assert.equal(signal.aborted, false);
        await session.abort();
        await prompt;
        await session.waitForIdle();
        assert.equal(scheduled, 0);
    } finally {
        lifecycle?.dispose();
        runtime.streamSimple = original;
        globalThis.fetch = oldFetch;
        session.dispose();
        await runtime.settleCredentialWrites();
    }
});

test("request-inactivity: stopped or disposed request cannot affect a subsequent request", { timeout: 10000 }, async t => {
    const { cwd, agentDirectory } = fixture(t);
    fs.writeFileSync(path.join(agentDirectory, "auth.json"), JSON.stringify({
        openai: { type: "oauth", access: "synthetic-access", refresh: "synthetic-refresh", expires: Date.now() + 3600_000 },
    }));
    const runtime = await openModels(agentDirectory);
    const model = runtime.getModels("openai").find(candidate => supportsRequestInactivity(candidate));
    assert.ok(model);
    const oldFetch = globalThis.fetch;
    try {
        for (const ending of ["stop", "dispose"]) {
            let now = 0, id = 0, dispatched;
            const timers = new Map(), callbacks = [], lifecycles = [];
            const clock = {
                now: () => now,
                setTimeout(fn, delay) { const key = ++id; timers.set(key, { fn, at: now + delay }); callbacks.push(fn); return key; },
                clearTimeout(key) { timers.delete(key); },
                advance(ms) { now += ms; for (const [key, timer] of [...timers]) if (timer.at <= now) { timers.delete(key); timer.fn(); } },
            };
            let ready = new Promise(resolve => { dispatched = resolve; });
            globalThis.fetch = (_url, init) => {
                dispatched(init.signal);
                return new Promise((_resolve, reject) => {
                    const abort = () => reject(Object.assign(new Error("aborted"), { name: "AbortError" }));
                    if (init.signal.aborted) abort(); else init.signal.addEventListener("abort", abort, { once: true });
                });
            };
            const session = await createFactorySession({ modelRuntime: runtime, model, cwd, agentDirectory, profile: "none" });
            const original = runtime.streamSimple;
            runtime.streamSimple = function(requestModel, context, options) {
                const controller = new AbortController();
                const lifecycle = startRequestInactivity({ timeoutMs: 100, supported: supportsRequestInactivity(requestModel), controller, clock });
                lifecycles.push(lifecycle);
                const onAbort = () => controller.abort();
                if (options.signal.aborted) onAbort(); else options.signal.addEventListener("abort", onAbort, { once: true });
                return original.call(this, requestModel, context, { ...options, signal: AbortSignal.any([options.signal, controller.signal]) });
            };
            try {
                const first = session.prompt("first", { expandPromptTemplates: false });
                await ready;
                const stale = callbacks[0];
                if (ending === "dispose") assert.equal(lifecycles[0].dispose(), true);
                await session.abort();
                await first;
                await session.waitForIdle();
                assert.equal(lifecycles[0].state, ending === "dispose" ? "disposed" : "aborted");
                assert.equal(timers.size, 0);
                ready = new Promise(resolve => { dispatched = resolve; });
                const second = session.prompt("second", { expandPromptTemplates: false });
                const signal = await ready;
                assert.equal(lifecycles.length, 2);
                stale();
                assert.equal(signal.aborted, false);
                assert.equal(lifecycles[1].state, "active");
                assert.equal(timers.size, 1);
                clock.advance(100);
                assert.equal(signal.aborted, true);
                assert.equal(lifecycles[1].state, "timed-out");
                await second;
                await session.waitForIdle();
            } finally {
                for (const lifecycle of lifecycles) lifecycle.dispose();
                runtime.streamSimple = original;
                session.dispose();
            }
        }
    } finally {
        globalThis.fetch = oldFetch;
        await runtime.settleCredentialWrites();
    }
});

test("request-inactivity: composed Responses retry backoff has no request timer", { timeout: 10000 }, async t => {
    const { cwd, agentDirectory } = fixture(t);
    fs.writeFileSync(path.join(agentDirectory, "auth.json"), JSON.stringify({
        openai: { type: "oauth", access: "synthetic-access", refresh: "synthetic-refresh", expires: Date.now() + 3600_000 },
    }));
    const oldFetch = globalThis.fetch;
    t.after(() => { globalThis.fetch = oldFetch; });
    let now = 0, id = 0, dispatches = 0, retryStarted, secondDispatched;
    const timers = new Map(), callbacks = [];
    const clock = {
        now: () => now,
        setTimeout(fn, delay) { const key = ++id; timers.set(key, { fn, at: now + delay }); callbacks.push(fn); return key; },
        clearTimeout(key) { timers.delete(key); },
        advance(ms) {
            now += ms;
            for (const [key, timer] of [...timers]) if (timer.at <= now) { timers.delete(key); timer.fn(); }
        },
    };
    const backoff = new Promise(resolve => { retryStarted = resolve; });
    const second = new Promise(resolve => { secondDispatched = resolve; });
    const signals = [];
    globalThis.fetch = (_input, init) => {
        const signal = init.signal;
        signals.push(signal);
        if (++dispatches === 1) return Promise.resolve(new Response(JSON.stringify({ error: { message: "rate limit", type: "rate_limit_error" } }), {
            status: 429, headers: { "content-type": "application/json" },
        }));
        secondDispatched(signal);
        return new Promise((_resolve, reject) => {
            const abort = () => reject(Object.assign(new Error("aborted"), { name: "AbortError" }));
            if (signal.aborted) abort(); else signal.addEventListener("abort", abort, { once: true });
        });
    };
    const runtime = await openModels(agentDirectory);
    const model = runtime.getModels("openai").find(candidate => candidate.api === "openai-responses");
    assert.ok(model);
    const session = await createFactorySession({ modelRuntime: runtime, model, cwd, agentDirectory, profile: "none", retryBaseDelayMs: 200 });
    const original = runtime.streamSimple, lifecycles = [];
    let current;
    runtime.streamSimple = function(requestModel, context, options) {
        const controller = new AbortController();
        current = startRequestInactivity({ timeoutMs: 100, supported: supportsRequestInactivity(requestModel), controller, clock });
        lifecycles.push(current);
        return original.call(this, requestModel, context, { ...options, signal: AbortSignal.any([options.signal, controller.signal]) });
    };
    const unsubscribe = session.subscribe(event => {
        if (event.type === "message_end" && event.message?.role === "assistant") current?.complete();
        if (event.type === "auto_retry_start") retryStarted();
    });
    try {
        const prompt = session.prompt("retry", { expandPromptTemplates: false });
        await backoff;
        assert.equal(dispatches, 1);
        assert.equal(lifecycles[0].state, "completed");
        assert.equal(timers.size, 0);
        const stale = [...callbacks];
        clock.advance(1000);
        assert.equal(signals[0].aborted, false);
        assert.equal(dispatches, 1, "still in SDK retry backoff");
        const signal = await second;
        assert.equal(lifecycles[1].state, "active");
        for (const callback of stale) callback();
        assert.equal(signal.aborted, false);
        assert.equal(lifecycles[1].state, "active");
        await session.abort();
        await prompt;
        await session.waitForIdle();
        assert.equal(timers.size, 0);
        assert.equal(dispatches, 2);
    } finally {
        unsubscribe();
        for (const lifecycle of lifecycles) lifecycle.dispose();
        runtime.streamSimple = original;
        session.dispose();
        await runtime.settleCredentialWrites();
    }
});

function spawnWorker(request) {
    const processResult = spawnSync(process.execPath, [fileURLToPath(new URL("./worker.mjs", import.meta.url))],
    { input: JSON.stringify(request), encoding: "utf8", timeout: 60_000,
        env: { ...process.env, OPENAI_API_KEY: "not-a-real-api-key" } });
    assert.equal(processResult.status, 0);
    return JSON.parse(processResult.stdout);
}

const localProvider = { name: "local-qwen4", baseUrl: "http://127.0.0.1:8080/v1",
    model: "qwen4-35b-a3b-gsq-rco-q3_k_xl", contextWindow: 262144, maxTokens: 32768 };
const qualified = `${localProvider.name}/${localProvider.model}`;

test("local checks and runs reject mismatches and invalid loopback configurations before opening a runtime", t => {
    const { agentDirectory } = fixture(t);
    const check = { command: "check", agentDirectory, models: [qualified], localProvider };
    const rejected = { type: "result", success: false, error: "request" };
    for (const models of [[qualified, "gpt-test"], [localProvider.model], ["local-other/" + localProvider.model], [qualified + "2"]])
        assert.deepEqual(spawnWorker({ ...check, models }), rejected);
    assert.deepEqual(spawnWorker({ ...check, localProvider: undefined }), rejected);
    assert.deepEqual(spawnWorker({ ...check, command: "run", model: "gpt-test" }), rejected);
    for (const change of [{ name: "openai" }, { name: "local-" }, { name: "local-" + "x".repeat(61) }, { model: "../bad" },
        { maxTokens: 0 }, { maxTokens: 2.5 }, { contextWindow: localProvider.maxTokens }, { contextWindow: "262144" },
        ...["http://localhost:8080/v1", "https://127.0.0.1:8080/v1", "http://127.0.0.1:8080@other/v1",
            "http://127.0.0.1/v1", "http://127.0.0.1:0/v1", "http://127.0.0.1:65536/v1", "http://127.0.0.1:80/v1?x"]
            .map(baseUrl => ({ baseUrl }))]) {
        const local = { ...localProvider, ...change };
        assert.deepEqual(spawnWorker({ ...check, localProvider: local, models: [`${local.name}/${local.model}`] }), rejected);
    }
});

async function runWorker(request) {
    const child = childProcess.spawn(process.execPath, [fileURLToPath(new URL("./worker.mjs", import.meta.url))], {
        timeout: 30_000, env: { ...process.env, OPENAI_API_KEY: "inert-key", OPENAI_CUSTOM_HEADERS: "X-Private: inert-header" },
    });
    let output = "";
    child.stdout.setEncoding("utf8").on("data", chunk => output += chunk);
    child.stdin.end(JSON.stringify(request));
    const [code] = await once(child, "close");
    assert.equal(code, 0, output);
    return output.trim().split("\n").map(line => JSON.parse(line));
}

test("local readiness is offline; a real Pi chat completion streams a scoped worktree tool round trip", async t => {
    const { cwd, agentDirectory } = fixture(t);
    const requests = [];
    // The pinned session has no final-only schema capability. Keep tool turns intact
    // and pass even a malformed final handoff to the host without extracting JSON.
    const prompt = "Check status. Return only the dispositions JSON object.";
    const finalText = 'I checked the status.\n{"dispositions":[]}';
    const server = createServer(async (req, res) => {
        let data = "";
        for await (const chunk of req) data += chunk;
        requests.push({ path: req.url, headers: req.headers, body: JSON.parse(data) });
        const first = requests.length === 1;
        const delta = first ? { tool_calls: [{ index: 0, id: "read1", type: "function",
            function: { name: "workspace_read", arguments: '{"path":"status.txt"}' } }] } : { content: finalText };
        const chunk = { id: `chat-${requests.length}`, object: "chat.completion.chunk", model: localProvider.model,
            choices: [{ index: 0, delta, finish_reason: first ? "tool_calls" : "stop" }],
            usage: { prompt_tokens: 4, completion_tokens: 2, total_tokens: 6 } };
        res.writeHead(200, { "Content-Type": "text/event-stream" });
        res.end(`data: ${JSON.stringify(chunk)}\n\ndata: [DONE]\n\n`);
    });
    server.listen(0, "127.0.0.1");
    await once(server, "listening");
    t.after(() => server.close());
    const local = { ...localProvider, baseUrl: `http://127.0.0.1:${server.address().port}/v1` };
    assert.deepEqual(await runWorker({ command: "check", agentDirectory, models: [qualified], localProvider: local }),
        [{ type: "result", success: true }]);
    assert.equal(requests.length, 0);
    fs.writeFileSync(path.join(cwd, "status.txt"), "status=ready");
    fs.writeFileSync(path.join(agentDirectory, "auth.json"), JSON.stringify({
        openai: { type: "oauth", access: "inert-access", refresh: "inert-refresh", expires: Date.now() + 3600_000 },
        [local.name]: { type: "api_key", key: "inert-stored" },
    }));
    fs.writeFileSync(path.join(agentDirectory, "models.json"), JSON.stringify({ providers: {
        [local.name]: { baseUrl: "http://127.0.0.1:1/v1", headers: { "X-Private": "inert-model" } },
    } }));
    fs.writeFileSync(path.join(agentDirectory, "settings.json"), '{"defaultTools":["bash"],"defaultThinkingLevel":"off"}');
    const output = await runWorker({ command: "run", agentDirectory, workingDirectory: cwd, tools: "read", prompt,
        localProvider: local, model: qualified, heartbeatIntervalSeconds: 15 });
    assert.equal(requests.length, 2, JSON.stringify(output));
    for (const { path, headers, body } of requests) {
        assert.equal(path, "/v1/chat/completions");
        assert.equal(headers.authorization, "Bearer cfactory-local");
        assert.doesNotMatch(JSON.stringify(headers), /inert/);
        assert.equal(body.model, local.model);
        assert.equal(body.stream, true);
        assert.equal(body.max_completion_tokens, local.maxTokens);
        assert.equal(body.response_format, undefined);
        assert.equal(body.text?.format, undefined);
        assert.ok(JSON.stringify(body.messages.find(m => m.role === "user").content).includes(prompt));
        assert.equal(body.reasoning_effort, "high");
        assert.ok(body.thinking_budget_tokens > 0);
        assert.deepEqual(body.tools.map(tool => tool.function.name).sort(), ["workspace_list", "workspace_read", "workspace_search"]);
    }
    assert.match(requests[1].body.messages.find(m => m.role === "tool").content, /status=ready/);
    assert.ok(output.some(e => e.kind === "system" && e.text === `Pi session started (${qualified})`));
    assert.ok(output.some(e => e.kind === "tool" && e.text === "workspace_read"));
    assert.ok(output.some(e => e.signal === "progress" && e.phase === "streaming"));
    assert.deepEqual(output.at(-1), { type: "result", success: true, model: qualified, finalText,
        turns: 2, inputTokens: 8, outputTokens: 4, cacheReadTokens: 0, cacheWriteTokens: 0 });
});

test("local inference never follows redirects and reports the local provider on failure", async t => {
    const { cwd, agentDirectory } = fixture(t);
    const paths = [];
    const server = createServer((req, res) => {
        paths.push(req.url);
        if (paths.length === 1) res.writeHead(307, { Location: "/unexpected" });
        else res.writeHead(400);
        res.end("rejected");
    });
    server.listen(0, "127.0.0.1");
    await once(server, "listening");
    t.after(() => server.close());
    const local = { ...localProvider, baseUrl: `http://127.0.0.1:${server.address().port}/v1` };
    const output = await runWorker({ command: "run", agentDirectory, workingDirectory: cwd, tools: "none", prompt: "Hello",
        localProvider: local, model: qualified });
    assert.deepEqual(paths, ["/v1/chat/completions"]);
    assert.ok(output.some(e => e.kind === "error" && e.text.startsWith("local-qwen4 request failed:")));
    assert.equal(output.at(-1).success, false);
    assert.equal(output.at(-1).model, qualified);
});

// A fake of Pi's file store: modify runs the update on the stored entry; undefined means "no change".
function fakeStore(entry) {
    const store = {
        entry,
        async read() { return store.entry; },
        async modify(_id, fn) {
            const next = await fn(store.entry);
            if (next !== undefined) store.entry = next;
            return store.entry;
        },
    };
    return store;
}

test("a refresh another request already completed is a no-change, not an error", async () => {
    // Parallel panel reviewers: one refreshes, the others find a fresh token under the lock and change nothing (run 112).
    const fresh = { type: "oauth", access: "new", refresh: "new-refresh", expires: Date.now() + 3600_000 };
    const store = fakeStore(fresh);
    const result = await oauthCredentials(store).modify("openai", async () => undefined);
    assert.deepEqual(result, fresh);
    assert.deepEqual(store.entry, fresh);
});

test("a refresh still stores only a complete OpenAI OAuth credential", async () => {
    const current = { type: "oauth", access: "old", refresh: "old-refresh", expires: Date.now() - 1000 };
    const refreshed = { type: "oauth", access: "new", refresh: "new-refresh", expires: Date.now() + 3600_000 };
    const store = fakeStore(current);
    const credentials = oauthCredentials(store);
    await assert.rejects(() => credentials.modify("openai", async () => ({ type: "api_key", key: "k" })), /Only OpenAI OAuth/);
    await assert.rejects(() => credentials.modify("anthropic", async () => refreshed), /Only OpenAI OAuth/);
    assert.deepEqual(store.entry, current);
    assert.deepEqual(await credentials.modify("openai", async () => refreshed), refreshed);
    await assert.rejects(() => oauthCredentials(fakeStore(undefined)).modify("openai", async () => refreshed), /credential unavailable/);
});

test("missing OAuth and stored API keys are rejected even if an API key is in the environment", t => {
    const { agentDirectory } = fixture(t);
    const request = { command: "check", agentDirectory, models: ["gpt-test"] };
    for (const stored of [undefined, { openai: { type: "api_key", key: "!unexpected-command" } },
        { "openai-codex": { type: "oauth", access: "wrong-provider", refresh: "unused", expires: Date.now() } }]) {
        if (stored) fs.writeFileSync(path.join(agentDirectory, "auth.json"), JSON.stringify(stored));
        assert.deepEqual(spawnWorker(request), { type: "result", success: false, error: "auth" });
    }
});

test("a session executes worktree reads and authoritative result lookups before its final verdict", async t => {
    const { cwd, agentDirectory } = fixture(t);
    fs.writeFileSync(path.join(agentDirectory, "auth.json"), JSON.stringify({
        openai: { type: "oauth", access: "inert", refresh: "inert", expires: Date.now() + 3600_000 },
    }));
    fs.writeFileSync(path.join(cwd, "status.txt"), "status=ready");
    const modelRuntime = await openModels(agentDirectory);
    const model = modelRuntime.getModels("openai")[0];
    modelRuntime.checkAuth = async () => ({ type: "oauth" });
    for (const toolName of ["workspace_read", "factory_test_results"]) {
    let calls = 0;
    // Stub the provider stream at the SDK boundary. No network or real credential is needed.
    modelRuntime.streamSimple = (_model, context) => {
        ++calls;
        if (calls === 2) {
            const toolResult = context.messages.findLast(message => message.role === "toolResult");
            assert.match(toolResult?.content[0].text, toolName === "workspace_read" ? /status=ready/ : /"outcome":"Passed"/);
        }
        const message = {
            role: "assistant", api: model.api, provider: model.provider, model: model.id,
            responseId: String(calls), timestamp: Date.now(),
            stopReason: calls === 1 ? "toolUse" : "stop",
            usage: { input: 4, output: 2, cacheRead: 0, cacheWrite: 0, totalTokens: 6,
                cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, total: 0 } },
            content: calls === 1 ? [{ type: "toolCall", id: "first", name: toolName,
                arguments: toolName === "workspace_read" ? { path: "status.txt" } : { identity: "App.Tests.Case" } }]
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

    const session = await createFactorySession({ modelRuntime, model, cwd, agentDirectory, profile: "read",
        testResults: toolName === "factory_test_results" ? async identity => {
            assert.equal(identity, "App.Tests.Case");
            return '{"status":"observed","results":[{"outcome":"Passed"}]}';
        } : undefined });
    const output = [];
    const observer = observeSession(ev => output.push(ev));
    const unsubscribe = session.subscribe(observer.event);
    try {
        await session.prompt("Check status.txt");
        await session.waitForIdle();
        assert.equal(calls, 2, JSON.stringify(session.messages));
        assert.equal(observer.result(session.messages).finalText, '{"ready":true}');
        assert.equal(observer.result(session.messages).turns, 2);
        assert.ok(output.some(e => e.kind === "tool" && e.text === toolName));
    } finally {
        unsubscribe();
        session.dispose();
    }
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

test("workspace failures carry an allowlisted outcome, never the requested path or contents", async t => {
    const { cwd } = fixture(t);
    const tools = workspaceTools("edit", cwd);
    const output = [];
    const observer = observeSession(ev => output.push(ev));
    for (const [name, args, expected] of [
        ["workspace_read", { path: "missing-private-file" }, "lookup-miss"],
        ["workspace_write", { path: ".git/private-file", content: "private-content" }, "edit-denied"],
    ]) {
        const result = await tools.find(tool => tool.name === name).execute("id", args);
        assert.equal(result.isError, true);
        observer.event({ type: "tool_execution_end", toolName: name, isError: result.isError, args, result });
        assert.equal(output.at(-1).kind, "error"); // Old hosts must still see an error.
        assert.equal(output.at(-1).toolOutcome, expected);
        assert.doesNotMatch(JSON.stringify(output.at(-1)), /private-file|private-content/);
    }
    const result = await tools.find(tool => tool.name === "workspace_search").execute("id", { query: "absent" });
    observer.event({ type: "tool_execution_end", toolName: "workspace_search", isError: false, result });
    assert.equal(output.length, 2);

    const write = tools.find(tool => tool.name === "workspace_write");
    const denied = t.mock.method(fs, "openSync", () => { throw Object.assign(new Error(`private OS error ${cwd}`), { code: "EACCES" }); });
    try {
        const result = await write.execute("id", { path: "allowed.txt", content: "private-content" });
        assert.equal(result.isError, true);
        assert.deepEqual(result.details, { outcome: "edit-denied" });
        assert.doesNotMatch(JSON.stringify(result), /private|allowed\.txt/);
    } finally { denied.mock.restore(); }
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

function activityFixture(t, seconds = 15) {
    const output = new EventEmitter();
    const records = [];
    let event, progress, time = 0;
    const session = { subscribe(fn) { event = fn; return () => {}; } };
    const runtime = { streamSimple(_model, _context, options) { progress = options.onProviderStreamEvent; } };
    const stop = startActivity(session, runtime, seconds, record => records.push(JSON.parse(JSON.stringify(record))), () => time, output);
    t.after(stop);
    return { records, output, stop, event, runtime, progress: data => progress(data), advance: ms => time += ms };
}

test('run heartbeat follows the configured interval and stops at termination', t => {
    t.mock.timers.enable({ apis: ['setInterval'] });
    const { records, stop } = activityFixture(t, 3);
    const legacy = activityFixture(t, null);
    t.mock.timers.tick(2999);
    assert.equal(records.length, 0);
    t.mock.timers.tick(1);
    t.mock.timers.tick(3000);
    assert.deepEqual(records, Array(2).fill({ type: 'activity', signal: 'heartbeat' }));
    stop();
    t.mock.timers.tick(60000);
    assert.equal(records.length, 2);
    assert.deepEqual(legacy.records, []);
});

test('overlapping tool calls close independently on success failure and cancellation', t => {
    const { records, event } = activityFixture(t);
    for (const end of [{}, { isError: true }, { isError: true, cancelled: true }]) {
        const search = { toolName: 'workspace_search', toolCallId: 's' };
        const read = { toolName: 'workspace_read', toolCallId: 'r' };
        event({ type: 'tool_execution_start', ...search });
        event({ type: 'tool_execution_start', ...read });
        assert.deepEqual(records.at(-1).tools, ['workspace_search', 'workspace_read']);
        event({ type: 'tool_execution_end', ...search, ...end });
        assert.deepEqual(records.at(-1).tools, ['workspace_read']);
        event({ type: 'tool_execution_end', ...read });
        assert.deepEqual(records.at(-1).tools, []);
        assert.equal(records.at(-1).phase, null);
    }
});

test('tool activity is bounded and excludes argument and result sentinels', t => {
    const { records, event } = activityFixture(t);
    const call = { toolName: 'workspace_read', toolCallId: 'sentinel-id', args: 'sentinel-args' };
    event({ type: 'tool_execution_start', ...call });
    event({ type: 'tool_execution_end', ...call, result: 'sentinel-result' });
    for (let i = 0; i < 65; i++) event({ type: 'tool_execution_start', ...call, toolCallId: String(i) });
    assert.equal(records.at(-2).tools.length, 64);
    assert.equal(records.at(-1).tools, undefined);
    event({ type: 'tool_execution_start', toolName: 'sentinel-name' });
    assert.equal(records.at(-1).phase, null);
    assert.doesNotMatch(JSON.stringify(records), /sentinel/);
});

test('provider activity flood retains bounded metadata and no private payloads', t => {
    const f = activityFixture(t);
    f.runtime.streamSimple();
    const data = { type: 'response.reasoning_summary_text.delta', delta: 'sentinel-private', payload: 'sentinel-payload' };
    for (let i = 0; i < 10000; i++) f.progress(data);
    assert.deepEqual(f.records.map(r => r.phase), ['waiting', 'streaming']);
    f.output.writableNeedDrain = true;
    for (let i = 0; i < 10000; i++) { f.advance(300); f.progress(data); }
    assert.equal(f.output.listenerCount('drain'), 1);
    assert.equal(f.records.length, 2);
    f.output.writableNeedDrain = false;
    f.output.emit('drain');
    assert.equal(f.records.length, 3);
    f.stop();
    f.advance(300);
    f.progress(data);
    assert.equal(f.records.length, 3);
    assert.doesNotMatch(JSON.stringify(f.records), /sentinel/);
});

test('provider wait stream and backoff reflect observed signals', async t => {
    const { cwd, agentDirectory } = fixture(t);
    fs.writeFileSync(path.join(agentDirectory, 'auth.json'), JSON.stringify({
        openai: { type: 'oauth', access: 'inert', refresh: 'inert', expires: Date.now() + 3600_000 }
    }));
    const modelRuntime = await openModels(agentDirectory);
    const model = modelRuntime.getModels('openai')[0];
    const state = flakyProvider(modelRuntime, model, 1, 'OpenAI API error (502): Bad Gateway');
    const original = modelRuntime.streamSimple;
    const started = Promise.withResolvers(), release = Promise.withResolvers();
    modelRuntime.streamSimple = (m, context, options) => {
        const stream = original(m, context, options);
        const iterate = stream[Symbol.asyncIterator].bind(stream);
        stream[Symbol.asyncIterator] = async function* () {
            started.resolve();
            await release.promise;
            await options.onProviderStreamEvent({ type: 'response.output_text.delta', delta: 'sentinel-provider' }, m);
            yield* { [Symbol.asyncIterator]: iterate };
        };
        return stream;
    };
    const session = await createFactorySession({ modelRuntime, model, cwd, agentDirectory, profile: 'none', retryBaseDelayMs: 1 });
    const records = [];
    const stop = startActivity(session, modelRuntime, 15, record => records.push(record));
    try {
        const run = session.prompt('Answer');
        await started.promise;
        assert.deepEqual(records.map(r => r.signal), ['phase']);
        assert.equal(records[0].phase, 'waiting');
        release.resolve();
        await run;
        await session.waitForIdle();
        assert.equal(state.calls, 2);
        assert.deepEqual(records.filter(r => r.phase).map(r => [r.phase, r.retry]), [
            ['waiting', undefined], ['streaming', undefined], ['backoff', 1], ['waiting', 1], ['streaming', 1]
        ]);
        assert.doesNotMatch(JSON.stringify(records), /sentinel/);
    } finally { release.resolve(); stop(); session.dispose(); }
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
