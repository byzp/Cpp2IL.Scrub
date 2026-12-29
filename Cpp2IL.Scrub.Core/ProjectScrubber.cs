using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace Cpp2IL.Scrub.Core;

public sealed record ProjectScrubRequest(string ProjectPath)
{
    public string? OutputPath { get; init; }
    public bool InPlace { get; init; }
    public bool DryRun { get; init; }
    public int MaxDegreeOfParallelism { get; init; } = Math.Min(4, Environment.ProcessorCount);
    public ScrubOptions Options { get; init; } = new();
}

public sealed record FileScrubReport(string Path, bool Changed, IReadOnlyDictionary<string, int> Changes, string? SkipReason);

public sealed record ProjectScrubReport(string InputPath, string OutputPath, bool DryRun, int FilesScanned,
    int FilesChanged, int FilesSkipped, IReadOnlyDictionary<string, int> Changes, IReadOnlyList<FileScrubReport> Files);

/// <summary>Mirrors complete generated project trees so relative project/reference paths keep working.</summary>
public sealed class ProjectScrubber
{
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", ".vs", ".idea", ".artifacts", ".scratch", ".dotnet-home",
    };

    public ProjectScrubReport Run(ProjectScrubRequest request, CancellationToken cancellationToken = default)
    {
        var input = ResolveProjectPath(request.ProjectPath);
        if (request.MaxDegreeOfParallelism is < 1 or > 32)
            throw new ArgumentException("MaxDegreeOfParallelism must be between 1 and 32.");
        if (request.InPlace && request.OutputPath is not null)
            throw new ArgumentException("InPlace and OutputPath cannot be combined.");
        var output = request.InPlace ? input : Path.GetFullPath(request.OutputPath ?? input + ".Scrub");
        RejectLinkedParents(input);
        RejectLinkedParents(output);
        if (!request.InPlace && (Within(output, input) || Within(input, output)))
            throw new ArgumentException("Input and output trees must not overlap. Use InPlace explicitly to overwrite sources.");
        if (!request.InPlace && !request.DryRun && (File.Exists(output)
            || Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any()))
            throw new IOException("Output must be a new or empty directory.");

        // Snapshot and validate before creating output. Never traverse symbolic links.
        var files = EnumerateFiles(input, cancellationToken).OrderBy(p => p, StringComparer.Ordinal).ToArray();
        if (!files.Any(p => Path.GetExtension(p).Equals(".cs", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("No C# source files were found in the project tree.");

        var sourcePaths = files.Where(p => Path.GetExtension(p).Equals(".cs", StringComparison.OrdinalIgnoreCase)).ToArray();
        var references = new[] { input, Path.GetDirectoryName(input), Path.GetDirectoryName(Path.GetDirectoryName(input)) }
            .Where(p => p is not null).Select(p => Path.Combine(p!, "References")).Where(Directory.Exists)
            .SelectMany(p => Directory.EnumerateFiles(p, "*.dll")).ToArray();
        var runtimeContext = request.Options.OptimizeRuntimeScaffolding
            ? RuntimeSemanticContext.ForProject(sourcePaths, references, cancellationToken) : RuntimeSemanticContext.Empty;
        var scrubber = new SourceScrubber(runtimeContext);
        var reports = new ConcurrentBag<FileScrubReport>();
        var changes = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        if (!request.DryRun && !request.InPlace)
            Directory.CreateDirectory(output);
        Parallel.ForEachAsync(files, new ParallelOptions
        {
            MaxDegreeOfParallelism = request.MaxDegreeOfParallelism, CancellationToken = cancellationToken,
        }, (path, token) =>
        {
            token.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(input, path);
            var destination = Path.Combine(output, relative);
            if (!Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase))
            {
                if (!request.DryRun && !request.InPlace)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Copy(path, destination);
                }
                return ValueTask.CompletedTask;
            }
            var bytes = File.ReadAllBytes(path);
            var (encoding, preambleLength) = DetectEncoding(bytes);
            var source = encoding.GetString(bytes, preambleLength, bytes.Length - preambleLength);
            var result = scrubber.Scrub(source, request.Options, token);
            var changed = result.Changed(source);
            // Keep reports small for large trees; unchanged files need no per-file entry.
            if (changed || result.SkipReason is not null)
                reports.Add(new(relative.Replace(Path.DirectorySeparatorChar, '/'), changed, result.Changes, result.SkipReason));
            foreach (var (rule, count) in result.Changes)
                changes.AddOrUpdate(rule, count, (_, previous) => previous + count);
            if (!request.DryRun && (!request.InPlace || changed))
            {
                if (changed)
                    AtomicWrite(destination, encoding.GetPreamble().Concat(encoding.GetBytes(result.Text)).ToArray());
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Copy(path, destination);
                }
            }
            return ValueTask.CompletedTask;
        }).GetAwaiter().GetResult();
        return new(input, output, request.DryRun,
            files.Count(p => Path.GetExtension(p).Equals(".cs", StringComparison.OrdinalIgnoreCase)),
            reports.Count(r => r.Changed), reports.Count(r => r.SkipReason is not null),
            changes.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Value),
            reports.OrderBy(r => r.Path, StringComparer.Ordinal).ToArray());
    }

    public static void WriteReport(ProjectScrubReport report, string path) =>
        AtomicWrite(Path.GetFullPath(path), JsonSerializer.SerializeToUtf8Bytes(report, new JsonSerializerOptions { WriteIndented = true }));

    public static string ResolveProjectPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("A project path is required.");
        path = Path.GetFullPath(path);
        if (File.Exists(path))
        {
            if (Path.GetExtension(path).ToLowerInvariant() is not (".csproj" or ".sln" or ".slnx" or ".proj"))
                throw new ArgumentException("Specify a project directory, .csproj, .sln, .slnx, or .proj file.");
            path = Path.GetDirectoryName(path)!;
        }
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException($"Project directory does not exist: {path}");
        return Path.TrimEndingDirectorySeparator(path);
    }

    private static bool Within(string path, string parent) => Path.GetRelativePath(parent, path) is var relative
        && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
        && !Path.IsPathRooted(relative);

    private static void RejectLinkedParents(string path)
    {
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
            if ((Directory.Exists(current) || File.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Symbolic links are not supported in project paths: {current}");
    }

    private static IEnumerable<string> EnumerateFiles(string directory, CancellationToken cancellationToken)
    {
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Symbolic links are not supported in project trees: {directory}");
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.Directory) != 0 && ExcludedDirectories.Contains(Path.GetFileName(path)))
                continue;
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Symbolic links are not supported in project trees: {path}");
            if ((attributes & FileAttributes.Directory) != 0)
            {
                foreach (var file in EnumerateFiles(path, cancellationToken))
                    yield return file;
            }
            else
                yield return path;
        }
    }

    private static (Encoding Encoding, int PreambleLength) DetectEncoding(byte[] bytes)
    {
        foreach (var encoding in new Encoding[]
        {
            new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true),
            new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true),
            new UTF8Encoding(true, true),
        })
        {
            var preamble = encoding.GetPreamble();
            if (bytes.AsSpan().StartsWith(preamble))
                return (encoding, preamble.Length);
        }
        return (new UTF8Encoding(false, true), 0);
    }

    private static void AtomicWrite(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            if (File.Exists(path) && !OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, File.GetUnixFileMode(path));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
