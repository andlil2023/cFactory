// Node's custom reporter API keeps test names and skip/fail outcomes separate
// from fixture stdout, which arrives as test:stdout/test:stderr events.
export default async function* report(source) {
    const tests = [];
    for await (const { type, data } of source) {
        if (type !== "test:pass" && type !== "test:fail") continue;
        if (data.details?.type === "suite" && type === "test:pass") continue;
        const hasDirective = value => value === true || typeof value === "string";
        const error = data.details?.error;
        // A TODO is not a platform exclusion. Fail it even if the body passed.
        const todo = hasDirective(data.todo);
        const status = todo || type === "test:fail" ? "failed" : hasDirective(data.skip) ? "skipped" : "passed";
        tests.push({ name: data.name, status,
            error: todo ? "unexpected TODO" :
                String(error?.cause?.message ?? error?.message ?? "").slice(0, 300) });
    }
    yield JSON.stringify({ tests });
}
