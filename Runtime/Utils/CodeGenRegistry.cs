using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using static Netick.Unity.NetickUtils;

namespace Netick.Unity
{
    /// <summary>What the weaver finds in an assembly: its input structs, static RPCs, and schema hash. Code the weaver
    /// adds to each such assembly hands them over before the first scene loads, so nothing scans the loaded assemblies
    /// at run time. Not for game code.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class CodeGenRegistry
    {
        private static readonly Dictionary<string, ulong> _schemas = new();

        public delegate void StaticRpcDispatch(NetworkSandbox sandbox, byte rpcId, ref RpcReader reader);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void AddInput(Type input) => EntityTypes.AddInput(input);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void AddStaticRpcs(uint typeKey, StaticRpcDispatch run, Func<byte, int> info) => RpcDispatcher.AddStatic(typeKey, run, info);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void AddSchema(string assemblyName, ulong hash) => _schemas[assemblyName] = hash;

        internal static ulong SchemaHash
        {
            get
            {
                ulong h = 0;
                foreach (ulong v in _schemas.Values)
                    h ^= v;
                return h;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryGetSchema(string assemblyName, out ulong hash) => _schemas.TryGetValue(assemblyName, out hash);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void RemoveSchema(string assemblyName) => _schemas.Remove(assemblyName);
    }
}
