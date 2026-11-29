using Microsoft.Extensions.Logging;
using MonacoRoslynCompletionProvider.Api;
using System;
using Microsoft.CodeAnalysis;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;

namespace MonacoRoslynCompletionProvider
{
    public class CompletionService : ICompletionService, IDisposable
    {
        private readonly ILogger<CompletionService> _logger;
        // Cache workspaces to avoid expensive re-creation.
        // Note: For a real-world scenario with many different assembly combinations, use IMemoryCache with eviction.
        // Lazy<> guarantees a single CompletionWorkspace per key even when many requests race on a cold cache
        // (ConcurrentDictionary.GetOrAdd may run the factory several times and would leak the extra workspaces).
        private readonly ConcurrentDictionary<string, Lazy<CompletionWorkspace>> _workspaceCache = new();

        public CompletionService(ILogger<CompletionService> logger)
        {
            _logger = logger;
        }

        public void Dispose()
        {
            foreach (var workspace in _workspaceCache.Values)
            {
                if (workspace.IsValueCreated)
                {
                    workspace.Value.Dispose();
                }
            }
            _workspaceCache.Clear();
        }

        public Task<TabCompletionResult[]> GetTabCompletion(TabCompletionRequest request, CancellationToken cancellationToken = default)
        {
            return ExecuteRequest(request, "TabCompletion", (doc, token) => doc.GetTabCompletion(request.Position, token),
                checkPosition: true, includeDiagnostics: false, cancellationToken);
        }

        public Task<TabCompletionResult> GetCompletionResolve(CompletionResolveRequest request, CancellationToken cancellationToken = default)
        {
            return ExecuteRequest(request, "CompletionResolve", (doc, token) => doc.GetCompletionResolve(request.Position, request.Suggestion, token),
                checkPosition: true, includeDiagnostics: false, cancellationToken);
        }

        public Task<HoverInfoResult> GetHoverInformation(HoverInfoRequest request, CancellationToken cancellationToken = default)
        {
            return ExecuteRequest(request, "HoverInformation", (doc, token) => doc.GetHoverInformation(request.Position, token),
                checkPosition: true, includeDiagnostics: false, cancellationToken);
        }

        public Task<CodeCheckResult[]> GetCodeCheckResults(CodeCheckRequest request, CancellationToken cancellationToken = default)
        {
            return ExecuteRequest(request, "CodeCheck", (doc, token) => doc.GetCodeCheckResults(token),
                checkPosition: false, includeDiagnostics: true, cancellationToken);
        }

        public Task<SignatureHelpResult> GetSignatureHelp(SignatureHelpRequest request, CancellationToken cancellationToken = default)
        {
            return ExecuteRequest(request, "SignatureHelp", (doc, token) => doc.GetSignatureHelp(request.Position, token),
                checkPosition: true, includeDiagnostics: false, cancellationToken);
        }

        public Task<CodeActionResult[]> GetCodeFormatting(CodeFormatRequest request, CancellationToken cancellationToken = default)
        {
            return ExecuteRequest(request, "CodeFormat", (doc, token) => doc.GetCodeFormatting(request, token),
                checkPosition: false, includeDiagnostics: false, cancellationToken);
        }

        public Task<GoToDefinitionResult> GetGoToDefinition(GoToDefinitionRequest request, CancellationToken cancellationToken = default)
        {
            return ExecuteRequest(request, "GoToDefinition", (doc, token) => doc.GetGoToDefinition(request.Position, token),
                checkPosition: true, includeDiagnostics: false, cancellationToken);
        }

        public Task<CodeActionResult> GetRename(RenameRequest request, CancellationToken cancellationToken = default)
        {
            return ExecuteRequest(request, "Rename", (doc, token) => doc.GetRename(request.Position, request.NewName, token),
                checkPosition: true, includeDiagnostics: false, cancellationToken);
        }

        private async Task<TResult> ExecuteRequest<TResult>(IRequestWithCode request, string operationName, Func<CompletionDocument, CancellationToken, Task<TResult>> action, bool checkPosition, bool includeDiagnostics, CancellationToken cancellationToken)
        {
            // Invalid input is the caller's problem: throw it without logging an error.
            ValidateRequest(request, checkPosition);

            try
            {
                var document = await GetDocument(request, includeDiagnostics, cancellationToken);
                return await action(document, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error executing {OperationName}. Code length: {CodeLength}", operationName, request?.Code?.Length ?? 0);
                throw;
            }
        }

        private void ValidateRequest(IRequestWithCode request, bool checkPosition)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));

            if (checkPosition && request is IRequestWithPosition posRequest)
            {
                 if (posRequest.Position < 0)
                 {
                     throw new ArgumentOutOfRangeException(nameof(posRequest.Position), "Position must be non-negative.");
                 }
                 if (request.Code != null && posRequest.Position > request.Code.Length)
                 {
                      throw new ArgumentOutOfRangeException(nameof(posRequest.Position), "Position is outside the code bounds.");
                 }
            }

            if (request is CodeFormatRequest formatRequest)
            {
                if (formatRequest.Start < 0 || formatRequest.End < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(formatRequest.Start), "Format range must be non-negative.");
                }
                if (formatRequest.End < formatRequest.Start)
                {
                    throw new ArgumentOutOfRangeException(nameof(formatRequest.End), "Format range end must not be before its start.");
                }
            }

            if (request is RenameRequest renameRequest && !RenameProvider.IsValidIdentifier(renameRequest.NewName))
            {
                throw new ArgumentException($"'{renameRequest.NewName}' is not a valid C# identifier.", nameof(renameRequest.NewName));
            }
        }

        private async Task<CompletionDocument> GetDocument(IRequestWithCode request, bool includeDiagnostics, CancellationToken cancellationToken)
        {
            var key = string.Join(";", request.Assemblies?.OrderBy(x => x) ?? Enumerable.Empty<string>());

            var lazy = _workspaceCache.GetOrAdd(key, _ => new Lazy<CompletionWorkspace>(() => new CompletionWorkspace(request.Assemblies, _logger), LazyThreadSafetyMode.ExecutionAndPublication));

            CompletionWorkspace workspace;
            try
            {
                workspace = lazy.Value;
            }
            catch
            {
                // Don't cache a failed initialization forever.
                _workspaceCache.TryRemove(new KeyValuePair<string, Lazy<CompletionWorkspace>>(key, lazy));
                throw;
            }

            return await workspace.CreateDocument(request.Code, OutputKind.DynamicallyLinkedLibrary, includeDiagnostics, cancellationToken);
        }
    }
}
