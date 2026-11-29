using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MonacoRoslynCompletionProvider;
using MonacoRoslynCompletionProvider.Api;

namespace Tests
{
    [TestClass]
    public class RobustnessTests
    {
        private const string RenameCode = @"using System;
class Program
{
    private int _counter = 1;
    static void Main()
    {
        Console.WriteLine(new Program()._counter);
    }
}";

        private CompletionService _service;

        [TestInitialize]
        public void Setup() => _service = new CompletionService(NullLogger<CompletionService>.Instance);

        [TestCleanup]
        public void Cleanup() => _service.Dispose();

        private static string Apply(string code, CodeActionChange[] changes)
        {
            foreach (var change in changes.OrderByDescending(c => c.OffsetFrom))
            {
                code = code.Substring(0, change.OffsetFrom) + change.NewText + code.Substring(change.OffsetTo);
            }
            return code;
        }

        [TestMethod]
        public async Task Rename_SourceSymbol_RenamesAllReferences()
        {
            var request = new RenameRequest { Code = RenameCode, Position = RenameCode.IndexOf("_counter"), NewName = "_total" };
            var result = await _service.GetRename(request);

            Assert.IsNotNull(result);
            var renamed = Apply(RenameCode, result.ChangesInDocument);
            Assert.AreEqual(RenameCode.Replace("_counter", "_total"), renamed);
        }

        [TestMethod]
        public async Task Rename_SymbolFromReferencedAssembly_ReturnsNull()
        {
            // Used to throw "Symbol "Console" is not from source." and surface as HTTP 500.
            var request = new RenameRequest { Code = RenameCode, Position = RenameCode.IndexOf("Console"), NewName = "Foo" };
            Assert.IsNull(await _service.GetRename(request));
        }

        [DataTestMethod]
        [DataRow("")]
        [DataRow(null)]
        [DataRow("1abc")]
        [DataRow("a b")]
        [DataRow("x;y")]
        public async Task Rename_InvalidIdentifier_Throws(string newName)
        {
            var request = new RenameRequest { Code = RenameCode, Position = RenameCode.IndexOf("_counter"), NewName = newName };
            await Assert.ThrowsExceptionAsync<ArgumentException>(() => _service.GetRename(request));
        }

        [TestMethod]
        public async Task Rename_VerbatimKeywordIdentifier_IsAllowed()
        {
            var request = new RenameRequest { Code = RenameCode, Position = RenameCode.IndexOf("_counter"), NewName = "@class" };
            var result = await _service.GetRename(request);
            Assert.IsNotNull(result);
            Assert.AreEqual(RenameCode.Replace("_counter", "@class"), Apply(RenameCode, result.ChangesInDocument));
        }

        [DataTestMethod]
        [DataRow(5, 2)]
        [DataRow(-1, 3)]
        [DataRow(3, -1)]
        public async Task Format_InvalidRange_ThrowsArgumentOutOfRange(int start, int end)
        {
            var request = new CodeFormatRequest { Code = RenameCode, Start = start, End = end };
            await Assert.ThrowsExceptionAsync<ArgumentOutOfRangeException>(() => _service.GetCodeFormatting(request));
        }

        [TestMethod]
        public async Task Format_RangePastEndOfDocument_IsClamped()
        {
            var code = "class A{void M(){int x=1;}}";
            var request = new CodeFormatRequest { Code = code, Start = 0, End = 10_000 };
            var result = await _service.GetCodeFormatting(request);
            Assert.IsTrue(result[0].ChangesInDocument.Length > 0);
        }

        [TestMethod]
        public async Task CodeCheck_DoesNotReportMissingXmlComments()
        {
            var code = "public class A { public void M() { } }";
            var results = await _service.GetCodeCheckResults(new CodeCheckRequest { Code = code });
            Assert.IsFalse(results.Any(r => r.Id == "CS1591"), string.Join(", ", results.Select(r => r.Id)));
        }

