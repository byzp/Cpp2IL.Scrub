using System.Reflection;
using System.Collections.Concurrent;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2IL.Scrub.Core;

internal sealed partial class RuntimeSemanticContext
{
    public static readonly RuntimeSemanticContext Empty = new();
    private readonly HashSet<string> publicationFlags = new(StringComparer.Ordinal);
    private readonly HashSet<string> shadows = new(StringComparer.Ordinal);
    private readonly HashSet<string> sourceFlagTypes = new(StringComparer.Ordinal);
    private readonly HashSet<string> sourcePublicationFlags = new(StringComparer.Ordinal);
    private readonly HashSet<string> implicitInitializationTypes = new(StringComparer.Ordinal);
    private readonly List<MetadataReference> constructorReferences = [];
    private readonly Dictionary<string, string[]> sourceTypePaths = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> sourceInitialization = new(StringComparer.Ordinal);
    private static readonly HashSet<string> IntrinsicTypes = new(StringComparer.Ordinal)
    {
        "System.Threading.Thread", "System.Runtime.CompilerServices.RuntimeHelpers",
        "System.Runtime.Serialization.FormatterServices",
    };

    [GeneratedRegex(@"\b(?:class|struct|interface|record)(?:\s|/\*[\s\S]*?\*/|//[^\r\n]*(?:\r?\n|$))+(?:(?:class|struct)(?:\s|/\*[\s\S]*?\*/|//[^\r\n]*(?:\r?\n|$))+)?@?(?:Thread|RuntimeHelpers|FormatterServices|MetadataInitializationFlags(?:_[0-9a-fA-F]+)?)\b")]
    private static partial Regex PossibleShadow();

