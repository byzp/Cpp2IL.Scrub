using Cpp2IL.Core;
using Cpp2IL.Core.Api;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.OutputFormats;
using Cpp2IL.Scrub.Core;

namespace Cpp2IL.Plugin.Scrub;

public sealed class ScrubOutputFormat : Cpp2IlOutputFormat
{
    public override string OutputFormatId => "scrub";
    public override string OutputFormatName => "Clean existing C# projects";

    public override void DoOutput(ApplicationAnalysisContext context, string outputRoot)
    {
        if (Cpp2IlApi.RuntimeOptions?.OutputFormats?.Any(f => f is CsRecoveryOutputFormat) == true)
            throw new InvalidOperationException("Use cs-recovery-scrub instead of combining cs-recovery and scrub; the host defers ordinary recovery source export.");
        if (!Directory.Exists(Path.Combine(outputRoot, "CSharp")))
            throw new InvalidOperationException("Scrub requires exported CSharp projects. For IL recovery select cs-recovery-scrub, which exports before cleaning.");
        ScrubComponent.Process(outputRoot);
    }
}

/// <summary>Composition ensures source export precedes cleaning, even when the host defers cs-recovery.</summary>
public sealed class ScrubRecoveryOutputFormat : Cpp2IlOutputFormat
{
    public override string OutputFormatId => "cs-recovery-scrub";
    public override string OutputFormatName => "C# projects with IL recovery and readability cleanup";

    public override void OnOutputFormatSelected() => new CsRecoveryOutputFormat().OnOutputFormatSelected();

    public override void DoOutput(ApplicationAnalysisContext context, string outputRoot)
    {
        new CsRecoveryOutputFormat().DoOutput(context, outputRoot);
        ScrubComponent.Process(outputRoot);
    }
}

/// <summary>Can also be called directly by an embedding host after its own source export.</summary>
public static class ScrubComponent
{
    public static ProjectScrubReport Process(string outputRoot, ScrubOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        outputRoot = Path.GetFullPath(outputRoot);
        if (!Directory.Exists(Path.Combine(outputRoot, "CSharp")))
            throw new DirectoryNotFoundException("The Cpp2IL output root must contain CSharp projects.");
        // Only sources are rewritten; the root keeps references, reports, and assembly layout.
        var report = new ProjectScrubber().Run(new(outputRoot) { InPlace = true, Options = options ?? new() }, cancellationToken);
        ProjectScrubber.WriteReport(report, Path.Combine(outputRoot, "scrub-report.json"));
        return report;
    }
}
