using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Client/peer-side pool of 2.5–3.0 s lingering vanilla-steam puff banks left behind by
    /// Fire Extinguisher spray in corridors and against walls, giving the spray real area coverage.
    /// Capped at <see cref="ExtinguisherRules.LingeringCloudMaxLive"/> live banks and cleared cleanly
    /// at every round boundary and disconnect.
    /// </summary>
    internal static class ExtinguisherLingeringClouds
    {
        private sealed class CloudEntry
        {
            internal GameObject Root;
            internal ParticleSystem[] Systems;
            internal float StopEmitAt;
            internal float DestroyAt;
            internal bool EmittingStopped;
        }

        private static readonly List<CloudEntry> Live = new List<CloudEntry>();
        private static ExtinguisherLingeringRunner _runner;

        internal static void Spawn(Vector3 worldPosition, float density)
        {
            EnsureRunner();

            // Evict oldest if over budget.
            while (Live.Count >= ExtinguisherRules.LingeringCloudMaxLive)
                DestroyEntryAt(0);

            GameObject root = ExtinguisherContentAssets.CreateLingeringCloudObject(worldPosition, density);
            if (root == null)
                return;

            root.SetActive(true);
            ParticleSystem[] systems = root.GetComponentsInChildren<ParticleSystem>(true);
            for (int i = 0; i < systems.Length; i++)
            {
                if (systems[i] != null)
                    systems[i].Play(false);
            }

            float now = Time.time;
            Live.Add(new CloudEntry
            {
                Root = root,
                Systems = systems,
                StopEmitAt = now + ExtinguisherRules.LingeringCloudEmitSeconds,
                DestroyAt = now + ExtinguisherRules.LingeringCloudEmitSeconds + ExtinguisherRules.LingeringCloudLifetimeMax + 0.25f,
                EmittingStopped = false,
            });
        }

        internal static void ClearAll()
        {
            for (int i = Live.Count - 1; i >= 0; i--)
                DestroyEntryAt(i);
            Live.Clear();
        }

        private static void Tick()
        {
            if (Live.Count == 0)
                return;

            float now = Time.time;
            for (int i = Live.Count - 1; i >= 0; i--)
            {
                CloudEntry entry = Live[i];
                if (entry.Root == null || now >= entry.DestroyAt)
                {
                    DestroyEntryAt(i);
                    continue;
                }

                if (!entry.EmittingStopped && now >= entry.StopEmitAt)
                {
                    entry.EmittingStopped = true;
                    if (entry.Systems != null)
                    {
                        for (int s = 0; s < entry.Systems.Length; s++)
                        {
                            if (entry.Systems[s] != null)
                                entry.Systems[s].Stop(false, ParticleSystemStopBehavior.StopEmitting);
                        }
                    }
                }
            }
        }

        private static void DestroyEntryAt(int index)
        {
            CloudEntry entry = Live[index];
            Live.RemoveAt(index);
            if (entry.Root != null)
                UnityEngine.Object.Destroy(entry.Root);
        }

        private static void EnsureRunner()
        {
            if (_runner != null)
                return;
            var host = new GameObject("BetterArmoryExtinguisherLingeringCloudRunner");
            UnityEngine.Object.DontDestroyOnLoad(host);
            host.hideFlags = HideFlags.HideAndDontSave;
            _runner = host.AddComponent<ExtinguisherLingeringRunner>();
        }

        private sealed class ExtinguisherLingeringRunner : MonoBehaviour
        {
            private void Update() => Tick();
        }
    }
}
