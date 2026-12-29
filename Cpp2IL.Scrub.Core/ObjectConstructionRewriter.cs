using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Cpp2IL.Scrub.Core;

/// <summary>Reconstructs the decompiler's unresolved .ctor spelling, never an ordinary resolved method.</summary>
internal sealed class ObjectConstructionRewriter(SemanticModel model, RuntimeSemanticContext context, Action<string> count)
    : CSharpSyntaxRewriter
{
    public override SyntaxNode? VisitBlock(BlockSyntax node)
    {
        var output = new List<StatementSyntax>();
        for (var i = 0; i < node.Statements.Count; i++)
        {
            if (i + 1 < node.Statements.Count
                && node.Statements[i] is LocalDeclarationStatementSyntax declaration
                && declaration.Declaration.Variables is [var variable]
                && variable.Initializer?.Value is CastExpressionSyntax cast
                && cast.Expression is InvocationExpressionSyntax allocation
                && context.IsRuntimeMethod(model, allocation, "System.Runtime.Serialization.FormatterServices", "GetUninitializedObject")
                && allocation.ArgumentList.Arguments is [var typeArgument]
                && typeArgument.Expression is TypeOfExpressionSyntax typeOf
                && model.GetTypeInfo(cast.Type).Type is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, IsStatic: false, IsUnboundGenericType: false } type
                && SymbolEqualityComparer.Default.Equals(type, model.GetTypeInfo(typeOf.Type).Type)
                && model.GetDeclaredSymbol(variable) is ILocalSymbol { RefKind: RefKind.None } local
                && SymbolEqualityComparer.Default.Equals(local.Type, type)
                && declaration.Modifiers.Count == 0 && declaration.UsingKeyword.RawKind == 0 && declaration.AwaitKeyword.RawKind == 0
                && node.Statements[i + 1] is IfStatementSyntax { Statement: BlockSyntax body } conditional
                && !declaration.DescendantTrivia().Any(SyntaxFactsEx.Interesting)
                && !conditional.GetLeadingTrivia().Any(SyntaxFactsEx.Interesting)
                && !SyntaxFactsEx.HasInternalTrivia(conditional.Condition))
            {
                if (IsNullTest(conditional.Condition, local, SyntaxKind.NotEqualsExpression)
                    && TryConstructor(body.Statements, local, cast.Type, type, out var creation, out var callIndex))
                {
                    // Keep fences before all user constructor code, along with the
                    // original null guard, branch scopes, diagnostics and fallback.
                    for (var fence = 0; fence < callIndex; fence++) output.Add(body.Statements[fence]);
                    output.Add(declaration.ReplaceNode(cast, creation.WithTriviaFrom(cast)));
                    var remaining = body.WithStatements(SyntaxFactory.List(body.Statements.Skip(callIndex + 1)));
                    output.Add(conditional.WithStatement(remaining));
                    count("object-construction");
                    i++;
                    continue;
                }
                if (conditional.Else is null && body.Statements is [ThrowStatementSyntax]
                    && !SyntaxFactsEx.HasInternalTrivia(conditional)
                    && IsNullTest(conditional.Condition, local, SyntaxKind.EqualsExpression)
                    && TryConstructor(node.Statements.Skip(i + 2).ToArray(), local, cast.Type, type, out creation, out callIndex))
                {
                    for (var fence = 0; fence < callIndex; fence++) output.Add(node.Statements[i + 2 + fence]);
                    output.Add(declaration.ReplaceNode(cast, creation.WithTriviaFrom(cast)));
                    output.Add(conditional);
                    count("object-construction");
                    i += callIndex + 2;
                    continue;
                }
            }
            output.Add((StatementSyntax)Visit(node.Statements[i])!);
        }
        return output.SequenceEqual(node.Statements) ? node : node.WithStatements(SyntaxFactory.List(output));
    }

    private bool TryConstructor(IReadOnlyList<StatementSyntax> statements, ILocalSymbol local, TypeSyntax typeSyntax, INamedTypeSymbol type,
        out ObjectCreationExpressionSyntax creation, out int callIndex)
    {
        creation = null!;
        callIndex = 0;
        while (callIndex < statements.Count && statements[callIndex] is ExpressionStatementSyntax
            { Expression: InvocationExpressionSyntax { ArgumentList.Arguments.Count: 0 } fence }
            && context.IsRuntimeMethod(model, fence, "System.Threading.Thread", "MemoryBarrier"))
        {
            if (statements[callIndex].DescendantTrivia().Any(SyntaxFactsEx.Interesting)) return false;
            callIndex++;
        }
        if (callIndex >= statements.Count || statements[callIndex] is not ExpressionStatementSyntax
            { Expression: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax member } call }
            || member.Name.Identifier.ValueText != "_002Ector"
            || !SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(member.Expression).Symbol, local)
            || call.DescendantTrivia().Any(SyntaxFactsEx.Interesting)
            || statements[callIndex].GetLeadingTrivia().Any(SyntaxFactsEx.Interesting)) return false;
        var alias = model.GetSymbolInfo(call);
        if (alias.Symbol is not null || alias.CandidateSymbols.Length != 0) return false;
        if (call.ArgumentList.Arguments.Any(a => a.RefKindKeyword.RawKind != 0 || !SafeArgument(model.GetOperation(a.Expression))
            || a.Expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                .Any(n => SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(n).Symbol, local))))
            return false;
        creation = SyntaxFactory.ObjectCreationExpression(typeSyntax.WithoutTrivia()).WithArgumentList(call.ArgumentList);
        var resolved = model.GetSpeculativeSymbolInfo(call.SpanStart, creation, SpeculativeBindingOption.BindAsExpression);
        if (resolved.Symbol is not IMethodSymbol { MethodKind: MethodKind.Constructor } constructor
            || !SymbolEqualityComparer.Default.Equals(constructor.ContainingType, type)
            || constructor.Parameters.Length != call.ArgumentList.Arguments.Count) return false;
        for (var i = 0; i < call.ArgumentList.Arguments.Count; i++)
        {
            var argument = call.ArgumentList.Arguments[i];
            var parameter = argument.NameColon is { } named
                ? constructor.Parameters.FirstOrDefault(p => p.Name == named.Name.Identifier.ValueText)
                : constructor.Parameters[i];
            if (parameter is null || parameter.IsParams || parameter.RefKind != RefKind.None) return false;
            var conversion = model.ClassifyConversion(argument.Expression, parameter.Type);
            if (!conversion.IsImplicit || conversion.IsUserDefined
                || !(conversion.IsIdentity || conversion.IsNumeric || conversion.IsReference)) return false;
        }
        return true;
    }

    private bool IsNullTest(ExpressionSyntax expression, ILocalSymbol local, SyntaxKind kind)
    {
        expression = SyntaxFactsEx.Unwrap(expression);
        if (expression is not BinaryExpressionSyntax binary || !binary.IsKind(kind)) return false;
        var left = SyntaxFactsEx.Unwrap(binary.Left);
        var right = SyntaxFactsEx.Unwrap(binary.Right);
        // User-defined comparisons are observable; require the built-in reference test.
        return model.GetOperation(binary) is IBinaryOperation { OperatorMethod: null }
            && (right.IsKind(SyntaxKind.NullLiteralExpression) && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(left).Symbol, local)
                || left.IsKind(SyntaxKind.NullLiteralExpression) && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(right).Symbol, local));
    }

    private static bool SafeArgument(IOperation? operation) => operation switch
    {
        ILiteralOperation => true,
        ILocalReferenceOperation { Local.RefKind: RefKind.None } => true,
        IParameterReferenceOperation { Parameter.RefKind: RefKind.None } => true,
        IConversionOperation { Conversion.IsIdentity: true } c => SafeArgument(c.Operand),
        IParenthesizedOperation p => SafeArgument(p.Operand),
        _ => false,
    };
}
