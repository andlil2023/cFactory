using System.Text;
using CFactory.Core.TestImpact;

namespace CFactory.Core.Tests;

public sealed class ChangedMembersTests
{
    static string Norm(string text) => text.Replace("\r\n", "\n");

    static string[] SplitLines(string? text) => text is null ? [] : Norm(text).Split('\n');

    /// <summary>Unified diff of one file with 3 context lines and a single hunk.</summary>
    static string Diff(string path, string? before, string? after)
    {
        var a = SplitLines(before);
        var b = SplitLines(after);
        var p = 0;
        while (p < a.Length && p < b.Length && a[p] == b[p])
            p++;
        var s = 0;
        while (s < a.Length - p && s < b.Length - p && a[a.Length - 1 - s] == b[b.Length - 1 - s])
            s++;
        var start = Math.Max(0, p - 3);
        var tail = Math.Min(3, s);
        var oldCount = p - start + (a.Length - p - s) + tail;
        var newCount = p - start + (b.Length - p - s) + tail;

        var sb = new StringBuilder();
        sb.Append($"diff --git a/{path} b/{path}\n");
        if (before is null)
            sb.Append("new file mode 100644\n--- /dev/null\n");
        else
            sb.Append($"--- a/{path}\n");
        if (after is null)
            sb.Append("deleted file mode 100644\n+++ /dev/null\n");
        else
            sb.Append($"+++ b/{path}\n");
        sb.Append($"@@ -{(oldCount == 0 ? start : start + 1)},{oldCount} +{(newCount == 0 ? start : start + 1)},{newCount} @@\n");
        for (var i = start; i < p; i++)
            sb.Append(' ').Append(a[i]).Append('\n');
        for (var i = p; i < a.Length - s; i++)
            sb.Append('-').Append(a[i]).Append('\n');
        for (var i = p; i < b.Length - s; i++)
            sb.Append('+').Append(b[i]).Append('\n');
        for (var i = 0; i < tail; i++)
            sb.Append(' ').Append(a[a.Length - s + i]).Append('\n');
        return sb.ToString();
    }

    static ChangeSet Run(string path, string? before, string? after) =>
        ChangedMembers.From(Diff(path, before, after), p => p == path && after is not null ? Norm(after) : null);

    static string[] Keys(ChangeSet set) => [.. set.Members.Select(m => $"{m.Type}::{m.Member}")];

    [Fact]
    public void Line_in_method_body_names_that_method()
    {
        var set = Run("src/P.cs",
            """
            namespace N;
            public class P
            {
                public int Foo() { return 1; }
                public int Bar() { return 2; }
            }
            """,
            """
            namespace N;
            public class P
            {
                public int Foo() { return 3; }
                public int Bar() { return 2; }
            }
            """);

        Assert.Equal(["N.P::Foo"], Keys(set));
        Assert.Empty(set.OtherFiles);
    }

    [Fact]
    public void Lambda_and_local_function_lines_name_the_enclosing_method()
    {
        var set = Run("src/P.cs",
            """
            namespace N
            {
                public class P
                {
                    public int Foo(int[] xs)
                    {
                        int Twice(int x)
                        {
                            return x * 2;
                        }
                        return xs.Select(x => x + 1).Sum() + Twice(1);
                    }

                    public int Bar() => 1;
                }
            }
            """,
            """
            namespace N
            {
                public class P
                {
                    public int Foo(int[] xs)
                    {
                        int Twice(int x)
                        {
                            return x * 3;
                        }
                        return xs.Select(x => x + 2).Sum() + Twice(1);
                    }

                    public int Bar() => 1;
                }
            }
            """);

        Assert.Equal(["N.P::Foo"], Keys(set));
    }

    [Fact]
    public void Property_change_names_both_accessors()
    {
        var set = Run("src/P.cs",
            """
            namespace N;
            public class P
            {
                public int X { get; set; }
                public void Foo() { }
            }
            """,
            """
            namespace N;
            public class P
            {
                public long X { get; set; }
                public void Foo() { }
            }
            """);

        Assert.Equal(["N.P::get_X", "N.P::set_X"], Keys(set));
    }

