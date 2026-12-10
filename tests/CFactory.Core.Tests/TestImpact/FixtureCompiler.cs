using CFactory.Core.TestImpact;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CFactory.Core.Tests;

/// <summary>Compiles fixture C# source into an in-memory assembly image for reference map tests.</summary>
static class FixtureCompiler
{
    static readonly Lazy<MetadataReference[]> Platform = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToArray());

    public static AssemblyImage Compile(string assemblyName, string source, bool isTest, params AssemblyImage[] references)
    {
        var compilation = CSharpCompilation.Create(assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            Platform.Value.Concat(references.Select(Reference)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var image = new MemoryStream();
        var result = compilation.Emit(image);
        if (!result.Success)
        {
            image.Dispose();
            throw new InvalidOperationException($"Fixture {assemblyName} failed to compile:{Environment.NewLine}" +
                string.Join(Environment.NewLine, result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        }
        image.Position = 0;
        return new AssemblyImage(assemblyName, image, isTest);
    }

    static MetadataReference Reference(AssemblyImage image)
    {
        var bytes = new MemoryStream();
        image.Image.Position = 0;
        image.Image.CopyTo(bytes);
        image.Image.Position = 0;
        return MetadataReference.CreateFromImage(bytes.ToArray());
    }
}
