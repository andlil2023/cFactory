namespace CFactory.Core;

/// <summary>The result of one verify command: a timeout is not passed and has no exit code.</summary>
public sealed record VerifyResult(string Name, bool Passed, int? ExitCode, TimeSpan Duration);
