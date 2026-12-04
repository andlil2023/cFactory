using System.Text.Json;

namespace CFactory.Core;

/// <summary>Trusted host configuration, never supplied by the selection agent.</summary>
public sealed record TestImpactPilot
{
    public List<string> Replaces { get; init; } = [];
    public List<string> AssignedProjects { get; init; } = [];
    public Dictionary<string, SelectedTestDiscoveryTarget> Projects { get; init; } = [];

    public void Validate(IReadOnlyList<VerifyCommand> commands)
    {
        string[] names = ["Agents", "Core", "Dashboard", "Host", "Storage", "Workspaces"];
        if (Projects.Count != 6 || names.Any(n => !Projects.TryGetValue("CFactory." + n + ".Tests", out var t) ||
            Path.GetFileName(t.ProjectPath.Replace('\\', '/')) != "CFactory." + n + ".Tests.csproj"))
            throw new InvalidOperationException("Test-impact selection is limited to cFactory's six pilot projects.");
        if (AssignedProjects.Count == 0 || AssignedProjects.Any(p => !Projects.ContainsKey(p)) ||
            Replaces.Count == 0 || Replaces.Distinct().Count() != Replaces.Count ||
            Replaces.Any(n => commands.Count(c => c.Name == n &&
                Path.GetFileNameWithoutExtension(c.Command).Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
                c.Args.FirstOrDefault() == "test") != 1))
            throw new InvalidOperationException("Pilot requires assigned projects and explicitly named dotnet test commands to replace.");
    }

    public IReadOnlyDictionary<string, SelectedTestDiscoveryTarget> Targets(string root)
    {
        string DeliveredPath(string path)
        {
            var full = Path.GetFullPath(path, root);
            var relative = Path.GetRelativePath(root, full);
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidOperationException("Pilot projects and assemblies must belong to the delivered task worktree, not the original checkout.");
            return full;
        }
        return Projects.ToDictionary(p => p.Key, p => p.Value with
        {
            ProjectPath = DeliveredPath(p.Value.ProjectPath),
            AssemblyPath = DeliveredPath(p.Value.AssemblyPath),
            ConsolePath = Path.GetFullPath(p.Value.ConsolePath, root),
            AdapterPath = Path.GetFullPath(p.Value.AdapterPath, root)
        });
    }
}

public sealed record ImpactTest(SelectedTest Test, string Reason, IReadOnlyList<string> Criteria);
public sealed record ImpactSelection(bool BehaviorChanged, string? NoImpactReason,
    IReadOnlyList<ImpactTest> Tests, IReadOnlyList<string> Gaps);
public sealed record ImpactCriterionEvidence(string Criterion, IReadOnlyList<SelectedTestEvidence> Tests);
public sealed record TestImpactReport(int? Task, int Attempt, ImpactSelection? Selection,
    SelectedTestSelectionEvidence Evidence, IReadOnlyList<ImpactCriterionEvidence> Criteria,
    IReadOnlyList<SelectedTestEvidence> Regressions, double SelectionSeconds, double ExecutionSeconds,
    string? Error)
{
    public bool Satisfied => Error is null;
    /// <summary>Retry overhead before this selection, excluding selection/execution already reported separately.</summary>
    public double GapRetrySeconds { get; init; }
}

public static class TestImpactEvidence
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    public static ImpactSelection? Parse(string? text)
    {
        try
        {
            using var doc = FinalJson.LastObject(text);
            if (doc is null || !doc.RootElement.TryGetProperty("behaviorChanged", out _) ||
                !doc.RootElement.TryGetProperty("tests", out _) || !doc.RootElement.TryGetProperty("gaps", out _)) return null;
            return doc.RootElement.Deserialize<ImpactSelection>(Json);
        }
        catch (JsonException) { return null; }
    }

    public static string? Validate(ImpactSelection? selection, IReadOnlyCollection<string> criteria,
        IReadOnlyCollection<string> projects)
    {
        if (selection is null || selection.Tests is null || selection.Gaps is null)
            return "Unreadable selection. Return the required structured selection.";
        if (selection.Gaps.Count > 0) return "Add or update focused tests for the reported gaps: " + string.Join("; ", selection.Gaps);
        if (selection.Tests.Any(t => t is null || t.Test is null || t.Criteria is null ||
            !projects.Contains(t.Test.Project) || string.IsNullOrWhiteSpace(t.Reason) ||
            t.Criteria.Any(c => !criteria.Contains(c)))) return "Invalid test, project, relevance reason, or AC mapping.";
        if (selection.Tests.Select(t => t.Test).Distinct().Count() != selection.Tests.Count)
            return "Duplicate test selections are not allowed; combine their AC mappings.";
        if (selection.Tests.Count == 0 && (selection.BehaviorChanged || string.IsNullOrWhiteSpace(selection.NoImpactReason)))
            return "Behavior changes require a focused test; empty selection requires a non-behavioral-impact explanation.";
        var missing = criteria.Where(c => !selection.Tests.Any(t => t.Criteria.Contains(c))).ToArray();
        return missing.Length == 0 ? null : "Add focused test evidence for linked ACs: " + string.Join(", ", missing);
    }

    public static TestImpactReport Reconcile(int? task, int attempt, ImpactSelection selection,
        IReadOnlyCollection<string> criteria, SelectedTestSelectionEvidence evidence, double selectionSeconds = 0, double executionSeconds = 0)
    {
        var actual = evidence.Projects.SelectMany(p => p.Tests).ToArray();
        var maps = criteria.Select(c => new ImpactCriterionEvidence(c, selection.Tests.Where(t => t.Criteria.Contains(c))
            .SelectMany(t => actual.Where(a => a.Request == t.Test)).ToArray())).ToArray();
        var complete = selection.Tests.All(t => actual.Count(a => a.Request == t.Test) == 1) &&
            actual.Length == selection.Tests.Count && actual.All(a => a.Outcome == SelectedTestOutcome.Passed) && evidence.Projects.All(p => p.Error is null) &&
            maps.All(m => m.Tests.Count > 0 && m.Tests.All(t => t.Outcome == SelectedTestOutcome.Passed));
        var regressions = selection.Tests.Where(t => t.Criteria.Count == 0)
            .SelectMany(t => actual.Where(a => a.Request == t.Test)).ToArray();
        return new(task, attempt, selection, evidence, maps, regressions, selectionSeconds, executionSeconds,
            complete ? null : "Selected tests or linked ACs lack complete passing evidence. Repair failed, skipped, missing or unexecuted tests and reassess the diff.");
    }
}
