using System.Reflection;
using Cpp2IL.Scrub.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

internal static class ConstructorInitializationTests
{
    private const string Flags = "namespace Cpp2ILInjected { public static class MetadataInitializationFlags { public static byte Flag_01; } }";
    private static string Publication(int barriers = 24) => "byte flag = Cpp2ILInjected.MetadataInitializationFlags.Flag_01; ulong wide = flag; ulong zero = 0UL; if (wide == zero) { "
        + string.Concat(Enumerable.Repeat("global::System.Threading.Thread.MemoryBarrier(); ", barriers))
        + "Cpp2ILInjected.MetadataInitializationFlags.Flag_01 = 1; } ";

    private static string Chain(string[] types, bool initialization = true)
    {
        string Nest(int i) => (initialization ? $"System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Item<{types[i]}>).TypeHandle); " : "")
            + $"Item<{types[i]}> local{i} = new Item<{types[i]}>(); if (local{i} != null) {{ field{i} = local{i}; "
            + (i + 1 < types.Length ? Nest(i + 1) : "return;") + " }";
        return Nest(0) + " throw new System.NullReferenceException();";
    }

    private static string Fixture(string? item = null, string? prefix = null, bool initialization = true, string[]? types = null)
    {
        types ??= ["A", "B", "C", "D", "E", "F"];
        return Flags + " class Trace { public static string Events = \"\"; public static int Init() { Events += \"S;\"; return 1; } } "
            + (item ?? "class Item<T> { static Item() { Trace.Events += \"S\" + typeof(T).Name + \";\"; } public Item() { Trace.Events += \"N\" + typeof(T).Name + \";\"; } }")
            + string.Concat(types.Select(t => $"class {t} {{}}")) + " public class Sample { "
            + string.Concat(types.Select((t, i) => $"private Item<{t}> field{i}; "))
            + "public Sample() { " + (prefix ?? Publication()) + Chain(types, initialization) + " } "
            + "public static string Run() { Trace.Events = \"\"; try { Sample value = new Sample(); return Trace.Events; } catch (System.Exception e) { return e.GetType().Name + Trace.Events; } } }";
    }

