namespace MonacoRoslynCompletionProvider.Api
{
    public interface IRequestWithCode : IRequest
    {
        string Code { get; }
        string[] Assemblies { get; }

        /// <summary>"csharp" (default) or "vb".</summary>
        string Language => null;
    }
}
