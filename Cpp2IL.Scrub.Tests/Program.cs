using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Cpp2IL.Core;
using Cpp2IL.Core.Api;
using Cpp2IL.Core.Attributes;
using Cpp2IL.Plugin.Scrub;
using Cpp2IL.Scrub;
using Cpp2IL.Scrub.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

if (args is ["--validate-corpus", var input, var cleaned])
    return CorpusValidation.Run(input, cleaned);

(string Name, Action Run)[] tests =
[
    .. RuntimeSemanticTests.Cases(Scrub, Compile, Evaluate, Require, WithTree),
    .. ConstructorInitializationTests.Cases(Scrub, Compile, Evaluate, Require, WithTree),
    ("boolean comparison and ternary", () => Equivalent("public static bool Run(bool a) { return (a == true) ? true : false; }", [true], [false])),
    ("negative boolean comparison", () => Equivalent("public static bool Run(bool a) { return false == a; }", [true], [false])),
    ("double boolean negation", () => Equivalent("public static bool Run(bool a) { return !!a; }", [true], [false])),
    ("nested boolean negation", () => Equivalent("public static bool Run(bool a) { return !!!!!!a; }", [true], [false])),
    ("odd boolean negation", () => Equivalent("public static bool Run(bool a) { return !!!a; }", [true], [false])),
    ("encoded boolean", () => Equivalent("public static bool Run(bool a) { return (byte)(a ? 1L : 0L) != 0; }", [true], [false])),
    ("encoded boolean inverted", () => Equivalent("public static bool Run(bool a) { return (uint)(a ? 1 : 0) == 0; }", [true], [false])),
    ("forwarded boolean chain", () =>
    {
        var clean = Equivalent("public static bool Run(int a) { bool __cpp2ilLocal0 = a > 3; bool __cpp2ilLocal1 = __cpp2ilLocal0; long __cpp2ilLocal2 = (__cpp2ilLocal1 ? 1L : 0L); return (byte)__cpp2ilLocal2 != 0; }", [2], [5]);
        Require(clean.Contains("forward-local"), "Forwarding did not run.");
    }),
    ("return keeps conversion", () => Equivalent("public static long Run() { int __cpp2ilLocal0 = 2147483647; return __cpp2ilLocal0; }", Array.Empty<object?>())),
    ("numeric narrowing retained", () => Equivalent("public static int Run() { byte __cpp2ilLocal0 = 255; return __cpp2ilLocal0; }", Array.Empty<object?>())),
    ("target typed new retained", () => Equivalent("class Item {} static object Make() { Item __cpp2ilLocal0 = new(); return __cpp2ilLocal0; } public static string Run() => Make().GetType().Name;", Array.Empty<object?>())),
    ("target typed collection retained", () => Equivalent("static object Make() { int[] __cpp2ilLocal0 = []; return __cpp2ilLocal0; } public static string Run() => Make().GetType().Name;", Array.Empty<object?>())),
    ("deep forwarding converges", () =>
    {
        var chain = string.Join(" ", Enumerable.Range(1, 90).Select(i => $"bool __cpp2ilLocal{i} = __cpp2ilLocal{i - 1};"));
        Equivalent("public static bool Run(bool a) { bool __cpp2ilLocal0 = a; " + chain + " return __cpp2ilLocal90; }", [true], [false]);
    }),
    ("evaluation order", () => Equivalent("static int n; static int Next() => ++n; static int Pair(int a, int b) => a * 10 + b; public static int Run() { n = 0; int __cpp2ilLocal0 = Next(); return Pair(Next(), __cpp2ilLocal0); }", Array.Empty<object?>())),
    ("capture binding", () => Equivalent("public static int Run() { int __cpp2ilLocal0 = 4; System.Func<int> f = () => __cpp2ilLocal0; __cpp2ilLocal0 = 9; return f(); }", Array.Empty<object?>())),
    ("nameof local value", () => Equivalent("public static string Run() { int __cpp2ilLocal0 = 4; return nameof(__cpp2ilLocal0); }", Array.Empty<object?>())),
    ("nameof primitive type", () => Equivalent("public static string Run() => nameof(global::System.Int32);", Array.Empty<object?>())),
    ("user boolean-like operator", () => Equivalent("struct Flag { public static Flag operator !(Flag a) => a; public static bool operator ==(Flag a, bool b) => !b; public static bool operator !=(Flag a, bool b) => b; public override bool Equals(object? o) => false; public override int GetHashCode() => 0; } public static bool Run() { Flag a = new(); return a == true; }", Array.Empty<object?>())),
    ("nullable boolean", () => Equivalent("public static bool Run(bool? a) => a == true;", new object?[] { null }, [true], [false])),
    ("floating NaN comparison", () => Equivalent("public static bool Run(double a) { bool __cpp2ilLocal0 = !(a >= 1); return __cpp2ilLocal0; }", [double.NaN], [1.0], [0.0])),
    ("ref local retained", () => Equivalent("public static int Run() { int a = 3; ref int __cpp2ilLocal0 = ref a; __cpp2ilLocal0 = 7; return a; }", Array.Empty<object?>())),
    ("checked overflow retained", () => Equivalent("public static int Run() { int a = int.MaxValue; int __cpp2ilLocal0 = checked(a + 1); return __cpp2ilLocal0; }", Array.Empty<object?>())),
    ("fallthrough goto", () => Equivalent("public static int Run() { goto IL_0010; IL_0010: return 4; }", Array.Empty<object?>())),
    ("loop target retained", () => Equivalent("public static int Run() { int n = 0; IL_0010: n++; if (n < 3) goto IL_0010; return n; }", Array.Empty<object?>())),
    ("nested labels", () => Equivalent("public static int Run() { goto IL_0020; IL_0010: IL_0020: return 8; }", Array.Empty<object?>())),
    ("unreferenced labeled jump converges", () => Equivalent("public static int Run() { IL_0010: goto IL_0020; IL_0020: return 8; }", Array.Empty<object?>())),
    ("labels expose forwarding", () => Equivalent("public static int Run() { int __cpp2ilLocal0 = 8; IL_0010: return __cpp2ilLocal0; }", Array.Empty<object?>())),
    ("goto case retained", () => Equivalent("public static int Run(int a) { switch(a) { case 0: goto case 1; case 1: return 2; default: return 3; } }", [0], [1], [3])),
    ("field and local collisions", () => Equivalent("static int value = 11; public static int Run(int value2) { int __cpp2ilLocal0 = value2; int __cpp2ilLocal1 = __cpp2ilLocal0 + value; return __cpp2ilLocal1; }", [5])),
    ("same names in separate scopes", () => Equivalent("public static int Run(int a) { if (a > 0) { int __cpp2ilLocal0 = 3; a += __cpp2ilLocal0; } else { int __cpp2ilLocal0 = 7; a += __cpp2ilLocal0; } return a; }", [1], [-1])),
    ("primitive type and static member", () => Equivalent("public static global::System.Int32 Run() => global::System.Int32.Parse(\"23\");", Array.Empty<object?>())),
    ("unresolved types preserved", () =>
    {
        var result = Scrub("class Sample { Missing __cpp2ilLocal0; Missing M(Missing x) { Missing __cpp2ilLocal1 = x; return __cpp2ilLocal1; } }");
        Require(result.Text.Contains("Missing __cpp2ilLocal0"), "A field was renamed.");
        Require(!result.Changes.ContainsKey("forward-local"), "Unknown type forwarded.");
    }),
    ("comments and literal contents", () =>
    {
        var source = "class Sample { string M(bool a) { // keep me\n bool __cpp2ilLocal0 = a /* inner comment */ == true; return \"__cpp2ilLocal0 global::System.Int32\"; } }";
        var result = Scrub(source);
        Require(result.Text.Contains("// keep me") && result.Text.Contains("/* inner comment */"), "Comments lost.");
        Require(result.Text.Contains("\"__cpp2ilLocal0 global::System.Int32\""), "Literal rewritten.");
    }),
    ("raw string literal", () => Equivalent("public static string Run() => \"\"\"\n  __cpp2ilLocal0\n  global::System.Int32\n  \"\"\";", Array.Empty<object?>())),
    ("directives preserved", () =>
    {
        const string source = "#if NEVER\nclass C { int __cpp2ilLocal0; }\n#else\nclass C { int M() { int __cpp2ilLocal0 = 1; return __cpp2ilLocal0; } }\n#endif\n";
        var result = Scrub(source);
        Require(result.Text == source && result.SkipReason is not null, "Conditional source changed.");
    }),
    ("invalid syntax preserved", () =>
    {
        const string source = "class C { void M( {";
        var result = Scrub(source);
        Require(result.Text == source && result.SkipReason is not null, "Invalid source changed.");
    }),
    ("copy tree and encoding", () => WithTree(root =>
    {
        var output = root + ".output";
        try
        {
            var sourcePath = Path.Combine(root, "CSharp", "Example", "Example.cs");
            var before = File.ReadAllBytes(sourcePath);
            var report = new ProjectScrubber().Run(new(root) { OutputPath = output });
            Require(report.FilesChanged == 1, "Expected a changed source file.");
            Require(File.ReadAllBytes(sourcePath).SequenceEqual(before), "Original source changed.");
            var after = File.ReadAllBytes(Path.Combine(output, "CSharp", "Example", "Example.cs"));
            Require(after.AsSpan().StartsWith(Encoding.UTF8.GetPreamble()), "UTF-8 BOM lost.");
            Require(Encoding.UTF8.GetString(after).Contains("\r\n"), "CRLF lost.");
            Require(File.ReadAllBytes(Path.Combine(output, "References", "Example.dll")).SequenceEqual(new byte[] { 1, 2, 3 }), "Reference bytes changed.");
            Require(File.Exists(Path.Combine(output, "CSharp", "Example", "Example.csproj")), "Project lost.");
            Require(!Directory.Exists(Path.Combine(output, "CSharp", "Example", "obj")), "Build artifacts copied.");
            var second = new ProjectScrubber().Run(new(output) { DryRun = true });
            Require(second.FilesChanged == 0, "Not idempotent.");
        }
        finally { if (Directory.Exists(output)) Directory.Delete(output, true); }
    })),
    ("UTF-16 encoding", () => WithTree(root =>
    {
        var path = Path.Combine(root, "CSharp", "Example", "Example.cs");
        File.WriteAllText(path, "class C { int M() { int __cpp2ilLocal0 = 1; return __cpp2ilLocal0; } }", Encoding.Unicode);
        new ProjectScrubber().Run(new(root) { InPlace = true });
        Require(File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.Unicode.GetPreamble()), "UTF-16 BOM lost.");
    })),
    ("overlap rejected", () => WithTree(root => Throws<ArgumentException>(() => new ProjectScrubber().Run(new(root) { OutputPath = Path.Combine(root, "child") })))),
    ("existing output rejected", () => WithTree(root =>
    {
        var output = root + ".occupied";
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, "keep.txt"), "keep");
        try { Throws<IOException>(() => new ProjectScrubber().Run(new(root) { OutputPath = output })); }
        finally { Directory.Delete(output, true); }
    })),
    ("symlink rejected", () => WithTree(root =>
    {
        File.CreateSymbolicLink(Path.Combine(root, "link.cs"), Path.Combine(root, "CSharp", "Example", "Example.cs"));
        Throws<IOException>(() => new ProjectScrubber().Run(new(root) { DryRun = true }));
    })),
    ("CLI check and dry run", () => WithTree(root =>
    {
        Require(ScrubCommandLine.Run(["--project", root, "--check"], TextWriter.Null, TextWriter.Null) == 1, "Check exit code.");
        Require(!Directory.Exists(root + ".Scrub"), "Check wrote output.");
        Require(ScrubCommandLine.Run(["--project", root, "--dry-run"], TextWriter.Null, TextWriter.Null) == 0, "Dry run failed.");
        Require(ScrubCommandLine.Run(["--project", root, "--no-such-option"], TextWriter.Null, TextWriter.Null) == 2, "Invalid args accepted.");
    })),
    ("CLI project file and in place", () => WithTree(root =>
    {
        var project = Path.Combine(root, "CSharp", "Example", "Example.csproj");
        Require(ScrubCommandLine.Run([project, "--in-place"], TextWriter.Null, TextWriter.Null) == 0, "Project file input failed.");
        Require(File.Exists(Path.Combine(Path.GetDirectoryName(project)!, "scrub-report.json")), "Report missing.");
        Require(ScrubCommandLine.Run([project, "--check"], TextWriter.Null, TextWriter.Null) == 0, "Clean check failed.");
    })),
    ("cancellation", () => WithTree(root =>
    {
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Require(ScrubCommandLine.Run([root, "--dry-run"], TextWriter.Null, TextWriter.Null, cts.Token) == 130, "Cancellation exit code.");
    })),
    ("parallel report determinism", () => WithTree(root =>
    {
        var a = new ProjectScrubber().Run(new(root) { DryRun = true, MaxDegreeOfParallelism = 1 });
        var b = new ProjectScrubber().Run(new(root) { DryRun = true, MaxDegreeOfParallelism = 4 });
        Require(System.Text.Json.JsonSerializer.Serialize(a) == System.Text.Json.JsonSerializer.Serialize(b), "Concurrent report ordering differs.");
    })),
    ("CLI report validated before writes", () => WithTree(root =>
    {
        Require(ScrubCommandLine.Run([root, "--report", Path.Combine(root, "existing.cs")], TextWriter.Null, TextWriter.Null) == 2, "Invalid report accepted.");
        Require(!Directory.Exists(root + ".Scrub"), "Invalid report request wrote output.");
    })),
    ("real plugin registration", () =>
    {
        var attribute = typeof(ScrubPlugin).Assembly.GetCustomAttribute<RegisterCpp2IlPluginAttribute>();
        Require(attribute?.PluginType == typeof(ScrubPlugin), "Registration attribute missing.");
        new ScrubPlugin().OnLoad();
        Require(OutputFormatRegistry.GetFormat("scrub") is ScrubOutputFormat, "Scrub format missing.");
        Require(OutputFormatRegistry.GetFormat("cs-recovery-scrub") is ScrubRecoveryOutputFormat, "Recovery format missing.");
    }),
    ("real plugin processes exported tree", () => WithTree(root =>
    {
        new ScrubOutputFormat().DoOutput(null!, root);
        Require(File.Exists(Path.Combine(root, "scrub-report.json")), "Plugin report missing.");
        Require(new ProjectScrubber().Run(new(root) { DryRun = true }).FilesChanged == 0, "Plugin cleanup incomplete.");
    })),
    ("deferred recovery combination rejected", () => WithTree(root =>
    {
        var original = Cpp2IlApi.RuntimeOptions;
        try
        {
            Cpp2IlApi.RuntimeOptions = new() { OutputFormats = [new Cpp2IL.Core.OutputFormats.CsRecoveryOutputFormat()] };
            Throws<InvalidOperationException>(() => new ScrubOutputFormat().DoOutput(null!, root));
            Require(!File.Exists(Path.Combine(root, "scrub-report.json")), "Stale output was cleaned.");
        }
        finally { Cpp2IlApi.RuntimeOptions = original; }
    })),
];

