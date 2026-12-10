# Test Impact Selection From Build Output Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Replace the factory's task-time test selection with a method-level reference map read from built assemblies, so a task check runs only tests related to the lines the task changed.

**Architecture:** After the task-time build, `System.Reflection.Metadata` reads the configured test assemblies and the repository assemblies beside them into a member graph. Roslyn syntax parsing turns the task diff into changed members. A reverse search selects test methods at distance 0 (direct) and 1 (one hop); they run on the built DLLs through a generated `.runsettings` filter, in budget tiers. Nothing widens to the full suite.

**Tech Stack:** C# / .NET 10, `System.Reflection.Metadata` (inbox), `Microsoft.CodeAnalysis.CSharp` 4.14.0 (already referenced by `CFactory.Core`), xUnit 2.9.3, VSTest TRX.

**Spec:** `docs/superpowers/specs/2026-12-10-test-impact-selection-design.md`

## Global Constraints

- No path may run the full configured suite at task time. A missing input shrinks the selection and is logged.
- Selection is a pure function of the worktree, the diff and the configuration. No state is kept between checks or across a host restart.
- No second build and no MSBuild project evaluation in order to select.
- Assemblies are read as data only (`PEReader`); never loaded or executed. Every path read must resolve inside the worktree.
- Dispatch edges exist only through types defined in the repository's own assemblies.
- Budget default is 120 seconds. Direct tests always run to completion.
- Test recognition is by attribute type name: `FactAttribute`, `TheoryAttribute`, `TestAttribute`, `TestCaseAttribute`, `TestCaseSourceAttribute`, `TestMethodAttribute`, `DataTestMethodAttribute`.
- New code lives in namespace `CFactory.Core.TestImpact`, folder `src/CFactory.Core/TestImpact/`.
- Build with `dotnet build CFactory.slnx --nologo`; test with `dotnet test <project> --nologo --filter "FullyQualifiedName~<Class>"`.
- Work on a branch, not `main`. Commit after each task.

## Review Focus

1. **Renamed file in the diff** (`rename from`/`rename to` headers): the old path's members must be attributed from the reconstructed base text. Test in Task 2.
2. **Two overloads, one changed:** both share a node; tests of either are selected and nothing throws. Test in Task 1.
3. **Test assembly pattern matches nothing after the build:** the check stops as a tool failure naming the pattern, not as coding feedback and not as a pass. Test in Task 5.
4. **Selection larger than a command line:** 2,000 selected methods in one assembly must still run; the filter goes through `.runsettings`. Test in Task 4.
5. **A changed file outside every project directory and not repository-wide by name** (for example `tools/data.json`): it adds nothing and is reported as left to the final run. Test in Task 3.

## File Structure

| File | Responsibility |
|---|---|
| `src/CFactory.Core/TestImpact/ReferenceMap.cs` | Graph model: nodes, edges, test cases, lookups |
| `src/CFactory.Core/TestImpact/ReferenceMapReader.cs` | Reads PE images into a `ReferenceMap` |
| `src/CFactory.Core/TestImpact/ChangedMembers.cs` | Unified diff plus current file text to changed members |
| `src/CFactory.Core/TestImpact/TestSelector.cs` | Reverse search, tiers, additions |
| `src/CFactory.Core/TestImpact/SelectionFilter.cs` | VSTest filter text and `.runsettings` content |
| `src/CFactory.Core/TestImpact/TestImpactConfig.cs` | Config record and validation (replaces `TestImpactPilot`) |
| `src/CFactory.Core/TestImpact/RepositoryAssemblies.cs` | Resolves configured globs and repository assemblies inside the worktree |
| `src/CFactory.Core/Steps/TestImpactCheck.cs` | Rewritten check: map, select, run tiers, evidence |
| `src/CFactory.Core/TestImpact/FinalRunMisses.cs` | Classifies final-run failures as selected, trimmed or unselected |
| `tests/CFactory.Core.Tests/TestImpact/FixtureCompiler.cs` | Compiles C# fixture source to in-memory assemblies for tests |
| `scripts/TiaReplay/Program.cs` | Replay and fault-injection tool on the new selector |
| `rules/testing/test-reachability.md` | Implementer rule |

---

### Task 1: Reference map and reader

**Files:**
- Create: `src/CFactory.Core/TestImpact/ReferenceMap.cs`, `src/CFactory.Core/TestImpact/ReferenceMapReader.cs`
- Create: `tests/CFactory.Core.Tests/TestImpact/FixtureCompiler.cs`, `tests/CFactory.Core.Tests/TestImpact/ReferenceMapReaderTests.cs`

**Interfaces:**
- Produces:

```csharp
namespace CFactory.Core.TestImpact;

public sealed record AssemblyImage(string Name, Stream Image, bool IsTestAssembly);

public sealed class MemberNode
{
    public int Id { get; }
    public string Type { get; }        // "Ns.Outer+Inner", generic arity as in metadata: "Ns.Box`1"
    public string Member { get; }      // "" is the type-only node; ".ctor", ".cctor", "get_X", "Foo"
    public string Assembly { get; }    // "" when only referenced, never defined in a read image
    public bool InTestAssembly { get; }
    public IReadOnlyCollection<int> References { get; }
}

public sealed record TestCase(string Assembly, string FixtureType, string Method, int NodeId)
{
    public string FullyQualifiedName => FixtureType + "." + Method;
}

