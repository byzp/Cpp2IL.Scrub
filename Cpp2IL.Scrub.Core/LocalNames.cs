using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2IL.Scrub.Core;

internal static partial class LocalNames
{
    [GeneratedRegex("^__cpp2ilLocal[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex GeneratedName();

    public static SyntaxNode Rewrite(SyntaxNode root, SemanticModel model, Action<string> count, CancellationToken cancellationToken)
    {
        var names = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
        // Reserve all tokens, including fields and identifiers in nested scopes, to
        // avoid hiding an existing member or changing a later declaration's binding.
        var reserved = root.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken))
            .Select(t => t.ValueText).ToHashSet(StringComparer.Ordinal);
        var candidates = root.DescendantNodes().OfType<VariableDeclaratorSyntax>()
            .Where(v => GeneratedName().IsMatch(v.Identifier.ValueText)).ToArray();
        var protectedNames = root.DescendantNodes().OfType<IdentifierNameSyntax>()
            .Where(n => GeneratedName().IsMatch(n.Identifier.ValueText) && SyntaxFactsEx.InNameOf(n))
            .Select(n => model.GetSymbolInfo(n, cancellationToken).Symbol)
            .Where(s => s is not null).ToHashSet(SymbolEqualityComparer.Default);
        var suffixes = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var variable in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (model.GetDeclaredSymbol(variable, cancellationToken) is not ILocalSymbol local || protectedNames.Contains(local))
                continue;
            var preferred = Suggest(variable.Initializer?.Value, local.Type);
            var name = preferred;
            var suffix = suffixes.GetValueOrDefault(preferred, 2);
            if (!reserved.Add(name))
            {
                do { name = preferred + suffix++; } while (!reserved.Add(name));
            }
            suffixes[preferred] = suffix;
            names.Add(local, name);
        }
        return new RenameRewriter(model, names, count).Visit(root)!;
    }

    private static string Suggest(ExpressionSyntax? expression, ITypeSymbol type)
    {
        if (expression is not null)
        {
            expression = SyntaxFactsEx.Unwrap(expression);
            var member = expression switch
            {
                MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
                InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax m } => m.Name.Identifier.ValueText,
                _ => null,
            };
            if (member is not null && !member.StartsWith("Cpp2IL", StringComparison.Ordinal)
                && !member.StartsWith("Flag_", StringComparison.Ordinal))
            {
                if (member.StartsWith("m_", StringComparison.Ordinal)) member = member[2..];
                else if (member.StartsWith("Get", StringComparison.Ordinal) && member.Length > 3) member = member[3..];
                if (member.Length > 0)
                {
                    var name = char.ToLowerInvariant(member[0]) + member[1..];
                    if (SyntaxFacts.IsValidIdentifier(name) && SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None
                        && SyntaxFacts.GetContextualKeywordKind(name) == SyntaxKind.None)
                        return name;
                }
            }
        }
        return type.SpecialType switch
        {
            SpecialType.System_Boolean => "condition",
            SpecialType.System_String => "text",
            SpecialType.System_Char => "character",
            SpecialType.System_Object => "instance",
            _ when type.TypeKind == TypeKind.Pointer => "pointer",
            _ when type.TypeKind == TypeKind.Array => "items",
            _ => "value",
        };
    }

    private sealed class RenameRewriter(SemanticModel model, Dictionary<ISymbol, string> names, Action<string> count) : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitVariableDeclarator(VariableDeclaratorSyntax node)
        {
            var visited = (VariableDeclaratorSyntax)base.VisitVariableDeclarator(node)!;
            var symbol = model.GetDeclaredSymbol(node);
            if (symbol is not null && names.TryGetValue(symbol, out var name))
            {
                count("rename-local");
                return visited.WithIdentifier(SyntaxFactory.Identifier(node.Identifier.LeadingTrivia, name, node.Identifier.TrailingTrivia));
            }
            return visited;
        }

        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
        {
            if (GeneratedName().IsMatch(node.Identifier.ValueText)
                && model.GetSymbolInfo(node).Symbol is { } symbol && names.TryGetValue(symbol, out var name))
                return node.WithIdentifier(SyntaxFactory.Identifier(node.Identifier.LeadingTrivia, name, node.Identifier.TrailingTrivia));
            return base.VisitIdentifierName(node);
        }
    }
}
