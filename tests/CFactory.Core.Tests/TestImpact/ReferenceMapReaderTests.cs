using CFactory.Core.TestImpact;

namespace CFactory.Core.Tests;

public sealed class ReferenceMapReaderTests
{
    const string Attributes = """
        namespace Xunit
        {
            public class FactAttribute : System.Attribute {} public class TheoryAttribute : System.Attribute {}
            public class MemberDataAttribute(string name, params object[] args) : System.Attribute { public System.Type MemberType { get; set; } }
        }
        namespace NUnit.Framework
        {
            public class TestAttribute : System.Attribute {} public class SetUpAttribute : System.Attribute {}
            public class TestCaseSourceAttribute : System.Attribute
            {
                public TestCaseSourceAttribute(string name) {}
                public TestCaseSourceAttribute(System.Type type, string name) {}
            }
        }
        namespace Microsoft.VisualStudio.TestTools.UnitTesting { public class TestMethodAttribute : System.Attribute {} }
        public class CoversAttribute(System.Type t) : System.Attribute {}

        """;

    static ReferenceMap Map(string production, string tests)
    {
        var prod = FixtureCompiler.Compile("Prod", production, isTest: false);
        var test = FixtureCompiler.Compile("Prod.Tests", Attributes + tests, isTest: true, prod);
        using (prod.Image)
        using (test.Image)
            return ReferenceMapReader.Read([prod, test]);
    }

    static bool Refs(ReferenceMap m, string fromType, string fromMember, string toType, string toMember) =>
        m.TryGet(fromType, fromMember, out var a) && m.TryGet(toType, toMember, out var b) && a.References.Contains(b.Id);

    [Fact]
    public void Direct_call_links_test_to_member()
    {
        var m = Map(
            "namespace N { public class P { public void Foo() {} public void Bar() {} } }",
            "namespace N { public class T { [Xunit.Fact] public void A() => new P().Foo(); } }");

        Assert.True(Refs(m, "N.T", "A", "N.P", "Foo"));
        Assert.False(Refs(m, "N.T", "A", "N.P", "Bar"));
    }

    [Fact]
    public void Async_lambda_and_local_function_fold_into_owner()
    {
        var m = Map("""
            namespace N
            {
                public static class Q { public static void X() {} public static void Y() {} public static void Z() {} }
                public class P
                {
                    public async System.Threading.Tasks.Task Run()
                    {
                        await System.Threading.Tasks.Task.Yield();
                        Q.X();
                        System.Action lambda = () => Q.Y();
                        lambda();
                        Local();
                        void Local() => Q.Z();
                    }
                }
            }
            """, "namespace N { public class T {} }");

        Assert.True(Refs(m, "N.P", "Run", "N.Q", "X"));
        Assert.True(Refs(m, "N.P", "Run", "N.Q", "Y"));
        Assert.True(Refs(m, "N.P", "Run", "N.Q", "Z"));
        Assert.DoesNotContain(m.Nodes, n => n.Type.Contains('<'));
    }

    [Fact]
    public void Nested_user_type_keeps_its_own_key()
    {
        var m = Map("namespace N { public class P { public class Inner { public void M() {} } } }", "namespace N { public class T {} }");

        Assert.True(m.TryGet("N.P+Inner", "M", out var node));
        Assert.Equal("N.P+Inner", node.Type);
        Assert.Equal("Prod", node.Assembly);
        Assert.True(m.DefinesType("N.P+Inner"));
    }

    [Fact]
    public void Type_only_reference_links_to_type_node()
    {
        var m = Map(
            "namespace N { public class Q { public void Foo() {} } public class P { public void M(Q q) {} } }",
            "namespace N { public class T {} }");

        Assert.True(Refs(m, "N.P", "M", "N.Q", ""));
        Assert.False(Refs(m, "N.P", "M", "N.Q", "Foo"));
    }

    [Fact]
    public void Generic_method_argument_is_a_reference()
    {
        var m = Map(
            "namespace N { public class Q {} public class P { static T Make<T>() where T : new() => new T(); public void M() => Make<Q>(); } }",
            "namespace N { public class T {} }");

        Assert.True(Refs(m, "N.P", "M", "N.Q", ""));
    }

