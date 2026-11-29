using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VB = Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace MonacoRoslynCompletionProvider.Logic
{
    public class InvocationContext
    {
        public static async Task<InvocationContext> GetInvocation(Document document, int position, CancellationToken cancellationToken = default)
        {
            var sourceText = await document.GetTextAsync(cancellationToken);
            var tree = await document.GetSyntaxTreeAsync(cancellationToken);
            var root = await tree.GetRootAsync(cancellationToken);
            var node = root.FindToken(position).Parent;

            if (document.Project.Language == LanguageNames.VisualBasic)
            {
                return await GetVisualBasicInvocation(document, node, position, cancellationToken);
            }

            while (node != null)
            {
                if (node is InvocationExpressionSyntax invocation && invocation.ArgumentList.Span.Contains(position))
                {
                    var semanticModel = await document.GetSemanticModelAsync(cancellationToken);
                    return new InvocationContext(semanticModel, position, invocation.Expression, invocation.ArgumentList, cancellationToken) { IsInStaticContext = IsStaticContext(semanticModel, position) };
                }

                if (node is BaseObjectCreationExpressionSyntax objectCreation && (objectCreation.ArgumentList?.Span.Contains(position) ?? false))
                {
                    var semanticModel = await document.GetSemanticModelAsync(cancellationToken);
                    return new InvocationContext(semanticModel, position, objectCreation, objectCreation.ArgumentList, cancellationToken) { IsInStaticContext = IsStaticContext(semanticModel, position) };
                }

                if (node is AttributeSyntax attributeSyntax && (attributeSyntax.ArgumentList?.Span.Contains(position) ?? false))
                {
                    var semanticModel = await document.GetSemanticModelAsync(cancellationToken);
                    return new InvocationContext(semanticModel, position, attributeSyntax, attributeSyntax.ArgumentList, cancellationToken) { IsInStaticContext = IsStaticContext(semanticModel, position) };
                }

                node = node.Parent;
            }

            return null;
        }

        private static async Task<InvocationContext> GetVisualBasicInvocation(Document document, SyntaxNode node, int position, CancellationToken cancellationToken)
        {
            for (; node != null; node = node.Parent)
            {
                VB.ArgumentListSyntax argumentList = null;
                SyntaxNode receiver = null;
                switch (node)
                {
                    case VB.InvocationExpressionSyntax invocation when invocation.Expression != null:
                        argumentList = invocation.ArgumentList;
                        receiver = invocation.Expression;
                        break;
                    case VB.ObjectCreationExpressionSyntax creation:
                        argumentList = creation.ArgumentList;
                        receiver = creation;
                        break;
                    case VB.AttributeSyntax attribute:
                        argumentList = attribute.ArgumentList;
                        receiver = attribute;
                        break;
                }

                // VB argument lists are parenthesized: the caret must be after "(" and not after ")".
                if (argumentList != null && position > argumentList.OpenParenToken.SpanStart &&
                    (argumentList.CloseParenToken.IsMissing || position <= argumentList.CloseParenToken.SpanStart))
                {
                    var semanticModel = await document.GetSemanticModelAsync(cancellationToken);
                    var arguments = argumentList.Arguments;
                    return new InvocationContext(semanticModel, position, receiver,
                        arguments.Select(a => a.GetExpression() is { } e ? semanticModel.GetTypeInfo(e, cancellationToken) : default).ToArray(),
                        arguments.GetSeparators().ToArray())
                    {
                        IsInStaticContext = IsStaticContext(semanticModel, position)
                    };
                }

                if (node is VB.StatementSyntax && !(node is VB.ExecutableStatementSyntax)) break;
            }
            return null;
        }

        private InvocationContext(SemanticModel semModel, int position, SyntaxNode receiver, IEnumerable<TypeInfo> argumentTypes, IEnumerable<SyntaxToken> separators)
        {
            SemanticModel = semModel;
            Position = position;
            Receiver = receiver;
            ArgumentTypes = argumentTypes;
            Separators = separators;
        }

        /// <summary>
        /// For a member access receiver (<c>a.B(</c>), the expression before the dot; otherwise null.
        /// </summary>
        public SyntaxNode ThroughExpression => Receiver switch
        {
            MemberAccessExpressionSyntax cs => cs.Expression,
            VB.MemberAccessExpressionSyntax vb => vb.Expression,
            _ => null
        };

        /// <summary>True when <see cref="ThroughExpression"/> is a literal or a typeof/GetType expression (instance members apply).</summary>
        public bool ThroughIsLiteralOrTypeOf => ThroughExpression is LiteralExpressionSyntax || ThroughExpression is TypeOfExpressionSyntax
            || ThroughExpression is VB.LiteralExpressionSyntax || ThroughExpression is VB.GetTypeExpressionSyntax;

        /// <summary>True when the receiver is a bare (unqualified) name.</summary>
        public bool ReceiverIsSimpleName => Receiver is SimpleNameSyntax || Receiver is VB.SimpleNameSyntax;

        public SemanticModel SemanticModel { get; }
        public int Position { get; }
        public SyntaxNode Receiver { get; }
        public IEnumerable<TypeInfo> ArgumentTypes { get; }
        public IEnumerable<SyntaxToken> Separators { get; }
        public bool IsInStaticContext { get; private set; }

        /// <summary>
        /// Determines whether <paramref name="position"/> is inside a static member (lambdas and non-static
        /// local functions inherit the static-ness of the member that contains them).
        /// </summary>
        private static bool IsStaticContext(SemanticModel semanticModel, int position)
        {
            var symbol = semanticModel.GetEnclosingSymbol(position);
            while (symbol is IMethodSymbol method &&
                   (method.MethodKind == MethodKind.AnonymousFunction || (method.MethodKind == MethodKind.LocalFunction && !method.IsStatic)))
            {
                symbol = symbol.ContainingSymbol;
            }
            return symbol?.IsStatic ?? false;
        }

        public InvocationContext(SemanticModel semModel, int position, SyntaxNode receiver, ArgumentListSyntax argList, CancellationToken cancellationToken)
        {
            SemanticModel = semModel;
            Position = position;
            Receiver = receiver;
            ArgumentTypes = argList.Arguments.Select(argument => semModel.GetTypeInfo(argument.Expression, cancellationToken));
            Separators = argList.Arguments.GetSeparators();
        }

        public InvocationContext(SemanticModel semModel, int position, SyntaxNode receiver, AttributeArgumentListSyntax argList, CancellationToken cancellationToken)
        {
            SemanticModel = semModel;
            Position = position;
            Receiver = receiver;
            ArgumentTypes = argList.Arguments.Select(argument => semModel.GetTypeInfo(argument.Expression, cancellationToken));
            Separators = argList.Arguments.GetSeparators();
        }
    }
}
