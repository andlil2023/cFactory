---
kind: coding
severity: should
roles: investigate
---
When the complete set of coherent acceptance criteria cannot fit the configured limit, do not omit, defer, weaken, or combine unrelated obligations. Return a blocking gap proposing smaller PBIs. Name each part and map every criterion ID to its outcome; keep each part within the applicable limit. Identify dependencies between parts and any shared obligations that the operator must review and coordinate.

Example: propose **Account recovery foundation** containing AC1 (request a recovery link), AC2 (expire recovery links), and AC4 (existing sign-in behavior remains unchanged); propose **Account recovery completion** containing AC3 (complete recovery using a valid link). AC3 depends on the recovery-link flow in the foundation. AC4 is an explicit preservation outcome owned by the foundation, and the completion part must also honor it; identify this shared obligation and dependency for operator review. Each named part contains only its mapped criteria and fits the applicable limit. Do not silently drop preservation or bundle unrelated work.
