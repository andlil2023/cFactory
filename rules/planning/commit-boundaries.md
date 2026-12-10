---
kind: coding
severity: should
roles: [investigate, replan]
---
Before returning an initial or replacement plan, compare plausible commit boundaries: what useful result can a reviewer establish at this commit without code or evidence from a later one? Split distinct decisions only when each has an observable result and the earlier change is safe and independently checkable. Use existing task descriptions and evidence to name the result, its proof, and remaining responsibility; a prerequisite does not complete an overall criterion.

Keep behavior, necessary wiring, safety boundaries, fallback behavior, and the tests needed to trust the change together. Merge tasks if an intermediate commit would expose incorrect behavior, add only unused scaffolding, or yield no independent observation. Several files or criteria do not by themselves require a split. For example, a standalone document-format validator can be used and checked while existing consumers remain unchanged; enabling a consumer later needs evidence on its actual consumer path. By contrast, changing a writer and its sole reader must stay together if either half alone breaks the supported format. A small change spanning several files and satisfying multiple criteria may remain one task.

For each task, identify the configured factory check and expected observation, or the review observation that can establish its result at that task. Writing tests is not executing them: do not require the implementer to run checks before handoff, claim an unobserved pass, or borrow a later suite as proof of this commit. Keep manual or unavailable evidence explicit. Respect the remaining task budget without sacrificing proof or safety; do not split merely to increase task count.
