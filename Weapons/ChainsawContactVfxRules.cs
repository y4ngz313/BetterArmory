namespace Y4NGZUpgrades.Weapons
{
    /// <summary>What one presented world-contact event does to a saw's contact emitter (#765 W9-C,
    /// <see cref="ChainsawContactVfxRules.OnEvent"/>).</summary>
    internal enum ChainsawContactVfxCommand : byte
    {
        /// <summary>Nothing is live on this saw: this family's emitter starts at the point, its
        /// emission ramping up from 0.</summary>
        Start,
        /// <summary>This family's emitter is live: it glides to the new point.</summary>
        Move,
        /// <summary>Another family's emitter is live: that one stops emitting (its particles finish)
        /// and this family's starts at the point.</summary>
        Swap,
    }

    /// <summary>Why a saw's contact emitters are torn down (#765 W9-C).</summary>
    internal enum ChainsawContactVfxLifecycle : byte
    {
        /// <summary>The saw is pocketed or otherwise not equipped.</summary>
        Unequipped,
        /// <summary>The holder dropped it, died or left.</summary>
        HolderLost,
        /// <summary>A round boundary (<c>CancelForRound</c>).</summary>
        RoundReset,
        /// <summary>The saw's NetworkObject despawned.</summary>
        Despawned,
        /// <summary>The driver is destroyed without a despawn.</summary>
        Destroyed,
    }

    /// <summary>How the emitters go on a lifecycle event (<see cref="ChainsawContactVfxRules.Teardown"/>).</summary>
    internal enum ChainsawContactVfxTeardown : byte
    {
        /// <summary>The live emitter stops emitting at once; every pooled instance is destroyed as
        /// soon as its particles have died, so the cut never vanishes mid-air.</summary>
        StopThenRelease,
        /// <summary>Every pooled instance is destroyed now: the saw or the round is going away.</summary>
        ReleaseNow,
    }

    /// <summary>Why the live contact emitter stops this frame (#765 W11-A,
    /// <see cref="ChainsawContactVfxRules.ResolveStop"/>), or <see cref="None"/>.</summary>
    internal enum ChainsawContactVfxStop : byte
    {
        None,
        /// <summary>No event within the hold (<see cref="ChainsawContactVfxRules.HoldSeconds"/>), the backstop.</summary>
        Expired,
        /// <summary>The rev this peer saw rise while the emitter was live stopped: the holder let go
        /// of the trigger.</summary>
        Stopped,
    }

    /// <summary>One saw's contact-emitter state on one peer (#765 W9-C).</summary>
    internal struct ChainsawContactVfxState
    {
        /// <summary>The family slot emitting now (<see cref="ChainsawContactVfxRules.SlotFor"/>), -1 for none.</summary>
        public int LiveSlot;
        /// <summary>When the last event arrived (<c>Time.time</c>).</summary>
        public float LastEventAt;
        /// <summary>When the live emitter started, the start of its emission ramp.</summary>
        public float StartedAt;
        /// <summary>One bit per family slot that has an instance in this saw's pool.</summary>
        public int PooledMask;
        /// <summary>The pool is destroyed as soon as no instance has live particles
        /// (<see cref="ChainsawContactVfxTeardown.StopThenRelease"/>); a new event cancels it.</summary>
        public bool ReleasePending;
        /// <summary>This peer has seen the saw revving while an emitter was live, so a rev that stops
        /// now is the holder letting go (#765 W11-A, <see cref="ChainsawContactVfxRules.ResolveStop"/>).</summary>
        public bool RevSeen;
        /// <summary>One bit per family slot whose stopped instance is rushing its leftover particles
        /// (#765 W11-A, <see cref="ChainsawContactVfxRules.SimulationSpeed"/>).</summary>
        public int RushedMask;

        internal static ChainsawContactVfxState Idle => new ChainsawContactVfxState
        {
            LiveSlot = -1,
            LastEventAt = float.NegativeInfinity,
            StartedAt = float.NegativeInfinity,
        };
    }

    /// <summary>
    /// The chainsaw's world-contact emitter rules (#765 W9-C), Unity-free so the rule checks can
    /// reach them. While the host's world-contact ticks keep arriving, each peer keeps one looping
    /// emitter of the contact's family at the contact point (<see cref="ChainsawContactVfx"/>):
    /// sparks off metal, dust and grit off concrete (and every surface the family table does not
    /// name), sawdust and chips off wood. The firearm <c>Y4NGZ_HitImpact_*</c> bursts never play
    /// for the saw.
    ///
    /// <b>Hold.</b> The ticks come one cut interval apart (0.75 s by default, about 1.33 Hz), so
    /// an emitter that stopped a fixed 0.25 s after each tick would strobe on for a third of the
    /// time. It holds for the host's cut interval plus <see cref="StopSlackSeconds"/>
    /// (<see cref="HoldSeconds"/>): continuous while the bar stays on the surface, stopping 0.25 s
    /// after the tick that would have come next. The hold is the backstop (#765 W11-A): the emitter
    /// stops first when the host publishes the world contact's release (<see cref="Release"/>) or
    /// on the rev edge this peer sees (<see cref="ResolveStop"/>).
    ///
    /// <b>Rush.</b> Every stop leaves the stopped instance's particles to finish, rushed
    /// (#765 W11-A): its systems simulate at <see cref="RushSpeed"/> so the authored 0.9-1.2 s tail
    /// ends in about <see cref="RushSeconds"/>, and a start plays at 1.0 again
    /// (<see cref="SimulationSpeed"/>). Nothing is cleared, so the particles die in place.
    /// </summary>
    internal static class ChainsawContactVfxRules
    {
        internal const string MetalPrefab = "Y4NGZ_SawContact_Metal";
        internal const string ConcretePrefab = "Y4NGZ_SawContact_Concrete";
        internal const string WoodPrefab = "Y4NGZ_SawContact_Wood";

        internal const int MetalSlot = 0;
        internal const int ConcreteSlot = 1;
        internal const int WoodSlot = 2;
        internal const int SlotCount = 3;

        /// <summary>The emitter keeps running this long past the tick that would have come next.</summary>
        internal const float StopSlackSeconds = 0.25f;
        /// <summary>A started emitter's rate rises from 0 to its authored rate over this.</summary>
        internal const float RampSeconds = 0.1f;
        /// <summary>A live emitter glides to a new contact point over this.</summary>
        internal const float MoveSeconds = 0.1f;
        /// <summary>The emitter sits this far off the surface along the normal.</summary>
        internal const float NormalOffsetMetres = 0.01f;
        /// <summary>A stopped instance's leftover particles finish in about this (#765 W11-A,
        /// <see cref="RushSpeed"/>).</summary>
        internal const float RushSeconds = 0.3f;
        /// <summary>The tail a rush assumes when the instance's read one is not a positive finite
        /// number: the longest authored family tail (#765 W11-A).</summary>
        internal const float RushFallbackTailSeconds = 1.2f;
        /// <summary>The fastest a rush ever simulates (#765 W11-A).</summary>
        internal const float MaxRushSpeed = 8f;

        private static readonly string[] PrefabNames = { MetalPrefab, ConcretePrefab, WoodPrefab };

        /// <summary>The family slot of a wire family byte: Metal and Wood their own, Default and any
        /// value this build does not know concrete.</summary>
        internal static int SlotFor(byte wireFamily)
        {
            if (wireFamily == (byte)WeaponWorldImpactFamily.Metal)
                return MetalSlot;
            if (wireFamily == (byte)WeaponWorldImpactFamily.Wood)
                return WoodSlot;
            return ConcreteSlot;
        }

        /// <summary>The bundle prefab of a family slot; an out-of-range slot is concrete.</summary>
        internal static string PrefabName(int slot) =>
            slot >= 0 && slot < SlotCount ? PrefabNames[slot] : ConcretePrefab;

        /// <summary>How long after the last event the emitter keeps running: the host's cut interval
        /// (none when it is not a positive finite number) plus <see cref="StopSlackSeconds"/>.</summary>
        internal static float HoldSeconds(float cutIntervalSeconds) =>
            (IsFinite(cutIntervalSeconds) && cutIntervalSeconds > 0f ? cutIntervalSeconds : 0f) + StopSlackSeconds;

        /// <summary>One presented world-contact event in family <paramref name="slot"/> at
        /// <paramref name="now"/>: what the emitters do, and the slot that stops on a
        /// <see cref="ChainsawContactVfxCommand.Swap"/> (-1 otherwise). The slot joins the pool, a
        /// pending release is cancelled, and the slot started or moved is no longer rushed
        /// (#765 W11-A).</summary>
        internal static ChainsawContactVfxCommand OnEvent(
            ref ChainsawContactVfxState state, float now, int slot, out int stoppedSlot)
        {
            if (slot < 0 || slot >= SlotCount)
                slot = ConcreteSlot;

            ChainsawContactVfxCommand command;
            stoppedSlot = -1;
            if (state.LiveSlot < 0)
            {
                command = ChainsawContactVfxCommand.Start;
                state.StartedAt = now;
            }
            else if (state.LiveSlot == slot)
            {
                command = ChainsawContactVfxCommand.Move;
            }
            else
            {
                command = ChainsawContactVfxCommand.Swap;
                stoppedSlot = state.LiveSlot;
                state.StartedAt = now;
            }

            state.LiveSlot = slot;
            state.LastEventAt = now;
            state.PooledMask |= 1 << slot;
            state.RushedMask &= ~(1 << slot);
            state.ReleasePending = false;
            return command;
        }

        /// <summary>The live emitter has outlived its hold (<see cref="HoldSeconds"/>) and stops.</summary>
        internal static bool ShouldStop(in ChainsawContactVfxState state, float now, float holdSeconds) =>
            state.LiveSlot >= 0
            && (!IsFinite(now) || !IsFinite(state.LastEventAt) || now - state.LastEventAt > holdSeconds);

        /// <summary>
        /// What stops the live emitter this frame (#765 W11-A), first cause first: the rev this peer
        /// saw rise while it was live stops (<see cref="ChainsawContactVfxStop.Stopped"/>; a peer
        /// whose replicated rev never rose falls back to the hold); no event within
        /// <paramref name="holdSeconds"/> (<see cref="ChainsawContactVfxStop.Expired"/>,
        /// <see cref="ShouldStop"/>). Latches <see cref="ChainsawContactVfxState.RevSeen"/> while
        /// an emitter is live; the caller stops the emitter and <see cref="Expire"/>s.
        /// </summary>
        internal static ChainsawContactVfxStop ResolveStop(
            ref ChainsawContactVfxState state, float now, float holdSeconds, bool revving)
        {
            if (state.LiveSlot < 0)
                return ChainsawContactVfxStop.None;
            if (state.RevSeen && !revving)
                return ChainsawContactVfxStop.Stopped;
            state.RevSeen |= revving;
            return ShouldStop(in state, now, holdSeconds) ? ChainsawContactVfxStop.Expired : ChainsawContactVfxStop.None;
        }

        /// <summary>The host released the saw's world contact (#765 W11-A): the live slot, which
        /// the caller stops, and the state <see cref="Expire"/>d; -1, changing nothing, when no
        /// emitter is live.</summary>
        internal static int Release(ref ChainsawContactVfxState state)
        {
            int slot = state.LiveSlot;
            if (slot < 0)
                return -1;
            Expire(ref state);
            return slot;
        }

        /// <summary>The live emitter stops emitting: no slot is live, the pool is kept, and the rev
        /// latch starts over (#765 W11-A).</summary>
        internal static void Expire(ref ChainsawContactVfxState state)
        {
            state.LiveSlot = -1;
            state.StartedAt = float.NegativeInfinity;
            state.RevSeen = false;
        }

        /// <summary>Family <paramref name="slot"/>'s instance stopped and rushes its leftover
        /// particles (#765 W11-A); an out-of-range slot marks nothing.</summary>
        internal static void MarkRushed(ref ChainsawContactVfxState state, int slot)
        {
            if (slot >= 0 && slot < SlotCount)
                state.RushedMask |= 1 << slot;
        }

        /// <summary>Family <paramref name="slot"/>'s instance is rushing (#765 W11-A).</summary>
        internal static bool IsRushed(in ChainsawContactVfxState state, int slot) =>
            slot >= 0 && slot < SlotCount && (state.RushedMask & (1 << slot)) != 0;

        /// <summary>The simulation speed that finishes a stopped instance's tail of
        /// <paramref name="tailSeconds"/> (its longest start lifetime) in about
        /// <see cref="RushSeconds"/> (#765 W11-A): tail / <see cref="RushSeconds"/>, never below 1
        /// nor above <see cref="MaxRushSpeed"/>; a tail that is not a positive finite number reads as
        /// <see cref="RushFallbackTailSeconds"/>. Metal and wood (1.2 s) rush at 4x, concrete
        /// (0.9 s) at 3x.</summary>
        internal static float RushSpeed(float tailSeconds)
        {
            float tail = IsFinite(tailSeconds) && tailSeconds > 0f ? tailSeconds : RushFallbackTailSeconds;
            float speed = tail / RushSeconds;
            if (speed < 1f)
                return 1f;
            return speed > MaxRushSpeed ? MaxRushSpeed : speed;
        }

        /// <summary>Family <paramref name="slot"/>'s simulation speed (#765 W11-A):
        /// <see cref="RushSpeed"/> of its <paramref name="tailSeconds"/> while it is rushed
        /// (<see cref="IsRushed"/>), else 1.</summary>
        internal static float SimulationSpeed(in ChainsawContactVfxState state, int slot, float tailSeconds) =>
            IsRushed(in state, slot) ? RushSpeed(tailSeconds) : 1f;

        /// <summary>The emission ramp's weight, 0 at the start to 1 after <see cref="RampSeconds"/>.</summary>
        internal static float RampWeight(float now, float startedAt) => Progress(now, startedAt, RampSeconds);

        /// <summary>The glide's weight, 0 at the event to 1 after <see cref="MoveSeconds"/>.</summary>
        internal static float MoveWeight(float now, float movedAt) => Progress(now, movedAt, MoveSeconds);

        /// <summary>A lifecycle event: no slot is live afterwards. Unequip and a lost holder stop and
        /// release once the particles have died; a round reset, a despawn and a destroyed driver
        /// release now, and the pool and rushed masks clear.</summary>
        internal static ChainsawContactVfxTeardown Teardown(ref ChainsawContactVfxState state, ChainsawContactVfxLifecycle lifecycle)
        {
            Expire(ref state);
            state.LastEventAt = float.NegativeInfinity;
            switch (lifecycle)
            {
                case ChainsawContactVfxLifecycle.Unequipped:
                case ChainsawContactVfxLifecycle.HolderLost:
                    state.ReleasePending = state.PooledMask != 0;
                    return ChainsawContactVfxTeardown.StopThenRelease;
                default:
                    state.PooledMask = 0;
                    state.RushedMask = 0;
                    state.ReleasePending = false;
                    return ChainsawContactVfxTeardown.ReleaseNow;
            }
        }

        /// <summary>A pending release finished: every pooled instance's particles had died and each
        /// was destroyed, so none is rushed either.</summary>
        internal static void Released(ref ChainsawContactVfxState state)
        {
            state.PooledMask = 0;
            state.RushedMask = 0;
            state.ReleasePending = false;
        }

        /// <summary>
        /// The emitter's forward (its spray axis): the bar direction reflected off the surface,
        /// <c>reflect(bar, normal)</c>, so the spray leaves the cut the way the chain throws it. The
        /// normal itself when the bar is missing (zero or not finite), when the normal is, or when the
        /// reflection would point into the surface (a bar pointing away from it). Unit length.
        /// </summary>
        internal static void EmitDirection(
            float barX, float barY, float barZ, float normalX, float normalY, float normalZ,
            out float x, out float y, out float z)
        {
            float normalLength = Length(normalX, normalY, normalZ);
            if (!IsFinite(normalLength) || normalLength < 1e-6f)
            {
                x = 0f;
                y = 1f;
                z = 0f;
                return;
            }

            float nx = normalX / normalLength, ny = normalY / normalLength, nz = normalZ / normalLength;
            x = nx;
            y = ny;
            z = nz;

            float barLength = Length(barX, barY, barZ);
            if (!IsFinite(barLength) || barLength < 1e-6f)
                return;

            float bx = barX / barLength, by = barY / barLength, bz = barZ / barLength;
            float along = bx * nx + by * ny + bz * nz;
            float rx = bx - 2f * along * nx, ry = by - 2f * along * ny, rz = bz - 2f * along * nz;
            if (rx * nx + ry * ny + rz * nz < 0f)
                return;

            float reflectedLength = Length(rx, ry, rz);
            if (reflectedLength < 1e-6f)
                return;
            x = rx / reflectedLength;
            y = ry / reflectedLength;
            z = rz / reflectedLength;
        }

        private static float Progress(float now, float from, float seconds)
        {
            if (!IsFinite(now) || !IsFinite(from) || now <= from)
                return IsFinite(now) && IsFinite(from) ? 0f : 1f;
            float t = (now - from) / seconds;
            return t >= 1f ? 1f : t;
        }

        private static float Length(float x, float y, float z) => (float)System.Math.Sqrt(x * x + y * y + z * z);

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
