import fs from "node:fs";
import { createHash } from "node:crypto";
import childProcess from "node:child_process";
import path from "node:path";
import { Type } from "typebox";

const fileLimit = 2 * 1024 * 1024;
const resultLimit = 32 * 1024;
const scanLimit = 10_000;
const skippedDirectories = new Set(["node_modules", "bin", "obj"]);
const protectedNames = new Set([".git", ".pi", ".claude", ".agents", ".env"]);
const specialDevice = /^(?:con|prn|aux|nul|com[1-9¹²³]|lpt[1-9¹²³]|conin\$|conout\$)$/i;
const noFollow = process.platform === "win32" ? 0 : (fs.constants.O_NOFOLLOW ?? 0);
const utf8 = new TextDecoder("utf-8", { fatal: true, ignoreBOM: true });
const pathParam = Type.String({ minLength: 1, maxLength: 1024, description: "Path relative to the worktree, using / separators." });

class ToolError extends Error {
    constructor(message, causeCode) { super(message); this.causeCode = causeCode; }
}
const fail = (message, causeCode) => { throw new ToolError(message, causeCode); };

function components(name) {
    if (typeof name !== "string" || !name || name.length > 1024)
        fail("Use a worktree-relative path.", "path-policy");
    const parts = name.split(/[\\/]/);
    if (parts.some(part => !part || part === "." || part === ".." || /[:*?"<>|\x00-\x1f]/.test(part)
        || /[. ]$/.test(part) || specialDevice.test(part.split(".")[0].trimEnd())
        || protectedNames.has(part.toLowerCase()) || part.toLowerCase().startsWith(".env.")))
        fail("Path is not an allowed worktree-relative path.", "path-policy");
    return parts;
}

function contained(root, target) {
    const relative = path.relative(root, target);
    return relative === "" || (!path.isAbsolute(relative) && relative !== ".." && !relative.startsWith(".." + path.sep));
}

function truncate(text) {
    return text.length <= resultLimit ? text : text.slice(0, resultLimit).toWellFormed() + "\n[output truncated]";
}

export function createWorkspace(cwd, workerArea) {
    if (!path.isAbsolute(cwd) || !fs.lstatSync(cwd).isDirectory()) fail("Invalid worktree directory.");
    const root = fs.realpathSync.native(cwd);
    if (workerArea) {
        const workerRoot = fs.realpathSync.native(workerArea);
        if (contained(root, workerRoot) || contained(workerRoot, root)) fail("Invalid worktree directory.");
    }

    function resolve(name, { allowRoot = false, create = false, onLeaf } = {}) {
        if (allowRoot && name === ".") return root;
        const parts = components(name);
        let current = root;
        for (let i = 0; i < parts.length; i++) {
            current = path.join(current, parts[i]);
            let entry = fs.lstatSync(current, { throwIfNoEntry: false, bigint: Boolean(onLeaf) });
            const leaf = i === parts.length - 1;
            if (!entry && create && !leaf) {
                fs.mkdirSync(current);
                entry = fs.lstatSync(current);
            }
            if (!entry) {
                if (create && leaf) return current;
                fail("Path does not exist.", "missing");
            }
            if (entry.isSymbolicLink() || (!entry.isDirectory() && !entry.isFile()))
                fail("Links and special files are not allowed.", "path-policy");
            if (entry.isFile() && (Number(entry.nlink) !== 1 || !leaf))
                fail("Hard links and non-directory parent paths are not allowed.", "path-policy");
            const real = fs.realpathSync.native(current);
            if (!contained(root, real) || real === root) fail("Path escapes the worktree.", "path-policy");
            // Recheck the canonical name as well (e.g. Windows short-name aliases).
            components(path.relative(root, real));
            if (leaf && onLeaf) onLeaf(entry);
            current = real;
        }
        return current;
    }

    function readText(file, verifyOpened) {
        const fd = fs.openSync(file, fs.constants.O_RDONLY | noFollow | (verifyOpened ? (fs.constants.O_NONBLOCK ?? 0) : 0));
        try {
            const stats = fs.fstatSync(fd);
            if (!stats.isFile() || stats.nlink !== 1) fail("Only regular, singly linked files can be read.");
            if (verifyOpened) verifyOpened(fd);
            if (stats.size > fileLimit) fail("File is too large to read.");
            const buffer = Buffer.alloc(stats.size);
            let read = 0;
            while (read < buffer.length) {
                const count = fs.readSync(fd, buffer, read, buffer.length - read);
                if (count === 0) break;
                read += count;
            }
            let text;
            try { text = utf8.decode(buffer.subarray(0, read)); }
            catch { fail("Only UTF-8 text files can be read."); }
            if (text.includes("\0")) fail("Only UTF-8 text files can be read.");
            return text;
        } finally {
            fs.closeSync(fd);
        }
    }

    const edits = new Map();
    let complete = true;
    const hash = text => createHash("sha256").update(text, "utf8").digest("hex");
    function record(file, before, after) {
        const name = path.relative(root, file).replaceAll("\\", "/");
        if (!edits.has(name) && edits.size >= 128) { complete = false; return; }
        const original = edits.has(name) ? edits.get(name).original : before;
        edits.set(name, { path: name, original, current: hash(after) });
    }

    // A Pi replacement must not silently erase a test fixture. Check the resolved path
    // and the proposed bytes before opening for write, outside the native-error path.
    const testSizes = new Map();
    function protectTests(file, before, after, replace) {
        const name = path.relative(root, file).replaceAll("\\", "/");
        const leaf = path.basename(file);
        const testFolder = /(^|\/)(?:__tests__|tests?|specs?|[^/]+\.tests?)\//i.test(name);
        const testFile = /(?:^|[._-])(?:tests?|specs?)\.|^test_/i.test(leaf) || /(?:Tests?|Specs?)\./.test(leaf);
        if (!testFolder && !testFile) return;
        if (typeof after !== "string") fail("Test content must be text.", "path-policy");
        const original = edits.get(name)?.original;
        if (before === after || (original && hash(after) === original)) return;
        const size = before.replace(/\s/g, "").length;
        if (!size) return;
        if (replace) fail("Existing test files require workspace_edit with exact surrounding text. Preserve existing tests.", "path-policy");
        const key = process.platform === "win32" ? name.toLowerCase() : name;
        if (!testSizes.has(key)) {
            if (testSizes.size >= 128) fail("Test edit tracking limit reached. Preserve existing tests.", "path-policy");
            testSizes.set(key, size);
        }
        const baseline = testSizes.get(key);
        const remaining = after.replace(/\s/g, "").length;
        if (!remaining || (baseline >= 128 && remaining * 2 < baseline))
            fail("Refusing to erase or substantially truncate an existing test file. Preserve coverage and use a targeted edit.", "path-policy");
    }

    function writeText(file, text, existing) {
        if (typeof text !== "string" || text.includes("\0") || Buffer.byteLength(text, "utf8") > fileLimit)
            fail("Only UTF-8 text up to 2 MiB can be written.");
        const flags = fs.constants.O_WRONLY | noFollow | (existing ? 0 : fs.constants.O_CREAT | fs.constants.O_EXCL);
        const fd = fs.openSync(file, flags);
        try {
            const stats = fs.fstatSync(fd);
            if (!stats.isFile() || stats.nlink !== 1) fail("Only regular, singly linked files can be written.");
            fs.ftruncateSync(fd, 0);
            fs.writeFileSync(fd, text, "utf8");
        } finally {
            fs.closeSync(fd);
        }
    }

    function searchRootOperation(operation) {
        try { return operation(); }
        catch (error) {
            if (error instanceof ToolError) throw error;
            if (error?.code === "ENOENT") fail("Search root does not exist. Check the relative path.");
            if (error?.code === "ENOTDIR") fail("A directory is required in the search root path. Check the relative path.");
            fail("Cannot access the search root. Check the relative path and readability.");
        }
    }

    function *walk(name, recursive, budget, startingDirectory) {
        let first = true;
        const queue = [name];
        while (queue.length && budget.remaining > 0) {
            const relative = queue.pop();
            const open = () => fs.opendirSync(resolve(relative, { allowRoot: true }));
            const strategy = first ? startingDirectory : undefined;
            const directory = strategy ? strategy.open() : open();
            first = false;
            try {
                if (strategy) strategy.probe();
                let entry;
                const read = () => directory.readSync();
                while (budget.remaining > 0 && (entry = strategy ? strategy.read(read) : read())) {
                    budget.remaining--;
                    const child = relative === "." ? entry.name : relative + "/" + entry.name;
                    if (!entry.isDirectory() && !entry.isFile()) continue;
                    let full;
                    try { full = resolve(child); }
                    catch { continue; }
                    yield { child, full, directory: entry.isDirectory() };
                    if (entry.isDirectory() && recursive && !skippedDirectories.has(entry.name.toLowerCase())) queue.push(child);
                }
            } finally {
                directory.closeSync();
            }
        }
    }

    return {
        changes() {
            if (!complete) return null;
            return [...edits.values()].filter(e => e.original !== e.current);
        },
        read(name, start = 1, lines = 200) {
            const entries = readText(resolve(name)).split("\n");
            const end = Math.min(start + lines - 1, entries.length);
            const shown = entries.slice(start - 1, end).map((line, i) => (start + i) + ": " + line).join("\n");
            return truncate(shown + (end < entries.length ? "\n[more lines available]" : ""));
        },
        list(name = ".", match = "", recursive = false) {
            const matches = [];
            const budget = { remaining: scanLimit };
            for (const entry of walk(name, recursive, budget)) {
                if (!entry.child.toLowerCase().includes(match.toLowerCase())) continue;
                matches.push(entry.child + (entry.directory ? "/" : ""));
                if (matches.length >= 200) break;
            }
            return truncate(matches.join("\n") + (budget.remaining === 0 || matches.length === 200 ? "\n[listing limited]" : ""));
        },
        search(query, name = ".") {
            const matches = [];
            const budget = { remaining: scanLimit };
            const needle = query.toLowerCase();
            let bytes = 0;
            searchRootOperation(() => {
                const entry = fs.lstatSync(root);
                if (entry.isSymbolicLink()) fail("Links and special files are not allowed for the worktree root.");
                if (!entry.isDirectory()) fail("A directory is required for the worktree root. Check the relative path.");
            });
            let classified;
            const rootPath = searchRootOperation(() => resolve(name, { allowRoot: true, onLeaf: entry => { classified = entry; } }));
            const rootStats = searchRootOperation(() => fs.statSync(rootPath, { bigint: true }));
            if (name === "." && !rootStats.isDirectory())
                fail("A directory is required for the worktree root. Check the relative path.");
            function scan(contents, relative) {
                const lines = contents.split("\n");
                for (let i = 0; i < lines.length; i++) {
                    if (!lines[i].toLowerCase().includes(needle)) continue;
                    matches.push(relative + ":" + (i + 1) + ": " + lines[i].slice(0, 400).toWellFormed());
                    if (matches.length === 100) break;
                }
            }
            if (name !== "." && rootStats.isFile()) {
                scan(searchRootOperation(() => readText(rootPath, fd => {
                    // Validate the opened object before reading, not only the path before open.
                    const opened = fs.fstatSync(fd, { bigint: true });
                    if (!opened.ino || opened.dev !== classified.dev || opened.ino !== classified.ino ||
                        opened.dev !== rootStats.dev || opened.ino !== rootStats.ino ||
                        resolve(name) !== rootPath)
                        fail("Search target changed or is outside the worktree.");
                })), name.replaceAll("\\", "/"));
            } else for (const entry of walk(name, true, budget, {
                open: () => searchRootOperation(() => {
                    const checked = resolve(name, { allowRoot: true });
                    const entry = fs.lstatSync(checked, { bigint: true });
                    if (entry.isSymbolicLink() || !entry.isDirectory() || checked !== rootPath
                        || entry.dev !== rootStats.dev || entry.ino !== rootStats.ino)
                        fail("Search root changed. Check the relative path.");
                    return fs.opendirSync(checked);
                }),
                probe: () => {
                if (process.platform === "win32") return;
                searchRootOperation(() => {
                    // Do not normalize the suffix: resolving "/." requires directory traversal.
                    try { fs.statSync(rootPath + "/."); }
                    catch (error) {
                        if (error?.code !== "ENAMETOOLONG") throw error;
                        // chdir uses effective credentials and does not extend the path.
                        // Only the child changes cwd. No shell, inherited Node options or repo code.
                        const probe = childProcess.spawnSync(process.execPath, ["-e", ""], {
                            cwd: rootPath, env: {}, stdio: "ignore", timeout: 5000,
                        });
                        if (probe.error || probe.status !== 0) fail("Cannot access the search root. Check the relative path and readability.");
                    }
                });
            }, read: read => {
                try { return read(); }
                catch (error) {
                    // A directory read can also perform metadata lookups for children.
                    // Translate only errors explicitly attributed to this directory stream.
                    if ((error?.syscall === "readdir" || error?.syscall === "scandir")
                        && (error?.path === undefined || error.path === rootPath))
                        return searchRootOperation(() => { throw error; });
                    throw error;
                }
            } })) {
                if (entry.directory) continue;
                let contents;
                try {
                    const size = fs.statSync(entry.full).size;
                    if (size > fileLimit) continue;
                    bytes += size;
                    if (bytes > 32 * 1024 * 1024) break;
                    contents = readText(entry.full);
                } catch { continue; }
                scan(contents, entry.child);
                if (matches.length === 100) break;
            }
            return truncate(matches.join("\n") + (budget.remaining === 0 || matches.length === 100 || bytes > 32 * 1024 * 1024 ? "\n[search limited]" : ""));
        },
        write(name, content) {
            const file = resolve(name, { create: true });
            const existing = fs.existsSync(file);
            const current = existing ? readText(file) : null; // Do not clobber a binary/special file.
            if (existing) protectTests(file, current, content, true);
            const before = existing ? hash(current) : null;
            // Fail closed if a native write fails after truncating a file.
            try { writeText(file, content, existing); }
            catch (error) { complete = false; throw error; }
            record(file, before, content);
            return "Wrote " + name;
        },
        edit(name, oldText, newText) {
            const file = resolve(name);
            const current = readText(file);
            const once = text => {
                const at = current.indexOf(text);
                return at >= 0 && current.indexOf(text, at + 1) < 0 ? at : -1;
            };
            if (!oldText || current.indexOf(oldText) >= 0 && once(oldText) < 0)
                fail("oldText must occur exactly once. Read the file and include enough surrounding text.");
            let position = once(oldText);
            // workspace_read splits on "\n", so a CRLF file reads without visible "\r" and the model writes LF text.
            // Match that text against the file's CRLF form and write the replacement with CRLF too.
            if (position < 0 && oldText.includes("\n") && !oldText.includes("\r")) {
                const crlf = oldText.replaceAll("\n", "\r\n");
                position = once(crlf);
                if (position >= 0) {
                    oldText = crlf;
                    newText = newText.replace(/\r?\n/g, "\r\n");
                }
            }
            if (position < 0)
                fail("oldText must occur exactly once. Read the file and include enough surrounding text.");
            const updated = current.slice(0, position) + newText + current.slice(position + oldText.length);
            protectTests(file, current, updated, false);
            try { writeText(file, updated, true); }
            catch (error) { complete = false; throw error; }
            record(file, hash(current), updated);
            return "Edited " + name;
        },
    };
}

function tool(name, description, parameters, run) {
    return {
        name, label: name, description, parameters,
        async execute(_id, args, signal) {
            signal?.throwIfAborted();
            let text;
            try { text = await run(args) || "(no matches)"; }
            catch (error) {
                // Never relay raw native errors, which can contain absolute paths.
                const message = error instanceof ToolError ? error.message : "Could not complete the worktree operation.";
                const discovery = ["workspace_read", "workspace_search", "workspace_list"].includes(name);
                const editing = name === "workspace_edit" || name === "workspace_write";
                const denied = error instanceof ToolError ? error.causeCode === "path-policy" : ["EACCES", "EPERM", "EROFS"].includes(error?.code);
                const outcome = discovery && error instanceof ToolError && error.causeCode === "missing" ? "lookup-miss"
                    : editing && denied ? "edit-denied" : undefined;
                if (outcome) return { isError: true, content: [{ type: "text", text: message }], details: { outcome } };
                throw new Error(message);
            }
            return { content: [{ type: "text", text }], details: {} };
        },
    };
}

export function workspaceTools(profile, cwd, workerArea, check, testResults) {
    if (profile === "none") return [];
    if (profile !== "read" && profile !== "edit") fail("Invalid tool profile.");
    const workspace = createWorkspace(cwd, workerArea);
    const tools = [
        tool("workspace_read", "Read UTF-8 text with line numbers. start is 1-based.",
            Type.Object({ path: pathParam, start: Type.Optional(Type.Integer({ minimum: 1 })), lines: Type.Optional(Type.Integer({ minimum: 1, maximum: 500 })) }),
            p => workspace.read(p.path, p.start, p.lines)),
        tool("workspace_list", "List worktree files. Use '.' for the root; match is an optional case-insensitive substring.",
            Type.Object({ path: Type.Optional(pathParam), match: Type.Optional(Type.String({ maxLength: 200 })), recursive: Type.Optional(Type.Boolean()) }),
            p => workspace.list(p.path, p.match, p.recursive)),
        tool("workspace_search", "Search a worktree-relative file or recursively search a directory for a literal, case-insensitive substring in UTF-8 text. Omit path to search the worktree root.",
            Type.Object({ query: Type.String({ minLength: 1, maxLength: 200 }), path: Type.Optional(pathParam) }),
            p => workspace.search(p.query, p.path)),
    ];
    if (profile === "edit") tools.push(
        tool("workspace_edit", "Replace one exact occurrence in a UTF-8 file. Include enough context to find it uniquely. In a CRLF file, text written with LF line breaks matches and is written back with CRLF.",
            Type.Object({ path: pathParam, oldText: Type.String({ minLength: 1 }), newText: Type.String() }),
            p => workspace.edit(p.path, p.oldText, p.newText)),
        tool("workspace_write", "Create or replace a UTF-8 file. Use workspace_edit for existing test files. Creates missing parent directories.",
            Type.Object({ path: pathParam, content: Type.String() }),
            p => workspace.write(p.path, p.content)),
    );
    const selector = /^FullyQualifiedName[~=][A-Za-z0-9._]+(?![\s\S])/;
    if (profile === "edit" && check) tools.push(tool("factory_check",
        "Request a named factory quick check. For a test check, optionally replace its configured filter with FullyQualifiedName~Name or FullyQualifiedName=Name. No project, command or other arguments.",
        Type.Object({
            name: Type.String({ minLength: 1, maxLength: 64 }),
            filter: Type.Optional(Type.String({ maxLength: 256, pattern: selector.source })),
        }, { additionalProperties: false }), p => {
            if (!p || typeof p !== "object" || Array.isArray(p) ||
                Object.keys(p).some(key => key !== "name" && key !== "filter") ||
                !Object.hasOwn(p, "name") || typeof p.name !== "string" || p.name.length < 1 || p.name.length > 64)
                fail("Use a configured check name and optional test filter only.");
            const filter = Object.hasOwn(p, "filter") ? p.filter : undefined;
            if (Object.hasOwn(p, "filter") &&
                (typeof filter !== "string" || filter.length > 256 || !selector.test(filter)))
                fail("Use FullyQualifiedName~Name or FullyQualifiedName=Name with only ASCII letters, digits, dots and underscores in Name.");
            return check(p.name, filter, workspace.changes());
        }));
    if (profile === "read" && testResults) tools.push(tool("factory_test_results",
        "Read recorded test outcomes in this review's evidence scope. Use an exact fully qualified runtime method or exact test name, then follow nextOffset. Runs no tests. not-observed/unavailable is unknown evidence, not a failure or proof no test exists.",
        Type.Object({ identity: Type.String({ minLength: 1, maxLength: 1024 }),
            offset: Type.Optional(Type.Integer({ minimum: 0 })) }, { additionalProperties: false }), p => {
            if (!p || typeof p !== "object" || Array.isArray(p) ||
                Object.keys(p).some(k => k !== "identity" && k !== "offset") ||
                typeof p.identity !== "string" || p.identity.length < 1 || p.identity.length > 1024 ||
                (Object.hasOwn(p, "offset") && (!Number.isSafeInteger(p.offset) || p.offset < 0)))
                fail("Use an exact test identity and optional nonnegative offset only.");
            return testResults(p.identity, p.offset ?? 0);
        }));
    return tools;
}