var failed = 0;
foreach (var (name, test) in tests)
{
    try { test(); Console.WriteLine($"PASS {name}"); }
    catch (Exception exception) { failed++; Console.Error.WriteLine($"FAIL {name}: {exception}"); }
}
Console.WriteLine($"{tests.Length - failed}/{tests.Length} tests passed.");
return failed == 0 ? 0 : 1;

static SourceScrubResult Scrub(string source) => new SourceScrubber().Scrub(source);

static string Equivalent(string members, params object?[][] arguments)
{
    var source = "public class Sample { " + members + " }";
    var result = Scrub(source);
    Require(result.SkipReason is null, "Source skipped: " + result.SkipReason);
    var original = Compile(source);
    var cleaned = Compile(result.Text);
    foreach (var args in arguments)
    {
        var a = Evaluate(original, args);
        var b = Evaluate(cleaned, args);
        Require(Equals(a, b), $"Behavior changed: {a} -> {b}\n{result.Text}");
    }
    Require(Scrub(result.Text).Text == result.Text, "Transformation not idempotent:\n" + result.Text);
    return string.Join(",", result.Changes.Keys);
}

static Assembly Compile(string source)
{
    var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
        .Select(p => MetadataReference.CreateFromFile(p));
    var compilation = CSharpCompilation.Create("Test" + Guid.NewGuid().ToString("N"), [CSharpSyntaxTree.ParseText(source)], references,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
    using var stream = new MemoryStream();
    var emitted = compilation.Emit(stream);
    Require(emitted.Success, "Compilation failed: " + string.Join("\n", emitted.Diagnostics) + "\n" + source);
    stream.Position = 0;
    return AssemblyLoadContext.Default.LoadFromStream(stream);
}

static object? Evaluate(Assembly assembly, object?[] args)
{
    try { return assembly.GetType("Sample")!.GetMethod("Run")!.Invoke(null, args); }
    catch (TargetInvocationException e) { return e.InnerException!.GetType().FullName; }
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}

static void WithTree(Action<string> action)
{
    var root = Path.Combine(Path.GetTempPath(), "cpp2il-scrub-test-" + Guid.NewGuid().ToString("N"));
    var project = Path.Combine(root, "CSharp", "Example");
    Directory.CreateDirectory(Path.Combine(project, "obj"));
    Directory.CreateDirectory(Path.Combine(root, "References"));
    File.WriteAllText(Path.Combine(project, "Example.cs"), "class Example {\r\n int M() { int __cpp2ilLocal0 = 7; return __cpp2ilLocal0; }\r\n}\r\n", new UTF8Encoding(true));
    File.WriteAllText(Path.Combine(project, "Example.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
    File.WriteAllText(Path.Combine(project, "obj", "ignored.cs"), "not valid C#");
    File.WriteAllBytes(Path.Combine(root, "References", "Example.dll"), [1, 2, 3]);
    try { action(root); }
    finally { Directory.Delete(root, true); }
}
