using System.Text.RegularExpressions;

namespace CFactory.Core;

/// <summary>Allowlisted fragments from VerifyOutputDigest. Never forward a raw message or assertion value.</summary>
internal static class FailureExcerpt
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Compiler = new(@"^- (?<file>.+?)(?<pos>\([0-9]{1,7}(,[0-9]{1,7})?\))?: error (?<code>(CS|FS|BC|MSB|CA|RZ)\d{3,6}): (?<cause>.*)$", Options);
    private static readonly Regex Source = new(@"^([\w. -]+/)*[\w. -]+\.(cs|fs|vb|razor|cshtml|csproj|fsproj|vbproj|props|targets)$", Options | RegexOptions.IgnoreCase);
    private static readonly Regex Cause = new(@"^(The name|A local or parameter named|A local variable named|The type or namespace name|Use of unassigned local variable|The variable) '(?<name>[a-zA-Z_]\w*)'", Options);
    private static readonly Regex Assertion = new(@"^Assert\.(?<kind>Equal|NotEqual|Contains|DoesNotContain|True|False|Null|NotNull|Single|Empty|NotEmpty|Throws|ThrowsAsync|IsType|IsAssignableFrom|Same|NotSame|StartsWith|EndsWith|Matches|All|Collection|Equivalent|InRange)\(\)", Options);
    private static readonly Regex Scalar = new(@"^(Expected|Actual):\s*(null|True|False|true|false|-?[0-9]{1,9}(\.[0-9]{1,6})?)( Expected:.*| Actual:.*)?$", Options);
    private static readonly Regex Frame = new(@"^at .+ in (?<file>.+):line (?<line>[0-9]{1,7})$", Options);

    private static string? FileName(string path) => Source.IsMatch(path) && ExecutionDiagnostics.Label(path, true) == path ? path : null;

    internal static IEnumerable<string> Lines(string details)
    {
        var lines = details.Split('\n');
        var build = lines.Select(line => Compiler.Match(line.TrimEnd())).FirstOrDefault(m => m.Success);
        if (build is not null)
        {
            var code = build.Groups["code"].Value;
            var location = FileName(build.Groups["file"].Value) is { } file ? file + build.Groups["pos"].Value + ": " : "";
            var name = Cause.Match(build.Groups["cause"].Value).Groups["name"].Value;
            var symbol = name.Length == 0 ? "" : " '" + ExecutionDiagnostics.Label(name) + "'";
            var cause = code switch
            {
                "CS0103" => "Name" + symbol + " does not exist in the current context",
                "CS0136" => "Local or parameter" + symbol + " conflicts with an enclosing scope",
                "CS0128" => "Local" + symbol + " already defined in this scope",
                "CS0246" => "Type or namespace" + symbol + " could not be found",
                "CS0165" => "Use of unassigned local variable" + symbol,
                "CS1002" => "; expected",
                _ => ""
            };
            yield return "Compiler/build diagnostic: " + location + code + (cause.Length == 0 ? "" : ": " + cause);
            yield break;
        }
        var start = Array.FindIndex(lines, line => line.StartsWith("Failed tests (", StringComparison.Ordinal));
        if (start < 0 || start + 1 >= lines.Length || !lines[start + 1].StartsWith("- ", StringComparison.Ordinal)) yield break;
        var method = lines[start + 1][2..].Split('(', 2)[0];
        if (Regex.IsMatch(method, @"^\w+(\.\w+)+$", Options)) yield return "First failed test: " + ExecutionDiagnostics.Label(method);
        // Never join a message in one test to the frame or values of another.
        var body = lines.Skip(start + 2).TakeWhile(l => l.StartsWith("  ", StringComparison.Ordinal)).Select(l => l.Trim()).ToArray();
        var assertion = body.Select(line => Assertion.Match(line)).FirstOrDefault(m => m.Success);
        if (assertion is not null)
        {
            yield return "Assert." + assertion.Groups["kind"].Value + "()";
            foreach (var label in new[] { "Expected:", "Actual:" })
            {
                foreach (var line in body)
                {
                    var index = line.IndexOf(label, StringComparison.Ordinal);
                    if (index < 0 || (index != 0 && !line.StartsWith("Assert.", StringComparison.Ordinal))) continue;
                    var scalar = Scalar.Match(line[index..]);
                    if (scalar.Success) yield return label + " " + scalar.Groups[2].Value;
                    break;
                }
            }
        }
        foreach (var line in body)
            if (Frame.Match(line) is { Success: true } frame && FileName(frame.Groups["file"].Value) is { } source)
            {
                yield return source + ":line " + frame.Groups["line"].Value;
                break;
            }
    }
}
