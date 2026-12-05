using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Audio;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Authored-first positional bullet-impact audio (#118). Creature audio remains owned by
    /// IHittable.Hit; this path is called once for each accepted world hit only. A melee weapon's
    /// world hit plays its own exact clip through the same voice pool (#722 W7-S).
    /// </summary>
    internal static class WeaponImpactAudio
    {
        private const int MaxSources = 16;
        private const float SpatialBlend = 1f;
        private const float MaxDistanceMeters = 25f;
        private const float MinDistanceMeters = 1.5f;
        private const float AuthoredPitchVariation = 0.03f;
        private const float VanillaPitchVariation = 0.06f;
        /// <summary>Volume of every surface impact and melee world hit (#118).</summary>
        private const float ImpactVolume = 0.75f;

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
            string surfaceTag = WeaponSurfaceClassifier.SurfaceTag(surfaceIndex);
            WeaponImpactSoundFamily family = WeaponImpactAudioModel.FamilyForSurfaceTag(surfaceTag);
            bool authored = WeaponImpactAudioRuntimeAssets.TrySelectClip(family, out AudioClip clip);

            if (clip == null)
                clip = WeaponSurfaceClassifier.HitSurfaceClip(surfaceIndex);

            if (clip == null
                && family != WeaponImpactSoundFamily.General
                && WeaponImpactAudioRuntimeAssets.TrySelectClip(
                    WeaponImpactSoundFamily.General,
                    out AudioClip general))
            {
                clip = general;
                authored = true;
            }

            if (clip == null)
                return;

            float pitchVariation = authored ? AuthoredPitchVariation : VanillaPitchVariation;
            PlayAt(clip, point, ImpactVolume, Random.Range(1f - pitchVariation, 1f + pitchVariation));
        }

        /// <summary>
        /// A melee weapon's own world-hit clip: the exact FAB variant and pitch every peer derived
        /// from the swing, through the same voice pool as a bullet's, at the impact volume times the
        /// weapon's authored hit volume. A clip the bundle lacks falls back to
        /// <see cref="PlaySurfaceHit"/>.
        /// </summary>
        internal static void PlayMeleeWorldHit(
            WeaponImpactSoundFamily family, int zeroBasedVariant, int surfaceIndex, Vector3 point,
            float volumeScale, float pitch)
        {
            AudioClip clip = WeaponImpactAudioRuntimeAssets.ClipFor(family, zeroBasedVariant);
            if (clip == null)
            {
                PlaySurfaceHit(surfaceIndex, point);
                return;
            }

            PlayAt(clip, point, Mathf.Clamp(ImpactVolume * Mathf.Clamp(volumeScale, 0f, 2f), 0f, 2f), pitch);
        }

        /// <summary>One pooled voice at <paramref name="point"/>: rents a free source or steals the
        /// oldest, then plays <paramref name="clip"/> once. Nothing plays when no voice exists.</summary>
        private static void PlayAt(AudioClip clip, Vector3 point, float volume, float pitch)
        {
            AudioSource source = RentSource(out int sourceIndex);
            if (source == null)
                return;

            source.transform.position = point;
            source.volume = volume;
            source.pitch = pitch;

            AudioMixerGroup group = ResolveMixerGroup();
            if (group != null && source.outputAudioMixerGroup != group)
                source.outputAudioMixerGroup = group;

            // A busy source is a genuinely stolen voice, not another one-shot layered onto it.
            source.Stop();
            source.PlayOneShot(clip);
            SourceStartedOrder[sourceIndex] = ++_playOrder;
        }

        private static AudioSource RentSource(out int sourceIndex)
        {
            sourceIndex = -1;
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
