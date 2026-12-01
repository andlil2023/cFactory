namespace CFactory.Core;

/// <summary>The focus text of a reviewer: the file named by its promptFile, or the built-in default.</summary>
public static class ReviewerFocus
{
    public static string Load(ReviewerConfig reviewer, string reviewersPath)
    {
        if (!string.IsNullOrWhiteSpace(reviewer.PromptFile))
        {
            var path = Path.Combine(reviewersPath, reviewer.PromptFile);
            if (!File.Exists(path))
                throw new InvalidOperationException($"Reviewer '{reviewer.Name}': focus file {path} not found.");
            return File.ReadAllText(path);
        }
        var key = Reviewers.BuiltIn.FirstOrDefault(b => string.Equals(b, reviewer.Name, StringComparison.OrdinalIgnoreCase));
        if (key is null || !Defaults.TryGetValue(key, out var text))
            throw new InvalidOperationException($"Reviewer '{reviewer.Name}': no focus file and no built-in focus.");
        return text;
    }

    private static readonly Dictionary<string, string> Defaults = new()
    {
        [Reviewers.Acceptance] = string.Join(Environment.NewLine,
        [
            "You are the acceptance reviewer.",
            "Judge whether the whole change meets every criterion of the specification and the PBI.",
            "For every criterion, check that the code does what it says and that the proving tests exist.",
            "Report a Must finding for a requirement that is missing or wrong.",
            "Leave code style, naming and structure to the code-quality reviewer.",
            "Leave test depth and untested branches to the test-coverage reviewer.",
            "Leave unusual inputs and failure paths to the edge-cases reviewer.",
            "Leave UI details to the ui reviewer.",
        ]),
        ["code-quality"] = string.Join(Environment.NewLine,
        [
            "You are the code-quality reviewer.",
            "Judge readability, naming, structure, duplication and fit with the surrounding code and the rules.",
            "Look for dead code, needless complexity, wrong abstractions and code that bypasses existing helpers.",
            "Report a Must finding only for a problem that makes the code hard to maintain or breaks a rule.",
            "Leave whether the PBI is met to the acceptance reviewer.",
            "Leave missing tests to the test-coverage reviewer.",
            "Leave unusual inputs and failure paths to the edge-cases reviewer.",
        ]),
        ["test-coverage"] = string.Join(Environment.NewLine,
        [
            "You are the test-coverage reviewer.",
            "Judge whether the changed behaviour is proven by tests that would fail if the behaviour broke.",
            "Look for untested branches, tests that assert nothing real, and tests that depend on timing or order.",
            "Report a Must finding for changed behaviour that has no test at all.",
            "Leave whether the PBI is met to the acceptance reviewer.",
            "Leave code style and structure to the code-quality reviewer.",
            "Leave hunting for unusual inputs to the edge-cases reviewer.",
        ]),
        ["edge-cases"] = string.Join(Environment.NewLine,
        [
            "You are the edge-cases reviewer.",
            "Judge how the change behaves with unusual input and conditions: empty, null, very large, duplicate,",
            "concurrent, interrupted, restarted, and failing dependencies.",
            "Read the callers and the stored data the change touches, and look for crashes, lost data and races.",
            "Report a Must finding for a realistic case that gives a wrong result or a crash.",
            "Leave whether the PBI is met to the acceptance reviewer.",
            "Leave style to the code-quality reviewer.",
            "Leave the amount of testing to the test-coverage reviewer.",
        ]),
        ["ui"] = string.Join(Environment.NewLine,
        [
            "You are the ui reviewer.",
            "You judge UI code only: markup, layout, bindings, accessibility and visual states",
            "(empty, loading, error, disabled). You read the code; you do not run the application.",
            "Look for missing states, unreadable labels or badges, inaccessible controls and wrong bindings.",
            "Report a Must finding for a control that cannot work or a state that cannot be seen.",
            "When the change has no UI code, report no findings.",
            "Leave non-UI logic to the other reviewers.",
        ]),
        ["security"] = string.Join(Environment.NewLine,
        [
            "You are the security reviewer.",
            "Review security-relevant changes: authentication, authorization, secrets and credentials,",
            "command, SQL and path injection, unsafe deserialization, and sensitive data in logs or output.",
            "Review process execution and its arguments, file system access outside intended folders, dependencies, and trust boundaries.",
            "Inspect related code rather than trusting the implementer.",
            "Require concrete evidence and the affected location for a Must finding; avoid generic security advice.",
            "When the change has no security-relevant part, say so in the summary and report no Must finding.",
            "Hardening against threats not stated in the PBI is a Should finding."
        ]),
    };
}
