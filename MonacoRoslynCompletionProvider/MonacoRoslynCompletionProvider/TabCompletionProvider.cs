using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Completion;
using MonacoRoslynCompletionProvider.Api;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MonacoRoslynCompletionProvider
{
    /// <summary>
    /// Provides tab completion results for a given document and position.
    /// </summary>
    internal class TabCompletionProvider
    {
        public static Task<TabCompletionResult[]> Provide(Document document, int position, CancellationToken cancellationToken)
            => Provide(document, position, null, null, cancellationToken);

        internal static async Task<TabCompletionResult[]> Provide(Document document, int position, string triggerCharacter, DocumentSnapshot snapshot, CancellationToken cancellationToken)
        {
            var completionService = Microsoft.CodeAnalysis.Completion.CompletionService.GetService(document);
            if (completionService == null)
            {
                return Array.Empty<TabCompletionResult>();
            }

            var trigger = await GetTriggerAsync(completionService, document, position, triggerCharacter, cancellationToken);
            if (trigger == null)
            {
                // e.g. a space that doesn't follow "new": Roslyn would not open the list, so don't send ~1000 items.
                return Array.Empty<TabCompletionResult>();
            }

            var results = await GetCompletionsAsync(completionService, document, position, trigger.Value, snapshot, cancellationToken);

            if (results == null)
            {
                return Array.Empty<TabCompletionResult>();
            }

            var items = results.ItemsList;
            var result = new TabCompletionResult[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                result[i] = new TabCompletionResult
                {
                    Suggestion = item.DisplayText,
                    Description = null, // Defer loading to resolve
                    Tag = item.Tags.FirstOrDefault(),
                    SortText = item.SortText,
                    FilterText = item.FilterText == item.DisplayText ? null : item.FilterText,
                    OffsetFrom = item.Span.Start,
                    OffsetTo = item.Span.End,
                    InlineDescription = string.IsNullOrEmpty(item.InlineDescription) ? null : item.InlineDescription,
                    Preselect = item.Rules.MatchPriority == MatchPriority.Preselect
                };
            }
            return result;
        }

        public static Task<TabCompletionResult> ProvideDescription(Document document, int position, string suggestion, CancellationToken cancellationToken)
            => ProvideDescription(document, position, suggestion, null, null, cancellationToken);

        internal static async Task<TabCompletionResult> ProvideDescription(Document document, int position, string suggestion, string triggerCharacter, DocumentSnapshot snapshot, CancellationToken cancellationToken)
        {
            var completionService = Microsoft.CodeAnalysis.Completion.CompletionService.GetService(document);
            if (completionService == null) return null;

            // Resolve looks the item up in the list computed for the completion request (cached on the snapshot), so
            // it costs one description lookup instead of a whole new completion pass. The trigger is ignored here:
            // the item exists in the invoke list too, which is what the editor has after the user keeps typing.
            var trigger = triggerCharacter is { Length: 1 } ? CompletionTrigger.CreateInsertionTrigger(triggerCharacter[0]) : CompletionTrigger.Invoke;
            var results = await GetCompletionsAsync(completionService, document, position, trigger, snapshot, cancellationToken);
            var item = results?.ItemsList.FirstOrDefault(i => i.DisplayText == suggestion);
            if (item == null && trigger.Kind != CompletionTriggerKind.Invoke)
            {
                results = await GetCompletionsAsync(completionService, document, position, CompletionTrigger.Invoke, snapshot, cancellationToken);
                item = results?.ItemsList.FirstOrDefault(i => i.DisplayText == suggestion);
            }
            if (item == null) return null;

            var description = await completionService.GetDescriptionAsync(document, item, cancellationToken);

            return new TabCompletionResult
            {
                Suggestion = item.DisplayText,
                Description = description.Text,
                Tag = item.Tags.FirstOrDefault(),
                SortText = item.SortText,
                FilterText = item.FilterText == item.DisplayText ? null : item.FilterText,
                OffsetFrom = item.Span.Start,
                OffsetTo = item.Span.End,
                InlineDescription = string.IsNullOrEmpty(item.InlineDescription) ? null : item.InlineDescription,
                Preselect = item.Rules.MatchPriority == MatchPriority.Preselect
            };
        }

        private static Task<CompletionList> GetCompletionsAsync(Microsoft.CodeAnalysis.Completion.CompletionService service, Document document, int position, CompletionTrigger trigger, DocumentSnapshot snapshot, CancellationToken cancellationToken)
        {
            return snapshot != null
                ? snapshot.GetCompletionsAsync(service, position, trigger, cancellationToken)
                : service.GetCompletionsAsync(document, position, trigger, cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Maps the LSP-style trigger character to a Roslyn trigger; null when Roslyn says the character should not
        /// open the completion list.
        /// </summary>
        private static async Task<CompletionTrigger?> GetTriggerAsync(Microsoft.CodeAnalysis.Completion.CompletionService service, Document document, int position, string triggerCharacter, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(triggerCharacter) || triggerCharacter.Length != 1)
            {
                return CompletionTrigger.Invoke;
            }

            var trigger = CompletionTrigger.CreateInsertionTrigger(triggerCharacter[0]);
            var text = await document.GetTextAsync(cancellationToken);
            return service.ShouldTriggerCompletion(text, position, trigger) ? trigger : null;
        }
    }
}