    [Fact]
    public void Field_change_names_field_and_constructors()
    {
        var set = Run("src/P.cs",
            """
            namespace N;
            public class P
            {
                int count;
                public void Foo() { }
            }
            """,
            """
            namespace N;
            public class P
            {
                int count = 1;
                public void Foo() { }
            }
            """);

        Assert.Equal(["N.P::.cctor", "N.P::.ctor", "N.P::count"], Keys(set));
        Assert.Equal([true, true, false], set.Members.Select(m => m.Optional));
    }

    [Fact]
    public void Accessor_not_written_in_the_source_is_optional()
    {
        var set = Run("src/P.cs",
            """
            namespace N;
            public class P
            {
                public int X => 1;
                public int Y { get; set; } = 1;
            }
            """,
            """
            namespace N;
            public class P
            {
                public int X => 2;
                public int Y { get; set; } = 2;
            }
            """);

        Assert.Equal(
            ["N.P::.cctor True", "N.P::.ctor True", "N.P::get_X False", "N.P::get_Y False", "N.P::set_X True", "N.P::set_Y False"],
            set.Members.Select(m => $"{m.Type}::{m.Member} {m.Optional}"));
    }

    [Fact]
    public void Const_field_change_is_whole_type()
    {
        var set = Run("src/P.cs",
            """
            namespace N;
            public class P
            {
                public const int Limit = 1;
            }
            """,
            """
            namespace N;
            public class P
            {
                public const int Limit = 2;
            }
            """);

        Assert.Equal(["N.P::*"], Keys(set));
    }

    [Fact]
    public void Literal_constructor_change_wins_over_the_optional_companion()
    {
        var set = Run("src/P.cs",
            """
            namespace N;
            public class P
            {
                int count;
                public P() { }
            }
            """,
            """
            namespace N;
            public class P
            {
                int count = 1;
                public P() { count++; }
            }
            """);

        Assert.Equal(["N.P::.cctor True", "N.P::.ctor False", "N.P::count False"], set.Members.Select(m => $"{m.Type}::{m.Member} {m.Optional}"));
    }

    [Fact]
    public void Base_list_or_record_parameter_change_is_whole_type()
    {
        var record = Run("src/R.cs",
            """
            namespace N;
            public record R(int A)
            {
                public int Foo() => 1;
            }
            """,
            """
            namespace N;
            public record R(int A, int B)
            {
                public int Foo() => 1;
            }
            """);
        var baseList = Run("src/C.cs",
            """
            namespace N;
            public class C : System.IDisposable
            {
                public void Dispose() { }
            }
            """,
            """
            namespace N;
            public class C : System.IDisposable, System.IComparable
            {
                public void Dispose() { }
            }
            """);

        Assert.Equal(["N.R::*"], Keys(record));
        Assert.Equal(["N.C::*"], Keys(baseList));
    }

    [Fact]
    public void Nested_and_generic_types_use_metadata_names()
    {
        var nested = Run("src/Outer.cs",
            """
            namespace N
            {
                public class Outer
                {
                    public class Inner<T>
                    {
                        public int M() { return 1; }
                    }
                }
            }
            """,
            """
            namespace N
            {
                public class Outer
                {
                    public class Inner<T>
                    {
                        public int M() { return 2; }
                    }
                }
            }
            """);
        var genericOuter = Run("src/Outer.cs",
            """
            namespace N
            {
                public class Outer<T>
                {
                    public class Inner
                    {
                        public int M() { return 1; }
                    }
                }
            }
            """,
            """
            namespace N
            {
                public class Outer<T>
                {
                    public class Inner
                    {
                        public int M() { return 2; }
                    }
                }
            }
            """);

        Assert.Equal(["N.Outer+Inner`1::M"], Keys(nested));
        Assert.Equal(["N.Outer`1+Inner::M"], Keys(genericOuter));
    }

    [Fact]
    public void Partial_class_file_needs_no_special_case()
    {
        var set = Run("src/P.Extra.cs",
            """
            namespace N
            {
                public partial class P
                {
                    public int M() { return 1; }
                }
            }
            """,
            """
            namespace N
            {
                public partial class P
                {
                    public int M() { return 2; }
                }
            }
            """);

        Assert.Equal(["N.P::M"], Keys(set));
    }

