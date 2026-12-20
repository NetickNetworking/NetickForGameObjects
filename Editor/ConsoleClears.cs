using System;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace Netick.Unity.Editor
{
    /// <summary>Clears the lines the sandboxes keep for the Sandboxes tab when Unity's Console is cleared. Unity raises
    /// no event for that, so this watches the Console's totals, as its toolbar counts them: a drop is a clear. Collapse
    /// and the type filters leave those totals alone.</summary>
    [InitializeOnLoad]
    internal static class ConsoleClears
    {
        private delegate void CountsByType(ref int errors, ref int warnings, ref int logs);

        private const double Interval = 0.25;

        private static readonly CountsByType _counts = Find();
        private static int                   _errors, _warnings, _logs;
        private static double                _due;

        internal static bool Watching => _counts != null;

        static ConsoleClears()
        {
            if (_counts != null)
                EditorApplication.update += Watch;
        }

        // UnityEditor.LogEntries is internal; without it, nothing is watched.
        private static CountsByType Find()
        {
            MethodInfo method = typeof(EditorWindow).Assembly.GetType("UnityEditor.LogEntries")?.GetMethod("GetCountsByType", BindingFlags.Public | BindingFlags.Static);
            try
            {
                return method != null ? (CountsByType)Delegate.CreateDelegate(typeof(CountsByType), method) : null;
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        private static void Watch()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < _due)
                return;
            _due = now + Interval;
            int errors = 0, warnings = 0, logs = 0;
            _counts(ref errors, ref warnings, ref logs);
            // Each count only grows until a clear, so any drop is one, however much was logged since.
            bool cleared = errors < _errors || warnings < _warnings || logs < _logs;
            (_errors, _warnings, _logs) = (errors, warnings, logs);
            if (!cleared || !Application.isPlaying)
                return;
            var sandboxes = Network.Sandboxes;
            for (int i = 0; i < sandboxes.Count; i++)
                if (sandboxes[i] != null)
                    sandboxes[i].ClearLogLines();
        }
    }
}
