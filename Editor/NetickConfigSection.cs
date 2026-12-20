using System.Runtime.CompilerServices;
using UnityEditor;

namespace Netick.Unity.Editor
{
    /// <summary>A section a package adds to the NetickConfig inspector. Derive from it in an editor assembly: the inspector
    /// finds the class, draws its folding header after Interest Management and calls <see cref="Draw"/> while it is open,
    /// with the settings locked while playing.</summary>
    public abstract class NetickConfigSection
    {
        /// <summary>The section's header.</summary>
        public abstract string Title { get; }

        /// <summary>Draws the section's settings of <paramref name="config"/>, the inspected NetickConfig.</summary>
        public abstract void Draw(SerializedObject config);

        /// <summary>The setting <paramref name="name"/> of the config, with a "?" that opens its tooltip under it, as the
        /// inspector draws its own settings.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected static void Field(SerializedObject config, string name, string label) => NetickEditorGUI.Field(config.targetObject, config.FindProperty(name), label);
    }
}
