using System;

namespace Netick
{
    /// <summary>Receives Netick's messages. <c>context</c> is the object a message is about, or null; in
    /// Unity it is a <c>UnityEngine.Object</c> the console selects when the message is clicked.</summary>
    public interface INetickLogger
    {
        void Log(string message, object context);
        void LogWarning(string message, object context);
        void LogError(string message, object context);
        void LogException(Exception exception, object context);
    }

    /// <summary>Where Netick's messages go, and an integration's: Unity's console in Unity builds, the process's
    /// console elsewhere, or a logger the application installs. Calls reach the logger one at a time, so a logger need
    /// not be thread-safe.</summary>
    public static class NetickLogger
    {
        private static readonly object _gate = new object();

        /// <summary>The logger messages go to; null drops them. To add to the default rather than replace
        /// it, keep the value read here and pass messages on to it.</summary>
        public static INetickLogger Logger { get; set; } = new DefaultLogger();

        public static void Log(string message, object context = null)
        {
            INetickLogger logger = Logger;
            if (logger != null)
                lock (_gate)
                    logger.Log(message, context);
        }

        public static void LogWarning(string message, object context = null)
        {
            INetickLogger logger = Logger;
            if (logger != null)
                lock (_gate)
                    logger.LogWarning(message, context);
        }

        public static void LogError(string message, object context = null)
        {
            INetickLogger logger = Logger;
            if (logger != null)
                lock (_gate)
                    logger.LogError(message, context);
        }

        public static void LogException(Exception exception, object context = null)
        {
            INetickLogger logger = Logger;
            if (logger != null)
                lock (_gate)
                    logger.LogException(exception, context);
        }

        private sealed class DefaultLogger : INetickLogger
        {
#if UNITY_5_3_OR_NEWER
            public void Log(string message, object context)        => UnityEngine.Debug.Log(message, context as UnityEngine.Object);
            public void LogWarning(string message, object context) => UnityEngine.Debug.LogWarning(message, context as UnityEngine.Object);
            public void LogError(string message, object context)   => UnityEngine.Debug.LogError(message, context as UnityEngine.Object);
            public void LogException(Exception exception, object context) => UnityEngine.Debug.LogException(exception, context as UnityEngine.Object);
#else
            public void Log(string message, object context)               => Console.Out.WriteLine(message);
            public void LogWarning(string message, object context)        => Console.Error.WriteLine("Warning: " + message);
            public void LogError(string message, object context)          => Console.Error.WriteLine("Error: " + message);
            public void LogException(Exception exception, object context) => Console.Error.WriteLine(exception);
#endif
        }
    }
}