public sealed class ReferenceMap
{
    public IReadOnlyList<MemberNode> Nodes { get; }
    public IReadOnlyList<TestCase> Tests { get; }
    public bool TryGet(string type, string member, out MemberNode node);
    public IReadOnlyCollection<MemberNode> MembersOf(string type);   // includes the type-only node; empty if unknown
    public bool DefinesType(string type);
    public bool IsDispatch(int fromNodeId, int toNodeId);
    public IReadOnlyCollection<string> AssemblyReferences(string assembly); // simple names from metadata
}

public static class ReferenceMapReader
{
    public static ReferenceMap Read(IEnumerable<AssemblyImage> images);
}
```

- Produces (test support): `static class FixtureCompiler { public static AssemblyImage Compile(string assemblyName, string source, bool isTest, params AssemblyImage[] references); }`. It uses `CSharpCompilation` with the runtime's trusted platform assemblies as references, emits to a `MemoryStream`, and throws with the diagnostics when compilation fails. Fixture source declares its own stub attributes (`namespace Xunit { public class FactAttribute : System.Attribute {} }` and so on), so no test framework package is needed.

Reader rules (the tests below pin each one):

- A nested type whose name starts with `<` is compiler-generated. Its members belong to the nearest enclosing user type, under the method name found between `<` and `>` of the generated type name or of the member name (`<Foo>d__3`, `<Foo>b__0`, `<Foo>g__Local|0_0` all give `Foo`).
- Edges come from IL operands (`InlineMethod`, `InlineField`, `InlineType`, `InlineTok`, `InlineSig`), method and local signatures, generic method arguments, base type, interfaces, and attribute constructors. A `typeof(X)` fixed or named argument in a custom attribute on a method or type adds an edge to every member of `X` (decode with `CustomAttribute.DecodeValue`).
- A reference to a type without a member links to the type-only node.
- Dispatch: for every type `T` and every transitive super `S` of `T` where `DefinesType(S)`, add `S::M -> T::M` for each member name present in both, and record it for `IsDispatch`. Explicit interface implementations match on the name after the last `.`.
- A test case is a method with a recognised test attribute. Each test node also references its fixture type's `.ctor` and the members named `InitializeAsync`, `Dispose`, `DisposeAsync`, and members carrying `SetUpAttribute`, `TearDownAttribute`, `OneTimeSetUpAttribute`, `OneTimeTearDownAttribute`, `TestInitializeAttribute`, `TestCleanupAttribute`.
- A test declared in an abstract or base class is listed once per concrete derived class in a test assembly, with `FixtureType` set to the derived class.

- [ ] **Step 1: Write `FixtureCompiler` and the failing tests**

```csharp
public sealed class ReferenceMapReaderTests
{
    const string Attributes = """
        namespace Xunit { public class FactAttribute : System.Attribute {} public class TheoryAttribute : System.Attribute {} }
        namespace NUnit.Framework { public class TestAttribute : System.Attribute {} public class SetUpAttribute : System.Attribute {} }
        namespace Microsoft.VisualStudio.TestTools.UnitTesting { public class TestMethodAttribute : System.Attribute {} }
        public class CoversAttribute(System.Type t) : System.Attribute {}
        """;

    static ReferenceMap Map(string production, string tests)
    {
        var prod = FixtureCompiler.Compile("Prod", production, isTest: false);
        var test = FixtureCompiler.Compile("Prod.Tests", Attributes + tests, isTest: true, prod);
        return ReferenceMapReader.Read([prod, test]);
    }

    static bool Refs(ReferenceMap m, string fromType, string fromMember, string toType, string toMember) =>
        m.TryGet(fromType, fromMember, out var a) && m.TryGet(toType, toMember, out var b) && a.References.Contains(b.Id);

    [Fact] public void Direct_call_links_test_to_member() { /* test T.A calls P.Foo(): Refs(T::A -> P::Foo) and not Refs(T::A -> P::Bar) */ }
    [Fact] public void Async_lambda_and_local_function_fold_into_owner() { /* P.Run is async, contains a lambda and a local function, each calling Q.X/Q.Y/Q.Z: Refs(P::Run -> Q::X), Q::Y, Q::Z; no node whose Type contains '<' */ }
    [Fact] public void Nested_user_type_keeps_its_own_key() { /* P+Inner.M exists as type "P+Inner" */ }
    [Fact] public void Type_only_reference_links_to_type_node() { /* method with parameter of type Q but no member use: Refs(P::M -> Q::"") and not Refs(P::M -> Q::Foo) */ }
    [Fact] public void Generic_method_argument_is_a_reference() { /* Make<Q>() => Refs(P::M -> Q::"") */ }
    [Fact] public void Typeof_in_test_attribute_links_to_every_member() { /* [Covers(typeof(Q))] on test => Refs(T::A -> Q::Foo) */ }
    [Fact] public void Dispatch_only_through_repository_types() { /* IShape.Area (repo) -> Square.Area: IsDispatch true. Square.ToString: no edge from System.Object::ToString */ }
    [Fact] public void Overloads_share_one_node() { /* P.Foo() and P.Foo(int): one node; a test calling either references it */ }
    [Fact] public void Recognises_xunit_nunit_and_mstest_tests() { /* three fixtures, one attribute each => 3 TestCases with exact FullyQualifiedName */ }
    [Fact] public void Test_references_fixture_constructor_and_setup() { /* ctor calls P.Init, [SetUp] calls P.Prep: Refs(T::A -> T::.ctor), Refs(T::A -> T::Prep) */ }
    [Fact] public void Inherited_test_is_listed_under_each_concrete_fixture() { /* abstract Base has [Fact] Shared; D1, D2 derive => Tests contains "D1.Shared" and "D2.Shared", none for Base */ }
}
```

Write every body in full; each asserts exactly what its comment states.

- [ ] **Step 2: Run to verify failure**

Run: `dotnet test tests/CFactory.Core.Tests/CFactory.Core.Tests.csproj --nologo --filter "FullyQualifiedName~ReferenceMapReaderTests"`
Expected: build error, `ReferenceMapReader` does not exist.

- [ ] **Step 3: Implement `ReferenceMap` and `ReferenceMapReader.Read`**

Decode IL with an opcode table built from `System.Reflection.Emit.OpCodes` fields; resolve tokens through an `ISignatureTypeProvider<string, int>` that returns the generic type definition's name for instantiations.

- [ ] **Step 4: Run to verify pass**

Run: the Step 2 command. Expected: 11 passed.

- [ ] **Step 5: Commit**

```bash
git add src/CFactory.Core/TestImpact tests/CFactory.Core.Tests/TestImpact
git commit -m "Add member-level reference map read from assemblies"
```

---

### Task 2: Changed members from a diff

**Files:**
- Create: `src/CFactory.Core/TestImpact/ChangedMembers.cs`
- Test: `tests/CFactory.Core.Tests/TestImpact/ChangedMembersTests.cs`

**Interfaces:**
- Produces:

```csharp
public sealed record ChangedMember(string Type, string Member);   // Member "*" means the whole type
public sealed record ChangeSet(IReadOnlyList<ChangedMember> Members, IReadOnlyList<string> OtherFiles);

