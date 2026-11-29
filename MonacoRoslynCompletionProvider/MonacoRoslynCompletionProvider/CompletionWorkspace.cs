using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Completion;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using MonacoRoslynCompletionProvider.Api;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace MonacoRoslynCompletionProvider
{
    /// <summary>
    /// One Roslyn project (a language plus a set of references) and a small cache of recent document snapshots.
    /// </summary>
    /// <remarks>
    /// Editors send the whole buffer with every request, and several requests (completion, signature help, hover,
    /// diagnostics) arrive for the same buffer after each keystroke. Like a language server that keeps open documents
    /// (OmniSharp, csharp-ls), the workspace keeps recent snapshots:
    /// <list type="bullet">
    /// <item>identical code reuses the snapshot, so its syntax tree, compilation and diagnostics are computed once;</item>
    /// <item>different code is diffed against the closest snapshot and applied as a text change, so Roslyn re-parses
    /// incrementally and updates the existing compilation instead of building a new one.</item>
    /// </list>
    /// </remarks>
    public class CompletionWorkspace : IDisposable
    {
        private readonly Project _project;
        private readonly AdhocWorkspace _workspace;
        private volatile bool _disposed;
        private readonly ILogger _logger;
        private readonly int _maxSnapshots;

        private readonly object _snapshotLock = new();
        // Most recently used first.
        private readonly LinkedList<DocumentSnapshot> _snapshots = new();

        // Leases keep an evicted workspace alive until the requests using it have finished.
        private int _leases;
        private bool _evicted;

        // Static host services to avoid re-initializing MefHostServices which is expensive
        private static readonly Microsoft.CodeAnalysis.Host.HostServices _host;
        private static readonly Exception _hostInitException;

        static CompletionWorkspace()
        {
            try
            {
                var assemblyNames = new[]
                {
                    "Microsoft.CodeAnalysis.Workspaces",
                    "Microsoft.CodeAnalysis.CSharp.Workspaces",
                    "Microsoft.CodeAnalysis.Features",
                    "Microsoft.CodeAnalysis.CSharp.Features",
                    "Microsoft.CodeAnalysis.VisualBasic.Workspaces",
                    "Microsoft.CodeAnalysis.VisualBasic.Features"
                };

                var assemblies = assemblyNames
                    .Select(name => Assembly.Load(name))
                    .ToArray();

                _host = MefHostServices.Create(assemblies);
            }
            catch (Exception ex)
            {
                _hostInitException = ex;
            }
        }

        public CompletionWorkspace(string[] assemblies, ILogger logger = null)
            : this(assemblies, LanguageNames.CSharp, logger)
        {
        }

        public CompletionWorkspace(string[] assemblies, string language, ILogger logger = null, int maxSnapshots = 8)
            : this(LoadReferences(assemblies, logger), language, logger, maxSnapshots)
        {
        }

        internal CompletionWorkspace(IEnumerable<MetadataReference> additionalReferences, string language, ILogger logger, int maxSnapshots)
        {
            _logger = logger;
            _maxSnapshots = Math.Max(1, maxSnapshots);
            Language = LanguageSupport.Normalize(language);
            if (_hostInitException != null)
            {
                _logger?.LogError(_hostInitException, "HostServices initialization failed");
                throw new InvalidOperationException("HostServices initialization failed", _hostInitException);
            }

            _workspace = new AdhocWorkspace(_host);

            var references = MetadataReferenceProvider.GetMetadataReferences(Language, _logger);
            references.AddRange(additionalReferences ?? Enumerable.Empty<MetadataReference>());

            var projectInfo = ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(), "TempProject", "TempProject", Language)
                .WithMetadataReferences(references)
                .WithParseOptions(LanguageSupport.ParseOptions(Language))
                .WithCompilationOptions(LanguageSupport.CompilationOptions(Language));

            _project = _workspace.AddProject(projectInfo);
        }

        /// <summary>See <see cref="CompletionServiceOptions.IncrementalDiagnostics"/>.</summary>
        public bool IncrementalDiagnostics { get; set; } = true;

        /// <summary>The Roslyn language name of this workspace.</summary>
        public string Language { get; }

        internal long LastUsedTicks;

        private static List<MetadataReference> LoadReferences(string[] assemblies, ILogger logger)
        {
            var references = new List<MetadataReference>();
            if (assemblies == null) return references;
            foreach (var asm in assemblies)
            {
                try
                {
                    references.Add(MetadataReferenceProvider.GetFileReference(asm));
                }
                catch (Exception ex)
                {
                    logger?.LogWarning(ex, "Failed to load reference {Assembly}", asm);
                }
            }
            return references;
        }

        public Task<CompletionDocument> CreateDocument(string code, OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary, bool includeDiagnostics = false)
            => CreateDocument(code, outputKind, includeDiagnostics, CancellationToken.None);

        public async Task<CompletionDocument> CreateDocument(string code, OutputKind outputKind, bool includeDiagnostics, CancellationToken cancellationToken)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(CompletionWorkspace));
            cancellationToken.ThrowIfCancellationRequested();

            var snapshot = GetSnapshot(code ?? string.Empty, outputKind);
            // Building the compilation up front (shared by every request for this snapshot) also makes the snapshot a
            // base that later edits can fork from incrementally.
            var semanticModel = await snapshot.GetSemanticModelAsync(cancellationToken);
            var diagnostics = includeDiagnostics ? await snapshot.GetDiagnosticsAsync(cancellationToken) : ImmutableArray<Diagnostic>.Empty;

            return new CompletionDocument(snapshot.Document, semanticModel, diagnostics, snapshot);
        }

        /// <summary>Number of cached snapshots (for diagnostics and tests).</summary>
        internal int SnapshotCount { get { lock (_snapshotLock) return _snapshots.Count; } }

        private DocumentSnapshot GetSnapshot(string code, OutputKind outputKind)
        {
            DocumentSnapshot[] candidates;
            lock (_snapshotLock)
            {
                for (var node = _snapshots.First; node != null; node = node.Next)
                {
                    var s = node.Value;
                    if (s.OutputKind == outputKind && s.Code.Length == code.Length && string.Equals(s.Code, code, StringComparison.Ordinal))
                    {
                        if (node != _snapshots.First)
                        {
                            _snapshots.Remove(node);
                            _snapshots.AddFirst(node);
                        }
                        return s;
                    }
                }
                // Only fork from snapshots whose compilation is finished. Forking from one that is still compiling
                // makes the new compilation wait for (and chain onto) it; under many concurrent editors that builds
                // long serial chains and is much slower than starting fresh.
                candidates = _snapshots.Where(s => s.OutputKind == outputKind && s.IsCompiled).ToArray();
            }

            // Diff outside the lock: it is linear in the code length.
            var (document, incrementalBase) = CreateDocumentFromClosest(code, outputKind, candidates);
            var created = new DocumentSnapshot(code, outputKind, document, incrementalBase);

            lock (_snapshotLock)
            {
                // Another request may have created the same snapshot meanwhile; prefer the one already cached so their
                // compilation work is shared.
                foreach (var s in _snapshots)
                {
                    if (s.OutputKind == outputKind && string.Equals(s.Code, code, StringComparison.Ordinal)) return s;
                }
                _snapshots.AddFirst(created);
                while (_snapshots.Count > _maxSnapshots) _snapshots.RemoveLast();
            }
            return created;
        }

        private (Document, IncrementalBase) CreateDocumentFromClosest(string code, OutputKind outputKind, DocumentSnapshot[] candidates)
        {
            DocumentSnapshot best = null;
            int bestPrefix = 0, bestSuffix = 0;
            foreach (var candidate in candidates)
            {
                var (prefix, suffix) = CommonPrefixAndSuffix(candidate.Code, code);
                if (prefix + suffix > bestPrefix + bestSuffix || best == null && prefix + suffix > 0)
                {
                    best = candidate;
                    bestPrefix = prefix;
                    bestSuffix = suffix;
                }
            }

            // Only worth it when most of the text is shared; otherwise a fresh parse is as fast and keeps no history.
            if (best != null && bestPrefix + bestSuffix >= code.Length / 2)
            {
                var oldText = best.Text;
                var removedLength = best.Code.Length - bestPrefix - bestSuffix;
                var inserted = code.Substring(bestPrefix, code.Length - bestPrefix - bestSuffix);
                var newText = oldText.WithChanges(new TextChange(new TextSpan(bestPrefix, removedLength), inserted));
                return (best.Document.WithText(newText), IncrementalDiagnostics ? best.CreateIncrementalBase(bestPrefix, removedLength, inserted.Length) : null);
            }

            var project = _workspace.CurrentSolution.GetProject(_project.Id);
            if (project.CompilationOptions.OutputKind != outputKind)
            {
                project = project.WithCompilationOptions(project.CompilationOptions.WithOutputKind(outputKind));
            }
            return (project.AddDocument(LanguageSupport.FileName(Language), SourceText.From(code)), null);
        }

        /// <summary>Length of the common prefix and (non-overlapping) common suffix of two strings.</summary>
        internal static (int Prefix, int Suffix) CommonPrefixAndSuffix(string a, string b)
        {
            var prefix = a.AsSpan().CommonPrefixLength(b.AsSpan());
            var max = Math.Min(a.Length, b.Length) - prefix;
            int suffix = 0;
            int ia = a.Length - 1, ib = b.Length - 1;
            while (suffix < max && a[ia - suffix] == b[ib - suffix]) suffix++;
            return (prefix, suffix);
        }

        internal bool TryAcquire()
        {
            lock (_snapshotLock)
            {
                if (_disposed || _evicted) return false;
                _leases++;
                return true;
            }
        }

        internal void Release()
        {
            bool dispose;
            lock (_snapshotLock)
            {
                _leases--;
                dispose = _evicted && _leases == 0;
            }
            if (dispose) Dispose();
        }

        /// <summary>Marks the workspace as removed from the cache; it is disposed once no request is using it.</summary>
        internal void Evict()
        {
            bool dispose;
            lock (_snapshotLock)
            {
                _evicted = true;
                dispose = _leases == 0;
            }
            if (dispose) Dispose();
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                lock (_snapshotLock) _snapshots.Clear();
                _workspace.Dispose();
            }
        }
    }

    /// <summary>
    /// An immutable document version plus lazily computed, shared results for it.
    /// </summary>
    internal sealed class DocumentSnapshot
    {
        private const int MaxCachedCompletionLists = 16;

        private readonly SharedResult<SemanticModel> _semanticModel = new();
        private readonly SharedResult<ImmutableArray<Diagnostic>> _diagnostics = new();
        private readonly ConcurrentDictionary<(int Position, char Trigger), SharedResult<CompletionList>> _completions = new();

        private readonly SharedResult<CodeCheckResult[]> _codeCheck = new();
        // Diagnostics of an earlier version + the edit since; dropped once this snapshot has its own diagnostics so
        // that snapshots don't keep a chain of old versions alive.
        private IncrementalBase _incrementalBase;
        private CodeCheckResult[] _semanticResults;
        private SyntaxTree _codeCheckTree;
        private int _resultDepth;

        public DocumentSnapshot(string code, OutputKind outputKind, Document document, IncrementalBase incrementalBase = null)
        {
            _incrementalBase = incrementalBase;
            Code = code;
            OutputKind = outputKind;
            Document = document;
            // AddDocument/WithText keep the SourceText we passed in, so this is available synchronously.
            Text = document.TryGetText(out var text) ? text : SourceText.From(code);
        }

        public string Code { get; }
        public OutputKind OutputKind { get; }
        public Document Document { get; }
        public SourceText Text { get; }

        /// <summary>True once the compilation for this version has been built.</summary>
        public bool IsCompiled => Volatile.Read(ref _compilation) != null;

        // Held strongly so that the next incremental edit forked from this snapshot can update this compilation
        // instead of rebuilding one from scratch.
        private Compilation _compilation;

        public Task<SemanticModel> GetSemanticModelAsync(CancellationToken cancellationToken) =>
            _semanticModel.GetAsync(async ct =>
            {
                var compilation = await Document.Project.GetCompilationAsync(ct);
                Volatile.Write(ref _compilation, compilation);
                var tree = await Document.GetSyntaxTreeAsync(ct);
                return compilation.GetSemanticModel(tree, true);
            }, cancellationToken);

        public Task<ImmutableArray<Diagnostic>> GetDiagnosticsAsync(CancellationToken cancellationToken) =>
            _diagnostics.GetAsync(async ct =>
            {
                var model = await GetSemanticModelAsync(ct);
                return model.Compilation.GetDiagnostics(ct);
            }, cancellationToken);

        /// <summary>Number of diagnostics passes that were computed incrementally (for tests and benchmarks).</summary>
        internal static int IncrementalCodeChecks;

        /// <summary>Diagnostics in editor form, computed incrementally from an earlier version when possible.</summary>
        public Task<CodeCheckResult[]> GetCodeCheckResultsAsync(CancellationToken cancellationToken) =>
            _codeCheck.GetAsync(async ct =>
            {
                var model = await GetSemanticModelAsync(ct);
                var tree = model.SyntaxTree;
                var text = await Document.GetTextAsync(ct);
                var incrementalBase = Volatile.Read(ref _incrementalBase);
                var semantic = IncrementalDiagnostics.TryCompute(incrementalBase, tree, model.Compilation, ct);
                if (semantic != null)
                {
                    Interlocked.Increment(ref IncrementalCodeChecks);
                    _resultDepth = incrementalBase.Depth + 1;
                }
                else
                {
                    semantic = IncrementalDiagnostics.SemanticOnly(model.Compilation.GetDiagnostics(ct), tree, text, ct);
                    _resultDepth = 0;
                }
                _codeCheckTree = tree;
                Volatile.Write(ref _semanticResults, semantic);
                Volatile.Write(ref _incrementalBase, null);
                return IncrementalDiagnostics.Combine(tree, text, semantic, ct);
            }, cancellationToken);

        /// <summary>
        /// Describes this snapshot (or, if its diagnostics aren't known yet, the latest ancestor whose are) as the base
        /// for an edit of <paramref name="removed"/> characters replaced by <paramref name="inserted"/> at <paramref name="start"/>.
        /// </summary>
        public IncrementalBase CreateIncrementalBase(int start, int removed, int inserted)
        {
            var results = Volatile.Read(ref _semanticResults);
            if (results != null)
            {
                return new IncrementalBase(results, _codeCheckTree, start, removed, inserted, _resultDepth);
            }
            return Volatile.Read(ref _incrementalBase)?.Then(start, removed, inserted);
        }

        /// <summary>
        /// Completion list at a position, shared between the completion request and the resolve requests that follow it
        /// (OmniSharp keeps the last list for the same reason: resolving must not recompute the whole list).
        /// </summary>
        public Task<CompletionList> GetCompletionsAsync(Microsoft.CodeAnalysis.Completion.CompletionService service, int position, CompletionTrigger trigger, CancellationToken cancellationToken)
        {
            var key = (position, trigger.Kind == CompletionTriggerKind.Insertion ? trigger.Character : '\0');
            if (!_completions.TryGetValue(key, out var shared))
            {
                if (_completions.Count >= MaxCachedCompletionLists) _completions.Clear();
                shared = _completions.GetOrAdd(key, _ => new SharedResult<CompletionList>());
            }
            return shared.GetAsync(ct => service.GetCompletionsAsync(Document, position, trigger, cancellationToken: ct), cancellationToken);
        }
    }

    /// <summary>
    /// Computes a value once and shares it between concurrent callers. If the caller doing the work is cancelled,
    /// the next caller starts over instead of observing someone else's cancellation; failures are not cached either.
    /// </summary>
    internal sealed class SharedResult<T>
    {
        private Task<T> _task;

        public async Task<T> GetAsync(Func<CancellationToken, Task<T>> factory, CancellationToken cancellationToken)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var existing = Volatile.Read(ref _task);
                if (existing == null || existing.IsCanceled || existing.IsFaulted)
                {
                    var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (Interlocked.CompareExchange(ref _task, tcs.Task, existing) != existing)
                    {
                        continue; // someone else started first; wait for theirs
                    }
                    try
                    {
                        var value = await factory(cancellationToken);
                        tcs.SetResult(value);
                        return value;
                    }
                    catch (OperationCanceledException)
                    {
                        tcs.SetCanceled();
                        throw;
                    }
                    catch (Exception ex)
                    {
                        tcs.SetException(ex);
                        _ = tcs.Task.Exception; // observed: the caller below rethrows it
                        throw;
                    }
                }

                try
                {
                    return await existing.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // The caller doing the work was cancelled: try again (and do it ourselves if nobody else does).
                }
            }
        }
    }
}
