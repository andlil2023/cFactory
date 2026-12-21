namespace CFactory.Storage;

internal static class Schema
{
    /// <summary>User_version 20 to 21: source-bound continuation material for replacement tasks.</summary>
    public const string UpgradeToV21 = """
        CREATE TABLE task_recovery_handoffs (
            run_id INTEGER NOT NULL REFERENCES runs(id),
            task_number INTEGER NOT NULL,
            handoff_json TEXT NOT NULL,
            PRIMARY KEY (run_id, task_number),
            FOREIGN KEY (run_id, task_number) REFERENCES tasks(run_id, number)
        );
        """;
    /// <summary>User_version 19 to 20: exclusive, durable failed-task recovery reservations.</summary>
    public const string UpgradeToV20 = """
        CREATE TABLE task_recovery_claims (
            run_id INTEGER PRIMARY KEY REFERENCES runs(id),
            plan INTEGER NOT NULL,
            task_number INTEGER NOT NULL,
            execution_id INTEGER NOT NULL REFERENCES executions(id),
            owner TEXT NOT NULL,
            FOREIGN KEY (run_id, task_number) REFERENCES tasks(run_id, number)
        );
        """;

    /// <summary>User_version 18 to 19: factory-recorded task checkpoint candidates.</summary>
    public const string UpgradeToV19 = """
        CREATE TABLE task_checkpoints (
            run_id INTEGER NOT NULL REFERENCES runs(id),
            plan INTEGER NOT NULL,
            task_number INTEGER NOT NULL,
            execution_id INTEGER NOT NULL REFERENCES executions(id),
            workspace_json TEXT NOT NULL,
            failure_kind TEXT NOT NULL,
            diagnostic TEXT NULL,
            PRIMARY KEY (run_id, plan, task_number, execution_id),
            FOREIGN KEY (run_id, task_number) REFERENCES tasks(run_id, number)
        );
        """;

    /// <summary>User_version 16 to 17: optional task-local planned evidence.</summary>
    public const string UpgradeToV17 = "ALTER TABLE tasks ADD COLUMN evidence TEXT NULL;";

    /// <summary>User_version 17 to 18: persisted manual queue holds; existing runs are unheld.</summary>
    public const string UpgradeToV18 = "ALTER TABLE runs ADD COLUMN is_held INTEGER NOT NULL DEFAULT 0;";

    /// <summary>User_version 15 to 16: one durable automatic final-review repair allocation per run.</summary>
    public const string UpgradeToV16 = """
        CREATE TABLE automatic_final_review_repairs (
            run_id INTEGER PRIMARY KEY REFERENCES runs(id),
            round INTEGER NOT NULL,
            task_number INTEGER NOT NULL,
            decision_id INTEGER NOT NULL REFERENCES review_decisions(id),
            created_at TEXT NOT NULL,
            FOREIGN KEY (run_id, task_number) REFERENCES tasks(run_id, number)
        );
        """;

    /// <summary>User_version 21 to 22: preserve legacy carry-forward without inventing a verdict.</summary>
    public const string UpgradeToV22 = """
        CREATE TABLE legacy_review_round_evidence (
            run_id INTEGER NOT NULL REFERENCES runs(id),
            round INTEGER NOT NULL,
            PRIMARY KEY (run_id, round)
        );

        -- V16 projected each send-back's dismissals into its destination round, even without a verdict there.
        -- Preserve that display unless that specific round has committed routing. This is not proof the panel ran.
        INSERT INTO legacy_review_round_evidence (run_id, round)
        SELECT DISTINCT d.run_id, d.round + 1
        FROM review_decisions AS d
        WHERE d.action = 'SendBack' AND NOT EXISTS (
            SELECT 1 FROM executions AS e
            JOIN output_events AS o ON o.execution_id = e.id
            WHERE e.run_id = d.run_id AND e.stage = 'review-routing' AND e.role = 'factory'
              AND e.state = 'Succeeded' AND o.kind = 'review-routing'
              AND CASE WHEN json_valid(o.text) THEN json_extract(o.text, '$.Round') END = d.round + 1
        );
        """;