    public static IEnumerable<(string Name, Action Run)> Cases(Func<string, SourceScrubResult> scrub, Func<string, Assembly> compile,
        Func<Assembly, object?[], object?> evaluate, Action<bool, string> require, Action<Action<string>> withTree)
    {
        SourceScrubResult Equivalent(string source)
        {
            var clean = scrub(source);
            require(clean.SkipReason is null, "Constructor source skipped.");
            require(Equals(evaluate(compile(source), []), evaluate(compile(clean.Text), [])), "Constructor order or exception behavior changed.");
            require(scrub(clean.Text).Text == clean.Text, "Constructor recovery is not idempotent.");
            return clean;
        }

        yield return ("six constructor fields recovered", () =>
        {
            var clean = Equivalent(Fixture());
            require(clean.Changes.GetValueOrDefault("constructor-field-initializers") == 1, "Constructor chain remained:\n" + clean.Text);
            require(clean.Changes.GetValueOrDefault("constructor-native-scaffolding") == 1, "Native scaffolding remained.");
            require(clean.Changes.GetValueOrDefault("constructor-class-initialization") == 6, "Explicit initializations remained.");
            var constructor = CSharpSyntaxTree.ParseText(clean.Text).GetRoot().DescendantNodes()
                .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax>().Single(c => c.Identifier.ValueText == "Sample");
            require(constructor.Body!.Statements.Count == 6 && constructor.Body.Statements.All(s =>
                s is Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionStatementSyntax { Expression: Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax }),
                "Expected only six field assignments.");
            require(!clean.Text.Contains("MemoryBarrier") && !clean.Text.Contains("RunClassConstructor"), "Runtime scaffolding remained.");
            require(compile(clean.Text).GetType("Sample")!.TypeInitializer is null, "Owner static initialization changed.");
        });
        yield return ("constructor recovery preserves throwing cctor", () =>
        {
            var source = Fixture("class Item<T> { static Item() { Trace.Events += \"S\" + typeof(T).Name + \";\"; if (typeof(T) == typeof(B)) throw new System.InvalidOperationException(); } public Item() { Trace.Events += \"N\" + typeof(T).Name + \";\"; } }");
            require(Equivalent(source).Changes.ContainsKey("constructor-field-initializers"), "Throwing cctor prevented safe new recovery.");
        });
        yield return ("constructor recovery retains relaxed cctor timing", () =>
        {
            var source = Fixture("class Item<T> { private static int n = Trace.Init(); public Item() { Trace.Events += \"N;\"; } }");
            var clean = Equivalent(source);
            require(clean.Changes.ContainsKey("constructor-field-initializers"), "Field chain was not recovered.");
            require(!clean.Changes.ContainsKey("constructor-class-initialization") && clean.Text.Contains("RunClassConstructor"), "beforefieldinit call removed.");
        });
        yield return ("constructor recovery without metadata guard", () =>
        {
            var clean = Equivalent(Fixture(prefix: "", initialization: false));
            require(clean.Changes.ContainsKey("constructor-field-initializers"), "Plain new guards were not collapsed.");
            require(!clean.Changes.ContainsKey("constructor-native-scaffolding"), "Unrelated metadata was removed.");
        });
        yield return ("constructor recovery with direct metadata guard", () =>
        {
            var prefix = "if ((ulong)Cpp2ILInjected.MetadataInitializationFlags.Flag_01 == (byte)0) { System.Threading.Thread.MemoryBarrier(); Cpp2ILInjected.MetadataInitializationFlags.Flag_01 = 1; }";
            require(Equivalent(Fixture(prefix: prefix)).Changes.ContainsKey("constructor-native-scaffolding"), "Direct metadata guard remained.");
        });
        yield return ("constructor overloaded null comparison retained", () =>
        {
            var source = Fixture("class Item<T> { public static bool operator !=(Item<T> a, Item<T> b) => false; public static bool operator ==(Item<T> a, Item<T> b) => true; public override bool Equals(object value) => true; public override int GetHashCode() => 0; }", prefix: "", initialization: false);
            require(!Equivalent(source).Changes.ContainsKey("constructor-field-initializers"), "User comparison removed.");
        });
        yield return ("constructor extra business operation retained", () =>
        {
            var source = Fixture().Replace("field0 = local0;", "field0 = local0; Trace.Events += \"W;\";", StringComparison.Ordinal);
            require(!Equivalent(source).Changes.ContainsKey("constructor-field-initializers"), "Business operation discarded.");
        });
        yield return ("constructor property setter retained", () =>
        {
            var source = Fixture().Replace("private Item<A> field0;", "private Item<A> field0 { get; set; }", StringComparison.Ordinal);
            require(!Equivalent(source).Changes.ContainsKey("constructor-field-initializers"), "Property setter treated as a field.");
        });
        yield return ("constructor comment retained", () =>
        {
            var source = Fixture().Replace("field0 = local0;", "field0 = local0; /* keep constructor note */", StringComparison.Ordinal);
            var clean = Equivalent(source);
            require(!clean.Changes.ContainsKey("constructor-field-initializers") && clean.Text.Contains("/* keep constructor note */"), "Constructor comment lost.");
        });
        yield return ("constructor impure publication retained", () =>
        {
            var source = Fixture(prefix: Publication().Replace("if (wide == zero) {", "if (wide == zero) { Trace.Events += \"P;\";", StringComparison.Ordinal));
            require(!Equivalent(source).Changes.ContainsKey("constructor-field-initializers"), "Impure metadata publication discarded.");
        });
        yield return ("constructor recovery option respected", () =>
        {
            var clean = new SourceScrubber().Scrub(Fixture(), new() { RecoverConstructorInitializers = false });
            require(!clean.Changes.ContainsKey("constructor-field-initializers") && clean.Text.Contains("if (local0 != null)"), "Constructor option ignored.");
        });
        yield return ("previously scrubbed constructor recovered", () =>
        {
            var previous = new SourceScrubber().Scrub(Fixture(), new() { RecoverConstructorInitializers = false });
            var clean = Equivalent(previous.Text);
            require(clean.Changes.GetValueOrDefault("constructor-field-initializers") == 1
                && clean.Changes.GetValueOrDefault("constructor-native-scaffolding") == 1, "Generated publication helper was not recognized.");
        });
        yield return ("modified publication helper retained", () =>
        {
            var previous = new SourceScrubber().Scrub(Fixture(), new() { RecoverConstructorInitializers = false });
            var source = previous.Text.Replace("flag = 1;", "Trace.Events += \"H;\"; flag = 1;", StringComparison.Ordinal);
            require(!Equivalent(source).Changes.ContainsKey("constructor-field-initializers"), "Modified helper effects were discarded.");
        });
        yield return ("constructor native flag observation is source recovery", () =>
        {
            var clean = scrub(Fixture());
            var assembly = compile(clean.Text);
            evaluate(assembly, []);
            require((byte)assembly.GetType("Cpp2ILInjected.MetadataInitializationFlags")!.GetField("Flag_01")!.GetValue(null)! == 0,
                "Recovery unexpectedly published the native flag.");
        });
        yield return ("constructor reference types recovered", () => withTree(root =>
        {
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(p => MetadataReference.CreateFromFile(p));
            var library = CSharpCompilation.Create("ConstructorLibrary", [CSharpSyntaxTree.ParseText("namespace Library; public class Item { static Item() {} public Item() {} }")],
                references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            require(library.Emit(Path.Combine(root, "References", "ConstructorLibrary.dll")).Success, "Could not create reference fixture.");
            File.WriteAllText(Path.Combine(root, "CSharp", "Example", "Example.cs"), Flags
                + "class Example { Library.Item field; public Example() { " + Publication()
                + "System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Library.Item).TypeHandle); Library.Item value = new Library.Item(); if (value != null) { field = value; return; } throw new System.NullReferenceException(); } }");
            var report = new ProjectScrubber().Run(new(root) { InPlace = true });
            require(report.Changes.GetValueOrDefault("constructor-field-initializers") == 1, "Referenced class did not bind.");
            require(report.Changes.GetValueOrDefault("constructor-class-initialization") == 1, "Referenced cctor timing was not recognized.");
            require(new ProjectScrubber().Run(new(root) { DryRun = true }).FilesChanged == 0, "Referenced constructor recovery is not idempotent.");
        }));
    }
}
