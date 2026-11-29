using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using MonacoRoslynCompletionProvider.Api;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using CS = Microsoft.CodeAnalysis.CSharp.Syntax;
using VB = Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace MonacoRoslynCompletionProvider
{
    /// <summary>
    /// Semantic (non-syntax) diagnostics of an earlier document version plus the single text change that leads to the
    /// current one. Syntax diagnostics are never carried over: they are cheap to read from the new tree, and Roslyn's
    /// incremental parser may place error tokens slightly differently than the earlier parse did.
    /// </summary>
    internal sealed class IncrementalBase
    {
        public IncrementalBase(CodeCheckResult[] results, SyntaxTree tree, int start, int removed, int inserted, int depth)
        {
            Depth = depth;
            Results = results;
            Tree = tree;
            Start = start;
            Removed = removed;
            Inserted = inserted;
        }

        public CodeCheckResult[] Results { get; }
        public SyntaxTree Tree { get; }
        public int Start { get; }
        public int Removed { get; }
        public int Inserted { get; }

        /// <summary>How many incremental passes produced <see cref="Results"/> since the last whole-document analysis.</summary>
        public int Depth { get; }

        /// <summary>
        /// Combines this change (base → B) with a following change (B → C) into one change base → C covering both.
        /// </summary>
        public IncrementalBase Then(int start, int removed, int inserted)
        {
            var u0 = Math.Min(Start, start);
            var u1 = Math.Max(Start + Inserted, start + removed); // end of the union, in B's coordinates
            return new IncrementalBase(Results, Tree, u0, (u1 - Inserted + Removed) - u0, (u1 + inserted - removed) - u0, Depth);
        }
    }

    /// <summary>
    /// Member-level incremental diagnostics, the same idea the Roslyn IDE uses for edits inside a method body: such an
    /// edit cannot change what the compiler reports for any other member, so only the edited member is re-analyzed and
    /// the other diagnostics are carried over (shifted by the edit's length). Anything that could have wider effects
    /// (edits outside a body, preprocessor directives, touching a field name that drives "unused field" warnings)
    /// falls back to analyzing the whole compilation.
    /// </summary>
    internal static class IncrementalDiagnostics
    {
        /// <summary>
        /// After this many incremental passes in a row the next pass analyzes the whole document. A few hints depend on
        /// the whole file (e.g. CS8019 "unnecessary using", which an edit in a body can change); they are carried over
        /// between incremental passes and corrected by the periodic full pass.
        /// </summary>
        public const int MaxIncrementalDepth = 10;

        public static CodeCheckResult[] Map(IEnumerable<Diagnostic> diagnostics, SourceText text)
        {
            var result = new List<CodeCheckResult>();
            foreach (var r in diagnostics)
            {
                var sev = r.Severity switch
                {
                    DiagnosticSeverity.Error => CodeCheckSeverity.Error,
                    DiagnosticSeverity.Warning => CodeCheckSeverity.Warning,
                    DiagnosticSeverity.Info => CodeCheckSeverity.Info,
                    _ => CodeCheckSeverity.Hint
                };
                var span = r.Location.SourceSpan;
                if (span.End > text.Length) span = new TextSpan(Math.Min(span.Start, text.Length), 0);

                result.Add(new CodeCheckResult
                {
                    Id = r.Id,
                    Keyword = text.ToString(span),
                    Message = r.GetMessage(),
                    OffsetFrom = span.Start,
                    OffsetTo = span.End,
                    Severity = sev,
                    SeverityNumeric = (int)sev
                });
            }
            return result.ToArray();
        }

        /// <summary>
        /// Splits whole-compilation diagnostics into the semantic part (what can be carried over to later versions).
        /// </summary>
        public static CodeCheckResult[] SemanticOnly(ImmutableArray<Diagnostic> all, SyntaxTree tree, SourceText text, CancellationToken cancellationToken)
        {
            var syntax = new HashSet<Diagnostic>(tree.GetDiagnostics(cancellationToken));
            return Map(all.Where(d => !syntax.Contains(d)), text);
        }

        /// <summary>Syntax diagnostics of the tree plus <paramref name="semantic"/>, in document order.</summary>
        public static CodeCheckResult[] Combine(SyntaxTree tree, SourceText text, CodeCheckResult[] semantic, CancellationToken cancellationToken)
        {
            return Map(tree.GetDiagnostics(cancellationToken), text).Concat(semantic)
                .OrderBy(r => r.OffsetFrom).ThenBy(r => r.OffsetTo).ThenBy(r => r.Id, StringComparer.Ordinal).ToArray();
        }

        /// <summary>
        /// Returns the semantic diagnostics for <paramref name="newTree"/> computed from <paramref name="b"/>, or null
        /// when the edit isn't confined to one member body and the whole compilation has to be analyzed.
        /// </summary>
        public static CodeCheckResult[] TryCompute(IncrementalBase b, SyntaxTree newTree, Compilation compilation, CancellationToken cancellationToken)
        {
            if (b == null || b.Results == null || b.Tree == null || b.Depth >= MaxIncrementalDepth) return null;

            var oldText = b.Tree.GetText(cancellationToken);
            var newText = newTree.GetText(cancellationToken);
            var oldChange = new TextSpan(b.Start, b.Removed);
            var newChange = new TextSpan(b.Start, b.Inserted);
            if (oldChange.End > oldText.Length || newChange.End > newText.Length) return null;

            // Directives (#if, #region, ...) can change how everything after them parses.
            if (oldText.ToString(oldChange).IndexOf('#') >= 0 || newText.ToString(newChange).IndexOf('#') >= 0) return null;

            var oldRoot = b.Tree.GetRoot(cancellationToken);
            var newRoot = newTree.GetRoot(cancellationToken);
            var oldMember = FindEditedMember(oldRoot, oldChange, out var oldBody);
            var newMember = FindEditedMember(newRoot, newChange, out var newBody);
            if (oldMember == null || newMember == null || oldMember.RawKind != newMember.RawKind) return null;

            var delta = b.Inserted - b.Removed;
            // The text outside the bodies is identical, so the member boundaries must line up exactly; otherwise the
            // edit changed the structure (e.g. typed a closing brace) and the parse around it differs.
            if (oldBody.Start != newBody.Start || oldBody.End + delta != newBody.End) return null;
            var oldSpan = oldMember.FullSpan;
            var newSpan = newMember.FullSpan;
            if (oldSpan.Start != newSpan.Start || oldSpan.End + delta != newSpan.End) return null;

            if (UsesNonPublicField(oldRoot, oldMember, newRoot, newMember)) return null;

            var kept = new List<CodeCheckResult>(b.Results.Length);
            foreach (var r in b.Results)
            {
                // Empty spans at the member's edges count as inside: the fresh analysis below reports those.
                if (r.OffsetTo <= oldSpan.Start && r.OffsetFrom < oldSpan.Start)
                {
                    kept.Add(r);
                }
                else if (r.OffsetFrom > oldSpan.End || (r.OffsetFrom == oldSpan.End && r.OffsetTo > r.OffsetFrom))
                {
                    kept.Add(Shift(r, delta));
                }
                else if (r.OffsetFrom < oldSpan.Start || r.OffsetTo > oldSpan.End)
                {
                    return null; // spans across the member boundary; can't be carried over safely
                }
                // else: inside the edited member, re-analyzed below
            }

            var model = compilation.GetSemanticModel(newTree);
            var fresh = model.GetDeclarationDiagnostics(newSpan, cancellationToken)
                .Concat(model.GetMethodBodyDiagnostics(newSpan, cancellationToken))
                .Where(d => d.Location.IsInSource && newSpan.Contains(d.Location.SourceSpan));
            kept.AddRange(Map(fresh, newText));
            return kept.ToArray();
        }

        private static CodeCheckResult Shift(CodeCheckResult r, int delta) => new CodeCheckResult
        {
            Id = r.Id,
            Keyword = r.Keyword,
            Message = r.Message,
            OffsetFrom = r.OffsetFrom + delta,
            OffsetTo = r.OffsetTo + delta,
            Severity = r.Severity,
            SeverityNumeric = r.SeverityNumeric
        };

        /// <summary>
        /// The member whose body strictly contains <paramref name="change"/> (accessors map to their property), and the
        /// inner span of that body.
        /// </summary>
        private static SyntaxNode FindEditedMember(SyntaxNode root, TextSpan change, out TextSpan body)
        {
            body = default;
            var token = root.FindToken(change.Start);
            for (var node = token.Parent; node != null; node = node.Parent)
            {
                // C#: block bodies of methods, constructors, operators, destructors and accessors.
                if (node is CS.BlockSyntax block && (block.Parent is CS.BaseMethodDeclarationSyntax || block.Parent is CS.AccessorDeclarationSyntax))
                {
                    if (block.OpenBraceToken.IsMissing || block.CloseBraceToken.IsMissing) return null;
                    var inner = TextSpan.FromBounds(block.OpenBraceToken.Span.End, block.CloseBraceToken.SpanStart);
                    if (change.Start < inner.Start || change.End > inner.End) return null;
                    body = inner;
                    var member = block.Parent is CS.AccessorDeclarationSyntax ? block.Parent.Parent?.Parent : block.Parent;
                    return member is CS.MemberDeclarationSyntax ? member : null;
                }

                // VB: Sub/Function/constructor/operator/accessor blocks.
                if (node is VB.MethodBlockBaseSyntax vbBlock)
                {
                    if (vbBlock.EndBlockStatement.IsMissing || vbBlock.EndBlockStatement.BlockKeyword.IsMissing) return null;
                    var inner = TextSpan.FromBounds(vbBlock.BlockStatement.FullSpan.End, vbBlock.EndBlockStatement.FullSpan.Start);
                    if (change.Start < inner.Start || change.End > inner.End) return null;
                    body = inner;
                    return vbBlock is VB.AccessorBlockSyntax ? vbBlock.Parent : vbBlock;
                }

                if (node is CS.MemberDeclarationSyntax || node is VB.TypeBlockSyntax || node is VB.NamespaceBlockSyntax) return null;
            }
            return null;
        }

        /// <summary>
        /// True when the old or new member mentions a non-public field or event. Whether such a field is read or
        /// assigned anywhere decides the compiler's "never used" / "never assigned" warnings (CS0169, CS0414, CS0649,
        /// CS0067), which are reported on the field, outside the edited member, so the whole file is re-analyzed.
        /// </summary>
        private static bool UsesNonPublicField(SyntaxNode oldRoot, SyntaxNode oldMember, SyntaxNode newRoot, SyntaxNode newMember)
        {
            if (newRoot.Language != LanguageNames.CSharp) return false; // VB has no unused-field warnings
            var names = NonPublicFieldNames(newRoot);
            if (names.Count == 0) return false;
            return MentionsAny(oldMember, names) || MentionsAny(newMember, names);
        }

        private static bool MentionsAny(SyntaxNode member, HashSet<string> names)
        {
            foreach (var token in member.DescendantTokens())
            {
                if (token.RawKind == (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.IdentifierToken && names.Contains(token.ValueText)) return true;
            }
            return false;
        }

        private static HashSet<string> NonPublicFieldNames(SyntaxNode root)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            // Only walk declarations, not member bodies: cheap even for very large files.
            foreach (var node in root.DescendantNodes(n => n is CS.CompilationUnitSyntax || n is CS.BaseNamespaceDeclarationSyntax || n is CS.TypeDeclarationSyntax))
            {
                if (node is CS.BaseFieldDeclarationSyntax field &&
                    !field.Modifiers.Any(m => m.RawKind == (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.PublicKeyword || m.RawKind == (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.ProtectedKeyword))
                {
                    foreach (var v in field.Declaration.Variables) names.Add(v.Identifier.ValueText);
                }
            }
            return names;
        }
    }
}