    /// <summary>User_version 22 to 23: old evidence cannot distinguish carry-forward from actual completion.</summary>
    public const string UpgradeToV23 = """
        ALTER TABLE legacy_review_round_evidence ADD COLUMN completed INTEGER NOT NULL DEFAULT 0;
        """;

    /// <summary>User_version 23 to 24: save pending-round display policy with the send-back itself.</summary>
    public const string UpgradeToV24 = """
        ALTER TABLE review_decisions ADD COLUMN carry_pending_dismissals INTEGER NULL;
        """;

    /// <summary>Private immutable enrollment snapshot; absence means no obligation.</summary>
    public const string UpgradeToV25 = """
        CREATE TABLE IF NOT EXISTS final_verification_enrollments (
            run_id INTEGER PRIMARY KEY REFERENCES runs(id),
            commands_json TEXT NOT NULL
        );
        """;

    /// <summary>Independent candidate verification history, separate from task results.</summary>
    public const string UpgradeToV26 = """
        CREATE TABLE IF NOT EXISTS final_verification_invocations (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            run_id INTEGER NOT NULL REFERENCES final_verification_enrollments(run_id),
            candidate_sha TEXT NOT NULL,
            execution_id INTEGER NOT NULL UNIQUE REFERENCES executions(id),
            completed INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS ix_final_verification_run ON final_verification_invocations(run_id);
        CREATE TABLE IF NOT EXISTS final_verification_outcomes (
            invocation_id INTEGER NOT NULL REFERENCES final_verification_invocations(id),
            position INTEGER NOT NULL CHECK(position >= 0),
            name TEXT NOT NULL,
            outcome TEXT NOT NULL,
            exit_code INTEGER NULL,
            duration_ticks INTEGER NOT NULL,
            PRIMARY KEY(invocation_id, position)
        );
        """;

    /// <summary>Legacy tasks have no factory-assigned recovery blockers.</summary>
    public const string UpgradeToV27 = "ALTER TABLE tasks ADD COLUMN assigned_blockers TEXT NULL;";

    /// <summary>User_version 27 to 28: append-only operator reports, with no legacy backfill.</summary>
    public const string UpgradeToV28 = """
        CREATE TABLE IF NOT EXISTS external_completion_revisions (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            run_id INTEGER NOT NULL REFERENCES runs(id),
            reported INTEGER NOT NULL CHECK (reported IN (0, 1)),
            note_utf8 BLOB NULL CHECK (note_utf8 IS NULL OR reported = 1),
            created_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_external_completion_revisions_run
            ON external_completion_revisions(run_id, id);
        """;

    // Legacy decisions carry no snapshot; never backfill them from current configuration.
    public const string UpgradeToV29 = "ALTER TABLE replans ADD COLUMN limits_json TEXT NULL;";

