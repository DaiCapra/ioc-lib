namespace Artmann.Ioc;

// What Container.Verify found: every problem, one a line.
public sealed class VerifyException(IReadOnlyList<string> problems)
    : InvalidOperationException($"The container has {problems.Count} problem(s):\n" + string.Join("\n", problems))
{
    public IReadOnlyList<string> Problems { get; } = problems;
}
