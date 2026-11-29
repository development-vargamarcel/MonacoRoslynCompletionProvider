namespace MonacoRoslynCompletionProvider.Api
{
    public class TabCompletionResult : IResponse
    {
        public TabCompletionResult() { }

        public virtual string Suggestion { get; set; }

        public virtual string Description { get; set; }

        public virtual string Tag { get; set; }

        /// <summary>Roslyn's sort key; lets the editor keep Roslyn's ordering (LSP <c>sortText</c>).</summary>
        public virtual string SortText { get; set; }

        /// <summary>Text the editor should filter on (LSP <c>filterText</c>), when it differs from <see cref="Suggestion"/>.</summary>
        public virtual string FilterText { get; set; }

        /// <summary>Start offset of the text the suggestion replaces (Roslyn's completion span).</summary>
        public virtual int? OffsetFrom { get; set; }

        /// <summary>End offset of the text the suggestion replaces.</summary>
        public virtual int? OffsetTo { get; set; }

        /// <summary>Extra text shown after the label, e.g. the namespace of an unimported type.</summary>
        public virtual string InlineDescription { get; set; }

        /// <summary>True when Roslyn would preselect this item.</summary>
        public virtual bool Preselect { get; set; }
    }
}
