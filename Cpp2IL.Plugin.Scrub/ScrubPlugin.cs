using Cpp2IL.Core.Api;
using Cpp2IL.Core.Attributes;
using Cpp2IL.Plugin.Scrub;

[assembly: RegisterCpp2IlPlugin(typeof(ScrubPlugin))]

namespace Cpp2IL.Plugin.Scrub;

public sealed class ScrubPlugin : Cpp2IlPlugin
{
    public override string Name => "C# Scrub";
    public override string Description => "Post-processes generated C# projects for readability.";

    public override void OnLoad()
    {
        OutputFormatRegistry.Register<ScrubOutputFormat>();
        OutputFormatRegistry.Register<ScrubRecoveryOutputFormat>();
    }
}
