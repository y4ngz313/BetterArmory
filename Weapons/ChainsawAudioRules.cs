using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// What one engine-state change does to the chainsaw's sound (#675,
    /// <c>docs/weapons/27-chainsaw-audio.md#audio</c>): a move between
    /// <see cref="ChainsawEngineSound"/> states, named so the mix answers each with an envelope, a
    /// throttle move or a transient instead of a cut.
    /// </summary>
    internal enum ChainsawEngineCue : byte
    {
        /// <summary>The engine state did not change.</summary>
        None,
        /// <summary>Off to Idle: the saw started (or resumed after a pocket); the loops fade in.</summary>
        Start,
        /// <summary>Off to Running: started with the rev already held; the loops fade in toward
        /// the running loop and the rev plays.</summary>
        StartRevving,
        /// <summary>Idle to Running.</summary>
        RevUp,
        /// <summary>Running to Idle.</summary>
        RevDown,
        /// <summary>Running to Off on an equipped saw whose meter ran out.</summary>
        Stall,
        /// <summary>Any other move to Off: pocket, drop, death, cancel.</summary>
        Stop,
    }

    /// <summary>
    /// What the presentation must do to its audio sources after one
    /// <see cref="ChainsawAudioRules.Step"/> (#675). Volume and pitch are written every frame from
    /// the gain and pitch functions, so these are only the starts and stops; a Stop is only ever
    /// emitted on a step that left that voice's gain at exactly 0.
    /// </summary>
    [Flags]
    internal enum ChainsawAudioCommands : byte
    {
        None = 0,
        /// <summary>Set both loop clips, volume 0, play the idle and running loops.</summary>
        StartLoops = 1,
        /// <summary>Stop both loops: the envelope reached 0.</summary>
        StopLoops = 2,
        /// <summary>Play <c>Chainsaw_Rev</c> once on the Accel voice.</summary>
        PlayAccel = 4,
        /// <summary>Stop the Accel voice: its gain faded to 0.</summary>
        StopAccel = 8,
    }

    /// <summary>One frame's input to <see cref="ChainsawAudioRules.Step"/> (#675), all read from
    /// the replicated state and this peer's own clock; nothing here is written back.</summary>
    internal struct ChainsawAudioInput
    {
        /// <summary><see cref="ChainsawRules.ResolveEngineSound"/> for this frame.</summary>
        public ChainsawEngineSound Engine;
        /// <summary>Held, not pocketed, holder alive: tells a stall from a stop.</summary>
        public bool Equipped;
        /// <summary>The state's meter: an empty meter on an equipped saw is a stall.</summary>
        public float MeterSeconds;
        /// <summary>This peer's time in seconds, on the clock the contact stamp uses.</summary>
        public float Now;
        /// <summary>Seconds since the last step; <see cref="ChainsawAudioRules.Step"/> clamps it to
        /// [0, 0.1], so a hitch never jumps a fade.</summary>
        public float DeltaSeconds;
        /// <summary>When this peer last saw a contact tick (a creature cut or a world contact);
        /// <see cref="float.NegativeInfinity"/> when none.</summary>
        public float LastContactAt;
        /// <summary>How long the load holds after the last tick
        /// (<see cref="ChainsawAudioRules.LoadReleaseSeconds"/>).</summary>
        public float ReleaseSeconds;
    }

    /// <summary>
    /// The chainsaw's audio mix state, per saw and per peer (#675): the engine envelope and its
    /// pitch sag, the throttle that crossfades the two loops, the cutting load that bogs the
    /// running loop, and the rev one-shot's gain, plus which voices the rules believe are playing.
    /// <c>default</c> is silence with the engine Off.
    /// </summary>
    internal struct ChainsawAudioMix
    {
        /// <summary>The engine state of the last step (default Off).</summary>
        public ChainsawEngineSound Engine;
        /// <summary>Engine envelope E (0 to 1), scaling both loops.</summary>
        public float Envelope;
        public float EnvelopeTarget;
        /// <summary>Linear rate toward <see cref="EnvelopeTarget"/>, in units per second.</summary>
        public float EnvelopeRate;
        /// <summary>The pitch drop at an envelope of 0 for the envelope move in progress (start,
        /// stop or stall): the loops' pitch is scaled by 1 − PitchSag · (1 − E).</summary>
        public float PitchSag;
        /// <summary>Throttle T: 0 is the idle loop, 1 the running loop.</summary>
        public float Throttle;
        public float ThrottleTarget;
        /// <summary>Cutting load L (0 to 1): no voice of its own, it bogs the running loop's
        /// pitch and lifts its gain.</summary>
        public float Load;
        public float AccelGain;
        public float AccelTarget;
        /// <summary>Linear rate toward <see cref="AccelTarget"/>, in units per second.</summary>
        public float AccelRate;
        public bool LoopsPlaying;
        public bool AccelPlaying;
    }

    /// <summary>
    /// The chainsaw's sound model (#675, <c>docs/weapons/27-chainsaw-audio.md#audio</c>), kept
    /// free of Unity like <see cref="ChainsawRules"/> so it can be exercised on its own. Lawson
    /// heard the saw's sounds start and end suddenly and not belong together, so it follows the
    /// Bundy enemy's technique on the saw's five existing clips: the idle and running loops
    /// crossfaded by a smoothed throttle, the rev one-shot on top, and envelopes instead of cuts.
    /// The rev-down, the stall and the cutting load have no clips of their own: they are the
    /// running loop's gain and pitch (the throttle falling, the envelope dying with a deep pitch
    /// sag, the load bogging it). A voice stops only on the step its gain reaches 0 with its target
    /// 0; despawn is the presentation's only hard stop.
    /// <para>
    /// It reads only the replicated state and this peer's contact ticks, so the server, the holder
    /// and every remote run the same model and need no message of their own.
    /// </para>
    /// </summary>
    internal static class ChainsawAudioRules
    {
        /// <summary>Engine envelope 0 to 1 on a start: the loops come in under the pull's tail.</summary>
        internal const float StartFadeSeconds = 0.30f;
        /// <summary>Engine envelope 1 to 0 on a stop (pocket, drop, death, cancel); the rev
        /// one-shot fades with it.</summary>
        internal const float StopFadeSeconds = 0.25f;
        /// <summary>Engine envelope 1 to 0 on a stall, long enough for the running loop to be heard
        /// dying in pitch.</summary>
        internal const float StallFadeSeconds = 0.70f;
        /// <summary>Pitch sag while the loops fade in: the engine catches and climbs to speed.</summary>
        internal const float StartPitchSag = 0.15f;
        /// <summary>Pitch sag while the loops fade out on a stop: the engine winds down.</summary>
        internal const float StopPitchSag = 0.15f;
        /// <summary>Pitch sag while the loops fade out on a stall: the engine chokes.</summary>
        internal const float StallPitchSag = 0.50f;
        /// <summary>Throttle time constant toward the running loop.</summary>
        internal const float ThrottleRiseSeconds = 0.12f;
        /// <summary>Throttle time constant back to the idle loop: the rev-down, heard as the
        /// running loop's pitch falling while it crossfades into the idle.</summary>
        internal const float ThrottleFallSeconds = 0.30f;
        /// <summary>A rev one-shot still sounding fades out over this on a rev down.</summary>
        internal const float AccelCutOnRevDownSeconds = 0.08f;
        /// <summary>A rev one-shot still sounding fades out over this on a stall.</summary>
        internal const float OneShotCutSeconds = 0.06f;
        /// <summary>Cutting load 0 to 1 on a contact tick.</summary>
        internal const float LoadAttackSeconds = 0.06f;
        /// <summary>Cutting load 1 to 0 once the release timeout has passed.</summary>
        internal const float LoadReleaseRampSeconds = 0.40f;
        /// <summary>Floor of the release timeout (<see cref="LoadReleaseSeconds"/>).</summary>
        internal const float MinLoadReleaseSeconds = 0.35f;
        /// <summary>Slack over the cut interval, so a tick stream with network jitter up to this
        /// holds the load instead of fluttering it.</summary>
        internal const float LoadReleaseJitterSeconds = 0.10f;
        /// <summary>An interrupted pull's sound fades out over this instead of cutting.</summary>
        internal const float PullCutSeconds = 0.08f;
        /// <summary>Idle loop pitch rise at full throttle, so the crossfade reads as one engine.</summary>
        internal const float IdlePitchRise = 0.25f;
        /// <summary>Running loop pitch at zero throttle, rising to 1 at full throttle.</summary>
        internal const float RunningPitchFloor = 0.72f;
        /// <summary>Running loop pitch drop under full load: the chain bogs in the cut.</summary>
        internal const float BogDepth = 0.12f;
        /// <summary>Running loop gain lift under full load: the engine labours in the cut.</summary>
        internal const float LoadGainBoost = 0.10f;
        /// <summary>The throttle snaps onto its target within this, so it settles exactly.</summary>
        internal const float SnapEpsilon = 0.001f;

        // Per-voice level constants: the gain functions include them, so the mix is tuned here.
        internal const float IdleLevel = 1.0f;
        internal const float RunningLevel = 0.9f;
        internal const float AccelLevel = 1.0f;
        internal const float PullLevel = 1.0f;

        /// <summary>Longest step <see cref="Step"/> takes: a hitch slows a fade, never skips it.</summary>
        private const float MaxStepSeconds = 0.1f;
        private const double HalfPi = Math.PI * 0.5;

        /// <summary>
        /// The cue for one engine-state change: none while it holds; from Off, Start (to Idle) or
        /// StartRevving (to Running); between the two, RevUp or RevDown; into Off, Stall when a
        /// running, equipped saw's meter is empty, otherwise Stop. A remote that extrapolates the
        /// meter to 0 a heartbeat before the server's release lands hears a stall, then a start.
        /// </summary>
        internal static ChainsawEngineCue ResolveEngineCue(
            ChainsawEngineSound previous, ChainsawEngineSound next, bool equipped, float meterSeconds)
        {
            if (previous == next)
                return ChainsawEngineCue.None;

            switch (next)
            {
                case ChainsawEngineSound.Idle:
                    return previous == ChainsawEngineSound.Off ? ChainsawEngineCue.Start : ChainsawEngineCue.RevDown;
                case ChainsawEngineSound.Running:
                    return previous == ChainsawEngineSound.Off ? ChainsawEngineCue.StartRevving : ChainsawEngineCue.RevUp;
                default:
                    return previous == ChainsawEngineSound.Running && equipped && meterSeconds <= 0f
                        ? ChainsawEngineCue.Stall
                        : ChainsawEngineCue.Stop;
            }
        }

        /// <summary>
        /// How long the load holds after the last contact tick: max(0.35 s, interval + 0.10 s), on
        /// the server's <c>Cut Interval Seconds</c> (a client's from the State, #675 W8-C3,
        /// <c>ChainsawPresentationFrame.HostCutIntervalSeconds</c>), so the default ~1.33 Hz
        /// tick stream (0.75 s) holds it through network jitter. A non-finite interval takes the floor.
        /// </summary>
        internal static float LoadReleaseSeconds(float cutIntervalSeconds)
        {
            if (!ChainsawRules.IsFinite(cutIntervalSeconds))
                return MinLoadReleaseSeconds;
            return Math.Max(MinLoadReleaseSeconds, cutIntervalSeconds + LoadReleaseJitterSeconds);
        }

        /// <summary>
        /// One step of the throttle toward <paramref name="target"/>: exponential, with
        /// <see cref="ThrottleRiseSeconds"/> going up and <see cref="ThrottleFallSeconds"/> coming
        /// down (frame-rate independent), snapped onto the target within
        /// <see cref="SnapEpsilon"/> so it settles exactly. A non-finite throttle takes the target;
        /// a step that is not positive and finite moves nothing.
        /// </summary>
        internal static float StepThrottle(float throttle, float target, float deltaSeconds)
        {
            if (!ChainsawRules.IsFinite(throttle))
                return target;

            if (deltaSeconds > 0f && ChainsawRules.IsFinite(deltaSeconds))
            {
                float timeConstant = target > throttle ? ThrottleRiseSeconds : ThrottleFallSeconds;
                throttle += (target - throttle) * (1f - (float)Math.Exp(-deltaSeconds / timeConstant));
            }

            return Math.Abs(target - throttle) <= SnapEpsilon ? target : throttle;
        }

        /// <summary>
        /// One linear step of <paramref name="gain"/> toward <paramref name="target"/> at
        /// <paramref name="ratePerSecond"/>, landing exactly on the target when it is within this
        /// step. True when the step leaves the gain at exactly 0 with the target 0 (a gain already
        /// there counts), which is the only moment its voice may stop; the caller's playing flag
        /// makes that one stop. A non-finite gain takes the target; a step or rate that is not
        /// positive moves nothing.
        /// </summary>
        internal static bool StepFade(ref float gain, float target, float ratePerSecond, float deltaSeconds)
        {
            if (!ChainsawRules.IsFinite(gain))
            {
                gain = target;
            }
            else if (deltaSeconds > 0f && ratePerSecond > 0f)
            {
                float step = ratePerSecond * deltaSeconds;
                float delta = target - gain;
                gain = Math.Abs(delta) <= step ? target : gain + (delta > 0f ? step : -step);
            }

            return target == 0f && gain == 0f;
        }

        /// <summary>
        /// One frame of the mix. In order: the step is clamped to [0, 0.1] s; the engine-state
        /// change's cue (<see cref="ResolveEngineCue"/>) sets targets, rates and the pitch sag and
        /// plays the rev; the engine state is recorded; the throttle, envelope, rev gain and load
        /// advance; then every voice whose gain reached 0 with its target 0 stops.
        /// <list type="bullet">
        /// <item>Start / StartRevving: envelope to 1 over <see cref="StartFadeSeconds"/> with the
        /// <see cref="StartPitchSag"/>; loops not already playing start at envelope and throttle 0;
        /// the throttle heads for 0 (Start) or 1 (StartRevving, which also plays the rev).</item>
        /// <item>RevUp: throttle to 1 and the rev plays; an envelope still fading out comes back up
        /// as a start.</item>
        /// <item>RevDown: throttle to 0, which is the rev-down (the running loop's pitch falls
        /// toward <see cref="RunningPitchFloor"/> as it crossfades into the idle); the rev fades
        /// over <see cref="AccelCutOnRevDownSeconds"/>.</item>
        /// <item>Stall: envelope to 0 over <see cref="StallFadeSeconds"/> with the
        /// <see cref="StallPitchSag"/> and the throttle frozen where it is (its target set to its
        /// value, so a rev-up or rev-down in progress stops moving), so the running loop dies in
        /// pitch; the rev fades over <see cref="OneShotCutSeconds"/>.</item>
        /// <item>Stop: envelope and rev to 0 over <see cref="StopFadeSeconds"/> with the
        /// <see cref="StopPitchSag"/>, the throttle frozen the same way, so the loops' pitch and
        /// gain only fall while the engine winds down. A resume sets the throttle's target again.</item>
        /// <item>Cutting: the load heads for 1 while Running with the loops playing and a tick
        /// within <see cref="ChainsawAudioInput.ReleaseSeconds"/>, else for 0; up over
        /// <see cref="LoadAttackSeconds"/>, down over <see cref="LoadReleaseRampSeconds"/>.</item>
        /// <item>The envelope reaching 0 stops both loops together and resets the throttle and the
        /// load to 0, so a resume starts at idle.</item>
        /// </list>
        /// </summary>
        internal static ChainsawAudioCommands Step(ref ChainsawAudioMix mix, in ChainsawAudioInput input)
        {
            ChainsawAudioCommands commands = ChainsawAudioCommands.None;
            float dt = input.DeltaSeconds;
            if (!(dt > 0f))
                dt = 0f;
            else if (dt > MaxStepSeconds)
                dt = MaxStepSeconds;

            switch (ResolveEngineCue(mix.Engine, input.Engine, input.Equipped, input.MeterSeconds))
            {
                case ChainsawEngineCue.Start:
                    commands |= ApplyStart(ref mix, revving: false);
                    break;
                case ChainsawEngineCue.StartRevving:
                    commands |= ApplyStart(ref mix, revving: true);
                    commands |= PlayAccel(ref mix);
                    break;
                case ChainsawEngineCue.RevUp:
                    mix.ThrottleTarget = 1f;
                    commands |= PlayAccel(ref mix);
                    if (mix.EnvelopeTarget < 1f)
                    {
                        mix.EnvelopeTarget = 1f;
                        mix.EnvelopeRate = 1f / StartFadeSeconds;
                        mix.PitchSag = StartPitchSag;
                    }
                    break;
                case ChainsawEngineCue.RevDown:
                    mix.ThrottleTarget = 0f;
                    mix.AccelTarget = 0f;
                    mix.AccelRate = 1f / AccelCutOnRevDownSeconds;
                    break;
                case ChainsawEngineCue.Stall:
                    mix.EnvelopeTarget = 0f;
                    mix.EnvelopeRate = 1f / StallFadeSeconds;
                    mix.PitchSag = StallPitchSag;
                    mix.ThrottleTarget = mix.Throttle;
                    mix.AccelTarget = 0f;
                    mix.AccelRate = 1f / OneShotCutSeconds;
                    break;
                case ChainsawEngineCue.Stop:
                    mix.EnvelopeTarget = 0f;
                    mix.EnvelopeRate = 1f / StopFadeSeconds;
                    mix.PitchSag = StopPitchSag;
                    mix.ThrottleTarget = mix.Throttle;
                    mix.AccelTarget = 0f;
                    mix.AccelRate = 1f / StopFadeSeconds;
                    break;
            }

            mix.Engine = input.Engine;

            mix.Throttle = StepThrottle(mix.Throttle, mix.ThrottleTarget, dt);
            bool envelopeDown = StepFade(ref mix.Envelope, mix.EnvelopeTarget, mix.EnvelopeRate, dt);
            bool accelDown = StepFade(ref mix.AccelGain, mix.AccelTarget, mix.AccelRate, dt);

            bool loaded = input.Engine == ChainsawEngineSound.Running && mix.LoopsPlaying
                && input.Now - input.LastContactAt <= input.ReleaseSeconds;
            if (loaded)
                StepFade(ref mix.Load, 1f, 1f / LoadAttackSeconds, dt);
            else
                StepFade(ref mix.Load, 0f, 1f / LoadReleaseRampSeconds, dt);

            if (envelopeDown && mix.LoopsPlaying)
            {
                commands |= ChainsawAudioCommands.StopLoops;
                mix.LoopsPlaying = false;
                mix.Throttle = 0f;
                mix.ThrottleTarget = 0f;
                mix.Load = 0f;
            }

            if (accelDown && mix.AccelPlaying)
            {
                commands |= ChainsawAudioCommands.StopAccel;
                mix.AccelPlaying = false;
            }

            return commands;
        }

        /// <summary>Idle loop gain: E · cos(T · π/2) · level (equal-power crossfade).</summary>
        internal static float IdleGain(in ChainsawAudioMix m) =>
            m.Envelope * (float)Math.Cos(m.Throttle * HalfPi) * IdleLevel;

        /// <summary>Running loop gain: E · sin(T · π/2) · level (equal-power crossfade), lifted by
        /// <see cref="LoadGainBoost"/> under the load.</summary>
        internal static float RunningGain(in ChainsawAudioMix m) =>
            m.Envelope * (float)Math.Sin(m.Throttle * HalfPi) * RunningLevel * (1f + LoadGainBoost * m.Load);

        /// <summary>Idle loop pitch: the sag times 1 + <see cref="IdlePitchRise"/> · T.</summary>
        internal static float IdlePitch(in ChainsawAudioMix m) =>
            Sag(m) * (1f + IdlePitchRise * m.Throttle);

        /// <summary>Running loop pitch: the sag times the throttle's rise from
        /// <see cref="RunningPitchFloor"/> to 1, bogged by <see cref="BogDepth"/> under the load.</summary>
        internal static float RunningPitch(in ChainsawAudioMix m) =>
            Sag(m) * (RunningPitchFloor + (1f - RunningPitchFloor) * m.Throttle) * (1f - BogDepth * m.Load);

        /// <summary>Rev one-shot gain, with its level.</summary>
        internal static float AccelGain(in ChainsawAudioMix m) => m.AccelGain * AccelLevel;

        /// <summary>Pitch sag 1 − <see cref="ChainsawAudioMix.PitchSag"/> · (1 − E).</summary>
        private static float Sag(in ChainsawAudioMix m) => 1f - m.PitchSag * (1f - m.Envelope);

        /// <summary>Start and StartRevving: the envelope fades in with the start's pitch sag; loops
        /// not already playing (a stop still fading keeps its loops) start silent at idle throttle.</summary>
        private static ChainsawAudioCommands ApplyStart(ref ChainsawAudioMix mix, bool revving)
        {
            ChainsawAudioCommands commands = ChainsawAudioCommands.None;
            mix.EnvelopeTarget = 1f;
            mix.EnvelopeRate = 1f / StartFadeSeconds;
            mix.PitchSag = StartPitchSag;
            if (!mix.LoopsPlaying)
            {
                commands = ChainsawAudioCommands.StartLoops;
                mix.LoopsPlaying = true;
                mix.Envelope = 0f;
                mix.Throttle = 0f;
            }

            mix.ThrottleTarget = revving ? 1f : 0f;
            return commands;
        }

        /// <summary>The rev at full gain. A new instance layers over any tail still sounding.</summary>
        private static ChainsawAudioCommands PlayAccel(ref ChainsawAudioMix mix)
        {
            mix.AccelGain = 1f;
            mix.AccelTarget = 1f;
            mix.AccelPlaying = true;
            return ChainsawAudioCommands.PlayAccel;
        }
    }
}
