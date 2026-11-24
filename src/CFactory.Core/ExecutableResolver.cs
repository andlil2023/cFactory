namespace CFactory.Core;

public static class ExecutableResolver
{
    /// <summary>
    /// Finds an executable by path or by PATH + PATHEXT lookup. A .cmd/.bat file cannot be started directly,
    /// so it comes back as ("cmd.exe", "/c \"full path\""). Anything else comes back as (full path, "").
    /// A name that cannot be found is returned unchanged so that starting it fails with "not found".
    /// </summary>
    public static (string FileName, string ArgumentPrefix) Resolve(string nameOrPath)
    {
        var found = Find(nameOrPath);
        if (found is null) return (nameOrPath, "");

        var ext = Path.GetExtension(found);
        if (ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase))
            return ("cmd.exe", $"/c \"{found}\"");
        return (found, "");
    }

    /// <summary>Quotes one argument for the command line of a .cmd/.bat started as <c>cmd.exe /s /c ""path" args"</c>.</summary>
    public static string QuoteForCmd(string arg) =>
        arg.Length > 0 && arg.IndexOfAny([' ', '\t', '"', '&', '|', '<', '>', '^', '%']) < 0
            ? arg
            : "\"" + arg.Replace("\"", "\\\"") + "\"";

    private static string? Find(string nameOrPath)
    {
        var extensions = (OperatingSystem.IsWindows()
                ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").ToLowerInvariant()
                : "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries);

        bool hasDirectory = Path.IsPathRooted(nameOrPath) || nameOrPath.Contains(Path.DirectorySeparatorChar) || nameOrPath.Contains(Path.AltDirectorySeparatorChar);
        var directories = hasDirectory
            ? new[] { Path.GetDirectoryName(Path.GetFullPath(nameOrPath))! }
            : (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var fileName = Path.GetFileName(nameOrPath);

        foreach (var directory in directories)
        {
            var candidate = Path.Combine(directory.Trim('"'), fileName);
            // Extensionless file names are tried with every PATHEXT extension first: on Windows an
            // extensionless file is not executable (npm leaves one next to claude.cmd).
            foreach (var ext in extensions)
            {
                if (File.Exists(candidate + ext)) return candidate + ext;
            }
            if (File.Exists(candidate) && (extensions.Length == 0 || Path.HasExtension(candidate))) return candidate;
        }
        return null;
    }
}
