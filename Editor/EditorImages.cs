using UnityEditor;

namespace Netick.Unity.Editor
{
    /// <summary>Imports the editor's own images as GUI textures: full alpha, no mipmaps, no compression, so they stay
    /// sharp on any background. Their .meta files are made in each project from these settings.</summary>
    internal sealed class EditorImages : AssetPostprocessor
    {
        private void OnPreprocessTexture()
        {
            string path = assetPath.Replace('\\', '/');
            if (!path.Contains("Netick") || !path.EndsWith("/Editor/Resources/NetickBanner.png"))
                return;
            var importer = (TextureImporter)assetImporter;
            importer.textureType         = TextureImporterType.GUI;
            importer.alphaIsTransparency = true;
            importer.mipmapEnabled       = false;
            importer.textureCompression  = TextureImporterCompression.Uncompressed;
        }
    }
}
