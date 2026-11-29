namespace MonacoRoslynCompletionProvider.Api
{
    public class TabCompletionRequest : IRequestWithPosition
    {
        public TabCompletionRequest()
        { }

        public TabCompletionRequest(string code, int position, string[] assemblies) 
        {
            this.Code = code;
            this.Position = position;
            this.Assemblies = assemblies;
        }

        public virtual string Code { get; set; }

        public virtual int Position { get; set; }

        public virtual string[] Assemblies { get; set; }

        /// <summary>"csharp" (default) or "vb". Monaco language ids and Roslyn language names are both accepted.</summary>
        public virtual string Language { get; set; }

        /// <summary>
        /// The character that triggered completion (LSP <c>CompletionContext.triggerCharacter</c>), or null when the user
        /// invoked completion explicitly. When set, the server asks Roslyn whether that character should open the list
        /// (e.g. "." always does, a space only after "new") and returns nothing otherwise.
        /// </summary>
        public virtual string TriggerCharacter { get; set; }

    }
}
