using System;
using System.Runtime.InteropServices;
using AOT;
using Unity.Burst;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;

namespace Netick.Unity
{
    /// <summary>The core's job hook (NkJobSystem) on Unity's job system: a dispatch is split over the worker threads,
    /// the main thread taking part, and finished before the core goes on.</summary>
    internal static unsafe class NativeJobs
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void DispatchFn(IntPtr user, IntPtr job, IntPtr context, int count);

        private static readonly DispatchFn _dispatch = Dispatch;   // kept alive: worlds hold its address

        internal static NetickJobSystem System => new() { Dispatch = Marshal.GetFunctionPointerForDelegate(_dispatch) };

        [MonoPInvokeCallback(typeof(DispatchFn))]
        private static void Dispatch(IntPtr user, IntPtr job, IntPtr context, int count)
        {
            int       chunks = Math.Min(count, (JobsUtility.JobWorkerCount + 1) * 4);
            JobHandle handle;
            try
            {
                handle = new Ranges { Job = job, Context = context, Count = count, Chunks = chunks }.Schedule(chunks, 1);
            }
            catch (Exception e)   // nothing may unwind into the core, which needs every range done
            {
                NetickLogger.LogException(e);
                ((delegate* unmanaged[Cdecl]<IntPtr, int, int, void>)job)(context, 0, count);
                return;
            }

            handle.Complete();
        }

        [BurstCompile]
        private struct Ranges : IJobParallelFor
        {
            [NativeDisableUnsafePtrRestriction] public IntPtr Job;
            [NativeDisableUnsafePtrRestriction] public IntPtr Context;
            public int                                        Count, Chunks;

            public void Execute(int chunk)
            {
                int start = (int)((long)Count * chunk / Chunks), end = (int)((long)Count * (chunk + 1) / Chunks);
                ((delegate* unmanaged[Cdecl]<IntPtr, int, int, void>)Job)(Context, start, end);
            }
        }
    }
}
