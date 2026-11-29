using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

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