    // Only the latest eligible task boundary is needed. A task may finish again on the
    // same SHA and plan; neither timestamps nor comparing those two fields establishes freshness.
    // No backfill: legacy invocations cannot prove a decision-time task boundary.
    public const string UpgradeToV30 = """
        CREATE TABLE IF NOT EXISTS final_suite_task_boundaries (
            run_id INTEGER PRIMARY KEY REFERENCES runs(id),
            invocation_id INTEGER NOT NULL UNIQUE REFERENCES final_verification_invocations(id),
            plan INTEGER NOT NULL
        );
        CREATE TRIGGER IF NOT EXISTS final_suite_capture_boundary AFTER INSERT ON final_verification_invocations
        BEGIN
            DELETE FROM final_suite_task_boundaries WHERE run_id=NEW.run_id;
            INSERT INTO final_suite_task_boundaries(run_id, invocation_id, plan)
                SELECT NEW.run_id, NEW.id, MAX(plan) FROM tasks WHERE run_id=NEW.run_id
                HAVING EXISTS (SELECT 1 FROM runs WHERE id=NEW.run_id AND state='Running' AND commit_sha=NEW.candidate_sha)
                   AND EXISTS (SELECT 1 FROM tasks WHERE run_id=NEW.run_id AND state='Done')
                   AND NOT EXISTS (SELECT 1 FROM tasks WHERE run_id=NEW.run_id
                       AND plan=(SELECT MAX(plan) FROM tasks WHERE run_id=NEW.run_id) AND state NOT IN ('Done','Replaced'));
        END;
        CREATE TRIGGER IF NOT EXISTS final_suite_invalidate_run AFTER UPDATE OF state, commit_sha ON runs
        WHEN (OLD.state='Running' AND NEW.state<>'Running') OR NEW.commit_sha IS NOT OLD.commit_sha
        BEGIN DELETE FROM final_suite_task_boundaries WHERE run_id=OLD.id; END;
        CREATE TRIGGER IF NOT EXISTS final_suite_invalidate_insert AFTER INSERT ON tasks
        BEGIN DELETE FROM final_suite_task_boundaries WHERE run_id=NEW.run_id; END;
        CREATE TRIGGER IF NOT EXISTS final_suite_invalidate_update AFTER UPDATE ON tasks
        BEGIN DELETE FROM final_suite_task_boundaries WHERE run_id=OLD.run_id; END;
        CREATE TRIGGER IF NOT EXISTS final_suite_invalidate_delete AFTER DELETE ON tasks
        BEGIN DELETE FROM final_suite_task_boundaries WHERE run_id=OLD.run_id; END;
        """;

    public const string UpgradeToV32 = """
        CREATE TABLE IF NOT EXISTS final_command_console_spans (
            invocation_id INTEGER NOT NULL, position INTEGER NOT NULL,
            first_seq INTEGER NOT NULL, last_seq INTEGER NOT NULL, line_count INTEGER NOT NULL,
            PRIMARY KEY(invocation_id,position),
            FOREIGN KEY(invocation_id,position) REFERENCES final_verification_outcomes(invocation_id,position)
        );
        """;

    public const string UpgradeToV31 = """
        CREATE TABLE IF NOT EXISTS final_command_repair_inputs (
            invocation_id INTEGER NOT NULL,
            position INTEGER NOT NULL,
            evidence_json TEXT NOT NULL,
            PRIMARY KEY (invocation_id, position),
            FOREIGN KEY (invocation_id, position) REFERENCES final_verification_outcomes(invocation_id, position)
        );

        -- Both failure and timeout produce an execution-level miss report. Attribute it only
        -- when its sole possible source is the nonzero failed command.
        INSERT INTO final_command_repair_inputs(invocation_id,position,evidence_json)
        SELECT i.id,f.position,cf_embedded_evidence(o.text)
        FROM final_verification_invocations i
        JOIN final_verification_outcomes f ON f.invocation_id=i.id AND f.outcome IN ('Failed','TimedOut')
        JOIN output_events o ON o.execution_id=i.execution_id AND o.kind='test-impact-misses'
        GROUP BY i.id HAVING count(*)=1 AND f.outcome='Failed' AND f.exit_code<>0 AND cf_embedded_evidence(o.text) IS NOT NULL;
        """;

    public const string ImportLegacyPrivateExcerpts = """
        INSERT INTO final_command_repair_inputs(invocation_id,position,evidence_json)
        SELECT x.invocation_id,x.position,cf_private_evidence(x.lines_json,(
            SELECT o.text FROM output_events o WHERE o.execution_id=i.execution_id AND o.kind='test-impact-misses'
            GROUP BY o.execution_id HAVING count(*)=1 AND
                (SELECT count(*) FROM final_verification_outcomes WHERE invocation_id=i.id AND outcome IN ('Failed','TimedOut'))=1))
        FROM final_verification_failure_excerpts x JOIN final_verification_invocations i ON i.id=x.invocation_id
        JOIN final_verification_outcomes f ON f.invocation_id=i.id AND f.position=x.position AND f.outcome='Failed'
        WHERE f.exit_code<>0 AND cf_private_evidence(x.lines_json,NULL) IS NOT NULL
        ON CONFLICT(invocation_id,position) DO UPDATE SET evidence_json=excluded.evidence_json;
        """;

