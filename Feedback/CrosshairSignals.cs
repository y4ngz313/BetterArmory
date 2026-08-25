using UnityEngine;

namespace Y4NGZUpgrades.Interactive.Feedback
{
    /// <summary>
    /// Tiny state bridge from committed weapon actions to presentation. It deliberately knows
    /// nothing about HUD objects and sends no network traffic; weapon paths remain the authority on
    /// whether a shot or stream transition was accepted.
    /// </summary>
    internal static class CrosshairSignals
    {
        private const float NoShotTime = -999f;

        private static float _latestCommittedLocalShotTime = NoShotTime;
        private static bool _continuousStreamActive;

        internal static float LatestCommittedLocalShotTime => _latestCommittedLocalShotTime;
        internal static bool ContinuousStreamActive => _continuousStreamActive;

        internal static void RecordCommittedLocalShot()
        {
            _latestCommittedLocalShotTime = Time.unscaledTime;
        }

        internal static void SetContinuousStream(bool active)
        {
            _continuousStreamActive = active;
            if (active)
                RecordCommittedLocalShot();
        }

        internal static void Reset()
        {
            _latestCommittedLocalShotTime = NoShotTime;
            _continuousStreamActive = false;
        }
    }
}
