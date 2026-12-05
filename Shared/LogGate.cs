using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Y4NGZUpgrades
{
    /// <summary>How long a <see cref="LogGate.Once"/> key stays spent.</summary>
    internal enum LogScope
    {
        /// <summary>Until <see cref="LogGate.ClearRound"/>: the next ship-ready-to-land or disconnect.</summary>
        Round,

        /// <summary>Until the game closes.</summary>
        Session,
    }

    /// <summary>
    /// Dedupe and rate limit for log lines on paths that repeat: per-frame code, per-tick retries,
    /// per-call facades. The caller keeps its own logger and asks the gate whether to write:
    /// <c>if (LogGate.Once("BetterArmory.Lgu.bind:instance", LogScope.Session)) Plugin.Log?.LogWarning(...)</c>.
    ///
    /// <para>Each plugin's DLL compiles its own copy, so the gate state is per plugin. A key starts
    /// with its package tag. A blank key is never deduplicated: swallowing a line nobody can
    /// re-enable is worse than a repeat.</para>
    ///
    /// <para>Each plugin's round hub calls <see cref="ClearRound"/> first on its ShipReadyToLand and
    /// Disconnected moments. Thread-safe. Unity-free on purpose: verification/LogGateChecks compiles
    /// this file directly. Compiled into Y4NGZUpgrades and Better Armory from src/Shared; PortalGun
    /// uses Better Armory's copy.</para>
    /// </summary>
    internal static class LogGate
    {
        private static readonly object Gate = new object();
        private static readonly HashSet<string> RoundKeys = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> SessionKeys = new HashSet<string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, double> LastEvery = new Dictionary<string, double>(StringComparer.Ordinal);

        /// <summary>
        /// Test seam: replaces the stopwatch as <see cref="Every"/>'s clock, in seconds. Null in
        /// the shipped runtime.
        /// </summary>
        internal static Func<double> SecondsSourceForTests { get; set; }

        /// <summary>
        /// True the first time <paramref name="key"/> is asked for in <paramref name="scope"/>,
        /// false after that until the scope ends.
        /// </summary>
        internal static bool Once(string key, LogScope scope = LogScope.Round)
        {
            if (string.IsNullOrEmpty(key))
                return true;

            lock (Gate)
                return (scope == LogScope.Session ? SessionKeys : RoundKeys).Add(key);
        }

        /// <summary>
        /// True the first time <paramref name="key"/> is asked for, then only once
        /// <paramref name="seconds"/> have passed since the last true. <see cref="ClearRound"/>
        /// re-arms it.
        /// </summary>
        internal static bool Every(string key, double seconds)
        {
            if (string.IsNullOrEmpty(key))
                return true;

            Func<double> source = SecondsSourceForTests;
            double now = source == null ? Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency : source();
            lock (Gate)
            {
                if (LastEvery.TryGetValue(key, out double last) && now - last < seconds)
                    return false;

                LastEvery[key] = now;
                return true;
            }
        }

        /// <summary>Re-arms every Round key and every <see cref="Every"/> key. Session keys stay spent.</summary>
        internal static void ClearRound()
        {
            lock (Gate)
            {
                RoundKeys.Clear();
                LastEvery.Clear();
            }
        }

        /// <summary>Test hook: forget every key in both scopes and the clock seam.</summary>
        internal static void ResetForTests()
        {
            lock (Gate)
            {
                RoundKeys.Clear();
                SessionKeys.Clear();
                LastEvery.Clear();
            }

            SecondsSourceForTests = null;
        }
    }
}
