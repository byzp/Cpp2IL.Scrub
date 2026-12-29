using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cpp2IL.Scrub.Core;

internal sealed class RuntimeInitializationRewriter(SemanticModel model, RuntimeSemanticContext context, Action<string> count)
    : CSharpSyntaxRewriter
{
    private readonly Stack<(string Name, bool Enabled, HashSet<BlockSyntax> Blocks)> owners = new();

    public override SyntaxNode? VisitClassDeclaration(ClassDeclarationSyntax node) => VisitOwner(node, () => base.VisitClassDeclaration(node));
    public override SyntaxNode? VisitStructDeclaration(StructDeclarationSyntax node) => VisitOwner(node, () => base.VisitStructDeclaration(node));
    public override SyntaxNode? VisitRecordDeclaration(RecordDeclarationSyntax node) => VisitOwner(node, () => base.VisitRecordDeclaration(node));

    private SyntaxNode? VisitOwner(TypeDeclarationSyntax node, Func<SyntaxNode?> visit)
    {
        var reserved = node.Members.SelectMany(m => m.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken)))
            .Select(t => t.ValueText).ToHashSet(StringComparer.Ordinal);
        reserved.Add(node.Identifier.ValueText);
        var name = "__Cpp2ILScrubMetadataInitialization";
        for (var suffix = 2; reserved.Contains(name); suffix++) name = "__Cpp2ILScrubMetadataInitialization" + suffix;
        owners.Push((name, !node.Modifiers.Any(SyntaxKind.PartialKeyword), new()));
        var visited = (TypeDeclarationSyntax)visit()!;
        var owner = owners.Pop();
        if (owner.Blocks.Count == 0) return visited;
        // The owner retains its original initialization timing / beforefieldinit flag.
        // A per-call fence and write remain necessary when a native flag is reset or shared.
        var helper = SyntaxFactory.ParseMemberDeclaration($$"""
            private static class {{name}}
            {
                static {{name}}()
                {
                    global::System.Threading.Thread.MemoryBarrier();
                }

                internal static void Publish(ref byte flag)
                {
                    global::System.Threading.Thread.MemoryBarrier();
                    flag = 1;
                }
            }
            """)!;
        return visited.AddMembers(helper);
    }

    public override SyntaxNode? VisitBlock(BlockSyntax node)
    {
        var visited = (BlockSyntax)base.VisitBlock(node)!;
        if (owners.TryPeek(out var owner) && owner.Enabled && node.Parent is IfStatementSyntax conditional
            && ReferenceEquals(conditional.Statement, node) && node.Statements.Count >= 3
            && node.Statements[^1] is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax assignment }
            && assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
            && assignment.Right is LiteralExpressionSyntax { Token.Value: 1 }
            && context.IsPublicationFlag(model, assignment.Left)
            && !SyntaxFactsEx.HasInternalTrivia(node)
            && node.Statements.Take(node.Statements.Count - 1).All(IsFence))
        {
            owner.Blocks.Add(node);
            count("metadata-publication-constructor");
            var call = SyntaxFactory.ExpressionStatement(SyntaxFactory.InvocationExpression(
                SyntaxFactory.ParseExpression(owner.Name + ".Publish"), SyntaxFactory.ArgumentList(
                    SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(assignment.Left.WithoutTrivia())
                        .WithRefKindKeyword(SyntaxFactory.Token(SyntaxKind.RefKeyword))))));
            return visited.WithStatements(SyntaxFactory.SingletonList<StatementSyntax>(call));
        }

        var output = new List<StatementSyntax>();
        for (var i = 0; i < node.Statements.Count; i++)
        {
            var original = node.Statements[i];
            if (IsSelfInitialization(original) && !original.DescendantTrivia().Any(SyntaxFactsEx.Interesting))
            {
                count("self-class-initialization");
                continue;
            }
            if (i > 0 && IsFence(original) && IsFence(node.Statements[i - 1])
                && !original.DescendantTrivia().Any(SyntaxFactsEx.Interesting))
            {
                count("redundant-memory-barrier");
                continue;
            }
            output.Add(visited.Statements[i]);
        }
        return output.SequenceEqual(visited.Statements) ? visited : visited.WithStatements(SyntaxFactory.List(output));
    }

    private bool IsFence(StatementSyntax statement) => statement is ExpressionStatementSyntax
        { Expression: InvocationExpressionSyntax { ArgumentList.Arguments.Count: 0 } invocation }
        && context.IsRuntimeMethod(model, invocation, "System.Threading.Thread", "MemoryBarrier");

    private bool IsSelfInitialization(StatementSyntax statement)
    {
        if (statement is not ExpressionStatementSyntax { Expression: InvocationExpressionSyntax invocation }
            || !context.IsRuntimeMethod(model, invocation, "System.Runtime.CompilerServices.RuntimeHelpers", "RunClassConstructor")
            || invocation.ArgumentList.Arguments is not [var argument]
            || argument.Expression is not MemberAccessExpressionSyntax { Expression: TypeOfExpressionSyntax type, Name.Identifier.ValueText: "TypeHandle" }
            || model.GetEnclosingSymbol(invocation.SpanStart) is not IMethodSymbol { MethodKind: MethodKind.StaticConstructor } constructor)
            return false;
        return SymbolEqualityComparer.Default.Equals(constructor.ContainingType, model.GetTypeInfo(type.Type).Type);
    }
}
