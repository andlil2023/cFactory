namespace CFactory.Contracts;

/// <summary>
/// Model and token counts come from the run's executions: last non-empty model, summed tokens.
/// ExecutionCount and FinishedExecutionCount let a viewer see that an execution started or ended.
/// </summary>
public sealed record RunDto(long Id, string Source, string Title, string State, string? FailureReason,
    string SnapshotSha256, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt,
    string? Model, int InputTokens, int OutputTokens,
    string? Repo = null, string? Branch = null, string? CommitSha = null, long? ProceedsFrom = null,
    int ExecutionCount = 0, int FinishedExecutionCount = 0, int TaskCount = 0, int TasksDone = 0,
    long? PullRequestId = null, string? PullRequestUrl = null, DateTimeOffset? ResumeAt = null,
    bool HasWorktree = false, IReadOnlyList<string>? BlockedOnNames = null, string AgentBackend = "claude-code",
    string HostingProvider = "azure-devops", string? GitHubRepository = null, bool IsHeld = false)
{
    /// <summary>The distinct dependency names of the run's Blocked tasks; empty when none.</summary>
    public IReadOnlyList<string> BlockedOn { get; init; } = BlockedOnNames ?? [];
}

public sealed record SubmitGitHubIssueRequest(string Issue, string? Repo = null);

/// <summary>Result of a dashboard action. PullRequestUrl is set only by a successful OpenPullRequest.</summary>
public sealed record RunActionResultDto(bool Success, string Message, string? PullRequestUrl = null)
{
    /// <summary>The factory refused an external-completion write because the run is no longer eligible.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExternalCompletionIneligible { get; init; }
}

/// <summary>Send review items back. Findings are item references ("12:0", "12:criterion:AC2", "12:error"); All selects every blocking item.</summary>
public sealed record FixRequest(IReadOnlyList<string> Findings, string? Note = null, bool All = false);

public sealed record AcceptRequest(string? Note = null);
public sealed record RecoverySourceDto(int Plan, int TaskNumber, long ExecutionId);
public sealed record HandoffCandidateDto(string Tree, string Content);
public sealed record RecoveryCandidateDto(RecoverySourceDto Source, bool CanResume, HandoffCandidateDto? Handoff = null);
public sealed record RetryRequest(string? Note = null, string? Mode = null, RecoverySourceDto? Source = null, string? Model = null);
public sealed record UnblockRequest(string? Note = null);

public sealed record UnblockDto(string? Note, DateTimeOffset At);

public sealed record ExecutionDto(long Id, long RunId, string Stage, string Role, string Model, string State,
    DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, int InputTokens, int OutputTokens, string? Error, int Attempt = 1,
    int? Task = null, string? AgentBackend = null, string? Provider = null)
{
    /// <summary>Null on responses from hosts that do not publish request policy evidence.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RequestPolicyDto? RequestPolicy { get; init; }
}

/// <summary>Position is zero-based in the captured inventory; Revision identifies this definition's content.</summary>
public sealed record PolicyDefinitionDto(int Position, string Id, string Revision)
{
    /// <summary>
    /// Null for ordinary text. "utf16-hex" means Id contains four uppercase hex digits per UTF-16
    /// code unit (in string order), so even an unpaired surrogate can be recovered without replacement.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? IdEncoding { get; init; }
}

/// <summary>All available captured occurrences, in canonical order. An empty inventory is a known capture.</summary>
public sealed record CapturedPolicyDto(string Revision, IReadOnlyList<PolicyDefinitionDto> Definitions);

/// <summary>
/// Prepared is null when preparation is unconfirmed or not applicable. IncludedRules is null when inclusion
/// is unknown or not applicable, empty when a prepared request included no Markdown rule definitions.
/// PolicyRevision identifies the matched capture, or is null when there is no verified match.
/// Dispatch is "unknown", "not-applicable", "not-dispatched", "intent-recorded", or "runner-returned".
/// Intent does not establish runner entry. Runner return is local evidence only, not remote delivery or compliance.
/// </summary>
public sealed record RequestPolicyDto(bool? Prepared, string Dispatch, string? PolicyRevision,
    IReadOnlyList<PolicyDefinitionDto>? IncludedRules, string? Reviewer = null, int? Round = null);

/// <summary>Policy-only run detail. The execution keys refer to the normal detail response.</summary>
public sealed record RunPolicyDetailDto(long RunId, CapturedPolicyDto? CapturedPolicy,
    IReadOnlyDictionary<long, RequestPolicyDto> Executions);

/// <summary>Fetch policy separately from log output. Continuations must identify the same serialized view.</summary>
public sealed record RunPolicyChunkQuery(long RunId, int Offset = 0, string? Revision = null);
public sealed record RunPolicyChunkDto(string Revision, byte[] Bytes, bool IsLast)
{
    public const int MaxBytes = 32 * 1024;
}

