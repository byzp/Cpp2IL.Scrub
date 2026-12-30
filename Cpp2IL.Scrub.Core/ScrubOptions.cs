namespace Cpp2IL.Scrub.Core;

public sealed record ScrubOptions
{
    public bool RenameLocals { get; init; } = true;
    public bool SimplifyExpressions { get; init; } = true;
    public bool SimplifyControlFlow { get; init; } = true;
    public bool SimplifyTypeNames { get; init; } = true;
    public bool OptimizeRuntimeScaffolding { get; init; } = true;
    public bool RecoverConstructorInitializers { get; init; } = true;
    public bool Format { get; init; } = true;
}

public sealed record SourceScrubResult(string Text, IReadOnlyDictionary<string, int> Changes, string? SkipReason = null)
{
    public bool Changed(string original) => !string.Equals(Text, original, StringComparison.Ordinal);
}
