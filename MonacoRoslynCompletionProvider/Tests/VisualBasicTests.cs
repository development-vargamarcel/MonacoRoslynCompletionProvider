using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MonacoRoslynCompletionProvider;
using MonacoRoslynCompletionProvider.Api;

namespace Tests
{
    [TestClass]
    public class VisualBasicTests
    {
        private const string Code = @"Imports System

Public Class Greeter
    ''' <summary>Says hello.</summary>
    Public Function Greet(name As String, Optional times As Integer = 1) As String
        Return String.Concat(Enumerable.Repeat(""Hello "" & name, times))
    End Function

    Public Sub Run()
        Dim message = Greet(""World"")
        Console.WriteLine(message)
    End Sub
End Class
";

        private CompletionService _service;

        [TestInitialize]
        public void Setup() => _service = new CompletionService(NullLogger<CompletionService>.Instance);

        [TestCleanup]
        public void Cleanup() => _service.Dispose();

        [TestMethod]
        public async Task CodeCheck_ValidVb_HasNoErrors()
        {
            var results = await _service.GetCodeCheckResults(new CodeCheckRequest(Code, null) { Language = "vb" });
            Assert.AreEqual(0, results.Count(r => r.Severity == CodeCheckSeverity.Error), string.Join("\n", results.Select(r => r.Id + " " + r.Message)));
        }

        [TestMethod]
        public async Task CodeCheck_VbError_IsReported()
        {
            var bad = Code.Replace("Console.WriteLine(message)", "Console.WriteLin(message)");
            var results = await _service.GetCodeCheckResults(new CodeCheckRequest(bad, null) { Language = "vb" });
            Assert.IsTrue(results.Any(r => r.Id == "BC30456" && r.Keyword.Contains("WriteLin")), string.Join("\n", results.Select(r => r.Id + " " + r.Message)));
        }

        [TestMethod]
        public async Task CodeCheck_VbIncrementalEdits_MatchFreshService()
        {
            var code = Code;
            for (int i = 0; i < 5; i++)
            {
                code = code.Replace("Console.WriteLine(message)", "Console.WriteLine(message)\n        Dim x" + i + " As Integer = undefined" + i);
                var incremental = await _service.GetCodeCheckResults(new CodeCheckRequest(code, null) { Language = "vb" });
                using var fresh = new CompletionService(NullLogger<CompletionService>.Instance);
                var expected = await fresh.GetCodeCheckResults(new CodeCheckRequest(code, null) { Language = "vb" });
                CollectionAssert.AreEquivalent(
                    expected.Select(r => $"{r.Id}@{r.OffsetFrom}-{r.OffsetTo}").ToArray(),
                    incremental.Select(r => $"{r.Id}@{r.OffsetFrom}-{r.OffsetTo}").ToArray());
            }
        }

        [TestMethod]
        public async Task Completion_AfterDot_OffersMembers()
        {
            var code = Code.Replace("Console.WriteLine(message)", "Console.");
            var pos = code.IndexOf("Console.", StringComparison.Ordinal) + 8;
            var items = await _service.GetTabCompletion(new TabCompletionRequest(code, pos, null) { Language = "vb" });
            Assert.IsTrue(items.Any(i => i.Suggestion == "WriteLine"), string.Join(", ", items.Take(20).Select(i => i.Suggestion)));
        }

        [TestMethod]
        public async Task Hover_OnFunction_ShowsVbSignatureAndDocs()
        {
            var pos = Code.IndexOf("Greet(\"World\")", StringComparison.Ordinal) + 1;
            var hover = await _service.GetHoverInformation(new HoverInfoRequest(Code, pos, null) { Language = "vb" });
            Assert.IsNotNull(hover);
            StringAssert.Contains(hover.Information, "```vb");
            StringAssert.Contains(hover.Information, "Greet");
            StringAssert.Contains(hover.Information, "Says hello.");
        }

        [TestMethod]
        public async Task SignatureHelp_InsideCall_ShowsParameters()
        {
            var code = Code.Replace("Greet(\"World\")", "Greet(\"World\", ");
            var pos = code.IndexOf("Greet(\"World\", ", StringComparison.Ordinal) + "Greet(\"World\", ".Length;
            var help = await _service.GetSignatureHelp(new SignatureHelpRequest(code, pos, null) { Language = "vb" });
            Assert.IsNotNull(help);
            Assert.IsTrue(help.Signatures.Any(s => s.Label.Contains("Greet")));
            Assert.AreEqual(1, help.ActiveParameter);
        }

        [TestMethod]
        public async Task SignatureHelp_ObjectCreation_ShowsConstructors()
        {
            var code = Code.Replace("Dim message = Greet(\"World\")", "Dim sb = New System.Text.StringBuilder(");
            var pos = code.IndexOf("StringBuilder(", StringComparison.Ordinal) + "StringBuilder(".Length;
            var help = await _service.GetSignatureHelp(new SignatureHelpRequest(code, pos, null) { Language = "vb" });
            Assert.IsNotNull(help);
            Assert.IsTrue(help.Signatures.Length > 1, "StringBuilder has several constructors");
        }

        [TestMethod]
        public async Task Rename_VbFunction_RenamesCallSites()
        {
            var pos = Code.IndexOf("Greet(name", StringComparison.Ordinal);
            var result = await _service.GetRename(new RenameRequest { Code = Code, Position = pos, NewName = "SayHello", Language = "vb" });
            Assert.IsNotNull(result);
            Assert.AreEqual(2, result.ChangesInDocument.Length);
        }

        [TestMethod]
        public async Task Rename_VbIdentifierRules_AreUsed()
        {
            var pos = Code.IndexOf("Greet(name", StringComparison.Ordinal);
            // Valid in VB (escaped keyword), invalid in C#.
            Assert.IsNotNull(await _service.GetRename(new RenameRequest { Code = Code, Position = pos, NewName = "[Function]", Language = "vb" }));
            await Assert.ThrowsExceptionAsync<ArgumentException>(() =>
                _service.GetRename(new RenameRequest { Code = Code, Position = pos, NewName = "@x", Language = "vb" }));
        }

        [TestMethod]
        public async Task Format_Vb_FixesIndentation()
        {
            const string messy = "Public Class A\nPublic Sub B()\nDim x = 1\nEnd Sub\nEnd Class\n";
            var result = await _service.GetCodeFormatting(new CodeFormatRequest { Code = messy, Language = "vb" });
            Assert.IsTrue(result[0].ChangesInDocument.Length > 0);
        }

        [TestMethod]
        public async Task GoToDefinition_Vb_FindsDeclaration()
        {
            var pos = Code.IndexOf("Greet(\"World\")", StringComparison.Ordinal);
            var result = await _service.GetGoToDefinition(new GoToDefinitionRequest { Code = Code, Position = pos, Language = "vb" });
            Assert.AreEqual(1, result.Definitions.Length);
            Assert.AreEqual(Code.IndexOf("Greet(name", StringComparison.Ordinal), result.Definitions[0].OffsetFrom);
        }
    }
}
