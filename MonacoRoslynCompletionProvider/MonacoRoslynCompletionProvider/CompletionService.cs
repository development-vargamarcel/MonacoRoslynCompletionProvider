using Microsoft.Extensions.Logging;
using MonacoRoslynCompletionProvider.Api;
using System;
using Microsoft.CodeAnalysis;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using System.IO;

namespace MonacoRoslynCompletionProvider
{
    public class CompletionService : ICompletionService, IDisposable
    {
        private readonly ILogger<CompletionService> _logger;
        private readonly CompletionServiceOptions _options;
        private readonly string[] _allowedDirectories;

        // One workspace per language + assembly set, bounded (LRU) and expiring when idle so that a client sending
        // many different assembly sets cannot grow memory without limit.
        // Lazy<> guarantees a single CompletionWorkspace per key even when many requests race on a cold cache
        // (ConcurrentDictionary.GetOrAdd may run the factory several times and would leak the extra workspaces).
        private readonly ConcurrentDictionary<string, Lazy<CompletionWorkspace>> _workspaceCache = new();
        private long _lastExpiryScan;
        private volatile bool _disposed;

        public CompletionService(ILogger<CompletionService> logger) : this(logger, null)
        {
        }

        public CompletionService(ILogger<CompletionService> logger, CompletionServiceOptions options)
        {
            _logger = logger;
            _options = options ?? new CompletionServiceOptions();
            _allowedDirectories = _options.AllowedAssemblyDirectories?
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => Path.TrimEndingDirectorySeparator(Path.GetFullPath(d)) + Path.DirectorySeparatorChar)
                .ToArray();
        }

        /// <summary>Number of cached workspaces (for monitoring and tests).</summary>
        public int CachedWorkspaceCount => _workspaceCache.Count;

        public void Dispose()
        {
            _disposed = true;
            foreach (var key in _workspaceCache.Keys.ToArray())
            {
                EvictWorkspace(key);
            }
        }

        public Task<TabCompletionResult[]> GetTabCompletion(TabCompletionRequest request, CancellationToken cancellationToken = default)
        {
            return ExecuteRequest(request, "TabCompletion", (doc, token) => doc.GetTabCompletion(request.Position, request.TriggerCharacter, token),
                checkPosition: true, includeDiagnostics: false, cancellationToken);
        }

        public Task<TabCompletionResult> GetCompletionResolve(CompletionResolveRequest request, CancellationToken cancellationToken = default)
        {
            return ExecuteRequest(request, "CompletionResolve", (doc, token) => doc.GetCompletionResolve(request.Position, request.Suggestion, request.TriggerCharacter, token),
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
                checkPosition: false, includeDiagnostics: false, cancellationToken);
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
            if (_disposed) throw new ObjectDisposedException(nameof(CompletionService));

            // Invalid input is the caller's problem: throw it without logging an error.
            ValidateRequest(request, checkPosition);
            var language = LanguageSupport.Normalize(request.Language);
            var assemblies = ValidateAssemblies(request.Assemblies);

            CompletionWorkspace workspace = null;
            try
            {
                workspace = AcquireWorkspace(language, assemblies);
                var document = await workspace.CreateDocument(request.Code, OutputKind.DynamicallyLinkedLibrary, includeDiagnostics, cancellationToken);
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
            finally
            {
                workspace?.Release();
            }
        }

        /// <summary>The document a request resolves to (used by tests to check results against the same syntax tree).</summary>
        internal Task<CompletionDocument> GetDocumentForTestsAsync(IRequestWithCode request, CancellationToken cancellationToken = default) =>
            ExecuteRequest(request, "Document", (doc, token) => Task.FromResult(doc), checkPosition: false, includeDiagnostics: false, cancellationToken);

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

            if (_options.MaxCodeLength > 0 && request.Code != null && request.Code.Length > _options.MaxCodeLength)
            {
                throw new ArgumentException($"Code is too long ({request.Code.Length} characters, the limit is {_options.MaxCodeLength}).", nameof(request.Code));
            }

            if (request is RenameRequest renameRequest)
            {
                var language = LanguageSupport.Normalize(request.Language);
                if (!LanguageSupport.IsValidIdentifier(renameRequest.NewName, language))
                {
                    var languageName = LanguageSupport.IsVisualBasic(language) ? "Visual Basic" : "C#";
                    throw new ArgumentException($"'{renameRequest.NewName}' is not a valid {languageName} identifier.", nameof(renameRequest.NewName));
                }
            }
        }