    [Fact]
    public void Typeof_in_test_attribute_links_to_every_member()
    {
        var m = Map(
            "namespace N { public class Q { public void Foo() {} } }",
            "namespace N { public class T { [Xunit.Fact, Covers(typeof(Q))] public void A() {} } }");

        Assert.True(Refs(m, "N.T", "A", "N.Q", "Foo"));
    }

    [Fact]
    public void Dispatch_only_through_repository_types()
    {
        var m = Map("""
            namespace N
            {
                public interface IShape { double Area(); }
                public class Square : IShape
                {
                    public double Area() => 4;
                    public override string ToString() => base.ToString() + "square";
                }
            }
            """, "namespace N { public class T { [Xunit.Fact] public void A() => ((IShape)new Square()).Area(); } }");

        Assert.True(m.TryGet("N.IShape", "Area", out var shapeArea));
        Assert.True(m.TryGet("N.Square", "Area", out var squareArea));
        Assert.Contains(squareArea.Id, shapeArea.References);
        Assert.True(m.IsDispatch(shapeArea.Id, squareArea.Id));
        Assert.True(m.TryGet("System.Object", "ToString", out var objectToString));
        Assert.True(m.TryGet("N.Square", "ToString", out var squareToString));
        Assert.DoesNotContain(squareToString.Id, objectToString.References);
        Assert.False(m.IsDispatch(objectToString.Id, squareToString.Id));
    }

    [Fact]
    public void Overloads_share_one_node()
    {
        var m = Map(
            "namespace N { public class P { public void Foo() {} public void Foo(int x) {} } }",
            """
            namespace N
            {
                public class T
                {
                    [Xunit.Fact] public void A() => new P().Foo();
                    [Xunit.Fact] public void B() => new P().Foo(1);
                }
            }
            """);

        Assert.Single(m.MembersOf("N.P"), n => n.Member == "Foo");
        Assert.True(Refs(m, "N.T", "A", "N.P", "Foo"));
        Assert.True(Refs(m, "N.T", "B", "N.P", "Foo"));
    }

    [Fact]
    public void Recognises_xunit_nunit_and_mstest_tests()
    {
        var m = Map("namespace N { public class P {} }", """
            namespace N
            {
                public class XTests { [Xunit.Fact] public void X() {} public void Helper() {} }
                public class NTests { [NUnit.Framework.Test] public void Y() {} }
                public class MTests { [Microsoft.VisualStudio.TestTools.UnitTesting.TestMethod] public void Z() {} }
            }
            """);

        Assert.Equal(["N.MTests.Z", "N.NTests.Y", "N.XTests.X"], m.Tests.Select(t => t.FullyQualifiedName).Order());
        Assert.All(m.Tests, t => Assert.Equal("Prod.Tests", t.Assembly));
        var x = Assert.Single(m.Tests, t => t.Method == "X");
        Assert.Equal("N.XTests", x.FixtureType);
        Assert.True(m.TryGet("N.XTests", "X", out var node));
        Assert.Equal(node.Id, x.NodeId);
        Assert.True(node.InTestAssembly);
    }

    [Fact]
    public void Test_references_fixture_constructor_and_setup()
    {
        var m = Map(
            "namespace N { public static class P { public static void Init() {} public static void Prep() {} } }",
            """
            namespace N
            {
                public class T
                {
                    public T() => P.Init();
                    [NUnit.Framework.SetUp] public void Prep() => P.Prep();
                    [NUnit.Framework.Test] public void A() {}
                }
            }
            """);

        Assert.True(Refs(m, "N.T", "A", "N.T", ".ctor"));
        Assert.True(Refs(m, "N.T", "A", "N.T", "Prep"));
    }

