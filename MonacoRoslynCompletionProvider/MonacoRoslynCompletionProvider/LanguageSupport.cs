using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.VisualBasic;
using System;

namespace MonacoRoslynCompletionProvider
{
    /// <summary>
    /// Maps the language id sent by the editor to Roslyn and holds the per-language project settings.
    /// </summary>
    public static class LanguageSupport
    {
        /// <summary>
        /// Normalizes a language id ("csharp", "cs", "c#", "vb", "vbnet", "visualbasic", or a Roslyn language name) to
        /// <see cref="LanguageNames.CSharp"/> or <see cref="LanguageNames.VisualBasic"/>. Null or empty means C#.
        /// </summary>
        public static string Normalize(string language)
        {
            if (string.IsNullOrWhiteSpace(language)) return LanguageNames.CSharp;
            switch (language.Trim().ToLowerInvariant())
            {
                case "csharp":
                case "cs":
                case "c#":
                    return LanguageNames.CSharp;
                case "vb":
                case "vbnet":
                case "vb.net":
                case "visualbasic":
                case "visual basic":
                    return LanguageNames.VisualBasic;
                default:
                    throw new ArgumentException($"Unsupported language '{language}'. Use \"csharp\" or \"vb\".", nameof(language));
            }
        }

        public static bool IsVisualBasic(string languageName) => languageName == LanguageNames.VisualBasic;

        internal static string FileName(string languageName) => IsVisualBasic(languageName) ? "MyFile.vb" : "MyFile.cs";

        /// <summary>Markdown code fence language for hover text.</summary>
        internal static string MarkdownFence(string languageName) => IsVisualBasic(languageName) ? "vb" : "csharp";

        internal static ParseOptions ParseOptions(string languageName) => IsVisualBasic(languageName)
            ? new VisualBasicParseOptions(Microsoft.CodeAnalysis.VisualBasic.LanguageVersion.Latest, DocumentationMode.Parse)
            // Parse (not Diagnose): doc comments are still available for hover/signature help, but the editor isn't
            // flooded with CS1591 "Missing XML comment" warnings on every public member.
            : new CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.Latest, DocumentationMode.Parse);

        internal static CompilationOptions CompilationOptions(string languageName) => IsVisualBasic(languageName)
            // Same project-level imports a new VB class library gets, so "Console.WriteLine" and LINQ work out of the box.
            ? new VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                globalImports: GlobalImport.Parse("Microsoft.VisualBasic", "System", "System.Collections", "System.Collections.Generic",
                    "System.Diagnostics", "System.Linq", "System.Threading.Tasks"),
                optionStrict: OptionStrict.Off, optionInfer: true, optionExplicit: true)
            : new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);

        /// <summary>True when <paramref name="name"/> is a valid identifier in the given language.</summary>
        public static bool IsValidIdentifier(string name, string languageName)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (IsVisualBasic(languageName))
            {
                // [Name] escapes a keyword in VB.
                var identifier = name.Length > 2 && name[0] == '[' && name[^1] == ']' ? name.Substring(1, name.Length - 2) : name;
                return Microsoft.CodeAnalysis.VisualBasic.SyntaxFacts.IsValidIdentifier(identifier);
            }
            var csIdentifier = name[0] == '@' ? name.Substring(1) : name;
            return Microsoft.CodeAnalysis.CSharp.SyntaxFacts.IsValidIdentifier(csIdentifier);
        }
    }
}