    public const string RequestPolicies = """
        CREATE TABLE IF NOT EXISTS request_policy_receipts (
            execution_id INTEGER PRIMARY KEY REFERENCES executions(id),
            format_version INTEGER NOT NULL,
            prepared INTEGER NOT NULL CHECK (prepared IN (0, 1)),
            dispatch TEXT NOT NULL,
            policy_revision TEXT NULL,
            included_rules TEXT NULL,
            reviewer TEXT NULL,
            review_round INTEGER NULL
        );
        """;

    public const string RuleSnapshots = """
        CREATE TABLE IF NOT EXISTS rule_snapshots (
            run_id INTEGER PRIMARY KEY REFERENCES runs(id),
            format_version INTEGER NOT NULL,
            revision TEXT NOT NULL,
            payload TEXT NOT NULL,
            source TEXT NOT NULL,
            captured_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS rule_snapshot_installation (
            singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
            last_legacy_run_id INTEGER NOT NULL
        );

        -- Run IDs are AUTOINCREMENT. Remember the boundary once, without backfilling rule data.
        INSERT INTO rule_snapshot_installation (singleton, last_legacy_run_id)
        VALUES (1, (SELECT COALESCE(MAX(id), 0) FROM runs))
        ON CONFLICT(singleton) DO NOTHING;
        """;

    // Admission metadata only. Existing executions are not generation reservations.
    public const string GenerationLedger = """
        CREATE TABLE IF NOT EXISTS generation_reservations (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            generation_id TEXT NOT NULL UNIQUE,
            run_id INTEGER NOT NULL REFERENCES runs(id),
            task_number INTEGER NOT NULL,
            attempt INTEGER NOT NULL,
            execution_id INTEGER NOT NULL REFERENCES executions(id),
            policy_revision TEXT NOT NULL,
            project_alias TEXT NOT NULL,
            method TEXT NOT NULL,
            mode TEXT NOT NULL,
            task_parent TEXT NOT NULL,
            started_at TEXT NOT NULL,
            finished_at TEXT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_generation_reservations_owner
            ON generation_reservations(run_id, task_number, attempt);
        CREATE TABLE IF NOT EXISTS generation_results (
            generation_id TEXT PRIMARY KEY REFERENCES generation_reservations(generation_id),
            outcome TEXT NOT NULL,
            diagnostic TEXT NOT NULL,
            input_fingerprint TEXT NOT NULL,
            input_hash TEXT NOT NULL,
            method_evidence TEXT NOT NULL,
            manifest_hash TEXT NULL
        );
        """;

    // Independent of rule snapshots: runs may predate artifact policies but not rules.
    public const string ArtifactPolicies = """
        CREATE TABLE IF NOT EXISTS artifact_policies (
            run_id INTEGER PRIMARY KEY REFERENCES runs(id),
            format_version INTEGER NOT NULL,
            revision TEXT NOT NULL,
            payload TEXT NOT NULL,
            source TEXT NOT NULL,
            captured_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS artifact_policy_installation (
            singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
            last_legacy_run_id INTEGER NOT NULL
        );
        INSERT INTO artifact_policy_installation (singleton, last_legacy_run_id)
        VALUES (1, (SELECT COALESCE(MAX(id), 0) FROM runs))
        ON CONFLICT(singleton) DO NOTHING;
        """;

    // One ordinary review cycle per task attempt. A clean retry creates a new task number.
    public const string VerdictAudits = """
        CREATE TABLE IF NOT EXISTS verdict_audits (
            run_id INTEGER NOT NULL REFERENCES runs(id),
            task_number INTEGER NOT NULL,
            attempt INTEGER NOT NULL,
            review_execution INTEGER NOT NULL REFERENCES executions(id),
            pending INTEGER NOT NULL,
            payload TEXT NOT NULL,
            PRIMARY KEY (run_id, task_number, attempt)
        );
        """;

