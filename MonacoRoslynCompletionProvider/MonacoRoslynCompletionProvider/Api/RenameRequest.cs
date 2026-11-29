namespace MonacoRoslynCompletionProvider.Api
{
    public class RenameRequest : IRequestWithPosition
    {
        public RenameRequest() { }

        public string Code { get; set; }
        public int Position { get; set; }
        public string NewName { get; set; }
        public string[] Assemblies { get; set; }

        /// <summary>"csharp" (default) or "vb". Monaco language ids and Roslyn language names are both accepted.</summary>
        public virtual string Language { get; set; }
    }
}
