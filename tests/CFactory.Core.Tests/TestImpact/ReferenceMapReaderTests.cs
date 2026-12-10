using CFactory.Core.TestImpact;

namespace CFactory.Core.Tests;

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
}
