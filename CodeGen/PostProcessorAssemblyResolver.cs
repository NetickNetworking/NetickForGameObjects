using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Reflection;
using Mono.Cecil;
using Unity.CompilationPipeline.Common.ILPostProcessing;

namespace Netick.Unity.CodeGen
{
    /// <summary>Imports references to System.Private.CoreLib as the corlib the woven assembly references (mscorlib or
    /// netstandard).</summary>
    internal class PostProcessorReflectionImporter : DefaultReflectionImporter
    {
        private const string                   SystemPrivateCoreLib = "System.Private.CoreLib";
        private readonly AssemblyNameReference _correctCorlib;

        public PostProcessorReflectionImporter(ModuleDefinition module) : base(module)
        {
            _correctCorlib = module.AssemblyReferences.FirstOrDefault(a => a.Name == "mscorlib" || a.Name == "netstandard" || a.Name == SystemPrivateCoreLib);
        }

        public override AssemblyNameReference ImportReference(AssemblyName reference)
        {
            return _correctCorlib != null && reference.Name == SystemPrivateCoreLib ? _correctCorlib : base.ImportReference(reference);
        }
    }

    internal class PostProcessorReflectionImporterProvider : IReflectionImporterProvider
    {
        public IReflectionImporter GetReflectionImporter(ModuleDefinition moduleDefinition)
            => new PostProcessorReflectionImporter(moduleDefinition);
    }

    /// <summary>Resolves the references of an assembly being woven for Unity's ILPostProcessor. Nothing in it is
    /// specific to Netick: change it only when Cecil or Unity change.</summary>
    internal class PostProcessorAssemblyResolver : IAssemblyResolver
    {
        private readonly Dictionary<string, string>             _referencePaths;
        private readonly string[]                               _searchDirs;
        private readonly Dictionary<string, AssemblyDefinition> _assemblyCache = new Dictionary<string, AssemblyDefinition>(StringComparer.Ordinal);
        private readonly ICompiledAssembly                      _compiledAssembly;
        private AssemblyDefinition                              _selfAssembly;

        public PostProcessorAssemblyResolver(ICompiledAssembly compiledAssembly)
        {
            _compiledAssembly = compiledAssembly;
            string[] refs = compiledAssembly.References;
            _referencePaths = new Dictionary<string, string>(refs.Length, StringComparer.Ordinal);
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < refs.Length; i++)
            {
                string r    = refs[i];
                string file = Path.GetFileName(r);
                if (!string.IsNullOrEmpty(file) && !_referencePaths.ContainsKey(file))
                    _referencePaths.Add(file, r);
                string dir = Path.GetDirectoryName(r);
                if (!string.IsNullOrEmpty(dir))
                    dirs.Add(dir);
            }

            _searchDirs = new string[dirs.Count];
            dirs.CopyTo(_searchDirs);
        }

        public void Dispose()
        {
            lock (_assemblyCache)
            {
                foreach (var asm in _assemblyCache.Values)
                    asm?.Dispose();
                _assemblyCache.Clear();
            }
        }

        public AssemblyDefinition Resolve(AssemblyNameReference name) => Resolve(name, new ReaderParameters(ReadingMode.Deferred));

        public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            lock (_assemblyCache)
            {
                if (name.Name == _compiledAssembly.Name)
                    return _selfAssembly;

                if (_assemblyCache.TryGetValue(name.Name, out var result))
                    return result;

                var fileName = FindFile(name);
                if (fileName == null)
                {
                    _assemblyCache.Add(name.Name, null);
                    return null;
                }

                // Referenced assemblies only supply metadata during weaving; never read their PDBs.
                parameters.AssemblyResolver = this;
                parameters.ReadSymbols      = false;
                parameters.SymbolStream     = null;

                var ms                 = MemoryStreamFor(fileName);
                var assemblyDefinition = AssemblyDefinition.ReadAssembly(ms, parameters);
                _assemblyCache.Add(name.Name, assemblyDefinition);
                return assemblyDefinition;
            }
        }

        private string FindFile(AssemblyNameReference name)
        {
            string dll = name.Name + ".dll";
            if (_referencePaths.TryGetValue(dll, out string fileName))
                return fileName;

            if (_referencePaths.TryGetValue(name.Name + ".exe", out fileName))
                return fileName;

            for (int i = 0; i < _searchDirs.Length; i++)
            {
                string candidate = Path.Combine(_searchDirs[i], dll);
                if (File.Exists(candidate))
                    return candidate;
            }

            return null;
        }

        private static MemoryStream MemoryStreamFor(string fileName)
        {
            return Retry(10, TimeSpan.FromSeconds(1), () =>
            {
                using var fileStream = new FileStream(fileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                int       length     = checked((int)fileStream.Length);
                var       byteArray  = new byte[length];
                int       offset     = 0;
                while (offset < length)
                {
                    int read = fileStream.Read(byteArray, offset, length - offset);
                    if (read == 0)
                        throw new InvalidOperationException("File read length is not full length of file.");
                    offset += read;
                }

                return new MemoryStream(byteArray);
            });
        }

        private static MemoryStream Retry(int retryCount, TimeSpan waitTime, Func<MemoryStream> func)
        {
            try
            {
                return func();
            }
            catch (IOException)
            {
                if (retryCount == 0)
                    throw;
                Thread.Sleep(waitTime);
                return Retry(retryCount - 1, waitTime, func);
            }
        }

        public void AddAssemblyDefinitionBeingOperatedOn(AssemblyDefinition assemblyDefinition)
            => _selfAssembly = assemblyDefinition;
    }
}
