using System;

namespace MonacoRoslynCompletionProvider.Api
{
    public class CodeFormatRequest : IRequestWithCode
    {
        public string Code { get; set; }
        public string[] Assemblies { get; set; }

        /// <summary>"csharp" (default) or "vb". Monaco language ids and Roslyn language names are both accepted.</summary>
        public virtual string Language { get; set; }
        public int Start { get; set; }
        public int End { get; set; }
    }
}
