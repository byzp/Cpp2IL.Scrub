using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2IL.Scrub.Core;

internal sealed class TypeNameRewriter(SemanticModel model, Action<string> count) : CSharpSyntaxRewriter
{
    public override SyntaxNode? VisitQualifiedName(QualifiedNameSyntax node) => Shorten(node) ?? base.VisitQualifiedName(node);
    public override SyntaxNode? VisitAliasQualifiedName(AliasQualifiedNameSyntax node) => Shorten(node) ?? base.VisitAliasQualifiedName(node);

    private SyntaxNode? Shorten(NameSyntax node)
    {
        var identifier = node switch
        {
            QualifiedNameSyntax q => q.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax a => a.Name.Identifier.ValueText,
            _ => null,
        };
        if (identifier is not ("Boolean" or "Byte" or "SByte" or "Int16" or "UInt16" or "Int32" or "UInt32"
            or "Int64" or "UInt64" or "Single" or "Double" or "Decimal" or "Char" or "String" or "Object"))
            return null;
        // Names inside imports and nameof have their own syntax/name semantics.
        if (SyntaxFactsEx.InNameOf(node) || node.Ancestors().Any(n => n is UsingDirectiveSyntax)
            || SyntaxFactsEx.HasInternalTrivia(node) || model.GetSymbolInfo(node).Symbol is not ITypeSymbol type)
            return null;
        var kind = type.SpecialType switch
        {
            SpecialType.System_Boolean => SyntaxKind.BoolKeyword,
            SpecialType.System_Byte => SyntaxKind.ByteKeyword,
            SpecialType.System_SByte => SyntaxKind.SByteKeyword,
            SpecialType.System_Int16 => SyntaxKind.ShortKeyword,
            SpecialType.System_UInt16 => SyntaxKind.UShortKeyword,
            SpecialType.System_Int32 => SyntaxKind.IntKeyword,
            SpecialType.System_UInt32 => SyntaxKind.UIntKeyword,
            SpecialType.System_Int64 => SyntaxKind.LongKeyword,
            SpecialType.System_UInt64 => SyntaxKind.ULongKeyword,
            SpecialType.System_Single => SyntaxKind.FloatKeyword,
            SpecialType.System_Double => SyntaxKind.DoubleKeyword,
            SpecialType.System_Decimal => SyntaxKind.DecimalKeyword,
            SpecialType.System_Char => SyntaxKind.CharKeyword,
            SpecialType.System_String => SyntaxKind.StringKeyword,
            SpecialType.System_Object => SyntaxKind.ObjectKeyword,
            _ => SyntaxKind.None,
        };
        if (kind == SyntaxKind.None)
            return null;
        count("primitive-type");
        return SyntaxFactory.PredefinedType(SyntaxFactory.Token(kind)).WithTriviaFrom(node);
    }
}
