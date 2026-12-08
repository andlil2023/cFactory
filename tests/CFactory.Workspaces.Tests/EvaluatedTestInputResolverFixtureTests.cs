using System.Xml.Linq;
using CFactory.Core;

namespace CFactory.Workspaces.Tests;

public sealed class EvaluatedTestInputResolverFixtureTests
{
    [Fact]
    public async Task Real_sdk_evaluation_tracks_linked_compile_inputs_and_reevaluates_project_changes()
    {
        var root = Directory.CreateTempSubdirectory("cf evaluated inputs ");
        try
        {
            var repository = AppContext.BaseDirectory;
            while (!File.Exists(Path.Combine(repository, "CFactory.slnx")))
                repository = Directory.GetParent(repository)?.FullName ?? throw new InvalidOperationException("Repository root not found");
            File.Copy(Path.Combine(repository, "global.json"), Path.Combine(root.FullName, "global.json"));
            var tests = root.CreateSubdirectory("specs");
            var lib = root.CreateSubdirectory("lib");
            var qa = root.CreateSubdirectory("src/Qa");
            File.WriteAllText(Path.Combine(lib.FullName, "Product.cs"), "partial class Product(int value) { int[] data = [value]; }");
            File.WriteAllText(Path.Combine(qa.FullName, "FixtureCases.cs"), "partial class FixtureCases { }");
            File.WriteAllText(Path.Combine(tests.FullName, "ConsumerTests.cs"), "namespace App.Tests; class ConsumerTests { }");
            new XDocument(new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement("PropertyGroup", new XElement("TargetFramework", "net10.0")),
                new XElement("ItemGroup", new XElement("Compile", new XAttribute("Include", "../src/Qa/FixtureCases.cs")))))
                .Save(Path.Combine(lib.FullName, "App.csproj"));
            var itemGroup = new XElement("ItemGroup",
                new XElement("ProjectReference", new XAttribute("Include", "../lib/App.csproj")),
                new XElement("Compile", new XAttribute("Include", "../src/Qa/FixtureCases.cs"), new XAttribute("Link", "FixtureCases.cs")));
            var testProject = new XDocument(new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement("PropertyGroup", new XElement("TargetFramework", "net10.0"), new XElement("IsTestProject", "true")), itemGroup));
            var path = Path.Combine(tests.FullName, "Spec.csproj");
            testProject.Save(path);
            var command = new VerifyCommand { Name = "test", Command = "dotnet", Args = ["test", "specs/Spec.csproj", "-c", "Release"] };
            var resolver = new EvaluatedTestInputResolver(new ProcessCommandRunner());
            var first = await resolver.ResolveAsync(root.FullName, command, default);
            Assert.Null(first.Limitation);
            Assert.Contains("lib/Product.cs", first.ProductionFiles);
            Assert.Contains("src/Qa/FixtureCases.cs", first.TestFiles);
            Assert.DoesNotContain("src/Qa/FixtureCases.cs", first.ProductionFiles);
            var graph = Assert.IsType<EvaluatedProjectGraph>(first.Projects);
            Assert.Equal(new[] { "specs/Spec.csproj" }, graph.Roots);
            Assert.True(graph.Projects["specs/Spec.csproj"].IsTestProject);
            Assert.False(graph.Projects["lib/App.csproj"].IsTestProject);
            Assert.Contains("lib/App.csproj", graph.Projects["specs/Spec.csproj"].ProjectReferences);
            Assert.Contains("src/Qa/FixtureCases.cs", graph.Projects["specs/Spec.csproj"].CompileFiles);
            Assert.Contains("src/Qa/FixtureCases.cs", graph.Projects["lib/App.csproj"].CompileFiles);
            itemGroup.Add(new XElement("Compile", new XAttribute("Include", "../lib/Product.cs"), new XAttribute("Link", "Product.cs")));
            testProject.Save(path);
            var second = await resolver.ResolveAsync(root.FullName, command, default);
            Assert.Null(second.Limitation);
            Assert.Contains("lib/Product.cs", second.TestFiles);
            Assert.DoesNotContain("lib/Product.cs", second.ProductionFiles);
            var updated = Assert.IsType<EvaluatedProjectGraph>(second.Projects);
            Assert.Contains("lib/Product.cs", updated.Projects["specs/Spec.csproj"].CompileFiles);
            Assert.Contains("lib/Product.cs", updated.Projects["lib/App.csproj"].CompileFiles);
            Assert.Contains("lib/App.csproj", updated.Projects["specs/Spec.csproj"].ProjectReferences);
            Assert.DoesNotContain("lib/Product.cs", graph.Projects["specs/Spec.csproj"].CompileFiles);
        }
        finally { TempRepo.DeleteFolder(root.FullName); }
    }
}