    // Additive: old failed invocations have no reservation until the operator explicitly retries.
    public const string FinalVerificationRetries = """
        CREATE TABLE IF NOT EXISTS final_verification_retries (
            run_id INTEGER NOT NULL REFERENCES runs(id),
            candidate_sha TEXT NOT NULL,
            failed_invocation INTEGER NOT NULL UNIQUE REFERENCES final_verification_invocations(id),
            retry_invocation INTEGER NOT NULL UNIQUE REFERENCES final_verification_invocations(id),
            PRIMARY KEY (run_id, candidate_sha)
        );
        """;

    public const string PassHistory = """
        CREATE TABLE IF NOT EXISTS pass_history (
            run_id INTEGER NOT NULL REFERENCES runs(id),
            task_number INTEGER NOT NULL,
            history TEXT NOT NULL,
            PRIMARY KEY (run_id, task_number)
        );
        """;

    public const string Create = """
        CREATE TABLE IF NOT EXISTS runs (
            id              INTEGER PRIMARY KEY AUTOINCREMENT,
            source          TEXT NOT NULL,
            title           TEXT NOT NULL,
            snapshot_text   TEXT NOT NULL,
            snapshot_sha256 TEXT NOT NULL,
            state           TEXT NOT NULL,
            failure_reason  TEXT NULL,
            created_at      TEXT NOT NULL,
            started_at      TEXT NULL,
            finished_at     TEXT NULL
        );

        CREATE TABLE IF NOT EXISTS executions (
            id            INTEGER PRIMARY KEY AUTOINCREMENT,
            run_id        INTEGER NOT NULL REFERENCES runs(id),
            stage         TEXT NOT NULL,
            role          TEXT NOT NULL,
            model         TEXT NOT NULL,
            state         TEXT NOT NULL,
            started_at    TEXT NOT NULL,
            finished_at   TEXT NULL,
            input_tokens  INTEGER NOT NULL DEFAULT 0,
            output_tokens INTEGER NOT NULL DEFAULT 0,
            error         TEXT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_executions_run ON executions(run_id);

        CREATE TABLE IF NOT EXISTS output_events (
            execution_id INTEGER NOT NULL REFERENCES executions(id),
            seq          INTEGER NOT NULL,
            at           TEXT NOT NULL,
            kind         TEXT NOT NULL,
            text         TEXT NOT NULL,
            PRIMARY KEY (execution_id, seq)
        );
        """;

    /// <summary>Slice 1 (user_version 0) to this increment (user_version 1); run in one transaction.</summary>
    public const string UpgradeToV1 = """
        ALTER TABLE runs ADD COLUMN repo TEXT NULL;
        ALTER TABLE runs ADD COLUMN repo_path TEXT NULL;
        ALTER TABLE runs ADD COLUMN branch TEXT NULL;
        ALTER TABLE runs ADD COLUMN worktree_path TEXT NULL;
        ALTER TABLE runs ADD COLUMN commit_sha TEXT NULL;
        ALTER TABLE runs ADD COLUMN changed_files TEXT NULL;
        ALTER TABLE executions ADD COLUMN attempt INTEGER NOT NULL DEFAULT 1;

        CREATE TABLE attempt_feedback (
            id         INTEGER PRIMARY KEY AUTOINCREMENT,
            run_id     INTEGER NOT NULL REFERENCES runs(id),
            step       TEXT NOT NULL,
            attempt    INTEGER NOT NULL,
            json       TEXT NOT NULL,
            created_at TEXT NOT NULL
        );
        CREATE INDEX ix_attempt_feedback_run ON attempt_feedback(run_id);
        """;