public static class ChangedMembers
{
    /// readCurrent returns the worktree text of a repository-relative path, or null when absent.
    public static ChangeSet From(string unifiedDiff, Func<string, string?> readCurrent);
}
```

Rules:

- `.cs` files are parsed; `.md` files are ignored; every other path goes to `OtherFiles`. Binary diffs go to `OtherFiles`.
- New-side hunk lines are attributed in the current text. Old-side lines are attributed in the base text, which is reconstructed by reverse-applying the file's hunks to the current text (for a deleted file, from the removed lines alone). No git call.
- Attribution: method → its name; constructor → `.ctor` or `.cctor`; property → `get_X` and `set_X`, plus `.ctor` and `.cctor` when it has an initializer; indexer → `get_Item`, `set_Item`; field or event field → its name plus `.ctor` and `.cctor`; operator, conversion, enum member, record parameter list, type header (attributes, modifiers, base list), or anything else inside a type → `*`.
- A member found only in the base text is returned as-is; the selector decides what a missing member means.
- A file whose current text has syntax errors yields `*` for every type it declares.
- Type keys match `MemberNode.Type`: namespace, `+` for nesting, `` `N `` for generic arity.

- [ ] **Step 1: Write the failing tests**

```csharp
public sealed class ChangedMembersTests
{
    // Helper: Diff(path, before, after) builds a unified diff with 3 context lines.
    [Fact] public void Line_in_method_body_names_that_method() { /* expect [("N.P","Foo")] only */ }
    [Fact] public void Lambda_and_local_function_lines_name_the_enclosing_method() { }
    [Fact] public void Property_change_names_both_accessors() { /* ("N.P","get_X"), ("N.P","set_X") */ }
    [Fact] public void Field_change_names_field_and_constructors() { /* ("N.P","count"), ("N.P",".ctor"), ("N.P",".cctor") */ }
    [Fact] public void Base_list_or_record_parameter_change_is_whole_type() { /* ("N.R","*") */ }
    [Fact] public void Nested_and_generic_types_use_metadata_names() { /* ("N.Outer+Inner`1","M") */ }
    [Fact] public void Partial_class_file_needs_no_special_case() { /* file P.Extra.cs declaring partial class P => ("N.P","M") */ }
    [Fact] public void Removed_method_is_attributed_from_reconstructed_base() { /* after lacks Gone(): expect ("N.P","Gone") */ }
    [Fact] public void Deleted_file_is_attributed_from_removed_lines() { /* readCurrent returns null */ }
    [Fact] public void Renamed_file_attributes_old_and_new_members() { /* diff with "rename from a.cs" / "rename to b.cs" plus one hunk */ }
    [Fact] public void Syntax_error_file_marks_every_declared_type() { /* ("N.P","*") */ }
    [Fact] public void Non_csharp_files_are_listed_and_markdown_ignored() { /* OtherFiles == ["src/A/A.csproj","src/A/data.json"]; README.md absent */ }
}
```

- [ ] **Step 2: Run to verify failure**

Run: `dotnet test tests/CFactory.Core.Tests/CFactory.Core.Tests.csproj --nologo --filter "FullyQualifiedName~ChangedMembersTests"`
Expected: build error, `ChangedMembers` does not exist.

- [ ] **Step 3: Implement `ChangedMembers.From`**

- [ ] **Step 4: Run to verify pass.** Expected: 12 passed.

- [ ] **Step 5: Commit**

```bash
git add src/CFactory.Core/TestImpact/ChangedMembers.cs tests/CFactory.Core.Tests/TestImpact/ChangedMembersTests.cs
git commit -m "Map a task diff to changed members"
```

---

### Task 3: Selector

**Files:**
- Create: `src/CFactory.Core/TestImpact/TestSelector.cs`
- Test: `tests/CFactory.Core.Tests/TestImpact/TestSelectorTests.cs`

**Interfaces:**
- Consumes: `ReferenceMap`, `TestCase`, `ChangeSet`, `ChangedMember` (Tasks 1–2).
- Produces:

```csharp
public sealed record SelectionRequest(
    ChangeSet Changes,
    IReadOnlyList<string> ProjectFiles,          // repository-relative .csproj paths, '/' separators
    IReadOnlyList<string> FixtureFiles,          // task evidence.fixtureFiles
    Func<string, string?> ReadCurrent,
    IReadOnlyList<string> RequiredTests);        // fully qualified names, always direct