    [Fact]
    public void Removed_method_is_attributed_from_reconstructed_base()
    {
        var set = Run("src/P.cs",
            """
            namespace N;
            public class P
            {
                public void Keep() { }
                public void Gone()
                {
                    System.Console.WriteLine();
                }
                public void Other() { }
            }
            """,
            """
            namespace N;
            public class P
            {
                public void Keep() { }
                public void Other() { }
            }
            """);

        Assert.Equal(["N.P::Gone"], Keys(set));
    }

    [Fact]
    public void Deleted_file_is_attributed_from_removed_lines()
    {
        var set = Run("src/P.cs",
            """
            namespace N;
            public class P
            {
                public void Foo() { }
            }
            """,
            null);

        Assert.Equal(["N.P::*", "N.P::Foo"], Keys(set));
    }

    [Fact]
    public void Renamed_file_attributes_old_and_new_members()
    {
        var diff = Diff("src/A.cs",
            """
            namespace N;
            public class P
            {
                public void Old() { }
                public void Keep() { }
            }
            """,
            """
            namespace N;
            public class P
            {
                public void New() { }
                public void Keep() { }
            }
            """)
            .Replace("diff --git a/src/A.cs b/src/A.cs", "diff --git a/src/A.cs b/src/B.cs\nsimilarity index 80%\nrename from src/A.cs\nrename to src/B.cs")
            .Replace("+++ b/src/A.cs", "+++ b/src/B.cs");
        var current = """
            namespace N;
            public class P
            {
                public void New() { }
                public void Keep() { }
            }
            """;

        var set = ChangedMembers.From(diff, p => p == "src/B.cs" ? Norm(current) : null);

        Assert.Equal(["N.P::New", "N.P::Old"], Keys(set));
        Assert.Empty(set.OtherFiles);
    }

    [Fact]
    public void Syntax_error_file_marks_every_declared_type()
    {
        var set = Run("src/P.cs",
            """
            namespace N;
            public class P
            {
                public void Foo() { int x = 1; }
                public void Bar() { }
            }
            """,
            """
            namespace N;
            public class P
            {
                public void Foo() { int x = ; }
                public void Bar() { }
            }
            """);

        Assert.Equal(["N.P::*"], Keys(set));
    }

    [Fact]
    public void Non_csharp_files_are_listed_and_markdown_ignored()
    {
        var diff = Diff("src/A/A.csproj", "<Project />", "<Project Sdk=\"x\" />")
            + Diff("README.md", "a", "b")
            + Diff("src/A/data.json", null, "{}");

        var set = ChangedMembers.From(diff, _ => null);

        Assert.Equal(["src/A/A.csproj", "src/A/data.json"], set.OtherFiles);
        Assert.Empty(set.Members);
    }

    [Fact]
    public void Comment_or_blank_lines_between_members_add_nothing()
    {
        var set = Run("src/P.cs",
            """
            using System;
            namespace N;
            public class P
            {
                public void Foo() { }

                public void Bar() { }
            }
            """,
            """
            using System;
            namespace N;
            public class P
            {
                public void Foo() { }

                // note

                public void Bar() { }
            }
            """);

        Assert.Empty(set.Members);
    }

    [Fact]
    public void Using_change_outside_types_adds_nothing()
    {
        var set = Run("src/P.cs",
            """
            using System;
            namespace N;
            public class P
            {
                public void Foo() { }
            }
            """,
            """
            using System.Linq;
            namespace N;
            public class P
            {
                public void Foo() { }
            }
            """);

        Assert.Empty(set.Members);
    }

    [Fact]
    public void Top_level_statement_change_marks_generated_Program()
    {
        var set = Run("src/Program.cs",
            "System.Console.WriteLine(1);\nSystem.Console.WriteLine(2);",
            "System.Console.WriteLine(3);\nSystem.Console.WriteLine(2);");

        Assert.Equal(["Program::*"], Keys(set));
    }

