using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Cpp2IL.Scrub.Core;

/// <summary>Recovers complete generated field-initialization chains, leaving other constructor bodies intact.</summary>
internal sealed class ConstructorInitializationRewriter(SemanticModel model, RuntimeSemanticContext context, Action<string> count)
    : CSharpSyntaxRewriter
{
    public static bool CouldRecover(ConstructorDeclarationSyntax node) => !node.Modifiers.Any(SyntaxKind.StaticKeyword)
        && node.Body is { Statements.Count: >= 3 } body && !SyntaxFactsEx.HasInternalTrivia(body)
        && body.Statements[^1] is ThrowStatementSyntax
        && body.Statements.OfType<LocalDeclarationStatementSyntax>().Any(d => d.Declaration.Variables is
            [{ Initializer.Value: ObjectCreationExpressionSyntax { ArgumentList.Arguments.Count: 0 } }]);

    public override SyntaxNode? VisitConstructorDeclaration(ConstructorDeclarationSyntax node)
    {
        if (!CouldRecover(node) || node.Body is not { } body || model.GetDeclaredSymbol(node) is not IMethodSymbol constructor)
            return base.VisitConstructorDeclaration(node);
        var prefix = MetadataPrefix(body);
        var statements = body.Statements.Skip(prefix).ToArray();
        if (statements.Length < 3 || !IsNullFailure(statements[^1])) return base.VisitConstructorDeclaration(node);
        var output = new List<StatementSyntax>();
        var removedInitializations = 0;
        if (!TryChain(statements[..^1], constructor.ContainingType, body, output, ref removedInitializations))
            return base.VisitConstructorDeclaration(node);
        count("constructor-field-initializers");
        if (prefix > 0) count("constructor-native-scaffolding");
        for (var i = 0; i < removedInitializations; i++) count("constructor-class-initialization");
        return node.WithBody(body.WithStatements(SyntaxFactory.List(output)));
    }

    private bool TryChain(IReadOnlyList<StatementSyntax> statements, INamedTypeSymbol owner, BlockSyntax scope,
        List<StatementSyntax> output, ref int removedInitializations)
    {
        var offset = 0;
        ExpressionStatementSyntax? initialization = null;
        INamedTypeSymbol? initializedType = null;
        if (statements.Count > 0 && TryClassInitialization(statements[0], out initializedType))
        {
            initialization = (ExpressionStatementSyntax)statements[0];
            offset++;
        }
        if (statements.Count != offset + 2
            || statements[offset] is not LocalDeclarationStatementSyntax declaration
            || declaration.Declaration.Variables is not [var variable]
            || declaration.Modifiers.Count != 0 || declaration.UsingKeyword.RawKind != 0 || declaration.AwaitKeyword.RawKind != 0
            || variable.Initializer?.Value is not ObjectCreationExpressionSyntax creation
            || creation.Initializer is not null || creation.ArgumentList?.Arguments.Count != 0
            || model.GetSymbolInfo(creation).Symbol is not IMethodSymbol { MethodKind: MethodKind.Constructor } createdConstructor
            || createdConstructor.ContainingType is not { TypeKind: TypeKind.Class, IsAbstract: false } type
            || !Known(type)
            || model.GetDeclaredSymbol(variable) is not ILocalSymbol { RefKind: RefKind.None, IsConst: false } local
            || !Same(local.Type, type)
            || statements[offset + 1] is not IfStatementSyntax { Else: null, Statement: BlockSyntax branch } conditional
            || !IsNonNull(conditional.Condition, local)
            || branch.Statements.Count < 2
            || branch.Statements[0] is not ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax assignment } fieldWrite
            || !assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
            || model.GetSymbolInfo(SyntaxFactsEx.Unwrap(assignment.Right)).Symbol is not ILocalSymbol assignedLocal
            || !Same(local, assignedLocal)
            || model.GetSymbolInfo(assignment.Left).Symbol is not IFieldSymbol { IsStatic: false } field
            || !Same(field.ContainingType, owner) || !Same(field.Type, type)
            || !OwnField(assignment.Left)
            || Uses(scope, local) != 2) return false;
        if (initialization is not null)
        {
            if (!Same(initializedType, type)) return false;
            if (context.NewInitializes(type)) removedInitializations++;
            else output.Add(initialization);
        }
        output.Add(fieldWrite.WithExpression(assignment.WithRight(creation.WithTriviaFrom(assignment.Right))));
        var tail = branch.Statements.Skip(1).ToArray();
        return tail is [ReturnStatementSyntax { Expression: null }]
            || TryChain(tail, owner, scope, output, ref removedInitializations);
    }

    private int MetadataPrefix(BlockSyntax body)
    {
        var statements = body.Statements;
        if (statements.Count >= 4 && Local(statements[0], out var read, out var flag)
            && read.Type.SpecialType == SpecialType.System_Byte && context.IsPublicationFlag(model, flag)
            && Local(statements[1], out var wide, out var copy) && wide.Type.SpecialType == SpecialType.System_UInt64
            && Same(model.GetSymbolInfo(SyntaxFactsEx.Unwrap(copy)).Symbol, read)
            && Local(statements[2], out var zero, out var value) && zero.Type.SpecialType == SpecialType.System_UInt64 && IsZero(value)
            && statements[3] is IfStatementSyntax guard && PurePublication(guard, flag)
            && SyntaxFactsEx.Unwrap(guard.Condition) is BinaryExpressionSyntax comparison
            && (Same(model.GetSymbolInfo(SyntaxFactsEx.Unwrap(comparison.Left)).Symbol, wide)
                    && Same(model.GetSymbolInfo(SyntaxFactsEx.Unwrap(comparison.Right)).Symbol, zero)
                || Same(model.GetSymbolInfo(SyntaxFactsEx.Unwrap(comparison.Right)).Symbol, wide)
                    && Same(model.GetSymbolInfo(SyntaxFactsEx.Unwrap(comparison.Left)).Symbol, zero))
            && Uses(body, read) == 1 && Uses(body, wide) == 1 && Uses(body, zero) == 1) return 4;
        if (statements.Count > 0 && statements[0] is IfStatementSyntax direct
            && SyntaxFactsEx.Unwrap(direct.Condition) is BinaryExpressionSyntax binary)
        {
            var flagExpression = StripNumericCasts(IsZero(binary.Right) ? binary.Left : binary.Right);
            if ((IsZero(binary.Left) || IsZero(binary.Right)) && context.IsPublicationFlag(model, flagExpression)
                && PurePublication(direct, flagExpression)) return 1;
        }
        return 0;
    }

    private bool PurePublication(IfStatementSyntax conditional, ExpressionSyntax flag)
    {
        if (conditional.Else is not null || conditional.Statement is not BlockSyntax { Statements.Count: >= 1 } block
            || SyntaxFactsEx.Unwrap(conditional.Condition) is not BinaryExpressionSyntax comparison
            || !comparison.IsKind(SyntaxKind.EqualsExpression)
            || model.GetOperation(comparison) is not IBinaryOperation { OperatorMethod: null }) return false;
        if (block.Statements is [ExpressionStatementSyntax { Expression: InvocationExpressionSyntax call }]
            && GeneratedPublication(call, flag)) return true;
        if (block.Statements.Count < 2 || block.Statements[^1] is not ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax assignment }
            || !assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) || assignment.Right is not LiteralExpressionSyntax { Token.Value: 1 }
            || !context.IsPublicationFlag(model, assignment.Left) || !EquivalentFlag(flag, assignment.Left)) return false;
        return block.Statements.Take(block.Statements.Count - 1).All(s => s is ExpressionStatementSyntax
            { Expression: InvocationExpressionSyntax { ArgumentList.Arguments.Count: 0 } invocation }
            && context.IsRuntimeMethod(model, invocation, "System.Threading.Thread", "MemoryBarrier"));
    }

    private bool GeneratedPublication(InvocationExpressionSyntax call, ExpressionSyntax flag)
    {
        if (call.ArgumentList.Arguments is not [var argument] || !argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword)
            || !EquivalentFlag(flag, argument.Expression) || !context.IsPublicationFlag(model, argument.Expression)
            || model.GetSymbolInfo(call).Symbol is not IMethodSymbol { Name: "Publish", IsStatic: true, Parameters: [var parameter] } method
            || parameter.RefKind != RefKind.Ref || parameter.Type.SpecialType != SpecialType.System_Byte
            || !method.ContainingType.Name.StartsWith("__Cpp2ILScrubMetadataInitialization", StringComparison.Ordinal)
            || method.ContainingType.DeclaringSyntaxReferences is not [var reference]
            || reference.GetSyntax() is not ClassDeclarationSyntax { Members.Count: 2 } helper
            || !helper.Modifiers.Any(SyntaxKind.PrivateKeyword) || !helper.Modifiers.Any(SyntaxKind.StaticKeyword)
            || SyntaxFactsEx.HasInternalTrivia(helper)
            || helper.Members.OfType<ConstructorDeclarationSyntax>().ToArray() is not
                [{ Modifiers: var modifiers, Body.Statements: [var constructorFence] }]
            || !modifiers.Any(SyntaxKind.StaticKeyword) || !Fence(constructorFence)
            || helper.Members.OfType<MethodDeclarationSyntax>().ToArray() is not
                [{ Identifier.ValueText: "Publish", Body.Statements: [var fence, ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax assignment }] }]
            || !Fence(fence) || !assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
            || assignment.Right is not LiteralExpressionSyntax { Token.Value: 1 }
            || !Same(model.GetSymbolInfo(assignment.Left).Symbol, parameter)) return false;
        return true;
    }

    private bool Fence(StatementSyntax statement) => statement is ExpressionStatementSyntax
        { Expression: InvocationExpressionSyntax { ArgumentList.Arguments.Count: 0 } invocation }
        && context.IsRuntimeMethod(model, invocation, "System.Threading.Thread", "MemoryBarrier");

    private ExpressionSyntax StripNumericCasts(ExpressionSyntax expression)
    {
        expression = SyntaxFactsEx.Unwrap(expression);
        while (expression is CastExpressionSyntax cast
            && model.GetOperation(cast) is IConversionOperation { OperatorMethod: null } conversion
            && SyntaxFactsEx.IsIntegral(conversion.Type)) expression = SyntaxFactsEx.Unwrap(cast.Expression);
        return expression;
    }

    private bool EquivalentFlag(ExpressionSyntax a, ExpressionSyntax b) => Same(model.GetSymbolInfo(a).Symbol, model.GetSymbolInfo(b).Symbol)
        || a.WithoutTrivia().ToString() == b.WithoutTrivia().ToString();

    private bool Local(StatementSyntax statement, out ILocalSymbol local, out ExpressionSyntax value)
    {
        local = null!;
        value = null!;
        if (statement is not LocalDeclarationStatementSyntax { Declaration.Variables: [var variable] } declaration
            || declaration.Modifiers.Count != 0 || declaration.UsingKeyword.RawKind != 0 || declaration.AwaitKeyword.RawKind != 0
            || variable.Initializer is not { } initializer || model.GetDeclaredSymbol(variable) is not ILocalSymbol symbol) return false;
        local = symbol;
        value = initializer.Value;
        return symbol.RefKind == RefKind.None;
    }

    private bool TryClassInitialization(StatementSyntax statement, out INamedTypeSymbol? type)
    {
        type = null;
        if (statement is not ExpressionStatementSyntax { Expression: InvocationExpressionSyntax invocation }
            || !context.IsRuntimeMethod(model, invocation, "System.Runtime.CompilerServices.RuntimeHelpers", "RunClassConstructor")
            || invocation.ArgumentList.Arguments is not [var argument]
            || argument.Expression is not MemberAccessExpressionSyntax { Expression: TypeOfExpressionSyntax typeOf, Name.Identifier.ValueText: "TypeHandle" }
            || model.GetTypeInfo(typeOf.Type).Type is not INamedTypeSymbol symbol) return false;
        type = symbol;
        return true;
    }

    private bool IsNonNull(ExpressionSyntax expression, ILocalSymbol local)
    {
        if (SyntaxFactsEx.Unwrap(expression) is not BinaryExpressionSyntax comparison
            || !comparison.IsKind(SyntaxKind.NotEqualsExpression)
            || model.GetOperation(comparison) is not IBinaryOperation { OperatorMethod: null }) return false;
        var left = SyntaxFactsEx.Unwrap(comparison.Left);
        var right = SyntaxFactsEx.Unwrap(comparison.Right);
        return left.IsKind(SyntaxKind.NullLiteralExpression) && Same(model.GetSymbolInfo(right).Symbol, local)
            || right.IsKind(SyntaxKind.NullLiteralExpression) && Same(model.GetSymbolInfo(left).Symbol, local);
    }

    private bool IsNullFailure(StatementSyntax statement) => statement is ThrowStatementSyntax
        { Expression: ObjectCreationExpressionSyntax { ArgumentList.Arguments.Count: 0 } creation }
        && model.GetSymbolInfo(creation).Symbol is IMethodSymbol constructor
        && constructor.ContainingType.ToDisplayString() == "System.NullReferenceException"
        && constructor.DeclaringSyntaxReferences.Length == 0
        && constructor.ContainingAssembly.Identity.Name is "System.Private.CoreLib" or "mscorlib";

    private bool IsZero(ExpressionSyntax expression) => model.GetConstantValue(expression) is
        { HasValue: true, Value: 0 or 0u or 0L or 0UL or (byte)0 or (sbyte)0 or (short)0 or (ushort)0 };

    private int Uses(SyntaxNode scope, ILocalSymbol local) => scope.DescendantNodes().OfType<IdentifierNameSyntax>()
        .Count(n => n.Identifier.ValueText == local.Name && Same(model.GetSymbolInfo(n).Symbol, local));

    private static bool OwnField(ExpressionSyntax expression) => expression is IdentifierNameSyntax
        || expression is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax };

    private static bool Same(ISymbol? a, ISymbol? b) => a is not null && b is not null && SymbolEqualityComparer.Default.Equals(a, b);

    private static bool Known(ITypeSymbol type) => type.TypeKind != TypeKind.Error
        && (type is not INamedTypeSymbol named || named.TypeArguments.All(Known));
}
