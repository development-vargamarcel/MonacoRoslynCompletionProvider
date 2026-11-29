using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using MonacoRoslynCompletionProvider;
using MonacoRoslynCompletionProvider.Api;

// Editor-realistic benchmark for the completion service. Run in Release:
//   dotnet run -c Release --project Benchmarks [-- quick]
// Scenarios mirror what Monaco does: every keystroke sends the whole buffer to several endpoints.

bool quick = args.Contains("quick");
var only = args.FirstOrDefault(a => a.StartsWith("--only="))?.Substring(7);
bool Run(string scenario) => only == null || only.Split(',').Contains(scenario);
var results = new List<(string Name, string Value)>();
void Report(string name, string value) { results.Add((name, value)); Console.WriteLine($"{name,-52} {value}"); }

static string Pct(List<double> xs)
{
    xs.Sort();
    double P(double p) => xs[Math.Min(xs.Count - 1, (int)Math.Ceiling(p * xs.Count) - 1)];
    return $"p50 {P(0.5),7:F1} ms  p95 {P(0.95),7:F1} ms  max {xs[^1],7:F1} ms";
}

static string GenerateFile(int classes)
{
    var sb = new StringBuilder("using System;\nusing System.Collections.Generic;\nusing System.Linq;\n\nnamespace Bench\n{\n");
    for (int i = 0; i < classes; i++)
    {
        sb.Append($@"    /// <summary>Class {i}</summary>
    public class C{i}
    {{
        private readonly List<int> _items = new List<int>();
        public string Name {{ get; set; }} = ""c{i}"";
        public int Sum(int a, int b) => a + b + _items.Count;
        public IEnumerable<string> Query() => _items.Where(x => x > {i}).Select(x => x.ToString() + Name);
        public void Run()
        {{
            var total = Sum({i}, 2);
            Console.WriteLine(total);
        }}
    }}
");
    }
    return sb.Append("}\n").ToString();
}

if (args.Contains("--refs"))
{
    foreach (var r in MetadataReferenceProvider.GetMetadataReferences()) Console.WriteLine(Path.GetFileName(r.Display));
    return;
}

var sw = Stopwatch.StartNew();
var service = new CompletionService(NullLogger<CompletionService>.Instance);

// --- Cold start ---
var hello = "using System;\nclass P { static void Main() { Console. } }";
await service.GetTabCompletion(new TabCompletionRequest(hello, hello.IndexOf("Console.") + 8, null));
Report("cold start: first completion", $"{sw.Elapsed.TotalMilliseconds:F0} ms");

// --- Typing session in a medium file (~N lines) ---
async Task TypingSession(int classes, int keystrokes)
{
    var baseCode = GenerateFile(classes);
    var anchor = baseCode.LastIndexOf("Console.WriteLine(total);") ;
    var lines = baseCode.Count(c => c == '\n');
    var typed = "Console.WriteLine(Sum(1, 2).ToString().Length);".Substring(0, Math.Min(keystrokes, 47));
    var lat = new Dictionary<string, List<double>> { ["complete"] = new(), ["signature"] = new(), ["hover"] = new(), ["codeCheck"] = new(), ["resolve"] = new(), ["keystroke total"] = new() };
    // warm this file once
    await service.GetCodeCheckResults(new CodeCheckRequest(baseCode, null));
    for (int k = 1; k <= typed.Length; k++)
    {
        var code = baseCode.Insert(anchor, typed.Substring(0, k) + "\n");
        var pos = anchor + k;
        var t0 = Stopwatch.GetTimestamp();
        // Monaco fires these roughly together after a keystroke; run them concurrently like the browser does.
        async Task Time(string n, Func<Task> f) { var s = Stopwatch.GetTimestamp(); await f(); lat[n].Add(Stopwatch.GetElapsedTime(s).TotalMilliseconds); }
        TabCompletionResult[] completions = null;
        await Task.WhenAll(
            Time("complete", async () => completions = await service.GetTabCompletion(new TabCompletionRequest(code, pos, null))),
            Time("signature", () => service.GetSignatureHelp(new SignatureHelpRequest { Code = code, Position = pos })),
            Time("hover", () => service.GetHoverInformation(new HoverInfoRequest { Code = code, Position = Math.Max(0, pos - 1) })),
            Time("codeCheck", () => service.GetCodeCheckResults(new CodeCheckRequest(code, null))));
        if (completions?.Length > 0)
            await Time("resolve", () => service.GetCompletionResolve(new CompletionResolveRequest { Code = code, Position = pos, Suggestion = completions[0].Suggestion }));
        lat["keystroke total"].Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
    }
    foreach (var (n, xs) in lat) Report($"typing {lines}-line file: {n}", Pct(xs));
}

if (Run("typing"))
{
    await TypingSession(20, quick ? 10 : 30);
    await TypingSession(400, quick ? 8 : 20);
}

// --- Large file ---
if (Run("large"))
{
    var big = GenerateFile(quick ? 2000 : 6000);
    var s = Stopwatch.GetTimestamp();
    var diags = await service.GetCodeCheckResults(new CodeCheckRequest(big, null));
    Report($"large file {big.Length / 1024} KB: first codeCheck", $"{Stopwatch.GetElapsedTime(s).TotalMilliseconds:F0} ms ({diags.Length} diags)");
    var pos = big.LastIndexOf("Console.WriteLine") + 8;
    var latC = new List<double>();
    var latD = new List<double>();
    for (int i = 0; i < 5; i++)
    {
        var edited = big.Insert(pos, new string(' ', i + 1));
        s = Stopwatch.GetTimestamp();
        await service.GetTabCompletion(new TabCompletionRequest(edited, pos + i + 1, null));
        latC.Add(Stopwatch.GetElapsedTime(s).TotalMilliseconds);
        s = Stopwatch.GetTimestamp();
        await service.GetCodeCheckResults(new CodeCheckRequest(edited, null));
        latD.Add(Stopwatch.GetElapsedTime(s).TotalMilliseconds);
    }
    Report($"large file {big.Length / 1024} KB: edit then complete", Pct(latC));
    Report($"large file {big.Length / 1024} KB: then codeCheck", Pct(latD));
}

// --- Throughput: many concurrent requests on the same small buffer (several users/editors) ---
if (Run("throughput"))
{
    var code = GenerateFile(5);
    var pos = code.IndexOf("Console.WriteLine") + 8;
    int total = quick ? 400 : 2000, conc = 64;
    async Task<double> Round(int n, int variants, int seed)
    {
        int done = 0;
        var s = Stopwatch.GetTimestamp();
        await Parallel.ForEachAsync(Enumerable.Range(0, n), new ParallelOptions { MaxDegreeOfParallelism = conc }, async (i, ct) =>
        {
            // vary the text per "user" so caching only helps where the text really repeats
            var c = code + "//" + seed + "_" + (i % variants);
            await service.GetTabCompletion(new TabCompletionRequest(c, pos, null), ct);
            Interlocked.Increment(ref done);
        });
        return done / Stopwatch.GetElapsedTime(s).TotalSeconds;
    }
    await Round(300, 16, -1); // warm-up (JIT, caches)
    // 4 buffers: a few editors re-requesting the same text; 2000: every request has new text.
    foreach (var variants in new[] { 4, 2000 })
    {
        var best = 0.0;
        for (int r = 0; r < 3; r++) best = Math.Max(best, await Round(total, variants, r));
        Report($"throughput: {total} completions @ {conc} concurrent, {variants} distinct texts", $"{best:F0} req/s (best of 3)");
    }
}

// --- Cache growth: distinct assembly sets ---
if (Run("cache"))
{
    var dlls = Directory.GetFiles(Path.GetDirectoryName(typeof(object).Assembly.Location), "System.*.dll").Take(40).ToArray();
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    var before = GC.GetTotalMemory(true);
    for (int i = 0; i < dlls.Length; i++)
    {
        try { await service.GetTabCompletion(new TabCompletionRequest(hello, hello.IndexOf("Console.") + 8, new[] { dlls[i] })); } catch { }
    }
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    var after = GC.GetTotalMemory(true);
    Report($"managed heap growth after {dlls.Length} assembly sets", $"{(after - before) / 1024 / 1024:F0} MB");
}

Report("process peak working set", $"{Process.GetCurrentProcess().PeakWorkingSet64 / 1024 / 1024} MB");
Report("total benchmark time", $"{sw.Elapsed.TotalSeconds:F1} s");
service.Dispose();

if (args.FirstOrDefault(a => a.StartsWith("--out="))?.Substring(6) is string outFile)
    File.WriteAllLines(outFile, results.Select(r => $"| {r.Name} | {r.Value} |"));
