using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Cpp2IL.Scrub.Core;

internal sealed class ExpressionRewriter(SemanticModel model, Action<string> count) : CSharpSyntaxRewriter
{
    public override SyntaxNode? VisitBinaryExpression(BinaryExpressionSyntax node)
    {
        var visited = (BinaryExpressionSyntax)base.VisitBinaryExpression(node)!;
        if (!node.IsKind(SyntaxKind.EqualsExpression) && !node.IsKind(SyntaxKind.NotEqualsExpression))
            return visited;
        var left = SyntaxFactsEx.Unwrap(node.Left);
        var right = SyntaxFactsEx.Unwrap(node.Right);
        // Binding every arithmetic node in a recovered method is expensive. Only
        // comparisons with a syntactic rewrite candidate need an operation tree.
        if (BoolLiteral(left) is null && BoolLiteral(right) is null
            && !HasEncodedBooleanShape(left) && !HasEncodedBooleanShape(right))
            return visited;
        if (SyntaxFactsEx.HasInternalTrivia(node) || SyntaxFactsEx.InNameOf(node)
            || model.GetOperation(node) is not IBinaryOperation { OperatorMethod: null, Type.SpecialType: SpecialType.System_Boolean })
            return visited;
        if (BoolLiteral(right) is { } b && SyntaxFactsEx.IsBoolean(model, left))
            return BooleanComparison(visited.Left, node.IsKind(SyntaxKind.EqualsExpression) == b, node);
        if (BoolLiteral(left) is { } a && SyntaxFactsEx.IsBoolean(model, right))
            return BooleanComparison(visited.Right, node.IsKind(SyntaxKind.EqualsExpression) == a, node);

        if (IntegralConstant(right, 0) && EncodedBoolean(left) is { } encoded)
            return BooleanComparison(encoded, node.IsKind(SyntaxKind.NotEqualsExpression), node);
        if (IntegralConstant(left, 0) && EncodedBoolean(right) is { } reversed)
            return BooleanComparison(reversed, node.IsKind(SyntaxKind.NotEqualsExpression), node);
        return visited;
    }

    private ExpressionSyntax BooleanComparison(ExpressionSyntax expression, bool positive, SyntaxNode original)
    {
        count("boolean-expression");
        return (positive ? SyntaxFactsEx.Parenthesize(expression) : SyntaxFactsEx.Negate(expression)).WithTriviaFrom(original);
    }

    public override SyntaxNode? VisitConditionalExpression(ConditionalExpressionSyntax node)
    {
        var visited = (ConditionalExpressionSyntax)base.VisitConditionalExpression(node)!;
        if (!SyntaxFactsEx.HasInternalTrivia(node) && !SyntaxFactsEx.InNameOf(node)
            && BoolLiteral(SyntaxFactsEx.Unwrap(node.WhenTrue)) is { } a
            && BoolLiteral(SyntaxFactsEx.Unwrap(node.WhenFalse)) is { } b && a != b
            && SyntaxFactsEx.IsBoolean(model, node.Condition))
            return BooleanComparison(visited.Condition, a, node);
        return visited;
    }

    public override SyntaxNode? VisitPrefixUnaryExpression(PrefixUnaryExpressionSyntax node)
    {
        if (node.IsKind(SyntaxKind.LogicalNotExpression)
            && SyntaxFactsEx.Unwrap(node.Operand) is PrefixUnaryExpressionSyntax inner
            && inner.IsKind(SyntaxKind.LogicalNotExpression)
            && SyntaxFactsEx.IsBoolean(model, inner.Operand)
            && model.GetOperation(node) is IUnaryOperation { OperatorMethod: null }
            && model.GetOperation(inner) is IUnaryOperation { OperatorMethod: null }
            && !SyntaxFactsEx.HasInternalTrivia(node) && !SyntaxFactsEx.InNameOf(node))
        {
            count("boolean-expression");
            return SyntaxFactsEx.Parenthesize((ExpressionSyntax)Visit(inner.Operand)!).WithTriviaFrom(node);
        }
        return base.VisitPrefixUnaryExpression(node);
    }

    private static bool? BoolLiteral(ExpressionSyntax expression) => expression.Kind() switch
    {
        SyntaxKind.TrueLiteralExpression => true,
        SyntaxKind.FalseLiteralExpression => false,
        _ => null,
    };

    private bool IntegralConstant(ExpressionSyntax expression, int expected)
    {
        var constant = model.GetConstantValue(expression);
        return SyntaxFactsEx.IsIntegral(model.GetTypeInfo(expression).Type) && constant.HasValue
            && Convert.ToDecimal(constant.Value, System.Globalization.CultureInfo.InvariantCulture) == expected;
    }

    private ExpressionSyntax? EncodedBoolean(ExpressionSyntax expression)
    {
        expression = SyntaxFactsEx.Unwrap(expression);
        while (expression is CastExpressionSyntax cast)
        {
            if (!SyntaxFactsEx.IsIntegral(model.GetTypeInfo(cast.Type).Type)
                || !SyntaxFactsEx.IsIntegral(model.GetTypeInfo(cast.Expression).Type)
                || model.GetOperation(cast) is not IConversionOperation { OperatorMethod: null })
                return null;
            expression = SyntaxFactsEx.Unwrap(cast.Expression);
        }
        if (expression is ConditionalExpressionSyntax ternary && SyntaxFactsEx.IsBoolean(model, ternary.Condition)
            && IntegralConstant(ternary.WhenTrue, 1) && IntegralConstant(ternary.WhenFalse, 0))
            return ternary.Condition;
        return null;
    }

    private static bool HasEncodedBooleanShape(ExpressionSyntax expression)
    {
        expression = SyntaxFactsEx.Unwrap(expression);
        while (expression is CastExpressionSyntax cast)
            expression = SyntaxFactsEx.Unwrap(cast.Expression);
        return expression is ConditionalExpressionSyntax;
    }
}