    [Fact]
    public void Multiple_hunks_in_one_file_attribute_each_hunk()
    {
        var current = """
            namespace N;
            public class A
            {
                public void One() { int a; }
                public void Extra() { }
                public void Two() { }
                public void Three() { }
                public void Four() { }
                public void Five() { }
                public void Six() { }
                public void Seven() { }
            }
            """;
        var diff = """
            diff --git a/src/A.cs b/src/A.cs
            --- a/src/A.cs
            +++ b/src/A.cs
            @@ -1,7 +1,8 @@
             namespace N;
             public class A
             {
            -    public void One() { }
            +    public void One() { int a; }
            +    public void Extra() { }
                 public void Two() { }
                 public void Three() { }
                 public void Four() { }
            @@ -8,5 +9,4 @@
                 public void Five() { }
                 public void Six() { }
                 public void Seven() { }
            -    public void Eight() { }
             }

            """.Replace("\r\n", "\n")
            + Diff("src/B.cs",
                "namespace N;\npublic class B\n{\n    public int M() { return 1; }\n}",
                "namespace N;\npublic class B\n{\n    public int M() { return 2; }\n}");

        var set = ChangedMembers.From(diff, p => p == "src/A.cs" ? Norm(current) : p == "src/B.cs"
            ? "namespace N;\npublic class B\n{\n    public int M() { return 2; }\n}" : null);

        Assert.Equal(["N.A::Eight", "N.A::Extra", "N.A::One", "N.B::M"], Keys(set));
    }

    [Fact]
    public void Change_inside_inactive_preprocessor_block_marks_whole_type()
    {
        var set = Run("src/P.cs",
            """
            namespace N;
            public class P
            {
            #if DEBUG
                public void Foo() { int a; }
            #endif
                public void Bar() { }
            }
            """,
            """
            namespace N;
            public class P
            {
            #if DEBUG
                public void Foo() { int b; }
            #endif
                public void Bar() { }
            }
            """);

        Assert.Equal(["N.P::*"], Keys(set));
    }

    [Fact]
    public void Syntax_error_file_still_reports_types_only_in_base()
    {
        var set = Run("src/P.cs",
            """
            namespace N;
            public class P
            {
                public void M() { }
            }
            """,
            """
            namespace N;
            public class Q
            {
                public void M() { int x = ; }
            }
            """);

        Assert.Equal(["N.P::*", "N.P::M", "N.Q::*"], Keys(set));
    }

    [Fact]
    public void Cs_renamed_to_other_extension_reports_old_types()
    {
        var diff = Diff("src/A.cs",
            "namespace N;\npublic class P\n{\n    public void M() { }\n}",
            "namespace N;\npublic class P\n{\n    public void M() { int a; }\n}")
            .Replace("diff --git a/src/A.cs b/src/A.cs", "diff --git a/src/A.cs b/src/A.txt\nrename from src/A.cs\nrename to src/A.txt")
            .Replace("+++ b/src/A.cs", "+++ b/src/A.txt");

        var set = ChangedMembers.From(diff, p => p == "src/A.txt" ? "namespace N;\npublic class P\n{\n    public void M() { int a; }\n}" : null);

        Assert.Equal(["N.P::*"], Keys(set));
        Assert.Equal(["src/A.txt"], set.OtherFiles);
    }

    [Fact]
    public void Hunkless_rename_away_from_cs_reports_old_types()
    {
        const string diff = "diff --git a/src/A.cs b/src/A.txt\nsimilarity index 100%\nrename from src/A.cs\nrename to src/A.txt\n";

        var set = ChangedMembers.From(diff, p => p == "src/A.txt" ? "namespace N;\npublic class P { }\npublic class Q { }" : null);
        var csToCs = ChangedMembers.From(diff.Replace("A.txt", "B.cs"), _ => "namespace N;\npublic class P { }");

        Assert.Equal(["N.P::*", "N.Q::*"], Keys(set));
        Assert.Equal(["src/A.txt"], set.OtherFiles);
        Assert.Empty(csToCs.Members);
        Assert.Empty(csToCs.OtherFiles);
    }

    [Fact]
    public void Missing_current_text_lists_the_path_instead_of_guessing()
    {
        var diff = Diff("src/P.cs", "namespace N;\npublic class P { }", "namespace N;\npublic class P { int a; }");

        var set = ChangedMembers.From(diff, _ => null);

        Assert.Empty(set.Members);
        Assert.Equal(["src/P.cs"], set.OtherFiles);
    }