        /// <summary>
        /// Normalizes the requested assembly paths and rejects any that the options don't allow. Without this check a
        /// browser could make the server read any file path it names.
        /// </summary>
        private string[] ValidateAssemblies(string[] assemblies)
        {
            if (assemblies == null || assemblies.Length == 0) return Array.Empty<string>();
            if (assemblies.Length > _options.MaxAssembliesPerRequest)
            {
                throw new ArgumentException($"Too many assemblies ({assemblies.Length}, the limit is {_options.MaxAssembliesPerRequest}).", nameof(IRequestWithCode.Assemblies));
            }

            var result = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var assembly in assemblies)
            {
                if (string.IsNullOrWhiteSpace(assembly))
                {
                    throw new ArgumentException("Assembly paths must not be empty.", nameof(IRequestWithCode.Assemblies));
                }

                string fullPath;
                try
                {
                    fullPath = Path.GetFullPath(assembly);
                }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
                {
                    throw new ArgumentException($"Assembly path '{assembly}' is not valid.", nameof(IRequestWithCode.Assemblies), ex);
                }

                if (_allowedDirectories != null || _options.AssemblyFilter != null)
                {
                    var allowed = (_allowedDirectories == null || _allowedDirectories.Any(dir => fullPath.StartsWith(dir, PathComparison)))
                        && fullPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                        && (_options.AssemblyFilter?.Invoke(fullPath) ?? true);
                    if (!allowed)
                    {
                        throw new ArgumentException($"Assembly '{assembly}' is not in an allowed location.", nameof(IRequestWithCode.Assemblies));
                    }
                    if (!File.Exists(fullPath))
                    {
                        throw new ArgumentException($"Assembly '{assembly}' was not found.", nameof(IRequestWithCode.Assemblies));
                    }
                }
                result.Add(fullPath);
            }
            return result.ToArray();
        }

        private static readonly StringComparison PathComparison =
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        private CompletionWorkspace AcquireWorkspace(string language, string[] assemblies)
        {
            ExpireIdleWorkspaces();
            var key = language + "|" + string.Join(";", assemblies);

            while (true)
            {
                var created = false;
                var lazy = _workspaceCache.GetOrAdd(key, _ => new Lazy<CompletionWorkspace>(
                    () => { created = true; return new CompletionWorkspace(assemblies, language, _logger, _options.MaxDocumentsPerWorkspace) { IncrementalDiagnostics = _options.IncrementalDiagnostics }; },
                    LazyThreadSafetyMode.ExecutionAndPublication));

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

                Interlocked.Exchange(ref workspace.LastUsedTicks, Environment.TickCount64);
                if (workspace.TryAcquire())
                {
                    // Only a newly created workspace can push the cache over its limit.
                    if (created) EnforceWorkspaceLimit(key);
                    return workspace;
                }
                // Evicted between lookup and acquire: drop the stale entry and create a fresh workspace.
                _workspaceCache.TryRemove(new KeyValuePair<string, Lazy<CompletionWorkspace>>(key, lazy));
            }
        }

        private void EnforceWorkspaceLimit(string keep)
        {
            var max = Math.Max(1, _options.MaxWorkspaces);
            while (_workspaceCache.Count > max)
            {
                var oldest = _workspaceCache
                    .Where(kv => kv.Key != keep && kv.Value.IsValueCreated)
                    .OrderBy(kv => Interlocked.Read(ref kv.Value.Value.LastUsedTicks))
                    .Select(kv => kv.Key)
                    .FirstOrDefault();
                if (oldest == null || !EvictWorkspace(oldest)) break;
            }
        }

        private void ExpireIdleWorkspaces()
        {
            var timeout = _options.WorkspaceIdleTimeout;
            if (timeout <= TimeSpan.Zero) return;

            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref _lastExpiryScan);
            // Scan at most every few seconds; it walks every cached workspace.
            if (now - last < Math.Min(5000, (long)timeout.TotalMilliseconds) || Interlocked.CompareExchange(ref _lastExpiryScan, now, last) != last) return;

            foreach (var kv in _workspaceCache)
            {
                if (kv.Value.IsValueCreated && now - Interlocked.Read(ref kv.Value.Value.LastUsedTicks) > timeout.TotalMilliseconds)
                {
                    EvictWorkspace(kv.Key);
                }
            }
        }

        private bool EvictWorkspace(string key)
        {
            if (!_workspaceCache.TryRemove(key, out var lazy)) return false;
            if (lazy.IsValueCreated)
            {
                try
                {
                    lazy.Value.Evict();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to dispose an evicted workspace");
                }
            }
            return true;
        }
    }
}
