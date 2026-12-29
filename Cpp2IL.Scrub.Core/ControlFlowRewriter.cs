using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2IL.Scrub.Core;

internal sealed class ControlFlowRewriter(Action<string> count) : CSharpSyntaxRewriter
{
    public override SyntaxNode? VisitBlock(BlockSyntax node)
    {
        var visited = (BlockSyntax)base.VisitBlock(node)!;
        var statements = visited.Statements.ToList();
        for (var i = statements.Count - 2; i >= 0; i--)
        {
            if (statements[i] is GotoStatementSyntax { Expression: IdentifierNameSyntax target } jump
                && jump.IsKind(SyntaxKind.GotoStatement) && IsNextLabel(statements[i + 1], target.Identifier.ValueText)
                && !jump.DescendantTrivia().Any(SyntaxFactsEx.Interesting))
            {
                statements.RemoveAt(i);
                count("fallthrough-goto");
            }
        }
        return statements.SequenceEqual(visited.Statements) ? visited : visited.WithStatements(SyntaxFactory.List(statements));
    }

    public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node) => CleanScope(base.VisitMethodDeclaration(node)!);
    public override SyntaxNode? VisitConstructorDeclaration(ConstructorDeclarationSyntax node) => CleanScope(base.VisitConstructorDeclaration(node)!);
    public override SyntaxNode? VisitDestructorDeclaration(DestructorDeclarationSyntax node) => CleanScope(base.VisitDestructorDeclaration(node)!);
    public override SyntaxNode? VisitOperatorDeclaration(OperatorDeclarationSyntax node) => CleanScope(base.VisitOperatorDeclaration(node)!);
    public override SyntaxNode? VisitConversionOperatorDeclaration(ConversionOperatorDeclarationSyntax node) => CleanScope(base.VisitConversionOperatorDeclaration(node)!);
    public override SyntaxNode? VisitAccessorDeclaration(AccessorDeclarationSyntax node) => CleanScope(base.VisitAccessorDeclaration(node)!);
    public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node) => CleanScope(base.VisitLocalFunctionStatement(node)!);

    private SyntaxNode CleanScope(SyntaxNode node)
    {
        var targets = node.DescendantNodes().OfType<GotoStatementSyntax>()
            .Where(g => g.IsKind(SyntaxKind.GotoStatement)).Select(g => (g.Expression as IdentifierNameSyntax)?.Identifier.ValueText)
            .ToHashSet(StringComparer.Ordinal);
        return new UnusedLabelRewriter(targets, count).Visit(node)!;
    }

    private static bool IsNextLabel(StatementSyntax statement, string target)
    {
        while (statement is LabeledStatementSyntax label)
        {
            if (label.Identifier.ValueText == target)
                return true;
            statement = label.Statement;
        }
        return false;
    }

    private sealed class UnusedLabelRewriter(HashSet<string?> targets, Action<string> count) : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitLabeledStatement(LabeledStatementSyntax node)
        {
            var visited = (LabeledStatementSyntax)base.VisitLabeledStatement(node)!;
            if (targets.Contains(node.Identifier.ValueText)
                || node.Identifier.TrailingTrivia.Any(SyntaxFactsEx.Interesting)
                || node.ColonToken.LeadingTrivia.Any(SyntaxFactsEx.Interesting)
                || node.ColonToken.TrailingTrivia.Any(SyntaxFactsEx.Interesting))
                return visited;
            count("unused-label");
            return visited.Statement.WithLeadingTrivia(visited.GetLeadingTrivia().AddRange(visited.Statement.GetLeadingTrivia()));
        }
    }
}
