using UnityEngine;
using Netick;
using Netick.Unity;

namespace Netick.Samples.Bomberman
{
    public class Block : NetworkBehaviour
    {
        private BoxCollider _collider;

        // Networked properties
        [Networked]
        public NetworkBool Visible { get; set; } = true;

        private void Awake()
        {
            _collider = GetComponent<BoxCollider>();
        }

        // [Server] Called by a bomb: the collider goes at once, so the players' moves this tick already pass through.
        public void Break()
        {
            Visible           = false;
            _collider.enabled = false;
        }

        // The collider is part of the simulation, so it follows Visible whenever state arrives, also on a headless server
        // or client, where OnChanged handlers (render phase) never run.
        public override void NetcodeIntoGameEngine()
        {
            _collider.enabled = Visible;
        }

        [OnChanged(nameof(Visible))]
        private void OnVisibleChanged(OnChangedData<NetworkBool> onChangedData)
        {
            // for visual components, don't use "enabled" property when you want to disable/enable it, instead use SetComponentEnabled().
            // -- GetComponent<Renderer>().enabled = Visible; #### Not like this.

            Sandbox.SetComponentEnabled(GetComponent<Renderer>(), Visible); // #### Like this.
        }
    }
}