    [Fact]
    public void File_local_helper_keeps_the_chain_to_production_code()
    {
        var m = Map(
            "namespace N { public static class P { public static void Foo() {} } }",
            """
            namespace N
            {
                file static class Helper { public static void Run() => P.Foo(); }
                public class T { [Xunit.Fact] public void A() => Helper.Run(); }
            }
            """);

        var helper = Assert.Single(m.Nodes, n => n.Type.EndsWith("__Helper", StringComparison.Ordinal) && n.Member == "Run");
        Assert.Equal("Prod.Tests", helper.Assembly);
        Assert.True(helper.InTestAssembly);
        Assert.True(Refs(m, "N.T", "A", helper.Type, "Run"));
        Assert.True(Refs(m, helper.Type, "Run", "N.P", "Foo"));
    }

    [Fact]
    public void Framework_override_is_reachable_from_construction_of_its_type()
    {
        var m = Map(
            "namespace N { public class Foo : System.IDisposable { public void Dispose() {} } }",
            "namespace N { public class T { [Xunit.Fact] public void A() { using var f = new N.Foo(); } } }");

        Assert.True(m.TryGet("N.Foo", ".ctor", out var ctor));
        Assert.True(m.TryGet("N.Foo", "Dispose", out var dispose));
        Assert.True(Refs(m, "N.Foo", ".ctor", "N.Foo", "Dispose"));
        Assert.True(m.IsDispatch(ctor.Id, dispose.Id));
        Assert.True(Refs(m, "N.Foo", "", "N.Foo", "Dispose"));
        Assert.True(m.TryGet("N.Foo", "", out var type));
        Assert.True(m.IsDispatch(type.Id, dispose.Id));
        Assert.DoesNotContain(m.MembersOf("System.IDisposable"), n => n.References.Contains(dispose.Id));
    }

    [Fact]
    public void Typeof_in_property_attribute_links_accessors_to_every_member_of_the_type()
    {
        var m = Map("""
            namespace N
            {
                public class Q { public void Foo() {} }
                public class ConvertAttribute(System.Type t) : System.Attribute {}
                public class Dto { [Convert(typeof(Q))] public int X { get; set; } }
            }
            """, "namespace N { public class T {} }");

        Assert.True(Refs(m, "N.Dto", "get_X", "N.Q", "Foo"));
        Assert.True(Refs(m, "N.Dto", "set_X", "N.Q", "Foo"));
        Assert.True(Refs(m, "N.Dto", "get_X", "N.ConvertAttribute", ".ctor"));
    }

    [Fact]
    public void Attributes_on_fields_parameters_returns_and_events_link_their_members()
    {
        var m = Map("""
            namespace N
            {
                public class Q1 {} public class Q2 {} public class Q3 {} public class Q4 {}
                public class MarkAttribute(System.Type t) : System.Attribute {}
                public class P
                {
                    [Mark(typeof(Q1))] public int F;
                    [return: Mark(typeof(Q2))] public int M([Mark(typeof(Q3))] int x) => x;
                    [Mark(typeof(Q4))] public event System.Action E { add {} remove {} }
                }
            }
            """, "namespace N { public class T {} }");

        Assert.True(Refs(m, "N.P", "F", "N.Q1", ""));
        Assert.True(Refs(m, "N.P", "M", "N.Q2", ""));
        Assert.True(Refs(m, "N.P", "M", "N.Q3", ""));
        Assert.True(Refs(m, "N.P", "add_E", "N.Q4", ""));
        Assert.True(Refs(m, "N.P", "remove_E", "N.Q4", ""));
    }

    [Fact]
    public void Catch_type_is_a_type_reference()
    {
        var m = Map(
            "namespace N { public class QException : System.Exception {} public class P { public void M() { try {} catch (QException) {} } } }",
            "namespace N { public class T {} }");

        Assert.True(Refs(m, "N.P", "M", "N.QException", ""));
    }

    [Fact]
    public void Byte_enum_attribute_argument_does_not_hide_a_following_typeof()
    {
        var m = Map(
            "namespace N { public class Q { public void Foo() {} } }",
            """
            namespace N
            {
                public enum Kind : byte { A, B }
                public class KindAttribute(Kind k, System.Type t) : System.Attribute {}
                public class T { [Xunit.Fact, Kind(Kind.B, typeof(Q))] public void A() {} }
            }
            """);

        Assert.True(Refs(m, "N.T", "A", "N.Q", "Foo"));
    }