    /// <summary>User_version 1 to 2: stored reviews; rules and findings are JSON text.</summary>
    public const string UpgradeToV2 = """
        CREATE TABLE reviews (
            id           INTEGER PRIMARY KEY AUTOINCREMENT,
            run_id       INTEGER NOT NULL REFERENCES runs(id),
            attempt      INTEGER NOT NULL,
            execution_id INTEGER NOT NULL,
            approved     INTEGER NOT NULL,
            summary      TEXT NOT NULL,
            rules        TEXT NOT NULL,
            findings     TEXT NOT NULL,
            created_at   TEXT NOT NULL
        );
        CREATE INDEX ix_reviews_run ON reviews(run_id);
        """;

    /// <summary>User_version 2 to 3: the run a proceed run continues, and one stored specification per run; criteria, gaps and areas are JSON text.</summary>
    public const string UpgradeToV3 = """
        ALTER TABLE runs ADD COLUMN proceeds_from INTEGER NULL;

        CREATE TABLE specifications (
            run_id       INTEGER PRIMARY KEY REFERENCES runs(id),
            execution_id INTEGER NOT NULL,
            outcome      TEXT NOT NULL,
            summary      TEXT NOT NULL,
            criteria     TEXT NOT NULL,
            gaps         TEXT NOT NULL,
            areas        TEXT NOT NULL,
            created_at   TEXT NOT NULL
        );
        """;

    /// <summary>User_version 4 to 5: the per-criterion results of a review (JSON text; an empty list for older reviews).</summary>
    public const string UpgradeToV5 = """
        ALTER TABLE reviews ADD COLUMN criteria TEXT NOT NULL DEFAULT '[]';
        """;

    /// <summary>User_version 6 to 7: the pull request of a run.</summary>
    public const string UpgradeToV7 = """
        ALTER TABLE runs ADD COLUMN pr_id INTEGER NULL;
        ALTER TABLE runs ADD COLUMN pr_url TEXT NULL;
        """;

    /// <summary>User_version 7 to 8: when a Paused run resumes.</summary>
    public const string UpgradeToV8 = """
        ALTER TABLE runs ADD COLUMN resume_at TEXT NULL;
        """;

    /// <summary>User_version 8 to 9: review panel (reviewer, round, model, status), fix tasks and review decisions.</summary>
    public const string UpgradeToV9 = """
        ALTER TABLE reviews ADD COLUMN reviewer TEXT NULL;
        ALTER TABLE reviews ADD COLUMN round INTEGER NULL;
        ALTER TABLE reviews ADD COLUMN model TEXT NULL;
        ALTER TABLE reviews ADD COLUMN status TEXT NULL;
        ALTER TABLE tasks ADD COLUMN fix_round INTEGER NULL;
        ALTER TABLE tasks ADD COLUMN explanation TEXT NULL;

        CREATE TABLE review_decisions (
            id         INTEGER PRIMARY KEY AUTOINCREMENT,
            run_id     INTEGER NOT NULL REFERENCES runs(id),
            round      INTEGER NOT NULL,
            action     TEXT NOT NULL,
            selected   TEXT NOT NULL,
            dismissed  TEXT NOT NULL,
            note       TEXT NULL,
            created_at TEXT NOT NULL
        );
        CREATE INDEX ix_review_decisions_run ON review_decisions(run_id);
        """;

