namespace CFactory.Host.Tests;

// The script tests start PowerShell (and the installer runs dotnet publish), so they run one at a time with each other.
// They only set variables on the child process they start, never on this process, so unlike the "environment"
// collection they can run in parallel with the rest of the suite.
[CollectionDefinition("powershell scripts")]
public sealed class PowerShellScriptCollection;