/// <summary>State is the task state's name. Attempts is the highest implement attempt, 0 when none.</summary>
public sealed record TaskDto(int Number, int Plan, string Title, string Description, IReadOnlyList<string> Criteria,
    IReadOnlyList<string> Areas, string State, int Attempts, string? CommitSha, IReadOnlyList<string> ChangedFiles,
    int? FixRound = null, string? Explanation = null, string? BlockedOn = null, string? BlockedReason = null,
    SatisfactionDto? AlreadySatisfied = null);

public sealed record SatisfactionEvidenceDto(string Criterion, string File, int Line, string Observation, string Verification,
    string? VerificationFile = null, int? VerificationLine = null, string? Command = null);
public sealed record SatisfactionDto(long ReviewExecutionId, string Candidate, IReadOnlyList<SatisfactionEvidenceDto> Proposal,
    IReadOnlyList<SatisfactionEvidenceDto> IndependentEvidence);

public sealed record ReplanLimitsDto(int MaxNewTasksPerReplan, int MaxReplacedTasksPerRun);
public sealed record ReplanDto(int Plan, int FailedTask, bool Solvable, string Reason, IReadOnlyList<string> Met, DateTimeOffset At,
    ReplanLimitsDto? Limits = null);

public sealed record OutputEventDto(long ExecutionId, int Seq, DateTimeOffset At, string Kind, string Text);

public sealed record AttemptFeedbackDto(string Step, int Attempt, string Source, string Reason, string Summary,
    string Details, IReadOnlyList<string> ChangedFiles, int? Task = null)
{
    public long? Id { get; init; }
}

public sealed record VerdictDecisionDto(string Id, string Original, string OriginalSeverity, string? EffectiveSeverity,
    string Reason, string Action, string? Justification);

public sealed record VerdictAuditDto(int? TaskNumber, int Attempt, long ReviewExecutionId, string Status,
    IReadOnlyList<VerdictDecisionDto> Decisions, long? CorrectionExecutionId, string? Error, string? CorrectionResponse);

public sealed record ReviewFindingDto(string Severity, string? Rule, string? File, int? Line, string Problem, string? Fix,
    string? Criterion = null, string? History = null, string? Origin = null); // origin is reviewer-reported for repair blockers

public sealed record ReviewDto(int Attempt, long ExecutionId, string Outcome, string Summary,
    IReadOnlyList<string> Rules, IReadOnlyList<ReviewFindingDto> Findings, DateTimeOffset? At, int? Task = null, IReadOnlyList<ReviewCriterionDto>? CriteriaResults = null) // "approved" | "rejected" | "unavailable"
{
    public bool FindingsUnavailable { get; init; }

    /// <summary>Persisted review identity, when supplied by the store.</summary>
    public long? Id { get; init; }

    /// <summary>Per-criterion results of a final review; empty for a task review.</summary>
    public IReadOnlyList<ReviewCriterionDto> Criteria { get; init; } = CriteriaResults ?? [];
}

public sealed record ReviewCriterionDto(string Id, bool Met, string Reason);

public sealed record CriterionDto(string Id, string Text, string? Source, string Check, string? How); // "test" | "review" | "manual"

public sealed record GapDto(string Severity, string? Criterion, string Problem, string? Assumption, bool Accepted); // "blocking" | "note"

public sealed record AreaDto(string Path, string? Why);

/// <summary>HasProposal: the run has a proposal, which GET /api/runs/{id}/proposal returns.</summary>
public sealed record SpecificationDto(long ExecutionId, string Outcome, string Summary, IReadOnlyList<CriterionDto> Criteria,
    IReadOnlyList<GapDto> Gaps, IReadOnlyList<AreaDto> Areas, DateTimeOffset At, bool HasProposal); // "clear" | "needs-clarification" | "proceeded"

public sealed record ProposalDto(int PbiId, string SnapshotText, IReadOnlyList<string> Criteria, IReadOnlyList<string> BlockingGaps);

public sealed record EvidenceEntryDto(string File, int? Line, string Note);

/// <summary>Status: "met" | "not met" | "manual" | "not judged" | "unavailable". Check: "test" | "review" | "manual".</summary>
public sealed record EvidenceCriterionDto(string Id, string Text, string Check, string Status, string Reason,
    IReadOnlyList<EvidenceEntryDto> Evidence);

public sealed record VerifyResultDto(string Name, bool Passed, int? ExitCode, long DurationMs);

/// <summary>Decision is "sent-back" | "dismissed" | "accepted-open" | "".</summary>
public sealed record ReviewerFindingDto(string Ref, string Severity, string? File, int? Line, string Problem, string? Fix,
    string Decision, string? History = null);

/// <summary>Status is "pass" | "fail" | "error" | "unavailable" | "passed-by-decision".</summary>
public sealed record ReviewerResultDto(string Name, string? Model, int Round, string Status, string Summary, long ExecutionId,
    IReadOnlyList<ReviewerFindingDto> Findings, IReadOnlyList<string> UnmetCriteria)
{
    public bool FindingsUnavailable { get; init; }

    /// <summary>Item references of the unmet criteria, parallel to UnmetCriteria ("&lt;reviewId&gt;:criterion:&lt;id&gt;").</summary>
    public IReadOnlyList<string> UnmetRefs { get; init; } = [];
    /// <summary>Item reference of an errored reviewer ("&lt;reviewId&gt;:error"), else null.</summary>
    public string? ErrorRef { get; init; }
}

