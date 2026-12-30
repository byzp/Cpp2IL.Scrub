using System.Reflection.Metadata;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2IL.Scrub.Core;

/// <summary>Per-file transformations. Missing project references never justify a type-dependent rewrite.</summary>
public sealed class SourceScrubber
{
    private readonly RuntimeSemanticContext runtimeContext;
    public SourceScrubber() : this(RuntimeSemanticContext.Empty) { }
    internal SourceScrubber(RuntimeSemanticContext runtimeContext) => this.runtimeContext = runtimeContext;
    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);
    private static readonly MetadataReference[] References =
    [
        .. CreateRuntimeReferences(),
    ];
    private static readonly CSharpCompilation AnalysisCompilation = CSharpCompilation.Create("ScrubAnalysis", references: References,
        options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));

    private static IEnumerable<MetadataReference> CreateRuntimeReferences()
    {
#pragma warning disable SYSLIB0050 // The recovered source still uses this framework API.
        var assemblies = new[] { typeof(object).Assembly, typeof(System.Runtime.Serialization.FormatterServices).Assembly };
#pragma warning restore SYSLIB0050
        return assemblies.Distinct().Select(CreateReference).ToArray();
    }

    private static unsafe MetadataReference CreateReference(System.Reflection.Assembly assembly)
    {
        // Loaded metadata also works in self-contained single-file hosts, where
        // Assembly.Location is empty. CoreLib stays loaded for this reference's lifetime.
        if (assembly.TryGetRawMetadata(out var metadata, out var length))
            return AssemblyMetadata.Create(ModuleMetadata.CreateFromMetadata((IntPtr)metadata, length)).GetReference();
        throw new NotSupportedException("The runtime must expose core library metadata for C# analysis.");
    }

    public SourceScrubResult Scrub(string source, ScrubOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new();
        var tree = CSharpSyntaxTree.ParseText(source, ParseOptions, cancellationToken: cancellationToken);
        var root = tree.GetRoot(cancellationToken);
        if (tree.GetDiagnostics(cancellationToken).Any(d => d.Severity == DiagnosticSeverity.Error))
            return new(source, new Dictionary<string, int>(), "Syntax errors; source preserved.");

        // Inactive branches can reference the same locals. Keep conditional source intact.
        if (root.ContainsDirectives)
            return new(source, new Dictionary<string, int>(), "Preprocessor directives; source preserved.");

        var changes = new Dictionary<string, int>(StringComparer.Ordinal);
        void Count(string rule) => changes[rule] = changes.GetValueOrDefault(rule) + 1;
        SyntaxNode? modeledRoot = null;
        SemanticModel? cachedModel = null;
        SemanticModel Model()
        {
            if (ReferenceEquals(root, modeledRoot) && cachedModel is not null)
                return cachedModel;
            tree = CSharpSyntaxTree.Create((CSharpSyntaxNode)root, ParseOptions);
            root = tree.GetRoot(cancellationToken);
            modeledRoot = root;
            return cachedModel = AnalysisCompilation.AddSyntaxTrees(tree).GetSemanticModel(tree);
        }

        if (options.SimplifyExpressions || options.SimplifyControlFlow || options.OptimizeRuntimeScaffolding)
        {
            // Labels can hide forwarding opportunities and forwarding can simplify
            // branch conditions. Converge the whole structural pipeline together.
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var before = changes.Values.Sum();
                if (options.OptimizeRuntimeScaffolding)
                {
                    var model = Model();
                    if (options.RecoverConstructorInitializers && root.DescendantNodes().OfType<ConstructorDeclarationSyntax>()
                        .Any(ConstructorInitializationRewriter.CouldRecover))
                    {
                        root = new ConstructorInitializationRewriter(runtimeContext.ConstructorModel(model), runtimeContext, Count).Visit(root)!;
                        model = Model();
                    }
                    root = new RuntimeInitializationRewriter(model, runtimeContext, Count).Visit(root)!;
                    model = Model();
                    root = new ObjectConstructionRewriter(model, runtimeContext, Count).Visit(root)!;
                }
                if (options.SimplifyExpressions)
                {
                    var model = Model();
                    root = new ExpressionRewriter(model, Count).Visit(root)!;
                    model = Model();
                    root = new LocalForwardingRewriter(model, Count).Visit(root)!;
                }
                if (options.SimplifyControlFlow)
                    root = new ControlFlowRewriter(Count).Visit(root)!;
                if (changes.Values.Sum() == before)
                    break;
            }
        }

        if (options.SimplifyTypeNames)
        {
            var model = Model();
            root = new TypeNameRewriter(model, Count).Visit(root)!;
        }
        if (options.RenameLocals)
        {
            var model = Model();
            root = LocalNames.Rewrite(root, model, Count, cancellationToken);
        }

        var newline = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var text = options.Format ? root.NormalizeWhitespace("    ", newline).ToFullString() : root.ToFullString();
        if (options.Format && !text.EndsWith(newline, StringComparison.Ordinal))
            text += newline;
        if (options.Format && text != root.ToFullString())
            Count("format");
        // A malformed rewrite must not damage a generated file.
        if (CSharpSyntaxTree.ParseText(text, ParseOptions, cancellationToken: cancellationToken)
            .GetDiagnostics(cancellationToken).Any(d => d.Severity == DiagnosticSeverity.Error))
            return new(source, new Dictionary<string, int>(), "Rewrite did not parse; source preserved.");
        return new(text, changes);
    }
}
