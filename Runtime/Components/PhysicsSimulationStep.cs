using UnityEngine;

namespace Netick.Unity
{
    /// <summary>Steps the sandbox's physics scene (PhysX or Box2D) in the tick's NetworkFixedUpdate pass, except while
    /// the sandbox loads its main scene. A predicting client steps it again for the ticks it resimulates only with
    /// <see cref="NetworkSandbox.PhysicsPrediction"/>.
    ///
    /// <para>It runs after the behaviour types ordered below 1000. A sandbox whose physics type is not None adds one to
    /// its GameObject when it starts, unless one is there already: put a type derived from this on the sandbox prefab
    /// to step physics another way.</para></summary>
    [AddComponentMenu("Netick/Physics Simulation Step")]
    [ExecutionOrder(1000)]
    public class PhysicsSimulationStep : NetickBehaviour
    {
        public override void NetworkFixedUpdate()
        {
            NetworkSandbox sb      = Sandbox;
            bool           forward = !sb.IsResimulating;
            if (sb.PhysicsType == PhysicsType.None || !forward && !sb.PhysicsPrediction || sb.IsLoadingMainScene)
                return;
            using (sb.Monitor.PhysicsProfiler.Auto())
            {
                sb.LocalBodies.Settle();
                Simulate(sb.FixedDeltaTime);
                if (forward)
                    sb.LocalBodies.Sample();
            }
        }

        /// <summary>One step of <paramref name="deltaTime"/> seconds of the sandbox's physics scene.</summary>
        protected virtual void Simulate(float deltaTime)
        {
            if (Sandbox.PhysicsType == PhysicsType.Physics3D && Sandbox.Physics.IsValid())
                Sandbox.Physics.Simulate(deltaTime);
            else if (Sandbox.PhysicsType == PhysicsType.Physics2D && Sandbox.Physics2D.IsValid())
                Sandbox.Physics2D.Simulate(deltaTime);
        }
    }
}
