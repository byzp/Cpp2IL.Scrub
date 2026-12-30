using Cpp2IL.Scrub.Core;

namespace Cpp2IL.Scrub;

public static class ScrubCommandLine
{
    public static int Run(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken = default)
    {
        try
        {
            string? project = null, destination = null, reportPath = null;
            var inPlace = false;
            var dryRun = false;
            var check = false;
            var jobs = Math.Min(4, Environment.ProcessorCount);
            var options = new ScrubOptions();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (!seen.Add(arg) && arg.StartsWith('-'))
                    throw new ArgumentException($"Duplicate option: {arg}");
                string Value()
                {
                    if (++i >= args.Length || args[i].StartsWith('-'))
                        throw new ArgumentException($"Missing value for {arg}.");
                    return args[i];
                }
                switch (arg)
                {
                    case "--help" or "-h":
                        output.WriteLine(Help);
                        return 0;
                    case "--project" or "-p":
                        if (project is not null) throw new ArgumentException("Only one project path is supported.");
                        project = Value(); break;
                    case "--output" or "-o": destination = Value(); break;
                    case "--report": reportPath = Value(); break;
                    case "--jobs":
                        if (!int.TryParse(Value(), out jobs)) throw new ArgumentException("--jobs requires an integer from 1 to 32.");
                        break;
                    case "--in-place": inPlace = true; break;
                    case "--dry-run": dryRun = true; break;
                    case "--check": check = true; dryRun = true; break;
                    case "--no-rename": options = options with { RenameLocals = false }; break;
                    case "--no-expressions": options = options with { SimplifyExpressions = false }; break;
                    case "--no-control-flow": options = options with { SimplifyControlFlow = false }; break;
                    case "--no-type-names": options = options with { SimplifyTypeNames = false }; break;
                    case "--no-runtime": options = options with { OptimizeRuntimeScaffolding = false }; break;
                    case "--no-constructors": options = options with { RecoverConstructorInitializers = false }; break;
                    case "--no-format": options = options with { Format = false }; break;
                    default:
                        if (arg.StartsWith('-')) throw new ArgumentException($"Unknown option: {arg}");
                        if (project is not null) throw new ArgumentException("Only one project path is supported.");
                        project = arg;
                        break;
                }
            }
            if (project is null) throw new ArgumentException("Specify --project <path>. Use --help for usage.");
            if (reportPath is not null)
            {
                reportPath = Path.GetFullPath(reportPath);
                if (Path.GetExtension(reportPath) != ".json" || File.Exists(reportPath))
                    throw new ArgumentException("An explicit report path must be a new .json file.");
            }
            var result = new ProjectScrubber().Run(new(project)
            {
                OutputPath = destination, InPlace = inPlace, DryRun = dryRun, Options = options, MaxDegreeOfParallelism = jobs,
            }, cancellationToken);
            if (reportPath is not null)
                ProjectScrubber.WriteReport(result, reportPath);
            else if (!dryRun)
                ProjectScrubber.WriteReport(result, Path.Combine(result.OutputPath, "scrub-report.json"));
            output.WriteLine($"Scanned {result.FilesScanned} C# files; changed {result.FilesChanged}; preserved/skipped {result.FilesSkipped}.");
            foreach (var (rule, count) in result.Changes.OrderBy(p => p.Key, StringComparer.Ordinal))
                output.WriteLine($"  {rule}: {count}");
            output.WriteLine(dryRun ? "Dry run; project files were not written." : $"Output: {result.OutputPath}");
            return check && result.FilesChanged > 0 ? 1 : 0;
        }
        catch (OperationCanceledException)
        {
            error.WriteLine("Scrub cancelled.");
            return 130;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"Scrub: {exception.Message}");
            return 2;
        }
    }

    private const string Help = """
        Cpp2IL.Scrub --project <directory|csproj|sln|slnx|proj> [options]
        A positional project path is also accepted.

          -o, --output <path>   Mirror the complete tree into a new/empty directory.
                               Default: <input>.Scrub
          --in-place           Replace changed C# files in the input tree.
          --dry-run            Analyze without writing project files.
          --check              Dry run; exit 1 if any C# file would change.
          --report <new.json>  Write a JSON report (also available in dry runs).
          --jobs <1..32>       Concurrent files; default: up to 4.
          --no-rename          Preserve generated local variable names.
          --no-expressions     Disable expression/local forwarding rewrites.
          --no-control-flow    Preserve goto statements and labels.
          --no-type-names       Preserve qualified primitive type names.
          --no-runtime         Preserve runtime initialization and allocation scaffolding.
          --no-constructors    Preserve constructor field-initialization chains.
          --no-format          Preserve existing trivia except around rewrites.
          -h, --help           Show this help.

        Exit codes: 0 success, 1 check found changes, 2 failure, 130 cancelled.
        Syntax errors and preprocessor directives cause a file to be preserved.
        """;
}
