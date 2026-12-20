namespace Netick.Unity
{
    /// <summary>Reads a <see cref="NetworkTimer"/> on a sandbox's clocks. A timer holds a tick of the clock it was
    /// started on, so it is read on that clock: the overloads that take an object read it on the clock that object is
    /// drawn on here.</summary>
    public static class NetworkTimerExtensions
    {
        /// <summary>Seconds until it ends, on this peer's simulation clock (see <see cref="NetworkSandbox.StartTimer"/>);
        /// 0 once it has ended or if it never started. Inside NetworkRender it counts down smoothly between ticks.</summary>
        public static float GetRemainingTime(this NetworkTimer timer, NetworkSandbox sandbox, bool usePredictedTiming = true)
            => (float)(timer.RemainingTicks(sandbox.TimerNow(usePredictedTiming)) * sandbox.FixedDeltaTime);

        /// <summary>Seconds since it ended; 0 while it runs or if it never started.</summary>
        public static float GetElapsedTime(this NetworkTimer timer, NetworkSandbox sandbox, bool usePredictedTiming = true)
            => (float)(timer.ElapsedTicks(sandbox.TimerNow(usePredictedTiming)) * sandbox.FixedDeltaTime);

        /// <summary>It was started and has not ended.</summary>
        public static bool IsRunning(this NetworkTimer timer, NetworkSandbox sandbox, bool usePredictedTiming = true) => timer.IsRunning(sandbox.TimerNow(usePredictedTiming));

        /// <summary>It has ended or never started.</summary>
        public static bool IsStopped(this NetworkTimer timer, NetworkSandbox sandbox, bool usePredictedTiming = true) => !timer.IsRunning(sandbox.TimerNow(usePredictedTiming));

        /// <summary>Seconds until a timer kept on <paramref name="obj"/> ends, on the clock the object is shown on here:
        /// a proxy counts down on its state owner's clock as it is shown, a predicted object on this peer's
        /// own, a replayed one on the recording's. Use these for any timer a peer reads on an object it does not simulate.</summary>
        public static float GetRemainingTime(this NetworkTimer timer, NetworkObject obj) => (float)(timer.RemainingTicks(obj.Sandbox.TimerNow(obj)) * obj.Sandbox.FixedDeltaTime);

        /// <summary>Seconds since a timer kept on <paramref name="obj"/> ended, on the object's clock.</summary>
        public static float GetElapsedTime(this NetworkTimer timer, NetworkObject obj) => (float)(timer.ElapsedTicks(obj.Sandbox.TimerNow(obj)) * obj.Sandbox.FixedDeltaTime);

        /// <summary>A timer kept on <paramref name="obj"/> was started and has not ended, on the object's clock.</summary>
        public static bool IsRunning(this NetworkTimer timer, NetworkObject obj) => timer.IsRunning(obj.Sandbox.TimerNow(obj));

        /// <summary>A timer kept on <paramref name="obj"/> has ended or never started, on the object's clock.</summary>
        public static bool IsStopped(this NetworkTimer timer, NetworkObject obj) => !timer.IsRunning(obj.Sandbox.TimerNow(obj));
    }
}
