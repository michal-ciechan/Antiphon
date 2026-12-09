namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #208: runs <c>Byoa:Gateway:TokenCommand</c> through the platform shell. <paramref name="standardInput"/> (the
/// forwarded access token, when there is one) is written to the command's standard input and closed; its standard output
/// is returned whole. Implementations never log the input or the output.
/// </summary>
public interface IByoaTokenCommandRunner
{
    Task<ByoaTokenCommandResult> RunAsync(
        string command,
        IReadOnlyDictionary<string, string> environment,
        string? standardInput,
        TimeSpan timeout,
        CancellationToken ct);
}

/// <summary>The command's exit code and standard output; <see cref="TimedOut"/> when it was stopped for running too long.</summary>
public sealed record ByoaTokenCommandResult(int ExitCode, string StandardOutput, bool TimedOut = false)
{
    public override string ToString() => $"ByoaTokenCommandResult {{ ExitCode = {ExitCode}, TimedOut = {TimedOut} }}";
}
