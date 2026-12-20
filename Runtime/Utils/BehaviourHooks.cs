using System;

namespace Netick.Unity
{
    /// <summary>What a hook around all the callbacks of one behaviour type is told, such as one given to
    /// <see cref="NetworkSandbox.RunBeforeAllNetworkFixedUpdates"/>.</summary>
    public readonly struct BehaviourCallbackContext
    {
        public readonly NetworkSandbox Sandbox;
        /// <summary>The behaviours of the type in this pass; never zero, since a pass without any has no hooks.</summary>
        public readonly int            BehaviourCount;

        internal BehaviourCallbackContext(NetworkSandbox sandbox, int behaviourCount)
        {
            Sandbox        = sandbox;
            BehaviourCount = behaviourCount;
        }
    }

    internal sealed class BehaviourHooks
    {
        public Action<BehaviourCallbackContext> BeforeFixedUpdate, AfterFixedUpdate, BeforeUpdate, AfterUpdate, BeforeRender, AfterRender;
    }
}
