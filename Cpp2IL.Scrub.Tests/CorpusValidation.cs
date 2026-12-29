using System.Collections.Concurrent;
using Cpp2IL.Scrub.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

internal static class CorpusValidation
{
    public static int Run(string input, string output)
    {
        input = Path.GetFullPath(input);
        output = Path.GetFullPath(output);
        var errors = new ConcurrentBag<string>();
        var sources = 0;
        var assets = 0;
        var second = new ProjectScrubber().Run(new(output) { DryRun = true });
        foreach (var file in second.Files.Where(f => f.Changed))
            errors.Add("Not idempotent: " + file.Path);
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "bin", "obj", ".git", ".vs", ".idea", ".artifacts", ".scratch", ".dotnet-home",
        };
        var files = Directory.EnumerateFiles(input, "*", SearchOption.AllDirectories)
            .Where(p => !Path.GetRelativePath(input, p).Split(Path.DirectorySeparatorChar).Any(excluded.Contains)).ToArray();
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount) }, path =>
        {
            var relative = Path.GetRelativePath(input, path);
            var destination = Path.Combine(output, relative);
            if (!File.Exists(destination)) { errors.Add("Missing file: " + relative); return; }
            if (!Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase))
            {
                if (relative != "scrub-report.json" && !File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(destination)))
                    errors.Add("Non-source bytes changed: " + relative);
                Interlocked.Increment(ref assets);
                return;
            }
            Interlocked.Increment(ref sources);
            var original = File.ReadAllText(path);
            var clean = File.ReadAllText(destination);
            var originalTree = CSharpSyntaxTree.ParseText(original, new CSharpParseOptions(LanguageVersion.Preview));
            var cleanTree = CSharpSyntaxTree.ParseText(clean, new CSharpParseOptions(LanguageVersion.Preview));
            if (!originalTree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)
                && cleanTree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
                errors.Add("New syntax errors: " + relative);
            var originalRoot = originalTree.GetRoot();
            var cleanRoot = cleanTree.GetRoot();
            if (!StringValues(originalRoot).SequenceEqual(StringValues(cleanRoot)))
                errors.Add("String literal contents changed: " + relative);
            if (!Comments(originalRoot).SequenceEqual(Comments(cleanRoot)))
                errors.Add("Comments changed: " + relative);
        });
        foreach (var error in errors.OrderBy(e => e, StringComparer.Ordinal))
            Console.Error.WriteLine(error);
        Console.WriteLine($"Validated {sources} source files and {assets} non-source files; {errors.Count} failures.");
        return errors.IsEmpty ? 0 : 1;
    }

    private static IEnumerable<string> StringValues(SyntaxNode node) => node.DescendantTokens()
        .Where(t => t.Kind().ToString().Contains("StringLiteralToken", StringComparison.Ordinal)
            || t.IsKind(SyntaxKind.InterpolatedStringTextToken))
        .Select(t => t.ValueText);

    private static IEnumerable<string> Comments(SyntaxNode node) => node.DescendantTrivia()
        .Where(t => t.IsKind(SyntaxKind.SingleLineCommentTrivia) || t.IsKind(SyntaxKind.MultiLineCommentTrivia)
            || t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || t.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))
        .Select(t => string.Join(' ', t.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
}
