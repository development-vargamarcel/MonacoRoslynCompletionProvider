using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MonacoRoslynCompletionProvider;
using MonacoRoslynCompletionProvider.Api;

namespace Tests
{
    [TestClass]
    public class CachingAndSecurityTests
    {
        private static readonly string RuntimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);

        private static CompletionService NewService(CompletionServiceOptions options = null) =>
            new CompletionService(NullLogger<CompletionService>.Instance, options);

        private const string Sample = @"using System;
using System.Collections.Generic;
using System.Linq;

namespace Demo
{
    public class Counter
    {
        private int _count;
        private readonly List<string> _names = new List<string>();

        public int Add(int value)
        {
            _count += value;
            return _count;
        }

        public string Describe()
        {
            var parts = _names.Where(n => n.Length > 0).ToList();
            return string.Join("","", parts) + _count;
        }

        public int Value { get { return _count; } }
    }

    public class Program
    {
        public static void Main()
        {
            var c = new Counter();
            Console.WriteLine(c.Add(1));
            Console.WriteLine(c.Describe());
        }
    }
}
";

        /// <summary>Diagnostics computed from scratch, for comparison with the cached/incremental path.</summary>
        private static string[] FullDiagnostics(string code)
        {
            var tree = CSharpSyntaxTree.ParseText(code, new CSharpParseOptions(LanguageVersion.Latest, DocumentationMode.Parse), "MyFile.cs");
            var compilation = CSharpCompilation.Create("Full", new[] { tree }, MetadataReferenceProvider.GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            return compilation.GetDiagnostics().Select(d => Key(d.Id, d.Location.SourceSpan.Start, d.Location.SourceSpan.End, d.GetMessage())).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        }

        private static string Key(string id, int from, int to, string message) => $"{id}@{from}-{to}:{message}";

        // Whole-file hints that incremental passes carry over until the next periodic full pass (see MaxIncrementalDepth).
        private static readonly string[] WholeFileHints = { "CS8019" };

        private static string[] Keys(CodeCheckResult[] results) =>
            results.Where(r => !WholeFileHints.Contains(r.Id)).Select(r => Key(r.Id, r.OffsetFrom, r.OffsetTo, r.Message)).OrderBy(x => x, StringComparer.Ordinal).ToArray();

        [DataTestMethod]
        [DataRow(12345)]
        [DataRow(1)]
        [DataRow(2)]
        [DataRow(3)]
        [DataRow(4)]
        [TestCategory("Stress")]
        [Timeout(300000)]
        public async Task IncrementalDiagnostics_MatchFullCompilation_UnderRandomEdits(int seed)
        {
            // Random edits, mostly inside method bodies (the incremental path) but also in declarations, braces,
            // field names and directives (the fallback paths). After every edit the service must report exactly what
            // a fresh compilation reports.
            using var service = NewService();
            var random = new Random(seed);
            var fragments = new[] { "x", "_count", "_names", ";", "}", "{", "(", ")", "var y = 1;", "return 0;", " ", "\n", "Console.", "\"", "#if X\n", "int", "// c", "/*", "*/", "await ", "yield return 1;", "_count++;" };
            var code = Sample;
            var checkedEdits = 0;
            var before = GetIncrementalCount();

            for (int i = 0; i < 600; i++)
            {
                // Bias towards body positions: the inside of Add/Describe/Main.
                int pos;
                if (random.Next(4) > 0)
                {
                    var anchors = new[] { "_count += value;", "var parts", "Console.WriteLine(c.Add", "return _count;" };
                    var anchor = code.IndexOf(anchors[random.Next(anchors.Length)], StringComparison.Ordinal);
                    pos = anchor >= 0 ? Math.Min(code.Length, anchor + random.Next(0, 12)) : random.Next(code.Length + 1);
                }
                else
                {
                    pos = random.Next(code.Length + 1);
                }

                if (random.Next(3) == 0 && pos < code.Length)
                {
                    code = code.Remove(pos, Math.Min(code.Length - pos, random.Next(1, 4)));
                }
                else
                {
                    code = code.Insert(pos, fragments[random.Next(fragments.Length)]);
                }

                // Occasionally go back to a valid file so edits keep landing in well-formed bodies.
                if (random.Next(15) == 0) code = Sample;

                var actual = Keys(await service.GetCodeCheckResults(new CodeCheckRequest(code, null)));
                // Oracle: the whole compilation of the very same syntax tree the service used.
                var document = await service.GetDocumentForTestsAsync(new CodeCheckRequest(code, null));
                var expected = Keys(IncrementalDiagnostics.Map(document.SemanticModel.Compilation.GetDiagnostics(), document.SemanticModel.SyntaxTree.GetText()));
                CollectionAssert.AreEqual(expected, actual, $"Seed {seed}, edit {i} differs.\nMissing:\n{string.Join("\n", expected.Except(actual))}\nUnexpected:\n{string.Join("\n", actual.Except(expected))}\nCode:\n{code}");
                checkedEdits++;
            }

            Assert.AreEqual(600, checkedEdits);
            Assert.IsTrue(GetIncrementalCount() - before > 30, "The incremental path should have been used for many of the edits.");
        }

        [TestMethod]
        public async Task CodeCheck_ListWithLinqAndStringJoin_HasNoErrors()
        {
            // Used to report CS0012 "The type 'List<>' is defined in an assembly that is not referenced
            // (System.Collections)" because only implementation assemblies were referenced.
            using var service = NewService();
            var results = await service.GetCodeCheckResults(new CodeCheckRequest(Sample, null));
            Assert.AreEqual(0, results.Count(r => r.Severity == CodeCheckSeverity.Error), string.Join("\n", results.Select(r => r.Id + " " + r.Message)));
        }

        [TestMethod]
        public async Task CodeCheck_CommonFrameworkTypes_HaveNoErrors()
        {
            // Each of these used to fail with CS0012/CS1069/CS0103 because the assembly wasn't referenced.
            const string code = @"using System; using System.Collections.Generic; using System.Linq; using System.Text;
using System.Text.RegularExpressions; using System.Threading.Tasks; using System.Xml.Linq; using System.Data;
using System.IO; using System.Net.Http; using System.Text.Json;
class A
{
    async Task<int> M()
    {
        var d = new Dictionary<string, List<int>>();
        var h = new HashSet<int>(d.Keys.Select(k => k.Length));
        var sb = new StringBuilder(); sb.AppendJoin("","", h);
        var json = JsonSerializer.Serialize(d);
        var ok = Regex.Match(""a"", ""a"").Success;
        var x = new XDocument(new XElement(""a""));
        var t = new DataTable(); t.Columns.Add(""c"", typeof(int));
        var q = d.Values.SelectMany(v => v).GroupBy(v => v % 2).ToDictionary(g => g.Key, g => g.Count());
        await Task.Delay(1);
        using var c = new HttpClient();
        var s = await File.ReadAllTextAsync(""x"");
        var sorted = new SortedDictionary<int, int>(q); var stack = new Stack<int>(); var queue = new Queue<int>();
        return sorted.Count + stack.Count + queue.Count + string.Join("";"", new List<string> { s, json }).Length + (ok ? 1 : 0);
    }
}";
            using var service = NewService();
            var results = await service.GetCodeCheckResults(new CodeCheckRequest(code, null));
            Assert.AreEqual(0, results.Count(r => r.Severity == CodeCheckSeverity.Error), string.Join("\n", results.Select(r => r.Id + " " + r.Message)));
        }

        [TestMethod]
        public async Task IncrementalDiagnostics_RemovingLastFieldUse_ReportsUnusedField()
        {
            using var service = NewService();
            const string code = "class C { private int _f; public int M() { return _f; } }";
            Assert.AreEqual(0, (await service.GetCodeCheckResults(new CodeCheckRequest(code, null))).Count(r => r.Id == "CS0169"));
            var edited = code.Replace("return _f;", "return 0;");
            var results = await service.GetCodeCheckResults(new CodeCheckRequest(edited, null));
            Assert.AreEqual(1, results.Count(r => r.Id == "CS0169"), "CS0169 (field never used) must appear after the only use is removed.");
        }

        [TestMethod]
        public async Task IncrementalDiagnostics_ErrorMovesWithEditsBeforeIt()
        {
            using var service = NewService();
            const string code = "class C {\n void A() { int a = 1; }\n void B() { undefinedName(); }\n}";
            var first = await service.GetCodeCheckResults(new CodeCheckRequest(code, null));
            var edited = code.Replace("int a = 1;", "int a = 1; int b = 2;");
            var second = await service.GetCodeCheckResults(new CodeCheckRequest(edited, null));
            var e1 = first.Single(r => r.Id == "CS0103");
            var e2 = second.Single(r => r.Id == "CS0103");
            Assert.AreEqual(e1.OffsetFrom + " int b = 2;".Length, e2.OffsetFrom);
            Assert.AreEqual("undefinedName", e2.Keyword);
        }

        private static int GetIncrementalCount()
        {
            var type = typeof(CompletionService).Assembly.GetType("MonacoRoslynCompletionProvider.DocumentSnapshot");
            return (int)type.GetField("IncrementalCodeChecks", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null);
        }

        [TestMethod]
        public async Task Completion_SameCodeTwice_ReturnsSameResults()
        {
            using var service = NewService();
            var code = Sample.Replace("Console.WriteLine(c.Describe());", "Console.WriteLine(c.Describe()); c.");
            var pos = code.IndexOf("c.Describe()); c.", StringComparison.Ordinal) + "c.Describe()); c.".Length;
            var a = await service.GetTabCompletion(new TabCompletionRequest(code, pos, null));
            var b = await service.GetTabCompletion(new TabCompletionRequest(code, pos, null));
            CollectionAssert.AreEqual(a.Select(x => x.Suggestion).ToArray(), b.Select(x => x.Suggestion).ToArray());
            Assert.IsTrue(a.Any(x => x.Suggestion == "Describe"));
        }

        [TestMethod]
        public async Task Completion_ReturnsSortTextAndReplacementSpan()
        {
            using var service = NewService();
            const string code = "class C { void M() { System.Console.Wri } }";
            var pos = code.IndexOf("Wri", StringComparison.Ordinal) + 3;
            var items = await service.GetTabCompletion(new TabCompletionRequest(code, pos, null));
            var write = items.First(i => i.Suggestion == "WriteLine");
            Assert.IsNotNull(write.SortText);
            Assert.AreEqual(code.IndexOf("Wri", StringComparison.Ordinal), write.OffsetFrom);
            Assert.AreEqual(pos, write.OffsetTo);
        }

        [TestMethod]
        public async Task Completion_TriggerCharacterThatRoslynIgnores_ReturnsNothing()
        {
            using var service = NewService();
            const string code = "class C { void M() { int x = 1; } }";
            var pos = code.IndexOf("int x", StringComparison.Ordinal) + 4; // after "int "
            var items = await service.GetTabCompletion(new TabCompletionRequest(code, pos, null) { TriggerCharacter = " " });
            Assert.AreEqual(0, items.Length);

            const string dot = "class C { void M() { System.Console. } }";
            var dotPos = dot.IndexOf("Console.", StringComparison.Ordinal) + 8;
            var dotItems = await service.GetTabCompletion(new TabCompletionRequest(dot, dotPos, null) { TriggerCharacter = "." });
            Assert.IsTrue(dotItems.Any(i => i.Suggestion == "WriteLine"));
        }

        [TestMethod]
        public async Task Resolve_AfterCompletion_ReturnsDescription()
        {
            using var service = NewService();
            const string code = "class C { void M() { System.Console. } }";
            var pos = code.IndexOf("Console.", StringComparison.Ordinal) + 8;
            await service.GetTabCompletion(new TabCompletionRequest(code, pos, null));
            var resolved = await service.GetCompletionResolve(new CompletionResolveRequest { Code = code, Position = pos, Suggestion = "WriteLine" });
            StringAssert.Contains(resolved.Description, "WriteLine");
        }

        [TestMethod]
        public async Task Workspaces_AreBoundedByMaxWorkspaces()
        {
            using var service = NewService(new CompletionServiceOptions { MaxWorkspaces = 3 });
            var dlls = Directory.GetFiles(RuntimeDir, "System.*.dll").Take(8).ToArray();
            const string code = "class C { }";
            foreach (var dll in dlls)
            {
                await service.GetCodeCheckResults(new CodeCheckRequest(code, new[] { dll }));
            }
            Assert.IsTrue(service.CachedWorkspaceCount <= 3, $"Expected at most 3 workspaces, found {service.CachedWorkspaceCount}.");
        }

        [TestMethod]
        public async Task Workspaces_ExpireWhenIdle()
        {
            using var service = NewService(new CompletionServiceOptions { WorkspaceIdleTimeout = TimeSpan.FromMilliseconds(50) });
            await service.GetCodeCheckResults(new CodeCheckRequest("class A { }", null));
            await Task.Delay(200);
            // The next request (different key) triggers the expiry scan.
            await service.GetCodeCheckResults(new CodeCheckRequest("Class A\nEnd Class", null) { Language = "vb" });
            Assert.AreEqual(1, service.CachedWorkspaceCount);
        }

        [TestMethod]
        public async Task Eviction_WhileRequestsRun_DoesNotBreakThem()
        {
            using var service = NewService(new CompletionServiceOptions { MaxWorkspaces = 1 });
            var dlls = Directory.GetFiles(RuntimeDir, "System.*.dll").Take(6).ToArray();
            var code = Sample;
            var tasks = Enumerable.Range(0, 60).Select(i =>
                service.GetCodeCheckResults(new CodeCheckRequest(code + "//" + i, new[] { dlls[i % dlls.Length] }))).ToArray();
            var results = await Task.WhenAll(tasks);
            Assert.IsTrue(results.All(r => r != null));
            Assert.AreEqual(1, service.CachedWorkspaceCount);
        }

        [TestMethod]
        public async Task AllowedDirectories_RejectPathsOutsideThem()
        {
            using var service = NewService(new CompletionServiceOptions { AllowedAssemblyDirectories = new[] { RuntimeDir } });
            const string code = "class C { }";

            // Inside the allowed directory: fine.
            var ok = Path.Combine(RuntimeDir, "System.Text.Json.dll");
            Assert.IsNotNull(await service.GetCodeCheckResults(new CodeCheckRequest(code, new[] { ok })));

            var outside = typeof(CachingAndSecurityTests).Assembly.Location;
            var traversal = Path.Combine(RuntimeDir, "..", "..", "..", "etc", "passwd");
            var notDll = Path.Combine(RuntimeDir, "Microsoft.NETCore.App.deps.json");
            var missing = Path.Combine(RuntimeDir, "DoesNotExist.dll");
            foreach (var bad in new[] { outside, traversal, notDll, missing, "", "relative.dll" })
            {
                await Assert.ThrowsExceptionAsync<ArgumentException>(
                    () => service.GetCodeCheckResults(new CodeCheckRequest(code, new[] { bad })), $"'{bad}' should be rejected");
            }
        }

        [TestMethod]
        public async Task AllowedDirectories_PrefixOfAnotherDirectoryIsNotAllowed()
        {
            // "/x/shared" must not allow "/x/shared-evil/a.dll".
            var root = Path.Combine(Path.GetTempPath(), "mrcp-" + Guid.NewGuid().ToString("N"));
            var allowed = Path.Combine(root, "shared");
            var evil = Path.Combine(root, "shared-evil");
            Directory.CreateDirectory(allowed);
            Directory.CreateDirectory(evil);
            try
            {
                var dll = Path.Combine(evil, "a.dll");
                File.Copy(Path.Combine(RuntimeDir, "System.Text.Json.dll"), dll);
                using var service = NewService(new CompletionServiceOptions { AllowedAssemblyDirectories = new[] { allowed } });
                await Assert.ThrowsExceptionAsync<ArgumentException>(() => service.GetCodeCheckResults(new CodeCheckRequest("class C { }", new[] { dll })));
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }

        [TestMethod]
        public async Task Limits_TooManyAssembliesOrTooMuchCode_AreRejected()
        {
            using var service = NewService(new CompletionServiceOptions { MaxAssembliesPerRequest = 2, MaxCodeLength = 100 });
            await Assert.ThrowsExceptionAsync<ArgumentException>(() =>
                service.GetCodeCheckResults(new CodeCheckRequest("class C { }", new[] { "a.dll", "b.dll", "c.dll" })));
            await Assert.ThrowsExceptionAsync<ArgumentException>(() =>
                service.GetCodeCheckResults(new CodeCheckRequest(new string(' ', 101), null)));
        }

        [TestMethod]
        public async Task UnknownLanguage_IsRejected()
        {
            using var service = NewService();
            await Assert.ThrowsExceptionAsync<ArgumentException>(() =>
                service.GetCodeCheckResults(new CodeCheckRequest("x", null) { Language = "cobol" }));
        }

        [TestMethod]
        [TestCategory("Stress")]
        [Timeout(120000)]
        public async Task Stress_ConcurrentCancellation_DoesNotPoisonSharedResults()
        {
            // Many callers share one snapshot's compilation/diagnostics; cancelling some of them must not make the
            // others fail or leave a cancelled result in the cache.
            using var service = NewService();
            var code = Sample;
            var tasks = new List<Task<CodeCheckResult[]>>();
            for (int i = 0; i < 40; i++)
            {
                var cts = new CancellationTokenSource();
                if (i % 2 == 0) cts.CancelAfter(i % 4 == 0 ? 0 : 5);
                tasks.Add(service.GetCodeCheckResults(new CodeCheckRequest(code, null), cts.Token));
            }
            int ok = 0, cancelled = 0;
            foreach (var t in tasks)
            {
                try { await t; ok++; }
                catch (OperationCanceledException) { cancelled++; }
            }
            Assert.IsTrue(ok >= 20, $"Uncancelled requests must succeed (ok={ok}, cancelled={cancelled}).");
            CollectionAssert.AreEqual(FullDiagnostics(code), Keys(await service.GetCodeCheckResults(new CodeCheckRequest(code, null))));
        }
    }
}
