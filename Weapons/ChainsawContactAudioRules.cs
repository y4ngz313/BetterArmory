using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>What the chainsaw's cut sounds like (#675 W8-C3): the material its bar is working
    /// through. <see cref="None"/> is silence.</summary>
    internal enum ChainsawContactMaterial : byte
    {
        None = 0,
        Wood,
        Metal,
        Concrete,
        Flesh,
    }

    /// <summary>
    /// A creature's <c>ImpactMaterial</c> as the contact loop sees it, a pure mirror so the rules
    /// stay free of Unity (the catalog's file uses UnityEngine). The driver maps one to the other.
    /// </summary>
    internal enum ChainsawCreatureSurface : byte
    {
        Neutral = 0,
        Flesh,
        Insect,
        Metal,
        /// <summary>Intangible: draws nothing, and so sounds nothing, on purpose.</summary>
        Ethereal,
        /// <summary>Solid with no signature (the Barber's clay, the Dreadweaver).</summary>
        Inert,
    }

    /// <summary>What one <see cref="ChainsawContactAudioRules.Step"/> did to the loop's voices.</summary>
    [Flags]
    internal enum ChainsawContactLoopEvents : byte
    {
        None = 0,
        /// <summary>A voice began from silence: the presentation plays the voice's clip.</summary>
        Started = 1,
        /// <summary>The voice became the tail and a new voice began: the presentation swaps the two
        /// sources' roles and plays the new voice's clip on the source the tail left.</summary>
        Switched = 2,
        /// <summary>Both slots are empty after sounding: every source may stop.</summary>
        Stopped = 4,
    }

    /// <summary>
    /// The contact loop's voices on one saw and one peer (#675 W8-C3): the voice that follows the
    /// target and, during a cross-fade, the tail the old voice fades out on. At most two sound, so
    /// the presentation needs two sources. <c>default</c> is silence.
    /// </summary>
    internal struct ChainsawContactLoopState
    {
        public ChainsawContactMaterial Voice;
        public float VoiceGain;
        public ChainsawContactMaterial Tail;
        public float TailGain;

        internal bool IsSounding => Voice != ChainsawContactMaterial.None || Tail != ChainsawContactMaterial.None;
    }

    /// <summary>
    /// The chainsaw's material-selected cut loop (#675 W8-C3), kept free of Unity like
    /// <see cref="ChainsawAudioRules"/>. Every peer runs the same model on every saw it hears: the
    /// host's contact ticks (world and creature) say what the bar is working through, and the
    /// local holder's own bar probe starts the sound at once (no network latency) with the host's
    /// tick confirming the material. The contact messages are unchanged; the hold's interval is
    /// the server's, from the State (<see cref="ChainsawContactSaw"/>).
    /// </summary>
    internal static class ChainsawContactAudioRules
    {
        /// <summary>None to a material: the gain rises over this.</summary>
        internal const float AttackSeconds = 0.05f;
        /// <summary>One material to another: the old voice falls and the new one rises over this.</summary>
        internal const float CrossfadeSeconds = 0.12f;
        /// <summary>A material to None: the gain falls over this.</summary>
        internal const float ReleaseSeconds = 0.25f;
        /// <summary>Longest step <see cref="Step"/> takes: a hitch slows a fade, never skips it.</summary>
        private const float MaxStepSeconds = 0.1f;

        /// <summary>
        /// A world contact's material: the wire family Metal is Metal and Wood is Wood; Default is
        /// refined by the surface's gun-audio family (this peer's own surface table):
        /// Wood is Wood, Metal and Tinplate are Metal, anything else, or a surface that did not
        /// resolve (<paramref name="audioFamily"/> null), is Concrete.
        /// </summary>
        internal static ChainsawContactMaterial WorldMaterial(
            WeaponWorldImpactFamily family, WeaponImpactSoundFamily? audioFamily)
        {
            switch (family)
            {
                case WeaponWorldImpactFamily.Metal:
                    return ChainsawContactMaterial.Metal;
                case WeaponWorldImpactFamily.Wood:
                    return ChainsawContactMaterial.Wood;
            }

            switch (audioFamily)
            {
                case WeaponImpactSoundFamily.Wood:
                    return ChainsawContactMaterial.Wood;
                case WeaponImpactSoundFamily.Metal:
                case WeaponImpactSoundFamily.Tinplate:
                    return ChainsawContactMaterial.Metal;
                default:
                    return ChainsawContactMaterial.Concrete;
            }
        }

        /// <summary>A creature's material: Metal is Metal; Ethereal is None (nothing to cut); Inert
        /// is Concrete (solid, no signature); Neutral, Flesh and Insect are Flesh.</summary>
        internal static ChainsawContactMaterial CreatureMaterial(ChainsawCreatureSurface surface)
        {
            switch (surface)
            {
                case ChainsawCreatureSurface.Metal:
                    return ChainsawContactMaterial.Metal;
                case ChainsawCreatureSurface.Ethereal:
                    return ChainsawContactMaterial.None;
                case ChainsawCreatureSurface.Inert:
                    return ChainsawContactMaterial.Concrete;
                default:
                    return ChainsawContactMaterial.Flesh;
            }
        }

        /// <summary>The voice's output volume: its gain times the contact volume
        /// (<see cref="ChainsawContactFeel.ContactVolume"/>),
        /// each held to 0..1; a gain or volume of 0 (or NaN) is silent.</summary>
        internal static float OutputVolume(float gain, float volume)
        {
            float g = !(gain > 0f) ? 0f : gain > 1f ? 1f : gain;
            float v = !(volume > 0f) ? 0f : volume > 1f ? 1f : volume;
            return g * v;
        }

        /// <summary>
        /// The material the bar is sounding on this frame, per saw and peer.
        /// <list type="bullet">
        /// <item>Not <paramref name="running"/> (the engine is not revving): None.</item>
        /// <item>A creature tick within <paramref name="holdSeconds"/> wins over the world; a tick
        /// of no material (an ethereal creature) never counts.</item>
        /// <item>The local holder with a live first-person session
        /// (<paramref name="ownerProbeLive"/>): sounding exactly while the probe holds contact
        /// (<paramref name="probeContact"/>, already hysteresis-held), with the host's world tick
        /// material if one arrived within the hold, else <paramref name="probeMaterial"/>. A tick
        /// never keeps the sound once the probe lost the surface.</item>
        /// <item>Everyone else (host non-owner, remote observer, an owner without a session):
        /// sounding for the hold after each world tick, on that tick's material.</item>
        /// </list>
        /// The hold is the cutting bog's window (<see cref="ChainsawContactSaw.HoldSeconds"/>), so
        /// the sound and the engine's load release together. Times are on one clock;
        /// <see cref="float.NegativeInfinity"/> is no tick.
        /// </summary>
        internal static ChainsawContactMaterial ResolveTarget(
            bool running, bool ownerProbeLive, bool probeContact, ChainsawContactMaterial probeMaterial,
            float now, float lastWorldTickAt, ChainsawContactMaterial worldTickMaterial,
            float lastCreatureTickAt, ChainsawContactMaterial creatureMaterial, float holdSeconds)
        {
            if (!running)
                return ChainsawContactMaterial.None;

            if (creatureMaterial != ChainsawContactMaterial.None && WithinHold(now, lastCreatureTickAt, holdSeconds))
                return creatureMaterial;

            bool worldTick = worldTickMaterial != ChainsawContactMaterial.None
                && WithinHold(now, lastWorldTickAt, holdSeconds);
            if (ownerProbeLive)
            {
                if (!probeContact)
                    return ChainsawContactMaterial.None;
                return worldTick ? worldTickMaterial : probeMaterial;
            }

            return worldTick ? worldTickMaterial : ChainsawContactMaterial.None;
        }

        private static bool WithinHold(float now, float tickAt, float holdSeconds) => now - tickAt <= holdSeconds;

        /// <summary>
        /// One step of the voices toward <paramref name="target"/> (the step is clamped to [0, 0.1] s).
        /// None to a material starts the voice at 0 and raises it over <see cref="AttackSeconds"/>;
        /// a material to another moves the voice to the tail at its gain and starts the new voice at
        /// 0, both ramping over <see cref="CrossfadeSeconds"/> (a switch while a tail still sounds
        /// drops the older tail); a material to None lowers the voice over
        /// <see cref="ReleaseSeconds"/>; the same material again keeps the voice going (it is never
        /// restarted). Gains hold 0..1 and reaching 0 clears the slot.
        /// </summary>
        internal static ChainsawContactLoopEvents Step(
            ref ChainsawContactLoopState s, ChainsawContactMaterial target, float dt)
        {
            if (!(dt > 0f))
                dt = 0f;
            else if (dt > MaxStepSeconds)
                dt = MaxStepSeconds;

            s.VoiceGain = Clamp01(s.VoiceGain);
            s.TailGain = Clamp01(s.TailGain);
            bool wasSounding = s.IsSounding;
            var events = ChainsawContactLoopEvents.None;

            if (target != ChainsawContactMaterial.None)
            {
                if (s.Voice == ChainsawContactMaterial.None)
                {
                    s.Voice = target;
                    s.VoiceGain = 0f;
                    events |= ChainsawContactLoopEvents.Started;
                }
                else if (s.Voice != target)
                {
                    s.Tail = s.Voice;
                    s.TailGain = s.VoiceGain;
                    s.Voice = target;
                    s.VoiceGain = 0f;
                    events |= ChainsawContactLoopEvents.Switched;
                }
            }

            if (s.Voice != ChainsawContactMaterial.None)
            {
                if (target == ChainsawContactMaterial.None)
                {
                    s.VoiceGain = Clamp01(s.VoiceGain - dt / ReleaseSeconds);
                    if (s.VoiceGain <= 0f)
                        s.Voice = ChainsawContactMaterial.None;
                }
                else
                {
                    float seconds = s.Tail != ChainsawContactMaterial.None ? CrossfadeSeconds : AttackSeconds;
                    s.VoiceGain = Clamp01(s.VoiceGain + dt / seconds);
                }
            }

            if (s.Tail != ChainsawContactMaterial.None)
            {
                s.TailGain = Clamp01(s.TailGain - dt / CrossfadeSeconds);
                if (s.TailGain <= 0f)
                    s.Tail = ChainsawContactMaterial.None;
            }

            if (wasSounding && !s.IsSounding)
                events |= ChainsawContactLoopEvents.Stopped;
            return events;
        }

        private static float Clamp01(float v) => !(v > 0f) ? 0f : v > 1f ? 1f : v;

        /// <summary>
        /// Whether the owner's bar probe ran recently enough to be believed (#675 W8-C3): it ran on
        /// this frame's LateUpdate or the last frame's (the driver's Update comes before the
        /// LateUpdate that runs it). A probe that did not run (no bar seats, the first-person
        /// session paused) cannot say the bar is free or touching, so the owner falls back to the
        /// host's ticks like any other peer. <paramref name="lastProbeFrame"/> is
        /// <c>int.MinValue</c> when it never ran.
        /// </summary>
        internal static bool IsProbeLive(int lastProbeFrame, int frame) => lastProbeFrame >= frame - 1;
    }

    /// <summary>
    /// One saw's contact loop on one peer (#675 W8-C3): the host's contact ticks it has seen, the
    /// voices, and the target they follow. A struct field of the driver, <c>default</c> is a saw
    /// that has heard nothing; two saws on one peer share nothing.
    /// <para>
    /// <b>The hold is the host's interval plus the bog margin.</b> Every tick, world or creature,
    /// holds the sound for <see cref="HoldSeconds"/>: the server's <c>Cut Interval Seconds</c> plus
    /// the cutting bog's margin (<see cref="ChainsawAudioRules.LoadReleaseSeconds"/>), so the sound
    /// and the engine's load release together and the sound neither drops between the host's
    /// ticks nor outlasts the last one by more than the hold and the release. The key is per peer,
    /// so the server sizes it by its own and every client by the server's from the State message
    /// (v3), never by its own key; until a client has one (before its first State v3, or from an
    /// old host's v2) it takes the ceiling, <see cref="ChainsawRules.UnknownHostCutIntervalSeconds"/>,
    /// so the hold errs long (2.1 s). A creature tick wins before the owner's probe check
    /// (<see cref="ChainsawContactAudioRules.ResolveTarget"/>) and the world probe cannot say the
    /// creature is gone, so the hold governs the owner's creature sound as it does an observer's.
    /// </para>
    /// </summary>
    internal struct ChainsawContactSaw
    {
        public ChainsawContactLoopState Loop;
        private bool _hasWorldTick;
        private float _worldTickAt;
        private ChainsawContactMaterial _worldTickMaterial;
        private bool _hasCreatureTick;
        private float _creatureTickAt;
        private ChainsawContactMaterial _creatureMaterial;

        /// <summary>A world contact tick (the host's own, or a WorldContact message) on
        /// <paramref name="material"/>.</summary>
        public void NoteWorldTick(float now, ChainsawContactMaterial material)
        {
            if (material == ChainsawContactMaterial.None)
                return;

            _hasWorldTick = true;
            _worldTickAt = now;
            _worldTickMaterial = material;
        }

        /// <summary>A creature contact tick on <paramref name="material"/>; a creature that sounds
        /// nothing (<see cref="ChainsawContactMaterial.None"/>) is not a contact.</summary>
        public void NoteCreatureTick(float now, ChainsawContactMaterial material)
        {
            if (material == ChainsawContactMaterial.None)
                return;

            _hasCreatureTick = true;
            _creatureTickAt = now;
            _creatureMaterial = material;
        }

        /// <summary>How long a tick of either kind holds the sound on the server's
        /// <paramref name="hostCutIntervalSeconds"/>: <see cref="ChainsawAudioRules.LoadReleaseSeconds"/>,
        /// max(0.35 s, interval + 0.10 s), the cutting bog's window (see the type's summary).</summary>
        public static float HoldSeconds(float hostCutIntervalSeconds) =>
            ChainsawAudioRules.LoadReleaseSeconds(hostCutIntervalSeconds);

        /// <summary>Whether the owner's probe material can matter this frame: no creature and no
        /// world tick is within its hold, so <see cref="ChainsawContactAudioRules.ResolveTarget"/>
        /// would take it. Lets the presentation skip classifying the probe's collider otherwise.</summary>
        public bool NeedsProbeMaterial(float now, float hostCutIntervalSeconds)
        {
            float hold = HoldSeconds(hostCutIntervalSeconds);
            return !(_hasWorldTick && now - _worldTickAt <= hold)
                && !(_hasCreatureTick && now - _creatureTickAt <= hold);
        }

        /// <summary>One frame: resolves the target (<see cref="ChainsawContactAudioRules.ResolveTarget"/>)
        /// with the hold on the server's <paramref name="hostCutIntervalSeconds"/> and steps the
        /// voices to it. While not <paramref name="running"/> the remembered ticks are forgotten
        /// (the voices still release), so a re-rev away from the wall cannot replay the old
        /// material.</summary>
        public ChainsawContactLoopEvents Update(
            bool running, bool ownerProbeLive, bool probeContact, ChainsawContactMaterial probeMaterial,
            float now, float hostCutIntervalSeconds, float dt)
        {
            if (!running)
            {
                _hasWorldTick = false;
                _hasCreatureTick = false;
            }

            ChainsawContactMaterial target = ChainsawContactAudioRules.ResolveTarget(
                running, ownerProbeLive, probeContact, probeMaterial, now,
                _hasWorldTick ? _worldTickAt : float.NegativeInfinity, _worldTickMaterial,
                _hasCreatureTick ? _creatureTickAt : float.NegativeInfinity, _creatureMaterial,
                HoldSeconds(hostCutIntervalSeconds));
            return ChainsawContactAudioRules.Step(ref Loop, target, dt);
        }

        /// <summary>Silence at once, and forget every tick, so one seen before a stop never revives
        /// the sound.</summary>
        public void Reset() => this = default;
    }
}