    [Fact]
    public void Interface_implemented_through_inherited_member_dispatches_to_the_base()
    {
        var m = Map(
            "namespace N { public interface I { void M(); } public class B { public void M() {} } public class C : B, I {} }",
            "namespace N { public class T {} }");

        Assert.True(m.TryGet("N.I", "M", out var contract));
        Assert.True(m.TryGet("N.B", "M", out var implementation));
        Assert.Contains(implementation.Id, contract.References);
        Assert.True(m.IsDispatch(contract.Id, implementation.Id));
    }

    [Fact]
    public void Closure_capturing_a_local_folds_into_owner()
    {
        var m = Map(
            "namespace N { public static class Q { public static void X(int v) {} } public class P { public void Run(int v) { System.Action a = () => Q.X(v); a(); } } }",
            "namespace N { public class T {} }");

        Assert.True(Refs(m, "N.P", "Run", "N.Q", "X"));
        Assert.DoesNotContain(m.Nodes, n => n.Type.Contains('<'));
    }

    [Fact]
    public void Iterator_folds_into_owner()
    {
        var m = Map(
            "namespace N { public static class Q { public static void X() {} } public class P { public System.Collections.Generic.IEnumerable<int> Items() { Q.X(); yield return 1; } } }",
            "namespace N { public class T {} }");

        Assert.True(Refs(m, "N.P", "Items", "N.Q", "X"));
        Assert.DoesNotContain(m.Nodes, n => n.Type.Contains('<'));
    }

    [Fact]
    public void Dispatch_reaches_explicit_interface_implementation()
    {
        var m = Map(
            "namespace N { public interface IShape { double Area(); } public class Square : IShape { double IShape.Area() => 4; } }",
            "namespace N { public class T {} }");

        Assert.True(m.TryGet("N.IShape", "Area", out var contract));
        Assert.True(m.TryGet("N.Square", "N.IShape.Area", out var implementation));
        Assert.True(m.IsDispatch(contract.Id, implementation.Id));
    }

    [Fact]
    public void Call_on_generic_instantiation_maps_to_generic_definition()
    {
        var m = Map(
            "namespace N { public class Q {} public class Box<T> { public void Foo() {} } public class P { public void M() => new Box<Q>().Foo(); } }",
            "namespace N { public class T {} }");

        Assert.True(Refs(m, "N.P", "M", "N.Box`1", "Foo"));
        Assert.False(m.TryGet("N.Q", "Foo", out _));
    }

    [Fact]
    public void Field_and_ldtoken_operands_are_references()
    {
        var m = Map(
            "namespace N { public class Q { public static int Field; } public class R {} public class P { public System.Type M() { Q.Field = 1; return typeof(R); } } }",
            "namespace N { public class T {} }");

        Assert.True(Refs(m, "N.P", "M", "N.Q", "Field"));
        Assert.True(Refs(m, "N.P", "M", "N.R", ""));
    }

    [Fact]
    public void Setup_inherited_from_base_fixture_is_referenced()
    {
        var m = Map(
            "namespace N { public static class P { public static void Prep() {} } }",
            """
            namespace N
            {
                public abstract class Base { [NUnit.Framework.SetUp] public void Prep() => P.Prep(); }
                public class D : Base { [NUnit.Framework.Test] public void A() {} }
            }
            """);

        Assert.True(Refs(m, "N.D", "A", "N.Base", "Prep"));
    }

    [Fact]
    public void Inherited_test_is_listed_under_each_concrete_fixture()
    {
        var m = Map("namespace N { public class P {} }", """
            namespace N
            {
                public abstract class Base { [Xunit.Fact] public void Shared() {} }
                public class D1 : Base {}
                public class D2 : Base {}
            }
            """);

        Assert.Equal(["N.D1.Shared", "N.D2.Shared"], m.Tests.Select(t => t.FullyQualifiedName).Order());
        Assert.DoesNotContain(m.Tests, t => t.FixtureType == "N.Base");
    }

