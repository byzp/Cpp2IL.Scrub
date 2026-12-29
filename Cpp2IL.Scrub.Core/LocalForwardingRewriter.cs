using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Cpp2IL.Scrub.Core;

internal sealed class LocalForwardingRewriter(SemanticModel model, Action<string> count) : CSharpSyntaxRewriter
{
    private readonly Dictionary<SyntaxNode, Dictionary<string, IdentifierNameSyntax[]>> references = new();

    private IdentifierNameSyntax[] Uses(SyntaxNode scope, ILocalSymbol local)
    {
        if (!references.TryGetValue(scope, out var index))
        {
            index = scope.DescendantNodes().OfType<IdentifierNameSyntax>()
                .GroupBy(n => n.Identifier.ValueText, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
            references.Add(scope, index);
        }
        return index.TryGetValue(local.Name, out var candidates)
            ? candidates.Where(n => SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(n).Symbol, local)).ToArray()
            : [];
    }

    public override SyntaxNode? VisitBlock(BlockSyntax node)
    {
        // Work on original statements and bindings; nested blocks are visited separately.
        var output = new List<StatementSyntax>();
        for (var i = 0; i < node.Statements.Count; i++)
        {
            var statement = node.Statements[i];
            if (i + 1 < node.Statements.Count && statement is LocalDeclarationStatementSyntax declaration
                && declaration.Declaration.Variables is [var variable] && variable.Initializer is { } initializer
                && declaration.Modifiers.Count == 0 && declaration.UsingKeyword.RawKind == 0
                && declaration.AwaitKeyword.RawKind == 0
                && model.GetDeclaredSymbol(variable) is ILocalSymbol { RefKind: RefKind.None, IsConst: false } local
                && local.Type.TypeKind != TypeKind.Error
                && SymbolEqualityComparer.Default.Equals(local.Type, model.GetTypeInfo(initializer.Value).Type)
                && !initializer.Value.DescendantNodesAndSelf().Any(n => n is ImplicitObjectCreationExpressionSyntax
                    or CollectionExpressionSyntax or AnonymousFunctionExpressionSyntax
                    || n.IsKind(SyntaxKind.DefaultLiteralExpression))
                && !statement.DescendantTrivia().Any(SyntaxFactsEx.Interesting))
            {
                var next = node.Statements[i + 1];
                var scope = node.AncestorsAndSelf().FirstOrDefault(n => n is BaseMethodDeclarationSyntax
                    or AccessorDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax) ?? node;
                var uses = Uses(scope, local);
                if (uses is [var use] && next.Span.Contains(use.Span) && !SyntaxFactsEx.InNameOf(use)
                    && !SyntaxFactsEx.HasInternalTrivia(next))
                {
                    // Direct returns preserve the evaluation point. Compound forwarding
                    // requires a nonthrowing initializer and no calls or mutations in the
                    // destination; built-in return conversions keep their checked context.
                    var directReturn = next is ReturnStatementSyntax { Expression: { } result }
                        && ReferenceEquals(SyntaxFactsEx.Unwrap(result), use);
                    var pureNext = next is LocalDeclarationStatementSyntax { Declaration.Variables: [var nextVariable] }
                        && nextVariable.Initializer is { } nextInitializer
                        && Pure(model.GetOperation(initializer.Value)) && Pure(model.GetOperation(nextInitializer.Value));
                    var pureReturn = next is ReturnStatementSyntax { Expression: { } returnExpression }
                        && Pure(model.GetOperation(initializer.Value)) && Pure(model.GetOperation(returnExpression), true);
                    if (directReturn || pureNext || pureReturn)
                    {
                        var replacement = next.ReplaceNode(use, SyntaxFactsEx.Parenthesize(initializer.Value).WithTriviaFrom(use));
                        output.Add(replacement);
                        i++;
                        count("forward-local");
                        continue;
                    }
                }
            }
            output.Add((StatementSyntax)Visit(statement)!);
        }
        return output.SequenceEqual(node.Statements) ? node : node.WithStatements(SyntaxFactory.List(output));
    }

    private static bool Pure(IOperation? operation, bool numericConversions = false) => operation switch
    {
        ILiteralOperation => true,
        ILocalReferenceOperation { Local.RefKind: RefKind.None } => true,
        IParameterReferenceOperation { Parameter.RefKind: RefKind.None } => true,
        IParenthesizedOperation p => Pure(p.Operand, numericConversions),
        IConversionOperation { Conversion.IsIdentity: true } c => Pure(c.Operand, numericConversions),
        IConversionOperation { OperatorMethod: null, Conversion.IsNumeric: true } c when numericConversions
            && Primitive(c.Type) && Primitive(c.Operand.Type) => Pure(c.Operand, numericConversions),
        IUnaryOperation { OperatorMethod: null, OperatorKind: UnaryOperatorKind.Not, Type.SpecialType: SpecialType.System_Boolean } u
            => Pure(u.Operand, numericConversions),
        IBinaryOperation { OperatorMethod: null } b when b.OperatorKind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals
            or BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual or BinaryOperatorKind.GreaterThan
            or BinaryOperatorKind.GreaterThanOrEqual or BinaryOperatorKind.And or BinaryOperatorKind.Or
            or BinaryOperatorKind.ExclusiveOr or BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr
            => Primitive(b.LeftOperand.Type) && Primitive(b.RightOperand.Type) && Pure(b.LeftOperand, numericConversions) && Pure(b.RightOperand, numericConversions),
        IConditionalOperation c => Pure(c.Condition, numericConversions) && Pure(c.WhenTrue, numericConversions) && Pure(c.WhenFalse, numericConversions),
        _ => false,
    };

    private static bool Primitive(ITypeSymbol? type) => SyntaxFactsEx.IsIntegral(type) || type?.SpecialType is
        SpecialType.System_Boolean or SpecialType.System_Single or SpecialType.System_Double;
}