    public static RuntimeSemanticContext ForProject(IEnumerable<string> sourcePaths, IEnumerable<string> referencePaths,
        CancellationToken cancellationToken = default)
    {
        var context = new RuntimeSemanticContext();
        var sources = sourcePaths.ToArray();
        foreach (var group in sources.GroupBy(Path.GetFileNameWithoutExtension, StringComparer.Ordinal))
            if (group.Key is not null) context.sourceTypePaths[group.Key] = group.ToArray();
        var sourceContainers = new Dictionary<string, List<TypeDeclarationSyntax>>(StringComparer.Ordinal);
        foreach (var path in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = File.ReadAllText(path);
            if (!PossibleShadow().IsMatch(source) && !source.Contains("\\u", StringComparison.Ordinal)
                && !source.Contains("\\U", StringComparison.Ordinal)) continue;
            var root = CSharpSyntaxTree.ParseText(source).GetRoot();
            if (root.ContainsDirectives)
            {
                // Active preprocessor symbols are unknown; a disabled declaration may
                // shadow a framework intrinsic in the actual generated project build.
                context.shadows.UnionWith(IntrinsicTypes);
            }
            foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                if (type.TypeParameterList is not null) continue;
                var ns = type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse()
                    .Select(n => string.Join('.', n.Name.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken)).Select(t => t.ValueText)));
                var parents = type.Ancestors().OfType<TypeDeclarationSyntax>().Reverse().Select(t => t.Identifier.ValueText);
                var name = string.Join('.', ns.Concat(parents).Append(type.Identifier.ValueText));
                if (IntrinsicTypes.Contains(name)) context.shadows.Add(name);
                if (FlagType(type.Identifier.ValueText))
                {
                    context.sourceFlagTypes.Add(name);
                    if (!sourceContainers.TryGetValue(name, out var declarations)) sourceContainers.Add(name, declarations = []);
                    declarations.Add(type);
                }
            }
        }
        foreach (var (name, declarations) in sourceContainers)
        {
            if (declarations is not [ClassDeclarationSyntax type] || type.TypeParameterList is not null
                || !type.Modifiers.Any(SyntaxKind.StaticKeyword) || type.Modifiers.Any(SyntaxKind.PartialKeyword)
                || type.ContainsDiagnostics || type.ContainsDirectives || type.BaseList is not null
                || type.Members.Any(m => m is not FieldDeclarationSyntax)) continue;
            var fields = type.Members.OfType<FieldDeclarationSyntax>().ToArray();
            var variables = fields.SelectMany(f => f.Declaration.Variables).ToArray();
            if (variables.Select(v => v.Identifier.ValueText).Distinct(StringComparer.Ordinal).Count() != variables.Length) continue;
            if (fields.Any(f => f.Declaration.Type is not PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.ByteKeyword }
                || !f.Modifiers.Any(SyntaxKind.StaticKeyword)
                || f.Modifiers.Any(t => t.IsKind(SyntaxKind.VolatileKeyword) || t.IsKind(SyntaxKind.ReadOnlyKeyword) || t.IsKind(SyntaxKind.ConstKeyword))
                || f.Declaration.Variables.Any(v => !FlagName(v.Identifier.ValueText)
                    || v.Initializer is { Value: not LiteralExpressionSyntax { Token.Value: 0 } }))) continue;
            foreach (var variable in variables)
                context.sourcePublicationFlags.Add(name + "." + variable.Identifier.ValueText);
        }
        foreach (var path in referencePaths.Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(path)) continue;
            try
            {
                using var stream = File.OpenRead(path);
                using var pe = new PEReader(stream);
                if (!pe.HasMetadata) continue;
                var reader = pe.GetMetadataReader();
                if (!reader.IsAssembly) continue;
                var assembly = reader.GetString(reader.GetAssemblyDefinition().Name);
                var framework = assembly is "mscorlib" or "System.Private.CoreLib" or "System.Runtime"
                    or "System.Runtime.Serialization.Formatters" or "System.Threading" or "System.Threading.Thread" or "netstandard";
                if (!framework && assembly != "System" && !assembly.StartsWith("System.", StringComparison.Ordinal)
                    && assembly != "Microsoft.CSharp")
                    context.constructorReferences.Add(MetadataReference.CreateFromFile(path));
                foreach (var handle in reader.TypeDefinitions)
                {
                    var type = reader.GetTypeDefinition(handle);
                    var ns = reader.GetString(type.Namespace);
                    var name = reader.GetString(type.Name);
                    var fullName = ns + "." + name;
                    if ((type.Attributes & TypeAttributes.BeforeFieldInit) == 0
                        || !type.GetMethods().Any(m => reader.GetString(reader.GetMethodDefinition(m).Name) == ".cctor"))
                        context.implicitInitializationTypes.Add(assembly + ":" + MetadataTypeName(reader, handle));
                    if (!framework && IntrinsicTypes.Contains(fullName)) context.shadows.Add(fullName);
                    if (assembly != "Cpp2IL.NativeState" || ns != "Cpp2ILInjected" || !FlagType(name)
                        || (type.Attributes & (TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit))
                            != (TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit)
                        || type.GetMethods().Count != 0 || type.GetGenericParameters().Count != 0) continue;
                    foreach (var fieldHandle in type.GetFields())
                    {
                        var field = reader.GetFieldDefinition(fieldHandle);
                        var fieldName = reader.GetString(field.Name);
                        if (!FlagName(fieldName) || (field.Attributes & FieldAttributes.Static) == 0
                            || (field.Attributes & (FieldAttributes.InitOnly | FieldAttributes.Literal | FieldAttributes.HasFieldRVA)) != 0)
                            continue;
                        // FIELD + ELEMENT_TYPE_U1. Custom modifiers (including volatile) are rejected.
                        if (reader.GetBlobBytes(field.Signature).AsSpan().SequenceEqual(new byte[] { 0x06, 0x05 }))
                            context.publicationFlags.Add(fullName + "." + fieldName);
                    }
                }
            }
            catch (BadImageFormatException)
            {
                // An invalid/non-managed reference supplies no proof for a rewrite.
            }
        }
        return context;
    }

    public bool IsRuntimeMethod(SemanticModel model, InvocationExpressionSyntax invocation, string type, string method)
    {
        var target = SyntaxFactsEx.Unwrap(invocation.Expression);
        var name = target is MemberAccessExpressionSyntax access ? access.Name.Identifier.ValueText
            : target is IdentifierNameSyntax identifier ? identifier.Identifier.ValueText : null;
        if (name != method) return false;
        if (shadows.Contains(type) || model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol symbol)
            return false;
        return symbol.IsStatic && symbol.Name == method && symbol.ContainingType.ToDisplayString() == type
            && symbol.DeclaringSyntaxReferences.Length == 0
            && symbol.ContainingAssembly.Identity.Name is "System.Private.CoreLib" or "mscorlib" or "System.Runtime.Serialization.Formatters";
    }

    public bool IsPublicationFlag(SemanticModel model, ExpressionSyntax expression)
    {
        var binding = model.GetSymbolInfo(expression);
        if (binding.Symbol is IFieldSymbol field)
        {
            var owner = field.ContainingType;
            if (!field.IsStatic || field.IsReadOnly || field.IsConst || field.IsVolatile
                || field.Type.SpecialType != SpecialType.System_Byte || owner.ContainingNamespace.ToDisplayString() != "Cpp2ILInjected"
                || !FlagType(owner.Name) || !FlagName(field.Name) || !owner.IsStatic) return false;
            if (owner.DeclaringSyntaxReferences.Length == 0)
                return field.ContainingAssembly.Identity.Name == "Cpp2IL.NativeState"
                    && PublicationFlag(owner.ToDisplayString() + "." + field.Name);
            if (owner.DeclaringSyntaxReferences is not [var declaration]) return false;
            if (declaration.GetSyntax() is not ClassDeclarationSyntax type || type.Modifiers.Any(SyntaxKind.PartialKeyword)
                || type.Members.Any(m => m is not FieldDeclarationSyntax)) return false;
            return type.Members.OfType<FieldDeclarationSyntax>().SelectMany(f => f.Declaration.Variables)
                .All(v => v.Initializer is null || model.GetConstantValue(v.Initializer.Value) is { HasValue: true, Value: 0 });
        }
        if (binding.Symbol is not null || binding.CandidateSymbols.Length != 0) return false;
        var receiver = expression;
        while (receiver is MemberAccessExpressionSyntax member) receiver = member.Expression;
        if (receiver is IdentifierNameSyntax identifier
            && (model.GetAliasInfo(identifier) is not null || model.GetSymbolInfo(identifier).Symbol is ILocalSymbol or IParameterSymbol
                or IFieldSymbol or IPropertySymbol)) return false;
        var name = expression.WithoutTrivia().ToString().Replace("global::", "", StringComparison.Ordinal);
        return PublicationFlag(name);
    }

    private bool PublicationFlag(string name)
    {
        var separator = name.LastIndexOf('.');
        return separator > 0 && (sourceFlagTypes.Contains(name[..separator])
            ? sourcePublicationFlags.Contains(name) : publicationFlags.Contains(name));
    }

    public SemanticModel ConstructorModel(SemanticModel model) => constructorReferences.Count == 0 ? model
        : ((CSharpCompilation)model.Compilation).AddReferences(constructorReferences).GetSemanticModel(model.SyntaxTree);

    public bool NewInitializes(INamedTypeSymbol type)
    {
        if (type.DeclaringSyntaxReferences.Length > 0)
            return SourceInitializes(type.DeclaringSyntaxReferences.Select(d => d.GetSyntax()).OfType<TypeDeclarationSyntax>().ToArray());
        var name = SymbolTypeName(type.OriginalDefinition);
        if (sourceTypePaths.TryGetValue(type.Name, out var paths))
            return sourceInitialization.GetOrAdd(name, _ => SourceInitializes(paths.SelectMany(p =>
                CSharpSyntaxTree.ParseText(File.ReadAllText(p)).GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
                .Where(t => SourceTypeName(t) == name).ToArray()));
        return implicitInitializationTypes.Contains(type.ContainingAssembly.Identity.Name + ":" + name);
    }

    private static bool SourceInitializes(TypeDeclarationSyntax[] declarations)
    {
        if (declarations.Length == 0 || declarations.Any(t => t.ContainsDiagnostics || t.ContainsDirectives)) return false;
        if (declarations.Any(t => t.Members.OfType<ConstructorDeclarationSyntax>().Any(c => c.Modifiers.Any(SyntaxKind.StaticKeyword))))
            return true;
        return declarations is [var type] && !type.Modifiers.Any(SyntaxKind.PartialKeyword)
            && !type.Members.Any(m => m switch
            {
                FieldDeclarationSyntax f => f.Modifiers.Any(SyntaxKind.StaticKeyword) && !f.Modifiers.Any(SyntaxKind.ConstKeyword)
                    && f.Declaration.Variables.Any(v => v.Initializer is not null),
                EventFieldDeclarationSyntax e => e.Modifiers.Any(SyntaxKind.StaticKeyword) && e.Declaration.Variables.Any(v => v.Initializer is not null),
                PropertyDeclarationSyntax p => p.Modifiers.Any(SyntaxKind.StaticKeyword) && p.Initializer is not null,
                _ => false,
            });
    }

    private static string SymbolTypeName(INamedTypeSymbol type) => type.ContainingType is { } parent
        ? SymbolTypeName(parent) + "+" + type.MetadataName : type.ContainingNamespace.IsGlobalNamespace
            ? type.MetadataName : type.ContainingNamespace.ToDisplayString() + "." + type.MetadataName;

    private static string SourceTypeName(TypeDeclarationSyntax type)
    {
        var name = type.Identifier.ValueText + (type.TypeParameterList is { Parameters.Count: > 0 } parameters ? "`" + parameters.Parameters.Count : "");
        if (type.Parent is TypeDeclarationSyntax parent) return SourceTypeName(parent) + "+" + name;
        return string.Join('.', type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString()).Append(name));
    }

    private static string MetadataTypeName(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var type = reader.GetTypeDefinition(handle);
        var parent = type.GetDeclaringType();
        var ns = reader.GetString(type.Namespace);
        return parent.IsNil ? (ns.Length == 0 ? "" : ns + ".") + reader.GetString(type.Name)
            : MetadataTypeName(reader, parent) + "+" + reader.GetString(type.Name);
    }

    private static bool FlagType(string name) => name == "MetadataInitializationFlags"
        || name.StartsWith("MetadataInitializationFlags_", StringComparison.Ordinal)
            && name["MetadataInitializationFlags_".Length..].Length > 0
            && name["MetadataInitializationFlags_".Length..].All(Uri.IsHexDigit);

    private static bool FlagName(string name) => name.StartsWith("Flag_", StringComparison.Ordinal)
        && name.Length > 5 && name[5..].All(Uri.IsHexDigit);
}
