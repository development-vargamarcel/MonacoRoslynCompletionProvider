namespace MonacoRoslynCompletionProvider.Api
{
    public class CodeCheckRequest : IRequestWithCode
    {
        public CodeCheckRequest()
        { }

        public CodeCheckRequest(string code, string[] assemblies)
        {
            this.Code = code;
            this.Assemblies = assemblies;
        }

        public virtual string Code { get; set; }

        public virtual string[] Assemblies { get; set; }

        /// <summary>"csharp" (default) or "vb". Monaco language ids and Roslyn language names are both accepted.</summary>
        public virtual string Language { get; set; }
    }
}
