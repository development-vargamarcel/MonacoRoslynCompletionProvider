namespace MonacoRoslynCompletionProvider.Api
{
    public class SignatureHelpRequest : IRequestWithPosition
    {
        public SignatureHelpRequest()
        { }

        public SignatureHelpRequest(string code, int position, string[] assemblies) 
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
    }
}
