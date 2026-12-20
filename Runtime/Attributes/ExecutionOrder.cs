using System;
using System.Collections.Generic;
using System.Reflection;

namespace Netick.Unity
{
    /// <summary>The numbers Project Settings > Script Execution Order changes, which only the editor can read: it keeps
    /// them in every NetickConfig asset, and an asset hands them over when it loads. Every other type runs at the
    /// number the weaver gave it.</summary>
    internal static class ExecutionOrders
    {
        internal static Dictionary<string, int> Baked;

        internal static void Use(List<NetickConfig.TypeOrder> orders)
        {
            var baked = new Dictionary<string, int>(orders.Count);
            foreach (NetickConfig.TypeOrder o in orders)
                baked[o.Type] = o.Order;
            Baked = baked;
        }

        internal static int Of(NetickBehaviour b)
        {
            Baked ??= Load();
            return Baked.Count > 0 && Baked.TryGetValue(b.GetType().FullName, out int baked) ? baked : b.NetworkExecutionOrder;
        }

        private static readonly Dictionary<Type, int> _woven = new();

        internal static int Of(Type type)
        {
            if (type == null || !typeof(NetickBehaviour).IsAssignableFrom(type))
                return 0;
            Baked ??= Load();
            if (Baked.Count > 0 && Baked.TryGetValue(type.FullName, out int baked))
                return baked;
            if (_woven.TryGetValue(type, out int order))
                return order;
            const BindingFlags constant = BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;
            for (Type at = type; at != null && at != typeof(NetickBehaviour); at = at.BaseType)
                if (at.GetField("__netickExecutionOrder", constant) is { } field)
                {
                    order = (int)field.GetRawConstantValue();
                    break;
                }

            _woven[type] = order;
            return order;
        }

        internal static int Compare(NetickBehaviour a, NetickBehaviour b)
        {
            int order = Of(a).CompareTo(Of(b));
            return order != 0 ? order : string.CompareOrdinal(a.GetType().FullName, b.GetType().FullName);
        }

        private static Dictionary<string, int> Load()
        {
            _ = NetickConfig.Default;   // loading the project's settings hands their table over
            return Baked ?? new Dictionary<string, int>();
        }
    }

    /// <summary>Gives a behaviour type its place in every network callback (NetworkFixedUpdate,
    /// NetworkRender and the rest): lower runs first, 0 is the default. Inherited by derived types.
    ///
    /// <para>Types with the same number run in order of their full name. The order is per type and the same on every
    /// peer, and it wins over Unity's script execution order. It is worked out when the game compiles: an ordering
    /// loop, a target that is not another behaviour type, or a type both after and before is a compile
    /// error.</para></summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = true)]
    public sealed class ExecutionOrder : Attribute
    {
        public readonly int Order;
        public ExecutionOrder(int order)
        {
            Order = order;
        }
    }

    /// <summary>Runs this behaviour type after another: it takes the number just above the other's.
    /// Ignored on a type that also has <see cref="ExecutionOrder"/>.</summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = true, AllowMultiple = true)]
    public sealed class ExecuteAfter : Attribute
    {
        public readonly Type Target;
        public ExecuteAfter(Type target)
        {
            Target = target;
        }
    }

    /// <summary>Runs this behaviour type before another: it takes the number just below the other's.
    /// Ignored on a type that also has <see cref="ExecutionOrder"/>.</summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = true, AllowMultiple = true)]
    public sealed class ExecuteBefore : Attribute
    {
        public readonly Type Target;
        public ExecuteBefore(Type target)
        {
            Target = target;
        }
    }
}