public sealed record TestSelection(
    IReadOnlyList<TestCase> Direct,
    IReadOnlyList<TestCase> OneHop,              // excludes Direct
    IReadOnlyList<IReadOnlyList<TestCase>> Unmappable,   // one list per test assembly, smallest first; excludes Direct and OneHop
    IReadOnlyList<string> LeftToFinalRun);       // changed files that added nothing

public static class TestSelector
{
    public static TestSelection Select(ReferenceMap map, SelectionRequest request);
}
```

Rules:

- Resolve each `ChangedMember`: `*` → every node of the type; a member present in the map → that node; a member absent while the type exists → every node of the type; type absent → nothing.
- Reverse 0-1 search from the changed nodes. An edge costs 0 when its caller is in a test assembly or it is a dispatch edge, else 1. Stop at distance 1. `Direct` is tests at 0, `OneHop` tests at 1.
- `FixtureFiles`: every test whose `FixtureType` is declared in such a file (parse with `ChangedMembers`' type-key logic) is added to `Direct`.
- `RequiredTests`: matching tests are added to `Direct`; unknown names are ignored.
- `OtherFiles`: the owning project is the `.csproj` in the nearest ancestor directory; its assembly is the `.csproj` file name without extension. Add every test of each test assembly that is that assembly or lists it in `AssemblyReferences`. A file with no owning project, or whose project matches no assembly in the map, goes to `LeftToFinalRun`.
- All output lists are ordered by `FullyQualifiedName` (ordinal).

- [ ] **Step 1: Write the failing tests** (fixtures compiled with `FixtureCompiler`)

```csharp
public sealed class TestSelectorTests
{
    [Fact] public void Test_calling_changed_member_is_direct() { }
    [Fact] public void Test_reaching_change_through_test_helper_is_direct() { /* T.A -> TestHelper.Make -> P.Foo */ }
    [Fact] public void Test_reaching_change_through_one_production_member_is_one_hop() { /* T.A -> P.Outer -> P.Foo */ }
    [Fact] public void Two_production_hops_are_not_selected() { }
    [Fact] public void Changed_implementation_selects_test_calling_the_interface() { /* T.A calls IShape.Area, Square.Area changed => Direct */ }
    [Fact] public void Unrelated_member_of_same_type_is_not_selected() { /* P.Bar changed; T.A calls only P.Foo => empty */ }
    [Fact] public void Changed_test_method_selects_itself() { }
    [Fact] public void Removed_member_marks_whole_type() { /* ChangedMember("N.P","Gone") with P present => tests using any P member */ }
    [Fact] public void Missing_type_adds_nothing() { }
    [Fact] public void Fixture_files_and_required_tests_are_added_to_direct() { }
    [Fact] public void Project_file_change_selects_owning_and_referencing_test_assemblies_smallest_first() { /* "src/Prod/Prod.csproj" => Unmappable has Prod.Tests tests */ }
    [Fact] public void File_without_owning_project_is_left_to_final_run() { /* "tools/data.json", "Directory.Build.props" => LeftToFinalRun, Unmappable empty */ }
    [Fact] public void No_changes_gives_empty_selection() { }
}
```

- [ ] **Step 2: Run to verify failure.** `--filter "FullyQualifiedName~TestSelectorTests"`; expected: build error.
- [ ] **Step 3: Implement `TestSelector.Select`.**
- [ ] **Step 4: Run to verify pass.** Expected: 13 passed.
- [ ] **Step 5: Commit** `git commit -m "Select tests at distance zero and one from changed members"`

---

### Task 4: Filter, configuration, assembly resolution

**Files:**
- Create: `src/CFactory.Core/TestImpact/SelectionFilter.cs`, `src/CFactory.Core/TestImpact/TestImpactConfig.cs`, `src/CFactory.Core/TestImpact/RepositoryAssemblies.cs`
- Modify: `src/CFactory.Core/TestImpact.cs` (delete `TestImpactPilot`), `src/CFactory.Core/FactoryConfig.cs:17`, `src/CFactory.Host/ConfigLoader.cs:79-85`, `src/CFactory.Core/PipelineSelector.cs`, `src/CFactory.Core/Bench/BenchService.cs:144`, `src/CFactory.Core/RunScheduler.cs:59,312` (type rename only)
- Test: `tests/CFactory.Core.Tests/TestImpact/SelectionFilterTests.cs`, `tests/CFactory.Core.Tests/TestImpact/RepositoryAssembliesTests.cs`, `tests/CFactory.Core.Tests/FactoryConfigTests.cs`

**Interfaces:**
- Produces:

```csharp
public static class SelectionFilter
{
    public static string Expression(IReadOnlyList<TestCase> selected, IReadOnlyList<TestCase> allInAssembly);
    public static string RunSettings(string expression);   // complete XML document
}

public sealed record TestImpactConfig
{
    public List<string> Replaces { get; init; } = [];
    public List<string> TestAssemblies { get; init; } = [];
    public int BudgetSeconds { get; init; } = 120;
    public void Validate(IReadOnlyList<VerifyCommand> commands);   // throws InvalidOperationException
}

