using System.Reflection;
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
        var sourceContainers = new Dictionary<string, List<TypeDeclarationSyntax>>(StringComparer.Ordinal);
        foreach (var path in sourcePaths)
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
                foreach (var handle in reader.TypeDefinitions)
                {
                    var type = reader.GetTypeDefinition(handle);
                    var ns = reader.GetString(type.Namespace);
                    var name = reader.GetString(type.Name);
                    var fullName = ns + "." + name;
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
                || !FlagType(owner.Name) || !FlagName(field.Name) || !owner.IsStatic
                || owner.DeclaringSyntaxReferences is not [var declaration]) return false;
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
        var separator = name.LastIndexOf('.');
        return separator > 0 && (sourceFlagTypes.Contains(name[..separator])
            ? sourcePublicationFlags.Contains(name) : publicationFlags.Contains(name));
    }

    private static bool FlagType(string name) => name == "MetadataInitializationFlags"
        || name.StartsWith("MetadataInitializationFlags_", StringComparison.Ordinal)
            && name["MetadataInitializationFlags_".Length..].Length > 0
            && name["MetadataInitializationFlags_".Length..].All(Uri.IsHexDigit);

    private static bool FlagName(string name) => name.StartsWith("Flag_", StringComparison.Ordinal)
        && name.Length > 5 && name[5..].All(Uri.IsHexDigit);
}
