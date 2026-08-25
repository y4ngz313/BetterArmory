using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Audio;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Authored-first positional bullet-impact audio (#118). Creature audio remains owned by
    /// IHittable.Hit; this path is called once for each accepted world hit only.
    /// </summary>
    internal static class WeaponImpactAudio
    {
        private const int MaxSources = 16;
        private const float SpatialBlend = 1f;
        private const float MaxDistanceMeters = 25f;
        private const float MinDistanceMeters = 1.5f;
        private const float AuthoredPitchVariation = 0.03f;
        private const float VanillaPitchVariation = 0.06f;

        private static readonly List<AudioSource> Sources = new List<AudioSource>(MaxSources);
        private static readonly List<ulong> SourceStartedOrder = new List<ulong>(MaxSources);
        private static GameObject _host;
        private static ulong _playOrder;
        private static AudioMixerGroup _mixerGroup;

        /// <summary>Preload all authored clips and construct all positional voices at StartGame.</summary>
        internal static void Prewarm()
        {
            WeaponImpactAudioRuntimeAssets.Prewarm();
            EnsureHost();
            EnsureSourcePool();
        }

        /// <summary>
        /// Resolve exactly one clip in this order: mapped authored family, vanilla material clip,
        /// authored General family, then silence.
        /// </summary>
        internal static void PlaySurfaceHit(int surfaceIndex, Vector3 point)
        {
            if (Plugin.WeaponsImpactAudioEnabled != null && !Plugin.WeaponsImpactAudioEnabled.Value)
                return;

            string surfaceTag = WeaponSurfaceClassifier.SurfaceTag(surfaceIndex);
            WeaponImpactSoundFamily family = WeaponImpactAudioModel.FamilyForSurfaceTag(surfaceTag);
            bool authored = WeaponImpactAudioRuntimeAssets.TrySelectClip(family, out AudioClip clip);
            // Which fallback won, composed into a string only inside the diagnostics block below —
            // "authored:" + family boxed and concatenated on every accepted hit, 12.5 times a
            // second under sustained MX16A4 fire, with diagnostics off (#180).
            int route = authored ? 0 : -1; // 0 authored family, 1 vanilla, 2 authored General

            if (clip == null)
            {
                clip = WeaponSurfaceClassifier.HitSurfaceClip(surfaceIndex);
                if (clip != null)
                    route = 1;
            }

            if (clip == null
                && family != WeaponImpactSoundFamily.General
                && WeaponImpactAudioRuntimeAssets.TrySelectClip(
                    WeaponImpactSoundFamily.General,
                    out AudioClip general))
            {
                clip = general;
                authored = true;
                route = 2;
            }

            if (clip == null)
                return;

            AudioSource source = RentSource(out int sourceIndex, out bool stoleOldest);
            if (source == null)
                return;

            source.transform.position = point;
            source.volume = Mathf.Clamp(
                Plugin.WeaponsImpactAudioVolume != null ? Plugin.WeaponsImpactAudioVolume.Value : 0.75f,
                0f,
                2f);

            float pitchVariation = authored ? AuthoredPitchVariation : VanillaPitchVariation;
            source.pitch = Random.Range(1f - pitchVariation, 1f + pitchVariation);

            AudioMixerGroup group = ResolveMixerGroup();
            if (group != null && source.outputAudioMixerGroup != group)
                source.outputAudioMixerGroup = group;

            // A busy source is a genuinely stolen voice, not another one-shot layered onto it.
            source.Stop();
            source.PlayOneShot(clip);
            SourceStartedOrder[sourceIndex] = ++_playOrder;

            if (WeaponVfxDiagnostics.Once("impact.audio"))
            {
                string routeText = route == 0 ? "authored:" + family
                    : route == 1 ? "vanilla:hitSurfaceSFX"
                    : route == 2 ? "authored:General"
                    : "<silence>";
                WeaponVfxDiagnostics.Emit(
                    $"Impact audio fired (#118). surface={surfaceIndex} tag='{surfaceTag}' " +
                    $"family={family} route={routeText} clip='{clip.name}' " +
                    $"point={point.ToString("F2")} volume={source.volume:F2} pitch={source.pitch:F3} " +
                    $"source={sourceIndex}/{MaxSources} stoleOldest={stoleOldest} " +
                    $"mixer='{(group != null ? group.name : "<none>")}' " +
                    $"listener={(Object.FindObjectOfType<AudioListener>() != null ? "present" : "MISSING")} " +
                    $"minDist={source.minDistance:F1} maxDist={source.maxDistance:F1}.");
            }
        }

        private static AudioSource RentSource(out int sourceIndex, out bool stoleOldest)
        {
            sourceIndex = -1;
            stoleOldest = false;
            EnsureHost();
            EnsureSourcePool();
            if (_host == null || Sources.Count == 0)
                return null;

            for (int i = 0; i < Sources.Count; i++)
            {
                AudioSource source = Sources[i];
                if (source == null)
                {
                    source = CreateSource(i);
                    Sources[i] = source;
                }

                if (source != null && !source.isPlaying)
                {
                    sourceIndex = i;
                    return source;
                }
            }

            int oldestIndex = 0;
            ulong oldestOrder = SourceStartedOrder[0];
            for (int i = 1; i < SourceStartedOrder.Count; i++)
            {
                if (SourceStartedOrder[i] >= oldestOrder)
                    continue;
                oldestOrder = SourceStartedOrder[i];
                oldestIndex = i;
            }

            sourceIndex = oldestIndex;
            stoleOldest = true;
            return Sources[oldestIndex];
        }

        private static void EnsureSourcePool()
        {
            if (_host == null)
                return;

            while (Sources.Count < MaxSources)
            {
                int index = Sources.Count;
                Sources.Add(CreateSource(index));
                SourceStartedOrder.Add(0);
            }
        }

        private static AudioSource CreateSource(int index)
        {
            if (_host == null)
                return null;

            var go = new GameObject($"Y4NGZ_ImpactAudio_{index}");
            go.transform.SetParent(_host.transform, false);

            AudioSource source = go.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.loop = false;
            source.spatialBlend = SpatialBlend;
            source.rolloffMode = AudioRolloffMode.Linear;
            source.minDistance = MinDistanceMeters;
            source.maxDistance = MaxDistanceMeters;
            source.dopplerLevel = 0f;
            return source;
        }

        private static AudioMixerGroup ResolveMixerGroup()
        {
            if (_mixerGroup != null)
                return _mixerGroup;

            GrabbableObject held =
                StartOfRound.Instance != null && StartOfRound.Instance.localPlayerController != null
                    ? StartOfRound.Instance.localPlayerController.currentlyHeldObjectServer
                    : null;

            AudioSource weaponAudio = held != null ? held.GetComponent<AudioSource>() : null;
            if (weaponAudio != null)
                _mixerGroup = weaponAudio.outputAudioMixerGroup;

            return _mixerGroup;
        }

        private static void EnsureHost()
        {
            if (_host != null)
                return;

            _host = new GameObject("Y4NGZ_WeaponImpactAudio");
            Object.DontDestroyOnLoad(_host);
            Sources.Clear();
            SourceStartedOrder.Clear();
            _playOrder = 0;
        }

        /// <summary>Stop round/disconnect residue without destroying the prewarmed source pool.</summary>
        internal static void StopAll()
        {
            for (int i = 0; i < Sources.Count; i++)
            {
                if (Sources[i] != null)
                    Sources[i].Stop();
                if (i < SourceStartedOrder.Count)
                    SourceStartedOrder[i] = 0;
            }

            _playOrder = 0;
            _mixerGroup = null;
            WeaponImpactAudioRuntimeAssets.ResetSelections();
        }
    }
}