    /// <summary>
    /// User_version 9 to 10: run metrics. Usage columns on executions (NULL = unknown), lines per task, pauses and
    /// interventions. Runs that exist before the upgrade get metrics_recorded = 0 and the interventions derivable from
    /// review_decisions and proceeds_from.
    /// </summary>
    public const string UpgradeToV10 = """
        ALTER TABLE executions ADD COLUMN cache_creation_tokens INTEGER NULL;
        ALTER TABLE executions ADD COLUMN cache_read_tokens INTEGER NULL;
        ALTER TABLE executions ADD COLUMN cost_usd REAL NULL;
        ALTER TABLE executions ADD COLUMN turns INTEGER NULL;
        ALTER TABLE executions ADD COLUMN api_duration_ms INTEGER NULL;
        ALTER TABLE tasks ADD COLUMN lines_added INTEGER NULL;
        ALTER TABLE tasks ADD COLUMN lines_removed INTEGER NULL;
        ALTER TABLE runs ADD COLUMN metrics_recorded INTEGER NOT NULL DEFAULT 0;

        CREATE TABLE run_pauses (
            run_id     INTEGER NOT NULL REFERENCES runs(id),
            paused_at  TEXT NOT NULL,
            resumed_at TEXT NULL,
            reason     TEXT NOT NULL
        );
        CREATE INDEX ix_run_pauses_run ON run_pauses(run_id);

        CREATE TABLE interventions (
            id     INTEGER PRIMARY KEY AUTOINCREMENT,
            run_id INTEGER NOT NULL REFERENCES runs(id),
            kind   TEXT NOT NULL,
            at     TEXT NOT NULL,
            note   TEXT NULL
        );
        CREATE INDEX ix_interventions_run ON interventions(run_id);

        INSERT INTO interventions (run_id, kind, at, note)
            SELECT run_id, 'fix', created_at, NULL FROM review_decisions WHERE action = 'SendBack' ORDER BY id;
        INSERT INTO interventions (run_id, kind, at, note)
            SELECT run_id, 'accept', created_at, NULL FROM review_decisions WHERE action = 'Accept' ORDER BY id;
        INSERT INTO interventions (run_id, kind, at, note)
            SELECT id, 'proceed', created_at, NULL FROM runs WHERE proceeds_from IS NOT NULL;
        INSERT INTO interventions (run_id, kind, at, note)
            SELECT proceeds_from, 'proceed', created_at, NULL FROM runs WHERE proceeds_from IS NOT NULL;
        """;

    /// <summary>User_version 10 to 11: benchmarks, their items, and the base commit and benchmark of a run.</summary>
    public const string UpgradeToV11 = """
        ALTER TABLE runs ADD COLUMN base_commit TEXT NULL;
        ALTER TABLE runs ADD COLUMN bench_id INTEGER NULL;

        CREATE TABLE bench_runs (
            id          INTEGER PRIMARY KEY AUTOINCREMENT,
            label       TEXT NULL,
            k           INTEGER NOT NULL,
            config_json TEXT NOT NULL,
            created_at  TEXT NOT NULL,
            finished_at TEXT NULL
        );

        CREATE TABLE bench_items (
            bench_id   INTEGER NOT NULL REFERENCES bench_runs(id),
            case_name  TEXT NOT NULL,
            iteration  INTEGER NOT NULL,
            run_id     INTEGER NOT NULL REFERENCES runs(id),
            result     TEXT NULL,
            grade_json TEXT NULL,
            PRIMARY KEY (bench_id, case_name, iteration)
        );
        """;

    /// <summary>User_version 11 to 12: blocked tasks (the dependency and the reason) and the unblocks of a run with their notes.</summary>
    public const string UpgradeToV12 = """
        ALTER TABLE tasks ADD COLUMN blocked_on TEXT NULL;
        ALTER TABLE tasks ADD COLUMN blocked_reason TEXT NULL;

        CREATE TABLE run_unblocks (
            id         INTEGER PRIMARY KEY AUTOINCREMENT,
            run_id     INTEGER NOT NULL REFERENCES runs(id),
            note       TEXT NULL,
            created_at TEXT NOT NULL
        );
        CREATE INDEX ix_run_unblocks_run ON run_unblocks(run_id);
        """;

    /// <summary>User_version 12 to 13: backend binding and execution provenance.</summary>
    public const string UpgradeToV13 = """
        ALTER TABLE runs ADD COLUMN agent_backend TEXT NOT NULL DEFAULT 'claude-code';
        ALTER TABLE executions ADD COLUMN agent_backend TEXT NULL;
        ALTER TABLE executions ADD COLUMN provider TEXT NULL;
        UPDATE executions SET agent_backend = 'claude-code' WHERE role <> 'factory';
        """;

    /// <summary>User_version 13 to 14: the saved Git hosting destination for each run.</summary>
    public const string UpgradeToV14 = """
        ALTER TABLE runs ADD COLUMN hosting_provider TEXT NOT NULL DEFAULT 'azure-devops';
        ALTER TABLE runs ADD COLUMN github_repository TEXT NULL;
        """;