    [Fact]
    public void Test_attribute_derived_in_the_test_assembly_is_recognised_through_two_levels()
    {
        var m = Map("namespace N { public class P {} }", """
            namespace N
            {
                public class MyFactAttribute : Xunit.FactAttribute {}
                public class WindowsOnlyAttribute : MyFactAttribute {}
                public class NotATestAttribute : System.Attribute {}
                public class T
                {
                    [MyFact] public void A() {}
                    [WindowsOnly] public void B() {}
                    [NotATest] public void C() {}
                }
            }
            """);

        Assert.Equal(["N.T.A", "N.T.B"], m.Tests.Select(t => t.FullyQualifiedName).Order());
    }

    [Fact]
    public void Test_attribute_from_an_unread_assembly_is_recognised_by_its_name()
    {
        var external = FixtureCompiler.Compile("Ext", """
            namespace Ext
            {
                public class SkippableFactAttribute : System.Attribute {}
                public class CategoryAttribute : System.Attribute {}
            }
            """, isTest: false);
        var prod = FixtureCompiler.Compile("Prod", "namespace N { public class P {} }", isTest: false);
        var test = FixtureCompiler.Compile("Prod.Tests", """
            namespace N
            {
                public class T { [Ext.SkippableFact] public void A() {} [Ext.Category] public void B() {} }
            }
            """, isTest: true, prod, external);
        ReferenceMap m;
        using (external.Image)
        using (prod.Image)
        using (test.Image)
            m = ReferenceMapReader.Read([prod, test]);

        Assert.Equal(["N.T.A"], m.Tests.Select(t => t.FullyQualifiedName));
    }

    [Fact]
    public void Test_attributed_method_in_a_production_assembly_is_not_a_test()
    {
        var m = Map(
            "namespace Other { public class FactAttribute : System.Attribute {} } namespace N { public class P { [Other.Fact] public void Look() {} } }",
            "namespace N { public class T { [Xunit.Fact] public void A() {} } }");

        Assert.Equal(["N.T.A"], m.Tests.Select(t => t.FullyQualifiedName));
    }

    [Fact]
    public void Data_members_named_by_string_link_the_test_to_the_data_member()
    {
        var m = Map("namespace N { public static class P { public static int One() => 1; } }", """
            namespace N
            {
                public static class External
                {
                    public static System.Collections.Generic.IEnumerable<object[]> Cases => [[P.One()]];
                }
                public class T
                {
                    public static System.Collections.Generic.IEnumerable<object[]> Property => [[P.One()]];
                    public static object[][] Field = [[1]];
                    public static System.Collections.Generic.IEnumerable<object[]> Method() => [[1]];
                    [Xunit.Theory, Xunit.MemberData(nameof(Property))] public void A(int x) {}
                    [Xunit.Theory, Xunit.MemberData(nameof(Field))] public void B(int x) {}
                    [Xunit.Theory, Xunit.MemberData(nameof(Method))] public void C(int x) {}
                    [Xunit.Theory, Xunit.MemberData(nameof(External.Cases), MemberType = typeof(External))] public void D(int x) {}
                    [NUnit.Framework.Test, NUnit.Framework.TestCaseSource(typeof(External), nameof(External.Cases))] public void E(int x) {}
                }
            }
            """);

        Assert.True(Refs(m, "N.T", "A", "N.T", "get_Property"));
        Assert.True(Refs(m, "N.T", "B", "N.T", "Field"));
        Assert.True(Refs(m, "N.T", "C", "N.T", "Method"));
        Assert.True(Refs(m, "N.T", "D", "N.External", "get_Cases"));
        Assert.True(Refs(m, "N.T", "E", "N.External", "get_Cases"));
        Assert.False(m.TryGet("N.T", "get_Field", out _));

        var editProperty = TestSelector.Select(m, new SelectionRequest(
            new ChangeSet([new ChangedMember("N.T", "get_Property")], []), [], [], _ => null, []));
        Assert.Equal(["N.T.A"], editProperty.Direct.Select(t => t.FullyQualifiedName));
    }
}