public sealed record ResolvedAssemblies(IReadOnlyList<string> TestAssemblies, IReadOnlyList<string> ProductionAssemblies,
    IReadOnlyList<string> ProjectFiles, IReadOnlyList<string> UnmatchedPatterns);

public static class RepositoryAssemblies
{
    public static ResolvedAssemblies Resolve(string worktree, IReadOnlyList<string> patterns);
}
```

Rules:

- `Expression`: a fixture whose tests are all selected becomes `FullyQualifiedName~<FixtureType>.`; otherwise one `FullyQualifiedName=<FixtureType>.<Method>` per test; clauses joined with `|`. Escape `\ ( ) & | = ! ~` with a backslash.
- `RunSettings`: `<RunSettings><RunConfiguration><TestCaseFilter>…</TestCaseFilter></RunConfiguration></RunSettings>`, XML-escaped.
- `Validate`: `Replaces` non-empty, distinct, each naming exactly one configured command; `TestAssemblies` non-empty; each pattern relative, using `/`, ending in `.dll`, with no `..` segment; `BudgetSeconds` between 1 and 3600. `RepoConfig.TestImpact` becomes `TestImpactConfig?`. Unknown legacy JSON properties (`assignedProjects`, `projects`, `standaloneFinalGateEvidence`) are ignored by the deserializer as today.
- `Resolve`: patterns support `*` within one path segment. Results are worktree-contained, with no reparse point on the path. `ProjectFiles` is every `.csproj` under the worktree, skipping `bin`, `obj`, `node_modules` and dot-directories. `ProductionAssemblies` is every `.dll` in a resolved test assembly's directory whose file name matches a `ProjectFiles` name and is not itself a test assembly, one copy per name, first by ordinal path. `UnmatchedPatterns` lists patterns that matched no file.

- [ ] **Step 1: Write the failing tests**

```csharp
public sealed class SelectionFilterTests
{
    [Fact] public void Whole_fixture_collapses_to_one_clause() { /* "FullyQualifiedName~N.T." */ }
    [Fact] public void Partial_fixture_lists_exact_methods() { /* "FullyQualifiedName=N.T.A|FullyQualifiedName=N.T.B" */ }
    [Fact] public void Special_characters_are_escaped() { /* fixture "N.T(1)" => "N.T\(1\)" */ }
    [Fact] public void Run_settings_is_well_formed_for_two_thousand_methods() { /* XDocument.Parse succeeds; TestCaseFilter text equals Expression */ }
}
public sealed class RepositoryAssembliesTests   // uses a temp directory tree
{
    [Fact] public void Star_matches_within_one_segment() { }
    [Fact] public void Production_assemblies_are_those_named_like_a_project() { /* Newtonsoft.Json.dll beside the test dll is excluded */ }
    [Fact] public void Unmatched_pattern_is_reported() { }
    [Fact] public void Bin_obj_and_node_modules_are_not_scanned_for_projects() { }
}
```

Add to `FactoryConfigTests`: a config with `testAssemblies` missing fails validation with `testAssemblies`; a config with legacy `projects` still loads; `BudgetSeconds` defaults to 120.

- [ ] **Step 2: Run to verify failure.** Expected: build errors for the new types.
- [ ] **Step 3: Implement; replace `TestImpactPilot` by `TestImpactConfig` at every use.** `PipelineSelector` keeps compiling against the old `TestImpactCheck` for now.
- [ ] **Step 4: Run** `dotnet test tests/CFactory.Core.Tests/CFactory.Core.Tests.csproj --nologo --filter "FullyQualifiedName~SelectionFilterTests|FullyQualifiedName~RepositoryAssembliesTests|FullyQualifiedName~FactoryConfigTests"`. Expected: all pass.
- [ ] **Step 5: Commit** `git commit -m "Add selection filter, test-impact config and assembly resolution"`

---

### Task 5: Rewrite the task check

**Files:**
- Rewrite: `src/CFactory.Core/Steps/TestImpactCheck.cs`
- Modify: `src/CFactory.Core/PipelineSelector.cs:22-30`, `src/CFactory.Core/Steps/ImplementStep.cs:169-176`, `src/CFactory.Core/Tasks.cs` (`TaskEvidence`)
- Delete tests: `tests/CFactory.Core.Tests/TestImpactTests.cs` (selection cases only; keep and move evidence-formatting cases to `TaskTestEvidenceFormatterTests.cs`), `tests/CFactory.Host.Tests/ColdOwnershipTaskDispatchTests.cs`, `tests/CFactory.Host.Tests/NestedFixtureTaskDispatchTests.cs`, `tests/CFactory.Core.Tests/FixtureSyntaxIdentityTests.cs`
- Test: `tests/CFactory.Core.Tests/TestImpact/TestImpactCheckTests.cs`

**Interfaces:**
- Consumes: everything from Tasks 1–4; existing `IAttemptCheck`, `VerifyCommand`, `ICommandRunner`, `IWorkspaceProvider.DiffAsync`, `SelectedTestTrx.Read`, `TaskTestVerificationEvidence`.
- Produces:

```csharp
public sealed class TestImpactCheck(VerifyCommand replaced, TestImpactConfig config, IWorkspaceProvider workspaces,
    ICommandRunner commands, TimeProvider? time = null) : IAttemptCheck
{
    internal string CommandName { get; }
}

