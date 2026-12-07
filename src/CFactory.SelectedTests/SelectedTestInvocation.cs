namespace CFactory.Core;

/// <summary>Builds a console invocation for exactly the target and filter used in discovery.
/// The caller owns the settings and result files and must keep the target unchanged until execution.</summary>
public static class SelectedTestInvocation
{
    public static bool TryBuild(SelectedTestDiscoveryTarget target, string filter, string settingsPath,
        string resultsDirectory, string trxFileName, TimeSpan timeout, out CommandRequest? command, out string? error)
    {
        command = null;
        error = null;
        try
        {
            const string operand = "FullyQualifiedName=";
            if (string.IsNullOrWhiteSpace(filter) || filter.Split('|').Any(t =>
                !t.StartsWith(operand, StringComparison.Ordinal) || t.Length == operand.Length ||
                t[operand.Length..].Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_'))))
                throw new ArgumentException("A bounded equality filter is required.");
            if (string.IsNullOrWhiteSpace(target.Framework) || target.Framework.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-')))
                throw new ArgumentException("Invalid framework.");
            if (timeout <= TimeSpan.Zero || !Path.IsPathFullyQualified(resultsDirectory) ||
                string.IsNullOrWhiteSpace(trxFileName) || Path.GetFileName(trxFileName) != trxFileName ||
                trxFileName.IndexOfAny([';', '=', '/', '\\']) >= 0)
                throw new ArgumentException("Invalid result location or timeout.");
            foreach (var path in new[] { target.ProjectPath, target.AssemblyPath, target.ConsolePath, target.AdapterPath, settingsPath })
                if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
                    throw new ArgumentException("Target and settings must be existing absolute files.");
            if (File.ReadAllText(settingsPath) != target.RunSettings)
                throw new ArgumentException("Settings differ from discovery.");
            var settings = System.Xml.Linq.XDocument.Parse(target.RunSettings);
            if (settings.Root?.Name.LocalName != "RunSettings" || settings.Descendants().Any(e =>
                e.Name.LocalName.Equals("TestAdaptersPaths", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Settings must not supply additional adapter search paths.");
            // Discovery uses runsettings (or source inference), not target.Framework. Require an
            // explicit matching modern .NET framework so the console override cannot diverge.
            var frameworkVersion = target.Framework.StartsWith("net", StringComparison.Ordinal) ? target.Framework[3..] : "";
            if (!Version.TryParse(frameworkVersion, out var version) || version.Major < 5 || version.Build >= 0 ||
                settings.Root?.Name != "RunSettings")
                throw new ArgumentException("An explicit modern .NET framework is required.");
            var configurations = settings.Root.Elements("RunConfiguration").ToArray();
            var frameworks = settings.Descendants().Where(e => e.Name.LocalName.Equals("TargetFrameworkVersion", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (configurations.Length != 1 || frameworks.Length != 1 || frameworks[0].Parent != configurations[0] ||
                frameworks[0].Name != "TargetFrameworkVersion" ||
                frameworks[0].Value.Trim() != $".NETCoreApp,Version=v{version.Major}.{version.Minor}")
                throw new ArgumentException("Discovery framework must explicitly match the execution framework.");
            if (target.AssemblyPath.IndexOfAny(['*', '?']) >= 0)
                throw new ArgumentException("Assembly path cannot be a VSTest source pattern.");
            var adapter = Path.GetFullPath(target.AdapterPath);
            var directory = Path.GetDirectoryName(adapter)!;
            if (directory.Contains(';') || directory != directory.Trim() || !Path.GetFileName(adapter).EndsWith("testadapter.dll", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Adapter path is not a single literal adapter directory.");
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var found = new List<string>();
            InspectDirectory(directory, found);
            if (found.Count != 1 || !string.Equals(found[0], adapter, comparison))
                throw new ArgumentException("Adapter directory does not contain exactly the configured adapter.");
            command = new CommandRequest("dotnet", [target.ConsolePath, target.AssemblyPath,
                "/Framework:" + target.Framework, "/Settings:" + settingsPath, "/TestAdapterPath:" + directory,
                "/TestCaseFilter:" + filter, "/Logger:trx;LogFileName=" + trxFileName,
                "/ResultsDirectory:" + resultsDirectory], Path.GetDirectoryName(target.ProjectPath)!, timeout);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException or System.Xml.XmlException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void InspectDirectory(string directory, List<string> adapters)
    {
        // Do not follow links: their targets can escape the inspected tree or create cycles.
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Adapter search contains a link.");
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Adapter search contains a link.");
            if ((attributes & FileAttributes.Directory) != 0) InspectDirectory(entry, adapters);
            else if (entry.EndsWith("testadapter.dll", StringComparison.OrdinalIgnoreCase)) adapters.Add(Path.GetFullPath(entry));
        }
    }
}
