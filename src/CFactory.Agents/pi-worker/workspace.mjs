import fs from "node:fs";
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

class ToolError extends Error {}
const fail = message => { throw new ToolError(message); };

function components(name) {
    if (typeof name !== "string" || !name || name.length > 1024)
        fail("Use a worktree-relative path.");
    const parts = name.split(/[\\/]/);
    if (parts.some(part => !part || part === "." || part === ".." || /[:*?"<>|\x00-\x1f]/.test(part)
        || /[. ]$/.test(part) || specialDevice.test(part.split(".")[0].trimEnd())
        || protectedNames.has(part.toLowerCase()) || part.toLowerCase().startsWith(".env.")))
        fail("Path is not an allowed worktree-relative path.");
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

    function resolve(name, { allowRoot = false, create = false } = {}) {
        if (allowRoot && name === ".") return root;
        const parts = components(name);
        let current = root;
        for (let i = 0; i < parts.length; i++) {
            current = path.join(current, parts[i]);
            let entry = fs.lstatSync(current, { throwIfNoEntry: false });
            const leaf = i === parts.length - 1;
            if (!entry && create && !leaf) {
                fs.mkdirSync(current);
                entry = fs.lstatSync(current);
            }
            if (!entry) {
                if (create && leaf) return current;
                fail("Path does not exist.");
            }
            if (entry.isSymbolicLink() || (!entry.isDirectory() && !entry.isFile()))
                fail("Links and special files are not allowed.");
            if (entry.isFile() && (entry.nlink !== 1 || !leaf))
                fail("Hard links and non-directory parent paths are not allowed.");
            const real = fs.realpathSync.native(current);
            if (!contained(root, real) || real === root) fail("Path escapes the worktree.");
            // Recheck the canonical name as well (e.g. Windows short-name aliases).
            components(path.relative(root, real));
            current = real;
        }
        return current;
    }

    function readText(file) {
        const fd = fs.openSync(file, fs.constants.O_RDONLY | noFollow);
        try {
            const stats = fs.fstatSync(fd);
            if (!stats.isFile() || stats.nlink !== 1) fail("Only regular, singly linked files can be read.");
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

    function *walk(name, recursive, budget) {
        const queue = [name];
        while (queue.length && budget.remaining > 0) {
            const relative = queue.pop();
            const directory = fs.opendirSync(resolve(relative, { allowRoot: true }));
            try {
                let entry;
                while (budget.remaining > 0 && (entry = directory.readSync())) {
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
            for (const entry of walk(name, true, budget)) {
                if (entry.directory) continue;
                let contents;
                try {
                    const size = fs.statSync(entry.full).size;
                    if (size > fileLimit) continue;
                    bytes += size;
                    if (bytes > 32 * 1024 * 1024) break;
                    contents = readText(entry.full);
                } catch { continue; }
                const lines = contents.split("\n");
                for (let i = 0; i < lines.length; i++) {
                    if (!lines[i].toLowerCase().includes(needle)) continue;
                    matches.push(entry.child + ":" + (i + 1) + ": " + lines[i].slice(0, 400).toWellFormed());
                    if (matches.length === 100) break;
                }
                if (matches.length === 100) break;
            }
            return truncate(matches.join("\n") + (budget.remaining === 0 || matches.length === 100 || bytes > 32 * 1024 * 1024 ? "\n[search limited]" : ""));
        },
        write(name, content) {
            const file = resolve(name, { create: true });
            const existing = fs.existsSync(file);
            if (existing) readText(file); // Do not clobber a binary/special file.
            writeText(file, content, existing);
            return "Wrote " + name;
        },
        edit(name, oldText, newText) {
            const file = resolve(name);
            const current = readText(file);
            const position = current.indexOf(oldText);
            if (!oldText || position < 0 || current.indexOf(oldText, position + 1) >= 0)
                fail("oldText must occur exactly once. Read the file and include enough surrounding text.");
            writeText(file, current.slice(0, position) + newText + current.slice(position + oldText.length), true);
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
                throw new Error(error instanceof ToolError ? error.message : "Could not complete the worktree operation.");
            }
            return { content: [{ type: "text", text }], details: {} };
        },
    };
}

export function workspaceTools(profile, cwd, workerArea, check) {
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
        tool("workspace_search", "Search UTF-8 text under a directory for a literal, case-insensitive substring.",
            Type.Object({ query: Type.String({ minLength: 1, maxLength: 200 }), path: Type.Optional(pathParam) }),
            p => workspace.search(p.query, p.path)),
    ];
    if (profile === "edit") tools.push(
        tool("workspace_edit", "Replace one exact occurrence in a UTF-8 file. Include enough context to find it uniquely; keep line endings unchanged.",
            Type.Object({ path: pathParam, oldText: Type.String({ minLength: 1 }), newText: Type.String() }),
            p => workspace.edit(p.path, p.oldText, p.newText)),
        tool("workspace_write", "Create or replace a UTF-8 file. Creates missing parent directories.",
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
            return check(p.name, filter);
        }));
    return tools;
}
