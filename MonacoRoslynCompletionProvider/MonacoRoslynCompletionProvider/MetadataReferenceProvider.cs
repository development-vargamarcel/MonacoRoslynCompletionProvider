using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Xml;

namespace MonacoRoslynCompletionProvider
{
    public static class MetadataReferenceProvider
    {
        // Metadata references are immutable and can be shared by every workspace. Creating them once means the
        // framework assemblies are read (and their symbols built) once per process instead of once per workspace.
        private static readonly Lazy<IReadOnlyList<MetadataReference>> _frameworkReferences =
            new(() => CreateFrameworkReferences(null), LazyThreadSafetyMode.ExecutionAndPublication);

        // VB code also needs the VB runtime (string functions, conversions, late binding). C# projects don't get it:
        // every extra reference makes completion and binding search more symbols.
        private static readonly Lazy<IReadOnlyList<MetadataReference>> _visualBasicReferences =
            new(() => _frameworkReferences.Value.Concat(CreateReferences(null, "Microsoft.VisualBasic.Core", "Microsoft.VisualBasic")).ToArray(),
                LazyThreadSafetyMode.ExecutionAndPublication);

        private static readonly ConcurrentDictionary<string, (DateTime LastWrite, long Length, MetadataReference Reference)> _fileReferences =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Returns a new list holding the shared framework references (safe for the caller to add to).
        /// </summary>
        public static List<MetadataReference> GetMetadataReferences(ILogger logger = null)
        {
            return new List<MetadataReference>(_frameworkReferences.Value);
        }

        /// <summary>The shared default references for a project in <paramref name="language"/>.</summary>
        public static List<MetadataReference> GetMetadataReferences(string language, ILogger logger = null)
        {
            return new List<MetadataReference>(LanguageSupport.IsVisualBasic(language) ? _visualBasicReferences.Value : _frameworkReferences.Value);
        }

        private static IEnumerable<MetadataReference> CreateReferences(ILogger logger, params string[] assemblyNames)
        {
            foreach (var name in assemblyNames)
            {
                MetadataReference reference = null;
                try
                {
                    reference = MetadataReference.CreateFromFile(Assembly.Load(name).Location);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Failed to load metadata reference for {name}: {ex.Message}");
                }
                if (reference != null) yield return reference;
            }
        }

        /// <summary>
        /// Returns a shared reference for the assembly at <paramref name="path"/>, re-reading it only when the file changed.
        /// </summary>
        internal static MetadataReference GetFileReference(string path)
        {
            var info = new FileInfo(path);
            var lastWrite = info.LastWriteTimeUtc;
            var length = info.Length;
            if (_fileReferences.TryGetValue(path, out var cached) && cached.LastWrite == lastWrite && cached.Length == length)
            {
                return cached.Reference;
            }
            var reference = MetadataReference.CreateFromFile(path);
            _fileReferences[path] = (lastWrite, length, reference);
            return reference;
        }

        private static IEnumerable<string> ReferencedAssemblyNames(string path)
        {
            try
            {
                using var stream = File.OpenRead(path);
                using var pe = new System.Reflection.PortableExecutable.PEReader(stream);
                if (!pe.HasMetadata) return Array.Empty<string>();
                var reader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
                return reader.AssemblyReferences.Select(h => reader.GetString(reader.GetAssemblyReference(h).Name)).ToArray();
            }
            catch (Exception)
            {
                return Array.Empty<string>();
            }
        }

        private static IReadOnlyList<MetadataReference> CreateFrameworkReferences(ILogger logger)
        {
            var references = new List<MetadataReference>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddPath(string location, string what)
            {
                if (string.IsNullOrEmpty(location) || !seen.Add(location)) return;
                try
                {
                    references.Add(MetadataReference.CreateFromFile(location));
                }
                catch (Exception ex)
                {
                    if (logger != null)
                    {
                        logger.LogWarning(ex, "Failed to load metadata reference for {AssemblyName}", what);
                    }
                    else
                    {
                        Console.WriteLine($"Failed to load metadata reference for {what}: {ex.Message}");
                    }
                }
            }

            void Add(string assemblyName)
            {
                try
                {
                    AddPath(Assembly.Load(assemblyName).Location, assemblyName);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Failed to load metadata reference for {assemblyName}: {ex.Message}");
                }
            }

            void AddType(Type type) => AddPath(type.Assembly.Location, type.FullName);

            AddType(typeof(Console));
            Add("System.Runtime");
            AddType(typeof(List<>));
            AddType(typeof(int));
            Add("netstandard");
            AddType(typeof(DescriptionAttribute));
            AddType(typeof(object));
            AddType(typeof(Dictionary<,>));
            AddType(typeof(Enumerable));
            AddType(typeof(DataSet));
            AddType(typeof(XmlDocument));
            AddType(typeof(INotifyPropertyChanged));
            AddType(typeof(System.Linq.Expressions.Expression));

            // Commonly used parts of the framework that the assemblies above don't pull in. Anything else can be added
            // per request through request.Assemblies.
            foreach (var name in new[] { "System.Xml.Linq", "System.Private.Xml.Linq", "System.Xml.XDocument", "System.Text.Json",
                                         "System.Text.Encodings.Web", "System.Net.Http", "System.Text.RegularExpressions", "System.Collections" })
            {
                Add(name);
            }

            // Plus the framework assemblies those depend on directly. Without them, using e.g. List<T> with
            // string.Join or LINQ fails with CS0012 ("System.Collections is not referenced"), because the
            // implementation assemblies above expose types through other framework assemblies. Only direct
            // dependencies are added (netstandard, a facade over the whole framework, is not expanded): every extra
            // reference makes completion and binding search more symbols.
            var runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location);
            if (runtimeDirectory != null)
            {
                foreach (var path in seen.ToArray())
                {
                    if (Path.GetFileName(path).Equals("netstandard.dll", StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (var dependency in ReferencedAssemblyNames(path))
                    {
                        var candidate = Path.Combine(runtimeDirectory, dependency + ".dll");
                        if (!seen.Contains(candidate) && File.Exists(candidate))
                        {
                            AddPath(candidate, dependency);
                        }
                    }
                }
            }

            return references;
        }
    }
}
