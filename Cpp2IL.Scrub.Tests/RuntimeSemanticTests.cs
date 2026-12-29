using System.Reflection;
using Cpp2IL.Scrub.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

internal static class RuntimeSemanticTests
{
    private const string Flags = "namespace Cpp2ILInjected { public static class MetadataInitializationFlags { public static byte Flag_01; } }";
    private const string Guard = "if (Cpp2ILInjected.MetadataInitializationFlags.Flag_01 == 0) { System.Threading.Thread.MemoryBarrier(); System.Threading.Thread.MemoryBarrier(); Cpp2ILInjected.MetadataInitializationFlags.Flag_01 = 1; }";

    public static IEnumerable<(string Name, Action Run)> Cases(Func<string, SourceScrubResult> scrub, Func<string, Assembly> compile,
        Func<Assembly, object?[], object?> evaluate, Action<bool, string> require, Action<Action<string>> withTree)
    {
        SourceScrubResult Equivalent(string source, params object?[][] args)
        {
            var result = scrub(source);
            require(result.SkipReason is null, "Source skipped.");
            var before = compile(source);
            var after = compile(result.Text);
            foreach (var arg in args) require(Equals(evaluate(before, arg), evaluate(after, arg)), "Runtime behavior changed.");
            require(scrub(result.Text).Text == result.Text, "Runtime cleanup not idempotent.");
            return result;
        }

        SourceScrubResult Recovered(string source, object expected)
        {
            var result = scrub(source);
            require(result.Changes.GetValueOrDefault("object-construction") == 1, "Constructor sequence was not recovered:\n" + result.Text);
            require(Equals(evaluate(compile(result.Text), []), expected), "Recovered constructor behavior differs.");
            require(scrub(result.Text).Text == result.Text, "Constructor recovery is not idempotent.");
            return result;
        }

        yield return ("metadata publication and flag reset", () =>
        {
            var source = Flags + " public class Sample { static void Touch() { " + Guard + " } public static int Run() { Cpp2ILInjected.MetadataInitializationFlags.Flag_01 = 0; Touch(); int a = Cpp2ILInjected.MetadataInitializationFlags.Flag_01; Cpp2ILInjected.MetadataInitializationFlags.Flag_01 = 0; Touch(); return a + Cpp2ILInjected.MetadataInitializationFlags.Flag_01; } }";
            var result = Equivalent(source, Array.Empty<object?>());
            require(result.Changes.ContainsKey("metadata-publication-constructor"), "Publication helper missing.");
            var owner = compile(result.Text).GetType("Sample")!;
            require(owner.TypeInitializer is null && (owner.Attributes & TypeAttributes.BeforeFieldInit) != 0, "Owner initialization timing changed.");
            require(owner.GetNestedTypes(BindingFlags.NonPublic).Any(t => t.TypeInitializer is not null), "Helper has no static constructor.");
        });
        yield return ("concurrent metadata publication", () =>
        {
            var source = Flags + " public class Sample { static void Touch() { " + Guard + " } public static int Run() { Cpp2ILInjected.MetadataInitializationFlags.Flag_01 = 0; System.Threading.Tasks.Parallel.For(0, 32, _ => Touch()); return Cpp2ILInjected.MetadataInitializationFlags.Flag_01; } }";
            Equivalent(source, Array.Empty<object?>());
        });
        yield return ("impure initialization guard preserved", () =>
        {
            var source = Flags + " public class Sample { static int n; public static int Run() { n = 0; Cpp2ILInjected.MetadataInitializationFlags.Flag_01 = 0; " + Guard.Replace("{ System", "{ n++; System", StringComparison.Ordinal) + " return n; } }";
            require(!Equivalent(source, Array.Empty<object?>()).Changes.ContainsKey("metadata-publication-constructor"), "User initialization was moved.");
        });
        yield return ("flag container constructor preserved", () =>
        {
            var source = Flags.Replace("public static byte", "static MetadataInitializationFlags() { Flag_01 = 0; } public static byte", StringComparison.Ordinal)
                + " public class Sample { public static int Run() { " + Guard + " return Cpp2ILInjected.MetadataInitializationFlags.Flag_01; } }";
            require(!Equivalent(source, Array.Empty<object?>()).Changes.ContainsKey("metadata-publication-constructor"), "Flag container constructor was ignored.");
        });
        yield return ("volatile publication flag preserved", () =>
        {
            var source = Flags.Replace("static byte", "static volatile byte", StringComparison.Ordinal)
                + " public class Sample { public static int Run() { " + Guard + " return Cpp2ILInjected.MetadataInitializationFlags.Flag_01; } }";
            require(!Equivalent(source, Array.Empty<object?>()).Changes.ContainsKey("metadata-publication-constructor"), "Volatile field passed by ref.");
        });
        yield return ("helper name collision", () =>
        {
            var source = Flags + " public class Sample { private class __Cpp2ILScrubMetadataInitialization {} public static int Run() { " + Guard + " return Cpp2ILInjected.MetadataInitializationFlags.Flag_01; } }";
            require(Equivalent(source, Array.Empty<object?>()).Text.Contains("__Cpp2ILScrubMetadataInitialization2"), "Helper name collision.");
        });
        yield return ("consecutive barriers", () =>
        {
            var result = Equivalent("public class Sample { public static int Run() { System.Threading.Thread.MemoryBarrier(); System.Threading.Thread.MemoryBarrier(); System.Threading.Thread.MemoryBarrier(); return 1; } }", Array.Empty<object?>());
            require(result.Changes.GetValueOrDefault("redundant-memory-barrier") == 2, "Consecutive barriers were not merged.");
        });
        yield return ("intervening writes retain barriers", () =>
        {
            var result = Equivalent("public class Sample { static int n; public static int Run() { System.Threading.Thread.MemoryBarrier(); n = 1; System.Threading.Thread.MemoryBarrier(); return n; } }", Array.Empty<object?>());
            require(!result.Changes.ContainsKey("redundant-memory-barrier"), "Fence crossed an observable write.");
        });
        yield return ("shadowed Thread preserved", () =>
        {
            var result = Equivalent("namespace System.Threading { public class Thread { public static int n; public static void MemoryBarrier() { n++; } } } public class Sample { public static int Run() { System.Threading.Thread.n = 0; System.Threading.Thread.MemoryBarrier(); System.Threading.Thread.MemoryBarrier(); return System.Threading.Thread.n; } }", Array.Empty<object?>());
            require(!result.Changes.ContainsKey("redundant-memory-barrier"), "User MemoryBarrier was removed.");
        });
        yield return ("cross-file Thread shadow preserved", () => withTree(root =>
        {
            var project = Path.Combine(root, "CSharp", "Example");
            File.WriteAllText(Path.Combine(project, "Example.cs"), "class Example { void M() { global::System.Threading.Thread.MemoryBarrier(); global::System.Threading.Thread.MemoryBarrier(); } }");
            File.WriteAllText(Path.Combine(project, "Thread.cs"), "namespace System.Threading; public class Thread { public static void MemoryBarrier() {} }");
            var result = new ProjectScrubber().Run(new(root) { DryRun = true });
            require(!result.Changes.ContainsKey("redundant-memory-barrier"), "Cross-file shadow was ignored.");
        }));
        yield return ("metadata-backed publication flag", () => withTree(root =>
        {
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(p => MetadataReference.CreateFromFile(p));
            var compilation = CSharpCompilation.Create("Cpp2IL.NativeState", [CSharpSyntaxTree.ParseText(Flags)], references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var path = Path.Combine(root, "References", "Cpp2IL.NativeState.dll");
            require(compilation.Emit(path).Success, "Could not emit native state fixture.");
            File.WriteAllText(Path.Combine(root, "CSharp", "Example", "Example.cs"),
                "class Example { void M() { " + Guard + " } }");
            var result = new ProjectScrubber().Run(new(root) { InPlace = true });
            require(result.Changes.GetValueOrDefault("metadata-publication-constructor") == 1, "Reference flag proof missing.");
            require(new ProjectScrubber().Run(new(root) { DryRun = true }).FilesChanged == 0, "Metadata cleanup not idempotent.");
            File.WriteAllText(Path.Combine(root, "CSharp", "Example", "Example.cs"),
                "class Example { void M() { " + Guard + " } }");
            File.WriteAllText(Path.Combine(root, "CSharp", "Example", "Flags.cs"), Flags.Replace("public static byte",
                "static MetadataInitializationFlags() { Flag_01 = 1; } public static byte", StringComparison.Ordinal));
            require(!new ProjectScrubber().Run(new(root) { DryRun = true }).Changes.ContainsKey("metadata-publication-constructor"),
                "Cross-file source flag constructor was ignored.");
        }));
        yield return ("source-backed cross-file publication flag", () => withTree(root =>
        {
            var project = Path.Combine(root, "CSharp", "Example");
            File.WriteAllText(Path.Combine(project, "Example.cs"), "class Example { void M() { " + Guard + " } }");
            File.WriteAllText(Path.Combine(project, "Flags.cs"), Flags);
            require(new ProjectScrubber().Run(new(root) { InPlace = true }).Changes.GetValueOrDefault("metadata-publication-constructor") == 1,
                "Complete cross-file source flag proof missing.");
            require(new ProjectScrubber().Run(new(root) { DryRun = true }).FilesChanged == 0, "Source flag cleanup not idempotent.");
        }));
        yield return ("bound publication property preserved", () => withTree(root =>
        {
            var project = Path.Combine(root, "CSharp", "Example");
            File.WriteAllText(Path.Combine(project, "Flags.cs"), Flags);
            File.WriteAllText(Path.Combine(project, "Example.cs"),
                "class Box { public Box MetadataInitializationFlags => this; public byte Flag_01 { get; set; } } class Example { void M(Box Cpp2ILInjected) { " + Guard + " } }");
            require(!new ProjectScrubber().Run(new(root) { DryRun = true }).Changes.ContainsKey("metadata-publication-constructor"),
                "A property was mistaken for a native publication field.");
        }));
        yield return ("conditional cross-file Thread shadow preserved", () => withTree(root =>
        {
            var project = Path.Combine(root, "CSharp", "Example");
            File.WriteAllText(Path.Combine(project, "Example.cs"), "class Example { void M() { System.Threading.Thread.MemoryBarrier(); System.Threading.Thread.MemoryBarrier(); } }");
            File.WriteAllText(Path.Combine(project, "Thread.cs"), "#if CUSTOM\nnamespace System.Threading; public class Thread { public static void MemoryBarrier() {} }\n#endif\n");
            require(!new ProjectScrubber().Run(new(root) { DryRun = true }).Changes.ContainsKey("redundant-memory-barrier"),
                "A conditional runtime shadow was ignored.");
        }));
        yield return ("self cctor call eliminated", () =>
        {
            var result = Equivalent("public class Sample { static int n; static Sample() { System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Sample).TypeHandle); n = 7; } public static int Run() => n; }", Array.Empty<object?>());
            require(result.Changes.ContainsKey("self-class-initialization"), "Reentrant cctor call retained.");
        });
        yield return ("other cctor call retained", () =>
        {
            var result = Equivalent("class Other { public static int n; static Other() { n = 7; } } public class Sample { public static int Run() { System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Other).TypeHandle); return Other.n; } }", Array.Empty<object?>());
            require(!result.Changes.ContainsKey("self-class-initialization"), "Other type initialization removed.");
        });
        yield return ("exception constructor reconstruction", () =>
        {
            Recovered("public class Sample { public static string Run() { System.ArgumentNullException item = (System.ArgumentNullException)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(System.ArgumentNullException)); if (item != null) { System.Threading.Thread.MemoryBarrier(); item._002Ector(\"argument\"); System.Threading.Thread.MemoryBarrier(); return item.ParamName; } throw new System.NullReferenceException(); } }", "argument");
        });
        yield return ("source constructor reconstruction", () =>
        {
            Recovered("class Item { public int Value; public Item(int value) { Value = value; } } public class Sample { public static int Run() { Item item = (Item)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Item)); if (item != null) { System.Threading.Thread.MemoryBarrier(); item._002Ector(7); System.Threading.Thread.MemoryBarrier(); return item.Value; } throw new System.NullReferenceException(); } }", 7);
        });
        yield return ("constructor after inverted null guard", () =>
        {
            Recovered("public class Sample { public static string Run() { System.ArgumentNullException item = (System.ArgumentNullException)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(System.ArgumentNullException)); if (item == null) { throw new System.NullReferenceException(); } System.Threading.Thread.MemoryBarrier(); item._002Ector(\"argument\"); System.Threading.Thread.MemoryBarrier(); return item.ParamName; } }", "argument");
        });
        yield return ("resolved ordinary ctor spelling retained", () =>
        {
            var result = Equivalent("class Item { public int Value; public Item(int value) { Value = value; } public void _002Ector(int value) { Value = value + 1; } } public class Sample { public static int Run() { Item item = (Item)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Item)); if (item != null) { item._002Ector(7); return item.Value; } throw new System.NullReferenceException(); } }", Array.Empty<object?>());
            require(!result.Changes.ContainsKey("object-construction"), "Ordinary method changed into a constructor.");
        });
        yield return ("side-effecting constructor arguments retained", () =>
        {
            var result = scrub("class Item { public Item(int value) {} } class Sample { static int Next() => 1; Item M() { Item item = (Item)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Item)); if (item != null) { item._002Ector(Next()); return item; } throw new System.NullReferenceException(); } }");
            require(!result.Changes.ContainsKey("object-construction"), "Argument evaluation moved before allocation.");
        });
        yield return ("self-referencing constructor argument retained", () =>
        {
            var result = scrub("class Item { public Item(Item other) {} } class Sample { Item M() { Item item = (Item)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Item)); if (item != null) { item._002Ector(item); return item; } throw new System.NullReferenceException(); } }");
            require(!result.Changes.ContainsKey("object-construction"), "Constructor reads its own unassigned local.");
        });
        yield return ("constructor argument conversion retained", () =>
        {
            var result = scrub("class Value { public static implicit operator int(Value value) => 7; } class Item { public Item(int value) {} } class Sample { Item M(Value value) { Item item = (Item)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Item)); if (item != null) { item._002Ector(value); return item; } throw new System.NullReferenceException(); } }");
            require(!result.Changes.ContainsKey("object-construction"), "User constructor conversion was moved.");
        });
        yield return ("unresolved constructor retained", () =>
        {
            var result = scrub("class Item { private Item(int value) {} } class Sample { Item M() { Item item = (Item)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Item)); if (item != null) { item._002Ector(7); return item; } throw new System.NullReferenceException(); } }");
            require(!result.Changes.ContainsKey("object-construction"), "Inaccessible constructor was selected.");
        });
        yield return ("encoded return collapses completely", () =>
        {
            var result = Equivalent("public class Sample { public static bool Run(int value) { bool a = value > 3; bool b = a; long c = b ? 1L : 0L; return (byte)c != 0; } }", [2], [5]);
            require(!result.Text.Contains("1L") && !result.Text.Contains("?"), "Encoded boolean temporary remains.");
        });
        yield return ("checked return cast preserves exceptions", () =>
            Equivalent("public class Sample { public static bool Run(long value) { long a = value; return checked((int)a) == 0; } }", [0L], [long.MaxValue]));
        yield return ("initializer cast retains checked context", () =>
            Equivalent("public class Sample { public static bool Run(long value) { int a = unchecked((int)value); return checked(a == 0); } }", [0L], [long.MaxValue]));
        yield return ("runtime rewrites can be disabled", () =>
        {
            var result = new SourceScrubber().Scrub(Flags + " class Sample { void M() { " + Guard + " } }", new() { OptimizeRuntimeScaffolding = false });
            require(!result.Changes.ContainsKey("metadata-publication-constructor") && !result.Changes.ContainsKey("redundant-memory-barrier"), "Runtime option ignored.");
        });
    }
}