// Tasks.cs, on TaskEvidence:
public IReadOnlyList<string>? RequiredTests { get; init; }   // fully qualified test names; JsonIgnore when null
```

Behaviour, in order:

1. Throw `StepFailedException("test-impact", …)` when `!context.Run.FinalVerificationEnrolled` (unchanged rule).
2. `workspaces.VerifyAsync`; take `SnapshotAsync` (or `DiffAsync` when it returns null) to detect mutation later, as the current check does.
3. `RepositoryAssemblies.Resolve(context.WorkingDirectory, config.TestAssemblies)`. Any `UnmatchedPatterns` → `StepFailedException("test-impact", "No test assembly matches '<pattern>' after the build.", failureKind: "tool failure")`.
4. Read the map from the resolved files; compute `ChangedMembers.From(await workspaces.DiffAsync(ws, ct), readCurrent)`; call `TestSelector.Select` with `FixtureFiles` and `RequiredTests` from `context.Scope?.Task.Evidence`.
5. Write output event `test-impact-selection` (JSON: `task`, `attempt`, `command`, `direct`, `oneHop`, `unmappable` as arrays of fully qualified names, `leftToFinalRun`, `changedMembers` count, `selectionSeconds`).
6. Run tiers. Tier 1 = `Direct`, grouped by assembly. Tier 2 = `OneHop`, started only if elapsed < `BudgetSeconds`. Tier 3 = each `Unmappable` list in order, each started only if elapsed < `BudgetSeconds`. Elapsed is measured from the start of tier 1 with `time ?? TimeProvider.System`. An empty tier is skipped.
7. One invocation per assembly and tier: write the `.runsettings` to a fresh temp directory and run `dotnet test <absolute dll> --nologo --settings <file> --results-directory <dir> --logger trx;LogFilePrefix=task`, with `replaced.Env` and `replaced.TimeoutMinutes`, through `VerifyCommandCheck` so output is stored the same way. Read results with `SelectedTestTrx.Read`.
8. Result rules: exit ≠ 0 with a failed row or a compiler diagnostic → return the `AttemptFeedback` and stop. Timeout, missing or unreadable TRX, or exit ≠ 0 without a failed row → tool failure. A selected test absent from the rows → tool failure naming it. Verify the worktree is unchanged after each invocation.
9. No tests in any tier → write `system` line `test-impact: no related tests for this change; left to the final run` and pass.
10. On pass add `TaskTestVerificationEvidence(replaced.Name, "selected tests", [], rows)` to `context.TaskTestEvidence`.
11. Always write `test-impact-evidence` (JSON: existing fields `task`, `attempt`, `command`, `resultRows`, `selectionSeconds`, `executionSeconds`, `error`, `results`; new fields `ran` and `trimmed`, each `{ direct, oneHop, unmappable }` counts). Delete the temp directory.

`PipelineSelector`: construct `new TestImpactCheck(command, pilot, workspaces, commands)`. `ImplementStep.TestImpactSection` text becomes: `"Factory-run task checks using test-impact selection: <names>. The factory runs the tests that reach the lines you changed, directly or through one production method. The full configured commands run once at the end of the run."`

- [ ] **Step 1: Write the failing tests**

Use the existing fakes in `tests/CFactory.Core.Tests/Fakes.cs` for the workspace and command runner. The fake runner writes a TRX into the `--results-directory` argument. Provide a temp worktree containing fixture DLLs produced by `FixtureCompiler` and matching `.csproj` files.

```csharp
public sealed class TestImpactCheckTests
{
    [Fact] public void Runs_only_selected_tests_through_run_settings() { /* one dotnet test call; args contain the dll path and --settings; settings file holds the expected TestCaseFilter */ }
    [Fact] public void No_related_tests_passes_without_running_anything() { /* zero runner calls; result null; system line written */ }
    [Fact] public void Unmatched_assembly_pattern_is_a_tool_failure_naming_the_pattern() { }
    [Fact] public void Failed_test_row_is_returned_as_feedback() { }
    [Fact] public void Missing_trx_is_a_tool_failure_not_feedback() { }
    [Fact] public void Selected_test_absent_from_results_is_a_tool_failure() { }
    [Fact] public void One_hop_tier_is_trimmed_when_direct_tier_used_the_budget() { /* FakeTimeProvider advanced past 120 s during tier 1; evidence trimmed.oneHop == count; result null */ }
    [Fact] public void Direct_tier_runs_even_when_budget_is_one_second() { }
    [Fact] public void Unmappable_assemblies_start_only_while_budget_remains() { }
    [Fact] public void Fixture_files_and_required_tests_are_added() { }
    [Fact] public void Reopened_worktree_selects_the_same_tests() { /* new RunContext over the same directory => identical test-impact-selection JSON */ }
    [Fact] public void Worktree_mutation_during_tests_fails_the_step() { }
}
```

- [ ] **Step 2: Run to verify failure.** `--filter "FullyQualifiedName~TestImpactCheckTests"`; expected: build error on the new constructor.
- [ ] **Step 3: Rewrite `TestImpactCheck`, update `PipelineSelector` and `ImplementStep`, add `RequiredTests`, delete the listed old tests.**
- [ ] **Step 4: Run** `dotnet build CFactory.slnx --nologo` then `dotnet test tests/CFactory.Core.Tests/CFactory.Core.Tests.csproj --nologo` and `dotnet test tests/CFactory.Host.Tests/CFactory.Host.Tests.csproj --nologo`. Expected: build succeeds, all tests pass. A Host test that asserted old fallback text is updated to the new behaviour or deleted with a one-line reason in the commit message.
- [ ] **Step 5: Commit** `git commit -m "Run task checks on the reference-map selection"`

---

### Task 6: Quick check and removal of the old selector

**Files:**
- Modify: `src/CFactory.Core/PiQuickChecks.cs`, `src/CFactory.Core/PipelineSelector.cs` (pass `repo.TestImpact` to `PiQuickChecks`), `src/CFactory.Core/Steps.cs:14-16`, `src/CFactory.Host/ConfigLoader.cs` (validation message and rule)
- Delete: `src/CFactory.Core/ChangedTestQuickCheck.cs`, `src/CFactory.Core/TestInputOwnership.cs`, `src/CFactory.Core/ProjectFallbackPlan.cs`, the `EvaluatedTestInputResolver` and `ITestInputResolver` sources, the remaining selection types in `src/CFactory.Core/TestImpact.cs` (`FixtureFileIdentification`, `TaskTestSelection`; keep `TaskTestVerificationEvidence`), `scripts/ownership-benchmark/`, `docs/ownership-dispatch-benchmark.md`
- Delete tests: `tests/CFactory.Core.Tests/ChangedTestQuickCheckTests.cs`, `tests/CFactory.Core.Tests/EvaluatedTestInputResolverTests.cs`, `tests/CFactory.Workspaces.Tests/EvaluatedTestInputResolverFixtureTests.cs`, `tests/CFactory.Host.Tests/ChangedTestQuickCheckDispatchTests.cs`
- Test: `tests/CFactory.Core.Tests/PiQuickCheckTests.cs`

**Interfaces:**
- Consumes: `TestImpactConfig`, `RepositoryAssemblies`, `ReferenceMapReader`, `ChangedMembers`, `TestSelector`, `SelectionFilter`.
- Produces: `PiQuickChecks(IReadOnlyDictionary<string, PiQuickCheck> checks, IWorkspaceProvider workspaces, ICommandRunner commands, int maxCalls = RepoConfig.DefaultPiQuickCheckMaxCalls, TestImpactConfig? testImpact = null)`.

`changed-tests` behaviour: `dotnet build ./<project> --nologo --disable-build-servers` (90 s limit, as today); on build failure return the digest. Then resolve assemblies, read the map, select from `workspaces.DiffAsync`, and run only the `Direct` tier restricted to the test assembly named like the configured project, with the same 90 s limit. No related tests → `"<name>: not run: no tests reach your changes yet."`. `testImpact` null → `"<name>: not run: testImpact is not configured for this repository."`. Config validation: a `changed-tests` check requires `testImpact`.

- [ ] **Step 1: Replace the `changed-tests` tests in `PiQuickCheckTests.cs`**

```csharp
[Fact] public void Changed_tests_builds_then_runs_direct_selection_of_that_project() { }
[Fact] public void Changed_tests_reports_build_failure_without_running_tests() { }
[Fact] public void Changed_tests_without_related_tests_is_not_run() { }
[Fact] public void Changed_tests_without_test_impact_config_is_not_run() { }
```

- [ ] **Step 2: Run to verify failure.** `--filter "FullyQualifiedName~PiQuickCheckTests"`.
- [ ] **Step 3: Implement; delete the listed files; remove `RunContext.MayContainPreparedOwnershipInputs`.**
- [ ] **Step 4: Verify nothing references the removed code**

Run: `git grep -nE "ChangedTestQuickCheck|EvaluatedTestInputResolver|ITestInputResolver|ProjectFallbackPlan|TestInputOwnership|MayContainPreparedOwnershipInputs|FixtureFileIdentification|TaskTestSelection|TestImpactPilot" -- src tests scripts`
Expected: no output.
Run: `dotnet build CFactory.slnx --nologo` and the Core, Host and Workspaces test projects. Expected: all pass.

- [ ] **Step 5: Commit** `git commit -m "Move changed-tests quick check to the new selector and remove the old one"`

---

### Task 7: Final-run miss tracking and repair selection

**Files:**
- Create: `src/CFactory.Core/TestImpact/FinalRunMisses.cs`
- Modify: `src/CFactory.Core/FinalVerificationGate.cs` (after a failed command), `src/CFactory.Core/RunScheduler.cs:335-338`, `src/CFactory.Contracts/Dtos.cs`, `src/CFactory.Host/DtoMapper.cs`, `src/CFactory.Dashboard/Components/Pages/RunDetail.razor`
- Test: `tests/CFactory.Core.Tests/TestImpact/FinalRunMissesTests.cs`, `tests/CFactory.Host.Tests/FinalVerificationSchedulerTests.cs`, `tests/CFactory.Dashboard.Tests/RunDetailPageTests.cs`

**Interfaces:**
- Produces:

```csharp
public sealed record FinalRunMissReport(IReadOnlyList<string> Selected, IReadOnlyList<string> Trimmed, IReadOnlyList<string> Unselected);

