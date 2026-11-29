using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using MonacoRoslynCompletionProvider.Api;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MonacoRoslynCompletionProvider
{
    /// <summary>
    /// Provides hover information for a given document and position.
    /// </summary>
    internal static class HoverInformationProvider
    {
        public static async Task<HoverInfoResult> Provide(Document document, int position, SemanticModel semanticModel, CancellationToken cancellationToken)
        {
            var syntaxRoot = await document.GetSyntaxRootAsync(cancellationToken);
            var token = syntaxRoot.FindToken(position);
            var expressionNode = token.Parent;
            if (expressionNode == null) return null;

            ISymbol symbol = null;

            if (document.Project.Language != LanguageNames.CSharp)
            {
                // Language-neutral lookup (used for VB): declarations first, then references, then types.
                symbol = semanticModel.GetDeclaredSymbol(expressionNode, cancellationToken);
                if (symbol == null)
                {
                    var info = semanticModel.GetSymbolInfo(expressionNode, cancellationToken);
                    symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault() ?? semanticModel.GetTypeInfo(expressionNode, cancellationToken).Type;
                }
                if (symbol is IErrorTypeSymbol) symbol = null;
                return Build(symbol, expressionNode);
            }

            switch (expressionNode)
            {
                case VariableDeclaratorSyntax variableDeclarator:
                    symbol = semanticModel.GetDeclaredSymbol(variableDeclarator, cancellationToken);
                    break;
                case PropertyDeclarationSyntax propertyDeclaration:
                    symbol = semanticModel.GetDeclaredSymbol(propertyDeclaration, cancellationToken);
                    break;
                case ParameterSyntax parameterSyntax:
                    symbol = semanticModel.GetDeclaredSymbol(parameterSyntax, cancellationToken);
                    break;
                case MethodDeclarationSyntax methodDeclaration:
                    symbol = semanticModel.GetDeclaredSymbol(methodDeclaration, cancellationToken);
                    break;
                case ClassDeclarationSyntax classDeclaration:
                    symbol = semanticModel.GetDeclaredSymbol(classDeclaration, cancellationToken);
                    break;
                case StructDeclarationSyntax structDeclaration:
                    symbol = semanticModel.GetDeclaredSymbol(structDeclaration, cancellationToken);
                    break;
                case InterfaceDeclarationSyntax interfaceDeclaration:
                    symbol = semanticModel.GetDeclaredSymbol(interfaceDeclaration, cancellationToken);
                    break;
                case EnumDeclarationSyntax enumDeclaration:
                    symbol = semanticModel.GetDeclaredSymbol(enumDeclaration, cancellationToken);
                    break;
                default:
                    // Try GetSymbolInfo
                    var symbolInfo = semanticModel.GetSymbolInfo(expressionNode, cancellationToken);
                    // Fall back to the best candidate when binding was ambiguous or failed (e.g. wrong argument count).
                    symbol = symbolInfo.Symbol ?? symbolInfo.CandidateSymbols.FirstOrDefault();

                    // If null, maybe it is a type? e.g. "Guid" in "Guid.NewGuid()"
                    if (symbol == null && expressionNode is IdentifierNameSyntax)
                    {
                        var typeInfo = semanticModel.GetTypeInfo(expressionNode, cancellationToken);
                        symbol = typeInfo.Type;
                    }
                    break;
            }

            return Build(symbol, expressionNode);
        }

        private static HoverInfoResult Build(ISymbol symbol, SyntaxNode expressionNode)
        {
            if (symbol != null)
            {
                var location = expressionNode.GetLocation();
                var info = HoverInfoBuilder.Build(symbol);
                if (!string.IsNullOrEmpty(info))
                {
                    return new HoverInfoResult()
                    {
                        Information = info,
                        OffsetFrom = location.SourceSpan.Start,
                        OffsetTo = location.SourceSpan.End
                    };
                }
            }

            return null;
        }
    }
}