/// <summary>Action is "send-back" | "accept".</summary>
public sealed record ReviewDecisionDto(int Round, string Action, IReadOnlyList<string> Selected, IReadOnlyList<string> Dismissed,
    string? Note, DateTimeOffset At);

public sealed record ReviewerSelectionDto(string Name, bool Selected, string Reason);

/// <summary>A saved routing snapshot, independent of reviewer results. A round can have no eligible reviewers.</summary>
public sealed record ReviewRoutingRoundDto(int Round, IReadOnlyList<ReviewerSelectionDto> Selections);

public sealed record EvidenceDto(IReadOnlyList<EvidenceCriterionDto> Criteria, IReadOnlyList<VerifyResultDto> Verify,
    IReadOnlyList<ReviewerResultDto>? ReviewerResults = null, IReadOnlyList<ReviewDecisionDto>? DecisionList = null,
    int MaxReviewRounds = 3)
{
    /// <summary>Some persisted review evidence is unreadable, including in superseded or non-panel reviews.</summary>
    public bool ReviewHistoryUnreadable { get; init; }
    public IReadOnlyList<ReviewerResultDto> Reviewers { get; init; } = ReviewerResults ?? [];
    public IReadOnlyList<ReviewDecisionDto> Decisions { get; init; } = DecisionList ?? [];
    public IReadOnlyList<ReviewRoutingRoundDto> RoutingRounds { get; init; } = [];
    /// <summary>In mixed-mode history, the latest recorded empty legacy panel, if any.</summary>
    public int? LatestEmptyLegacyReviewRound { get; init; }
}

/// <summary>Failed final-run tests by how task-time test selection treated them.</summary>
public sealed record TaskCompletionDto(long RunId, int Number, string State, string Evidence, string Review,
    IReadOnlyList<TaskProofDto> Criteria, IReadOnlyList<TaskFindingDto> Findings, IReadOnlyList<string> Required,
    IReadOnlyList<string> Actions, TaskObservationDto? Observation, string? PlannedObservation = null);
public sealed record TaskProofDto(string Id, string? Text, string Check, string? How);
public sealed record TaskFindingDto(string Id, string Problem, string? Fix);
public sealed record TaskObservationDto(long Edit, int Attempt, int Limit, string? Candidate, string? Reason,
    string? Diagnostic, IReadOnlyList<TaskCheckDto> Commands, IReadOnlyList<TaskCaseDto> Cases, int Omitted);
public sealed record TaskCheckDto(string Name, bool Passed, int? ExitCode);
public sealed record TaskCaseDto(string Scope, string Method, string Name, string Outcome, string? Project);

public sealed record FinalRunMissesDto(int Selected, int Trimmed, int Unselected);
public sealed record FinalVerificationRetryDto(string CandidateSha, long FailedExecutionId, long RetryExecutionId,
    string RetryState, IReadOnlyList<string> OriginalFailures, IReadOnlyList<string> RetryFailures,
    IReadOnlyList<string> SuspectedFlakyTests);

public sealed record RunDetailDto(RunDto Run, string SnapshotText, IReadOnlyList<ExecutionDto> Executions,
    IReadOnlyList<OutputEventDto> Output, string? WorktreePath = null,
    IReadOnlyList<string>? ChangedFiles = null, IReadOnlyList<AttemptFeedbackDto>? Feedback = null,
    IReadOnlyList<ReviewDto>? Reviews = null, SpecificationDto? Specification = null,
    IReadOnlyList<TaskDto>? Tasks = null, IReadOnlyList<ReplanDto>? Replans = null,
    EvidenceDto? Evidence = null)
{
    public IReadOnlyList<TaskCompletionDto> TaskCompletion { get; init; } = [];
    /// <summary>The run's unblocks, oldest first.</summary>
    public IReadOnlyList<UnblockDto> Unblocks { get; init; } = [];
    public IReadOnlyList<VerdictAuditDto> VerdictAudits { get; init; } = [];
    public RecoveryCandidateDto? Recovery { get; init; }
    /// <summary>Null unless a failed final verification recorded a <c>test-impact-misses</c> event.</summary>
    public FinalRunMissesDto? FinalRunMisses { get; init; }
    public IReadOnlyList<FinalVerificationRetryDto> FinalVerificationRetries { get; init; } = [];
    /// <summary>Null when no captured inventory is available; never reconstructed from live files or reviews.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CapturedPolicyDto? CapturedPolicy { get; init; }
}

public sealed record SubmitRequest(string Source, string Title, string SnapshotText, string? Repo = null);

public sealed record FactoryStateDto(string MachineName, IReadOnlyList<RunDto> Runs);