public static class FinalRunMisses
{
    public static IReadOnlyList<string> FailedTests(IEnumerable<string> finalVerificationOutputLines);
    public static FinalRunMissReport Classify(IReadOnlyList<string> failedTests,
        IEnumerable<string> selectionEventJson, IEnumerable<string> evidenceEventJson);
}
```

Rules:

- `FailedTests`: lines matching `^\s*Failed\s+(\S+?)(\(.*)?\s+\[` give the name before any `(`; distinct, ordinal order.
- `Classify`: `Selected` when some task's `test-impact-selection` listed the test and it was not trimmed in that check; `Trimmed` when it was listed only in checks whose `test-impact-evidence` reports a non-zero `trimmed` count for its tier; else `Unselected`.
- `FinalVerificationGate`: when a command fails, append output event `test-impact-misses` (the report as JSON) to the final-verification execution. No schema change.
- `RunScheduler`: the "Repair final-suite failure" `TaskDraft` gets `Evidence = new TaskEvidence("", "final-suite failure", "the listed tests pass") { RequiredTests = failed }` when any failed test was found.
- DTO and dashboard: the run detail page shows one line, `Final-run failures: <s> selected, <t> trimmed, <u> unselected`, only when a `test-impact-misses` event exists.

- [ ] **Step 1: Write the failing tests**

```csharp
public sealed class FinalRunMissesTests
{
    [Fact] public void Parses_failed_test_names_and_strips_theory_arguments() { /* "  Failed N.T.A [12 ms]", "  Failed N.T.B(x: 1) [3 ms]" => ["N.T.A","N.T.B"] */ }
    [Fact] public void Ignores_summary_lines() { /* "Failed!  - Failed: 2, Passed: 5" => [] */ }
    [Fact] public void Classifies_selected_trimmed_and_unselected() { }
}
```

Host: a failed final verification writes a `test-impact-misses` event, and the retry's repair task carries `RequiredTests`. Dashboard: the line renders with the three counts and is absent without the event.

- [ ] **Step 2: Run to verify failure.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the Core, Host and Dashboard test projects. Expected: all pass.
- [ ] **Step 5: Commit** `git commit -m "Record which final-run failures the task selection missed"`

---

### Task 8: Replay tool, rule, documentation

**Files:**
- Rewrite: `scripts/TiaReplay/Program.cs`
- Create: `rules/testing/test-reachability.md`
- Rewrite: `docs/diff-based-test-selection.md`; update the test-impact and `changed-tests` sections of `README.md`; update `scripts/test_impact_report.py` and its tests for the new event fields
- Modify: local host configuration example in `README.md`

**Interfaces:**
- Consumes: the public selector API.
- Produces command lines:
  - `dotnet run --project scripts/TiaReplay -- replay <repo> <testAssemblyPattern> <commit>...`
  - `dotnet run --project scripts/TiaReplay -- inject <repo> <testAssemblyPattern> <commit> <file> <oldText> <newText>`

`replay`: for each commit, `git archive` into a temp directory, build with `dotnet build <solution> --nologo -p:NuGetAudit=false`, select from `git diff <commit>^ <commit>`, run the selection, and print one line: commit, total tests, direct, one-hop, selected seconds. `inject`: extract, apply the text replacement, build, run every test assembly with TRX, and print failing tests split into selected and not selected. Exit code 0 in both modes unless a step could not run.

Rule file content, exact:

```markdown
---
kind: coding
severity: should
---
The factory selects task-time tests by following references from each test to the code it changed. Write each test so it calls the code it verifies directly, or through helpers in the test project. When a test reaches that code only through dependency injection, reflection or configuration, declare the link on the test with an attribute that takes `typeof(TheType)`; any attribute with a `typeof` argument counts. No file or class naming convention is required.
```

`docs/diff-based-test-selection.md` must state: the configuration keys, what direct and one-hop mean, the three budget tiers, what happens for non-C# and repository-wide files, that zero related tests passes, the miss categories on the dashboard, the known limits from the spec, and how to run the replay tool.

- [ ] **Step 1: Rewrite `TiaReplay` and run it**

Run: `dotnet run --project scripts/TiaReplay -- replay . "tests/*/bin/Debug/net10.0/*.Tests.dll" 70c844c ed8774e 22767aa 2f561d5 5c0b372 df33913 5f02eeb fff9d89`
Expected: eight lines; every commit selects at most 10 % of its total tests; every selected run passes.

- [ ] **Step 2: Run one injected fault**

Run: `dotnet run --project scripts/TiaReplay -- inject . "tests/*/bin/Debug/net10.0/*.Tests.dll" 5c0b372 src/CFactory.Core/Rules/RuleSet.cs "Rules.Where(r => r.Targets(role) && r.AppliesTo(repo)" "Rules.Where(r => !r.Targets(role) && r.AppliesTo(repo)"`
Expected: 3 failing tests, 3 selected, 0 not selected.

- [ ] **Step 3: Add the rule file, rewrite the documentation, update the report script; run** `python -m pytest scripts/tests` **and** `dotnet build CFactory.slnx --nologo`. Expected: pass.
- [ ] **Step 4: Commit** `git commit -m "Add replay tool, implementer rule and documentation for test-impact selection"`

---

### Task 9: Whole-branch verification

- [ ] **Step 1:** `dotnet build CFactory.slnx --nologo` then `dotnet test CFactory.slnx --nologo`. Expected: 0 failed.
- [ ] **Step 2:** Run both Task 8 commands again on the final branch and record the output in the pull request description.
- [ ] **Step 3:** Report to the user the host configuration change needed to switch (`testImpact.testAssemblies`, removal of legacy keys). Do not edit `%LOCALAPPDATA%\CFactory\config.json` or restart the host without the user's instruction.

## Not in this plan

- `CFactory.SelectedTests` and its tests stay. The spec made its removal conditional on nothing using it; its own test projects do, and it is not selection code.
- `vstest.console.exe` runner, `net481` fixtures, replacing hand-written `piQuickChecks` filters, and the slow suites (spec, Phase 2).
