using UnityEngine;

namespace Netick.Unity
{
    /// <summary>Keeps one instance of a scene object across all sandboxes in the process: the copies loaded for other
    /// sandboxes destroy themselves. Use it for EventSystems, launchers and other objects the process needs
    /// once.</summary>
    [AddComponentMenu("Netick/Single Instance Enforcer")]
    [DisallowMultipleComponent]
    public sealed class SingleInstanceEnforcer : MonoBehaviour { }
}
