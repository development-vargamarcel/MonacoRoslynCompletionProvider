using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using MonacoRoslynCompletionProvider.Api;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;

namespace MonacoRoslynCompletionProvider
{
    public class CompletionDocument
    {
        public Document Document { get; }
        public SemanticModel SemanticModel { get; }
        public ImmutableArray<Diagnostic> Diagnostics { get; }

        private readonly DocumentSnapshot _snapshot;

        internal CompletionDocument(Document document, SemanticModel semanticModel, ImmutableArray<Diagnostic> diagnostics, DocumentSnapshot snapshot = null)
        {
            Document = document;
            SemanticModel = semanticModel;
            Diagnostics = diagnostics;
            _snapshot = snapshot;
        }

        public async Task<HoverInfoResult> GetHoverInformation(int position, CancellationToken cancellationToken)
        {
            return await HoverInformationProvider.Provide(Document, position, await GetSemanticModelAsync(cancellationToken), cancellationToken);
        }

        private async Task<SemanticModel> GetSemanticModelAsync(CancellationToken cancellationToken)
        {
            if (SemanticModel != null) return SemanticModel;
            if (_snapshot != null) return await _snapshot.GetSemanticModelAsync(cancellationToken);
            return await Document.GetSemanticModelAsync(cancellationToken);
        }

        public Task<TabCompletionResult[]> GetTabCompletion(int position, CancellationToken cancellationToken)
            => GetTabCompletion(position, null, cancellationToken);

        public Task<TabCompletionResult[]> GetTabCompletion(int position, string triggerCharacter, CancellationToken cancellationToken)
        {
            return TabCompletionProvider.Provide(Document, position, triggerCharacter, _snapshot, cancellationToken);
        }

        public Task<TabCompletionResult> GetCompletionResolve(int position, string suggestion, CancellationToken cancellationToken)
            => GetCompletionResolve(position, suggestion, null, cancellationToken);

        public Task<TabCompletionResult> GetCompletionResolve(int position, string suggestion, string triggerCharacter, CancellationToken cancellationToken)
        {
            return TabCompletionProvider.ProvideDescription(Document, position, suggestion, triggerCharacter, _snapshot, cancellationToken);
        }

        public async Task<CodeCheckResult[]> GetCodeCheckResults(CancellationToken cancellationToken)
        {
            // Documents from a workspace share (and incrementally update) diagnostics through their snapshot.
            if (_snapshot != null && Diagnostics.IsDefaultOrEmpty)
            {
                return await _snapshot.GetCodeCheckResultsAsync(cancellationToken);
            }
            return await CodeCheckProvider.Provide(Diagnostics, Document, cancellationToken);
        }

        public async Task<SignatureHelpResult> GetSignatureHelp(int position, CancellationToken cancellationToken)
        {
            return await SignatureHelpProvider.Provide(Document, position, await GetSemanticModelAsync(cancellationToken), cancellationToken);
        }

        public Task<CodeActionResult[]> GetCodeFormatting(CodeFormatRequest request, CancellationToken cancellationToken)
        {
            TextSpan? span = null;
            if (request.Start > 0 || request.End > 0)
            {
                var length = Document.TryGetText(out var text) ? text.Length : int.MaxValue;
                var start = System.Math.Min(request.Start, length);
                var end = System.Math.Min(request.End, length);
                span = TextSpan.FromBounds(start, end);
            }
            return CodeFormatProvider.Provide(Document, span, cancellationToken);
        }

        public Task<GoToDefinitionResult> GetGoToDefinition(int position, CancellationToken cancellationToken)
        {
            return GoToDefinitionProvider.Provide(Document, position, cancellationToken);
        }

        public Task<CodeActionResult> GetRename(int position, string newName, CancellationToken cancellationToken)
        {
            return RenameProvider.Provide(Document, position, newName, cancellationToken);
        }
    }
}