        [TestMethod]
        public async Task CancelledToken_IsHonoured()
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var request = new CodeCheckRequest { Code = RenameCode };
            await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => _service.GetCodeCheckResults(request, cts.Token));
        }

        [TestMethod]
        public async Task SignatureHelp_InStaticMethod_OnlyOffersStaticOverloads()
        {
            var code = @"class C
{
    static void Foo(int a) { }
    void Foo(string s) { }
    static void Main()
    {
        Foo(
    }
}";
            var request = new SignatureHelpRequest { Code = code, Position = code.IndexOf("Foo(\n") + 4 };
            var result = await _service.GetSignatureHelp(request);

            Assert.IsNotNull(result);
            Assert.AreEqual(1, result.Signatures.Length, string.Join(" | ", result.Signatures.Select(s => s.Label)));
            StringAssert.Contains(result.Signatures[0].Label, "int a");
        }

        [TestMethod]
        public async Task SignatureHelp_InInstanceMethod_OffersAllOverloads()
        {
            var code = @"class C
{
    static void Foo(int a) { }
    void Foo(string s) { }
    void Bar()
    {
        Foo(
    }
}";
            var request = new SignatureHelpRequest { Code = code, Position = code.IndexOf("Foo(\n") + 4 };
            var result = await _service.GetSignatureHelp(request);

            Assert.IsNotNull(result);
            Assert.AreEqual(2, result.Signatures.Length);
        }

        [TestMethod]
        public async Task Hover_OnCallWithWrongArguments_StillShowsMethod()
        {
            var code = @"class C
{
    static void Foo(int a) { }
    static void Main() { Foo(""text"", 2); }
}";
            var request = new HoverInfoRequest { Code = code, Position = code.LastIndexOf("Foo") };
            var result = await _service.GetHoverInformation(request);
            Assert.IsNotNull(result);
            StringAssert.Contains(result.Information, "Foo(int a)");
        }

        [TestMethod]
        [TestCategory("Stress")]
        [Timeout(120_000)]
        public async Task Stress_ConcurrentMixedRequests_AllSucceedAndAreConsistent()
        {
            const string template = @"using System;
using System.Collections.Generic;
class Program_ID
{
    static void S(int a, string b) { }
    static void Main()
    {
        var list = new List<int>();
        S(1, ""x"");
        Console.
    }
}";
            const int total = 400;
            var results = await Task.WhenAll(Enumerable.Range(0, total).Select(i => Task.Run(async () =>
            {
                var code = template.Replace("_ID", i.ToString("D4")); // every request gets a distinct document of equal length
                switch (i % 4)
                {
                    case 0:
                        var completions = await _service.GetTabCompletion(new TabCompletionRequest(code, code.IndexOf("Console.") + 8, null));
                        return completions.Any(c => c.Suggestion == "WriteLine") ? "ok" : $"completion {i}: {completions.Length} items";
                    case 1:
                        var check = await _service.GetCodeCheckResults(new CodeCheckRequest { Code = code });
                        return check.Any(c => c.Severity == CodeCheckSeverity.Error) ? "ok" : $"codeCheck {i}: no error";
                    case 2:
                        var hover = await _service.GetHoverInformation(new HoverInfoRequest { Code = code, Position = code.IndexOf("List") });
                        return hover?.Information?.Contains("List") == true ? "ok" : $"hover {i}: {hover?.Information}";
                    default:
                        var sig = await _service.GetSignatureHelp(new SignatureHelpRequest { Code = code, Position = code.IndexOf("S(1") + 2 });
                        return sig?.Signatures.Length == 1 ? "ok" : $"signature {i}: {sig?.Signatures.Length}";
                }
            })));

            var failures = results.Where(r => r != "ok").ToArray();
            Assert.AreEqual(0, failures.Length, string.Join(Environment.NewLine, failures.Take(10)));
        }

        [TestMethod]
        [TestCategory("Stress")]
        [Timeout(120_000)]
        public async Task Stress_LargeDocument_IsHandled()
        {
            var sb = new StringBuilder("using System;\npublic class Big\n{\n");
            for (int i = 0; i < 5_000; i++)
            {
                sb.Append($"    public int M{i}(int a) {{ return a + {i}; }}\n");
            }
            sb.Append("    void Z() { this. }\n}\n");
            var code = sb.ToString(); // ~230 KB

            var completions = await _service.GetTabCompletion(new TabCompletionRequest(code, code.IndexOf("this.") + 5, null));
            Assert.IsTrue(completions.Any(c => c.Suggestion == "M4999"));

            var check = await _service.GetCodeCheckResults(new CodeCheckRequest { Code = code });
            Assert.IsTrue(check.Any(c => c.Severity == CodeCheckSeverity.Error)); // "this." is incomplete
            Assert.IsTrue(check.Length < 10, $"Expected only the syntax errors, got {check.Length} diagnostics");

            var hover = await _service.GetHoverInformation(new HoverInfoRequest { Code = code, Position = code.IndexOf("M2500") });
            StringAssert.Contains(hover.Information, "M2500");
        }

        [TestMethod]
        [TestCategory("Stress")]
        [Timeout(120_000)]
        public async Task Stress_ColdCacheRace_CreatesWorkingWorkspace()
        {
            // Many simultaneous first requests for the same (new) assembly set must all succeed.
            var assemblies = new[] { typeof(object).Assembly.Location };
            var code = "class A { void M() { System.Console. } }";
            var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() =>
                _service.GetTabCompletion(new TabCompletionRequest(code, code.IndexOf("Console.") + 8, assemblies)))));
            Assert.IsTrue(results.All(r => r.Any(c => c.Suggestion == "WriteLine")));
        }
    }
}
