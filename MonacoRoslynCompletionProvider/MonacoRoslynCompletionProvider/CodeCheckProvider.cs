using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Emit;
using MonacoRoslynCompletionProvider.Api;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;

namespace MonacoRoslynCompletionProvider
{
    public static class CodeCheckProvider
    {
        public static async Task<CodeCheckResult[]> Provide(ImmutableArray<Diagnostic> diagnostics, Document document, CancellationToken cancellationToken)
        {
            var sourceText = await document.GetTextAsync(cancellationToken);
            return IncrementalDiagnostics.Map(diagnostics, sourceText);
        }
    }
}
