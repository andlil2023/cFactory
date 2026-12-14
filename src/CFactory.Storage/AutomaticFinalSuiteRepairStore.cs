using CFactory.Core;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage;

public sealed partial class SqliteRunStore : IAutomaticFinalSuiteRepairStore
{
    private const string SuiteRepairStage = IAutomaticFinalSuiteRepairStore.Stage;

    public Task<AutomaticFinalSuiteRepairResult> AllocateAutomaticFinalSuiteRepairAsync(long runId, int plan,
        string candidateSha, long invocationId, int commandPosition, TaskDraft repair, CancellationToken ct = default) =>
        AllocateAutomaticFinalSuiteRepairAsync(runId, plan, candidateSha, invocationId, commandPosition, repair, FactoryConfig.DefaultMaxTasks, ct);

    public Task<AutomaticFinalSuiteRepairResult> AllocateAutomaticFinalSuiteRepairAsync(long runId, int plan,
        string candidateSha, long invocationId, int commandPosition, TaskDraft repair, int maxTasks, CancellationToken ct) => WriteAsync(async conn =>
    {
        // Serialize the check and both inserts across store instances, not just this process's writer lock.
        ct.ThrowIfCancellationRequested();
        using var tx = conn.BeginTransaction(deferred: false);
        SqliteCommand Command(string sql)
        {
            var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$run", runId);
            return cmd;
        }
        using var used = Command("SELECT id FROM executions WHERE run_id=$run AND stage=$stage AND role='factory' ORDER BY id LIMIT 1");
        used.Parameters.AddWithValue("$stage", SuiteRepairStage);
        if (await used.ExecuteScalarAsync() is long prior) return new AutomaticFinalSuiteRepairResult(AutomaticFinalSuiteRepairStatus.AlreadyAllocated, ExecutionId: prior);

        using var source = Command("""
            SELECT e.id FROM final_suite_task_boundaries b
            JOIN final_verification_invocations i ON i.id=b.invocation_id AND i.run_id=b.run_id
            JOIN runs r ON r.id=i.run_id
            JOIN final_verification_enrollments s ON s.run_id=r.id
            JOIN executions e ON e.id=i.execution_id AND e.run_id=r.id
            JOIN final_verification_outcomes o ON o.invocation_id=i.id AND o.position=$position
            WHERE b.run_id=$run AND b.plan=$plan AND b.invocation_id=$invocation
              AND r.state='Running' AND r.commit_sha=$sha AND i.candidate_sha=$sha AND i.completed=0
              AND e.stage='final-verification' AND e.role='factory' AND e.task IS NULL AND e.state='Failed' AND e.finished_at IS NOT NULL
              AND o.outcome='Failed' AND o.exit_code<>0
              AND (SELECT COUNT(*) FROM final_verification_outcomes WHERE invocation_id=i.id)=$position+1
              AND NOT EXISTS (SELECT 1 FROM final_verification_outcomes p WHERE p.invocation_id=i.id AND
                  (p.position>$position OR p.name IS NOT json_extract(s.commands_json,'$['||p.position||'].Name') OR
                   (p.position<$position AND (p.outcome<>'Passed' OR p.exit_code IS NOT 0))))
            """);
        source.Parameters.AddWithValue("$plan", plan);
        source.Parameters.AddWithValue("$sha", candidateSha);
        source.Parameters.AddWithValue("$position", commandPosition);
        source.Parameters.AddWithValue("$invocation", invocationId);
        if (repair.BlockedOn is not null || repair.FixRound is not null || await source.ExecuteScalarAsync() is not long failedExecution)
            return new AutomaticFinalSuiteRepairResult(AutomaticFinalSuiteRepairStatus.InvalidSource);

        // Replans carry forward completed tasks; replaced history is not another active slot.
        using var capacity = Command("SELECT COUNT(*) FROM tasks WHERE run_id=$run AND (state='Done' OR (plan=$plan AND state<>'Replaced'))");
        capacity.Parameters.AddWithValue("$plan", plan);
        if ((long)(await capacity.ExecuteScalarAsync())! >= maxTasks)
            return new AutomaticFinalSuiteRepairResult(AutomaticFinalSuiteRepairStatus.PlanAtCapacity);

        var task = (await WriteTaskRowsAsync(conn, tx, runId, plan, [repair], false, null, false)).Single();
        var now = Now();
        using var marker = Command("""
            INSERT INTO executions(run_id,stage,role,model,state,started_at,finished_at)
            VALUES ($run,$stage,'factory','factory','Succeeded',$now,$now) RETURNING id
            """);
        marker.Parameters.AddWithValue("$stage", SuiteRepairStage);
        marker.Parameters.AddWithValue("$now", now);
        var id = (long)(await marker.ExecuteScalarAsync())!;
        using var audit = Command("INSERT INTO output_events(execution_id,seq,at,kind,text) VALUES ($id,1,$now,$kind,$text)");
        audit.Parameters.AddWithValue("$id", id);
        audit.Parameters.AddWithValue("$now", now);
        audit.Parameters.AddWithValue("$kind", SuiteRepairStage);
        audit.Parameters.AddWithValue("$text", $"Final-verification execution {failedExecution}, invocation {invocationId}, command position {commandPosition}, repair task {task}");
        await audit.ExecuteNonQueryAsync();
        ct.ThrowIfCancellationRequested(); // Also covers a stop while queued behind an independent SQLite writer.
        await tx.CommitAsync();
        return new AutomaticFinalSuiteRepairResult(AutomaticFinalSuiteRepairStatus.Allocated, task, id);
    });
}
