using System;
using UnityEditor;
using UnityEditor.Compilation;

namespace Netick.Unity.Editor
{
    /// <summary>Picks which of the package's native libraries a player build takes: the WebGL library of this Unity
    /// version's Emscripten, and the Linux ARM64 library only from Unity 6.3, which builds Linux ARM64
    /// players.</summary>
    [InitializeOnLoad]
    internal static class LibraryChoice
    {
        // Define constraints apply only to managed plugins, so the choice is made here. The libraries are found beside
        // this assembly, wherever the package is.

#if UNITY_6000_5_OR_NEWER
        private const string Emscripten = "web/4.0.19/";
#elif UNITY_2023_2_OR_NEWER
        private const string Emscripten = "web/3.1.38/";
#else
        private const string Emscripten = "web/3.1.8/";
#endif

        static LibraryChoice()
        {
            string asmdef = CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName(typeof(LibraryChoice).Assembly.GetName().Name);
            if (string.IsNullOrEmpty(asmdef))
                return;
            string editor  = asmdef.Substring(0, asmdef.LastIndexOf('/'));
            string plugins = editor.Substring(0, editor.LastIndexOf('/') + 1) + "Plugins/";
            string chosen  = plugins + Emscripten;
            foreach (PluginImporter plugin in PluginImporter.GetAllImporters())
            {
                string path = plugin.assetPath;
                if (path.StartsWith(plugins + "web/", StringComparison.Ordinal))
                    plugin.SetIncludeInBuildDelegate(p => p.StartsWith(chosen, StringComparison.Ordinal));
#if !UNITY_6000_3_OR_NEWER
                else if (path.StartsWith(plugins + "linux/arm64/", StringComparison.Ordinal))
                    plugin.SetIncludeInBuildDelegate(p => false);
#endif
            }
        }
    }
}
