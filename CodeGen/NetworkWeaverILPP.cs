using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Unity.CompilationPipeline.Common.Diagnostics;
using Unity.CompilationPipeline.Common.ILPostProcessing;
using ILPPInterface = Unity.CompilationPipeline.Common.ILPostProcessing.ILPostProcessor;

namespace Netick.Unity.CodeGen
{
    /// <summary>Unity's ILPostProcessor entry point: weaves each game assembly that references Netick.Unity, and skips
    /// Netick's own assemblies.</summary>
    public sealed class NetworkWeaverILPP : ILPPInterface
    {
        private const string RuntimeAssembly = "Netick.Unity";

        public override ILPPInterface GetInstance() => this;

        // The integration assembly itself (built-in [Networked] components) OR any assembly that
        // references it or Netick (whose input structs must be found). Never Netick itself or the
        // codegen assembly.
        public override bool WillProcess(ICompiledAssembly a)
            => a.Name != "Netick"
            && a.Name != "Unity.Netick.CodeGen"
            && (a.Name == RuntimeAssembly
                || a.References.Any(r => Path.GetFileNameWithoutExtension(r) is RuntimeAssembly or "Netick"));

        public override ILPostProcessResult Process(ICompiledAssembly compiledAssembly)
        {
            var       diagnostics = new List<DiagnosticMessage>();
            using var resolver    = new PostProcessorAssemblyResolver(compiledAssembly);
            using var asm         = AssemblyDefinitionFor(compiledAssembly, resolver);
            if (asm == null)
            {
                diagnostics.Add(Error($"Netick weaver: cannot read assembly {compiledAssembly.Name}"));
                return new ILPostProcessResult(null, diagnostics);
            }

            bool excludeSchema = compiledAssembly.Name is "Assembly-CSharp-Editor" or "Assembly-CSharp-Editor-firstpass"
                || compiledAssembly.References.Any(r => Path.GetFileNameWithoutExtension(r) is "UnityEngine.TestRunner" or "UnityEngine.TestRunner.ref" or "UnityEditor.TestRunner" or "UnityEditor.TestRunner.ref");
            var  weaver        = new NetworkWeaver(msg => diagnostics.Add(Error(msg)), excludeSchema);
            // Symbols are loaded lazily only if the assembly actually has Netick types to weave.
            byte[] pdbData = compiledAssembly.InMemoryAssembly.PdbData;
            if (!weaver.ProcessAssembly(asm, () => LoadSymbols(asm, pdbData)) || diagnostics.Count > 0)
                return new ILPostProcessResult(null, diagnostics);

            bool      hasSymbols       = asm.MainModule.HasSymbols;
            using var pe               = new MemoryStream();
            using var pdb              = hasSymbols ? new MemoryStream() : null;
            var       writerParameters = new WriterParameters
            {
                WriteSymbols = hasSymbols
            };
            if (hasSymbols)
            {
                writerParameters.SymbolWriterProvider = new PortablePdbWriterProvider();
                writerParameters.SymbolStream         = pdb;
            }

            asm.Write(pe, writerParameters);
            return new ILPostProcessResult(new InMemoryAssembly(pe.ToArray(), hasSymbols ? pdb.ToArray() : pdbData), diagnostics);
        }

        private static AssemblyDefinition AssemblyDefinitionFor(ICompiledAssembly compiledAssembly, PostProcessorAssemblyResolver resolver)
        {
            var readerParameters = new ReaderParameters
            {
                AssemblyResolver           = resolver,
                ReflectionImporterProvider = new PostProcessorReflectionImporterProvider(),
                ReadingMode                = ReadingMode.Deferred,
                ReadSymbols                = false
            };

            var asm = AssemblyDefinition.ReadAssembly(new MemoryStream(compiledAssembly.InMemoryAssembly.PeData), readerParameters);
            resolver.AddAssemblyDefinitionBeingOperatedOn(asm);
            return asm;
        }

        private static void LoadSymbols(AssemblyDefinition asm, byte[] pdbData)
        {
            if (pdbData == null || pdbData.Length == 0 || asm.MainModule.HasSymbols)
                return;
            var reader = new PortablePdbReaderProvider().GetSymbolReader(asm.MainModule, new MemoryStream(pdbData));
            asm.MainModule.ReadSymbols(reader);
        }

        private static DiagnosticMessage Error(string message) => new DiagnosticMessage
        {
            DiagnosticType = DiagnosticType.Error,
            MessageData    = $"[Netick codegen] {message}"
        };
    }
}