    /// <summary>User_version 14 to 15: the last read outcome of each run's pull request.</summary>
    public const string UpgradeToV15 = """
        CREATE TABLE pr_outcomes (
            run_id             INTEGER PRIMARY KEY REFERENCES runs(id),
            status             TEXT NOT NULL,
            created_at         TEXT NOT NULL,
            closed_at          TEXT NULL,
            merged_as_is       INTEGER NULL,
            human_commits      INTEGER NULL,
            human_lines_added  INTEGER NULL,
            human_lines_removed INTEGER NULL,
            revert_pr_id       INTEGER NULL,
            final              INTEGER NOT NULL,
            synced_at          TEXT NOT NULL
        );
        """;

    /// <summary>User_version 5 to 6: the verify results of a run's last accepted attempt.</summary>
    public const string UpgradeToV6 = """
        CREATE TABLE verify_results (
            run_id      INTEGER NOT NULL REFERENCES runs(id),
            seq         INTEGER NOT NULL,
            name        TEXT NOT NULL,
            passed      INTEGER NOT NULL,
            exit_code   INTEGER NULL,
            duration_ms INTEGER NOT NULL,
            PRIMARY KEY (run_id, seq)
        );
        """;

    /// <summary>User_version 3 to 4: the tasks of a run and its re-plans, and the task an execution, feedback or review belongs to; criteria, areas, changed files and met are JSON text.</summary>
    // The operator selection must survive an interrupted dispatch. No legacy rows are inferred.
    public const string HandoffRecoverySelections = """
        CREATE TABLE IF NOT EXISTS handoff_recovery_selections (
            run_id INTEGER NOT NULL,
            task_number INTEGER NOT NULL,
            source_execution_id INTEGER NOT NULL UNIQUE REFERENCES executions(id),
            reserved INTEGER NOT NULL DEFAULT 0 CHECK (reserved IN (0, 1)),
            PRIMARY KEY (run_id, task_number),
            FOREIGN KEY (run_id, task_number) REFERENCES task_recovery_handoffs(run_id, task_number)
        );
        """;

    public const string PanelRepairAssignments = """
        CREATE TABLE IF NOT EXISTS panel_repair_assignments (
            run_id INTEGER NOT NULL,
            task_number INTEGER NOT NULL,
            findings TEXT NOT NULL,
            criterion_context TEXT NOT NULL,
            PRIMARY KEY (run_id, task_number),
            FOREIGN KEY (run_id, task_number) REFERENCES tasks(run_id, number)
        );
        """;

    public const string UpgradeToV4 = """
        ALTER TABLE executions ADD COLUMN task INTEGER NULL;
        ALTER TABLE attempt_feedback ADD COLUMN task INTEGER NULL;
        ALTER TABLE reviews ADD COLUMN task INTEGER NULL;

        CREATE TABLE tasks (
            run_id        INTEGER NOT NULL REFERENCES runs(id),
            number        INTEGER NOT NULL,
            plan          INTEGER NOT NULL,
            title         TEXT NOT NULL,
            description   TEXT NOT NULL,
            criteria      TEXT NOT NULL,
            areas         TEXT NOT NULL,
            state         TEXT NOT NULL,
            commit_sha    TEXT NULL,
            changed_files TEXT NULL,
            created_at    TEXT NOT NULL,
            finished_at   TEXT NULL,
            PRIMARY KEY (run_id, number)
        );

        CREATE TABLE replans (
            run_id      INTEGER NOT NULL REFERENCES runs(id),
            plan         INTEGER NOT NULL,
            failed_task  INTEGER NOT NULL,
            execution_id INTEGER NOT NULL,
            solvable     INTEGER NOT NULL,
            reason       TEXT NOT NULL,
            met          TEXT NOT NULL,
            created_at   TEXT NOT NULL
        );
        CREATE INDEX ix_replans_run ON replans(run_id);
        """;
}