    [Fact]
    public void Quoted_git_paths_are_unescaped()
    {
        const string diff = "diff --git \"a/src/caf\\303\\251 \\\"x\\\".json\" \"b/src/caf\\303\\251 \\\"x\\\".json\"\n"
            + "Binary files \"a/src/caf\\303\\251 \\\"x\\\".json\" and \"b/src/caf\\303\\251 \\\"x\\\".json\" differ\n"
            + "diff --git \"a/tab\\there.txt\" \"b/tab\\there.txt\"\n"
            + "--- \"a/tab\\there.txt\"\n+++ \"b/tab\\there.txt\"\n@@ -1 +1 @@\n-a\n+b\n";

        var set = ChangedMembers.From(diff, _ => null);

        Assert.Equal(["src/café \"x\".json", "tab\there.txt"], set.OtherFiles);
    }

    [Fact]
    public void Crlf_diff_and_current_text_attribute_correctly()
    {
        const string before = "namespace N;\npublic class P\n{\n    public int Foo() { return 1; }\n    public int Bar() { return 2; }\n}\n";
        const string after = "namespace N;\npublic class P\n{\n    public int Foo() { return 3; }\n    public int Bar() { return 2; }\n}\n";

        var set = ChangedMembers.From(
            Diff("src/P.cs", before, after).Replace("\n", "\r\n"),
            _ => after.Replace("\n", "\r\n"));

        Assert.Equal(["N.P::Foo"], Keys(set));
    }

    [Fact]
    public void No_newline_marker_between_removed_and_added_line_is_skipped()
    {
        const string diff = """
            diff --git a/src/P.cs b/src/P.cs
            --- a/src/P.cs
            +++ b/src/P.cs
            @@ -1,3 +1,3 @@
             namespace N;
             public class P
            -{ public void Foo() { return; } }
            \ No newline at end of file
            +{ public void Foo() { } }
            \ No newline at end of file

            """;

        var set = ChangedMembers.From(diff.Replace("\r\n", "\n") + Diff("src/Q.cs", "namespace N;\nclass Q { }", "namespace N;\nclass Q { int a; }"),
            p => p == "src/P.cs" ? "namespace N;\npublic class P\n{ public void Foo() { } }" : p == "src/Q.cs" ? "namespace N;\nclass Q { int a; }" : null);

        Assert.Equal(["N.P::*", "N.P::Foo", "N.Q::*", "N.Q::.cctor", "N.Q::.ctor", "N.Q::a"], Keys(set));
    }

    [Fact]
    public void Token_between_members_marks_whole_type()
    {
        var set = Run("src/P.cs",
            """
            namespace N;
            public class P
            {
                public void Foo() { }
            }
            """,
            """
            namespace N;
            public class P
            {
                public void Foo() { }
                ;
            }
            """);

        Assert.Equal(["N.P::*"], Keys(set));
    }

    [Fact]
    public void Binary_rename_and_no_newline_marker_are_handled()
    {
        var diff = """
            diff --git a/img/a.png b/img/b.png
            similarity index 100%
            rename from img/a.png
            rename to img/b.png
            Binary files a/img/a.png and b/img/b.png differ

            """.Replace("\r\n", "\n")
            + Diff("src/P.cs", "namespace N;\npublic class P\n{\n    public void Foo() { }\n}", "namespace N;\npublic class P\n{\n    public void Foo() { int x; }\n}")
            + "\\ No newline at end of file\n";

        var set = ChangedMembers.From(diff, p => p == "src/P.cs" ? "namespace N;\npublic class P\n{\n    public void Foo() { int x; }\n}" : null);

        Assert.Equal(["img/a.png", "img/b.png"], set.OtherFiles);
        Assert.Equal(["N.P::Foo"], Keys(set));
    }

    // Ported from the removed fixture identification helper: same "Class.Method" shape, top-level classes only.
    [Fact]
    public void DeclaredMethods_names_methods_of_top_level_classes_by_simple_class_name()
    {
        const string text = """
            namespace N
            {
                public class A { public void One() {} public int Two => 1; class Inner { void Skipped() {} } }
                public struct S { public void NotAClass() {} }
            }
            public class B { void Three() {} }
            """;

        Assert.Equal(["A.One", "B.Three"], ChangedMembers.DeclaredMethods(text).Order());
        Assert.Empty(ChangedMembers.DeclaredMethods("public class A { void Broken( }"));
    }
}
