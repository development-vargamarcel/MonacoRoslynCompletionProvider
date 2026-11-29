using System;
using System.Collections.Generic;

namespace MonacoRoslynCompletionProvider
{
    /// <summary>
    /// Limits and security settings for <see cref="CompletionService"/>.
    /// </summary>
    public class CompletionServiceOptions
    {
        /// <summary>
        /// Directories that extra assemblies (<c>request.Assemblies</c>) may be loaded from. A path outside every
        /// directory is rejected with an <see cref="ArgumentException"/>. When null, any existing .dll path is accepted,
        /// which is only safe when every caller is trusted (never when the endpoints are reachable from a browser).
        /// </summary>
        public IList<string> AllowedAssemblyDirectories { get; set; }

        /// <summary>
        /// Optional extra check for assembly paths, applied after <see cref="AllowedAssemblyDirectories"/>.
        /// Receives the normalized full path and returns false to reject it.
        /// </summary>
        public Func<string, bool> AssemblyFilter { get; set; }

        /// <summary>Maximum number of extra assemblies a single request may reference.</summary>
        public int MaxAssembliesPerRequest { get; set; } = 64;

        /// <summary>
        /// Maximum number of workspaces (one per distinct language + assembly set) kept in memory.
        /// The least recently used one is dropped when the limit is reached.
        /// </summary>
        public int MaxWorkspaces { get; set; } = 16;

        /// <summary>Workspaces that have not been used for this long are dropped. <see cref="TimeSpan.Zero"/> disables expiry.</summary>
        public TimeSpan WorkspaceIdleTimeout { get; set; } = TimeSpan.FromMinutes(30);

        /// <summary>
        /// Recent document snapshots kept per workspace. A request whose code matches a snapshot reuses its parsed tree,
        /// compilation, diagnostics and completion list; a request with different code is applied as an incremental
        /// edit to the closest snapshot. Roughly one snapshot per open editor is enough.
        /// </summary>
        public int MaxDocumentsPerWorkspace { get; set; } = 8;

        /// <summary>
        /// Re-analyze only the edited member when an edit stays inside one method/accessor body (default true).
        /// Set to false to always analyze the whole document.
        /// </summary>
        public bool IncrementalDiagnostics { get; set; } = true;

        /// <summary>Maximum accepted code length in characters. 0 means unlimited.</summary>
        public int MaxCodeLength { get; set; }
    }
}
