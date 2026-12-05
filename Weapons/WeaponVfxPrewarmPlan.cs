namespace Y4NGZUpgrades.Weapons
{
    /// <summary>One step of the round-start prewarm (<see cref="WeaponVfxPrewarmPlan"/> order).</summary>
    internal enum WeaponVfxPrewarmStep : byte
    {
        /// <summary>Open the chainsaw cut-audio bundle and load its four clips (#765 W10-1).</summary>
        CutAudio,
        /// <summary>Ask BloodVFX 1.1.6 to warm its creature blood (#765 W10-1).</summary>
        CreatureBlood,
        /// <summary>Open the weapon VFX bundle and resolve every prefab the fire path and the saw use (#385).</summary>
        VfxPrefabs,
        /// <summary>Bank one of each bullet hole, on the call frame (#385).</summary>
        BulletHoles,
        /// <summary>Clone the muzzle-flash working set over frames (#680 K).</summary>
        MuzzleFlashes,
        /// <summary>Clone the impact-burst working set over frames (#680 K).</summary>
        ImpactBursts,
        /// <summary>Warm one clone of each chainsaw contact effect over frames (#765 W10-1).</summary>
        SawContacts,
    }

    /// <summary>What the prewarm coroutine does next on a frame (<see cref="WeaponVfxPrewarmPlan.Next"/>).</summary>
    internal enum WeaponVfxPrewarmAction : byte
    {
        /// <summary>Nothing more this frame: yield.</summary>
        EndFrame,
        /// <summary>Clone the next muzzle flash (<c>WeaponMuzzleFlash.PrewarmNext</c>).</summary>
        CloneFlash,
        /// <summary>Clone the next impact burst (<c>WeaponImpactEffects.PrewarmNext</c>).</summary>
        CloneBurst,
        /// <summary>Warm the saw contact slot <c>Next</c> named (<c>ChainsawContactVfx.PrewarmSlot</c>).</summary>
        WarmSaw,
        /// <summary>Every phase is done and no saw clone is still active: the run ends.</summary>
        Finish,
    }

    /// <summary>Where one prewarm run's frame-paced phases stand (<see cref="WeaponVfxPrewarmPlan"/>).</summary>
    internal struct WeaponVfxPrewarmCursor
    {
        /// <summary>The phase being worked, one of the <see cref="WeaponVfxPrewarmPlan.OverFrames"/> steps.</summary>
        internal WeaponVfxPrewarmStep Phase;
        /// <summary>Every phase is done (or the run cap was reached).</summary>
        internal bool Done;
        /// <summary>The next saw contact slot to consider.</summary>
        internal int SawSlot;
        /// <summary>Frames begun so far; 0 is the call frame, which clones nothing.</summary>
        internal int Frames;
        internal int ClonesThisFrame;
        internal int Flashes;
        internal int Bursts;
        internal int SawContacts;
        /// <summary>Saw slots activated on the current frame, which the next frame retires first.</summary>
        internal int SawActiveMask;

        /// <summary>Clones made this run, saw contacts included.</summary>
        internal int Clones => Flashes + Bursts + SawContacts;
    }

    /// <summary>
    /// The round-start prewarm's order and pacing (#385, #680 K, #765 W10-1), Unity-free so the
    /// checks can drive it; <see cref="WeaponVfxPrewarm"/> consumes it.
    ///
    /// <b>Steps.</b> The chainsaw's cut audio and the BloodVFX creature-blood request come first and
    /// need nothing from the weapon VFX bundle, so they run whether or not its prefabs resolved;
    /// every later step needs those prefabs (<see cref="Runs"/>).
    ///
    /// <b>Frames.</b> The flash, burst and saw contact phases share one budget:
    /// <see cref="MaxClonesPerFrame"/> clones a frame, none on the call frame, at most
    /// <see cref="MaxClonesPerRun"/> a run. A saw contact clone is activated on the frame that makes
    /// it and retired at the start of the next one (<see cref="BeginFrame"/>), before that frame
    /// clones anything; the run does not finish while one is still active.
    /// </summary>
    internal static class WeaponVfxPrewarmPlan
    {
        /// <summary>Hierarchies cloned per frame across every phase (#680 K, #765 W10-1).</summary>
        internal const int MaxClonesPerFrame = 2;

        /// <summary>Backstop on clones per run, above every pooled cap together (24 + 32, plus 3 saw
        /// contacts): the working sets are 15, 21 and 3, and each clone path stops at its own cap anyway.</summary>
        internal const int MaxClonesPerRun = 64;

        private static readonly WeaponVfxPrewarmStep[] Order =
        {
            WeaponVfxPrewarmStep.CutAudio,
            WeaponVfxPrewarmStep.CreatureBlood,
            WeaponVfxPrewarmStep.VfxPrefabs,
            WeaponVfxPrewarmStep.BulletHoles,
            WeaponVfxPrewarmStep.MuzzleFlashes,
            WeaponVfxPrewarmStep.ImpactBursts,
            WeaponVfxPrewarmStep.SawContacts,
        };

        internal static int StepCount => Order.Length;

        internal static WeaponVfxPrewarmStep StepAt(int index) => Order[index];

        /// <summary>Whether a step needs the weapon VFX bundle's prefabs: the bullet holes and every
        /// clone phase.</summary>
        internal static bool NeedsVfxPrefabs(WeaponVfxPrewarmStep step) =>
            step == WeaponVfxPrewarmStep.BulletHoles || OverFrames(step);

        /// <summary>Whether a step is paced over frames by the coroutine rather than run on the call frame.</summary>
        internal static bool OverFrames(WeaponVfxPrewarmStep step) =>
            step == WeaponVfxPrewarmStep.MuzzleFlashes
            || step == WeaponVfxPrewarmStep.ImpactBursts
            || step == WeaponVfxPrewarmStep.SawContacts;

        /// <summary>Whether a step runs this time: always when it does not need the VFX prefabs,
        /// otherwise only when they resolved.</summary>
        internal static bool Runs(WeaponVfxPrewarmStep step, bool vfxPrefabsResolved) =>
            vfxPrefabsResolved || !NeedsVfxPrefabs(step);

        /// <summary>Whether a saw contact slot still needs its warm clone: not when its prefab is
        /// missing, when one is already banked (a later round re-banks only what a saw adopted), or
        /// when one is warming now.</summary>
        internal static bool SawSlotNeedsWarm(bool prefabMissing, bool banked, bool warming) =>
            !prefabMissing && !banked && !warming;

        /// <summary>A new run, at the first clone phase, on its call frame.</summary>
        internal static WeaponVfxPrewarmCursor Begin()
        {
            var cursor = new WeaponVfxPrewarmCursor();
            cursor.Phase = NextPhase(-1, out cursor.Done);
            return cursor;
        }

        /// <summary>The start of a frame after the call frame: returns the saw slots activated on the
        /// previous frame, which the caller retires now, before this frame clones anything.</summary>
        internal static int BeginFrame(ref WeaponVfxPrewarmCursor cursor)
        {
            int retire = cursor.SawActiveMask;
            cursor.SawActiveMask = 0;
            cursor.ClonesThisFrame = 0;
            cursor.Frames++;
            return retire;
        }

        /// <summary>
        /// What to do next this frame. <paramref name="sawNeedMask"/> has bit <c>slot</c> set for
        /// every saw contact slot that still needs a warm clone (<see cref="SawSlotNeedsWarm"/>);
        /// <paramref name="sawSlot"/> is the slot to warm on <see cref="WeaponVfxPrewarmAction.WarmSaw"/>,
        /// else -1. Report each clone action's result with <see cref="Report"/>.
        /// </summary>
        internal static WeaponVfxPrewarmAction Next(ref WeaponVfxPrewarmCursor cursor, int sawNeedMask, out int sawSlot)
        {
            sawSlot = -1;
            if (cursor.Frames == 0)
                return WeaponVfxPrewarmAction.EndFrame;

            if (cursor.Clones >= MaxClonesPerRun)
                cursor.Done = true;

            if (!cursor.Done && cursor.Phase == WeaponVfxPrewarmStep.SawContacts)
            {
                while (cursor.SawSlot < ChainsawContactVfxRules.SlotCount && (sawNeedMask & (1 << cursor.SawSlot)) == 0)
                    cursor.SawSlot++;
                if (cursor.SawSlot >= ChainsawContactVfxRules.SlotCount)
                    cursor.Phase = NextPhase((int)cursor.Phase, out cursor.Done);
            }

            if (cursor.Done)
                return cursor.SawActiveMask != 0 ? WeaponVfxPrewarmAction.EndFrame : WeaponVfxPrewarmAction.Finish;
            if (cursor.ClonesThisFrame >= MaxClonesPerFrame)
                return WeaponVfxPrewarmAction.EndFrame;

            switch (cursor.Phase)
            {
                case WeaponVfxPrewarmStep.MuzzleFlashes:
                    return WeaponVfxPrewarmAction.CloneFlash;
                case WeaponVfxPrewarmStep.ImpactBursts:
                    return WeaponVfxPrewarmAction.CloneBurst;
                default:
                    sawSlot = cursor.SawSlot;
                    return WeaponVfxPrewarmAction.WarmSaw;
            }
        }

        /// <summary>The result of the clone action <see cref="Next"/> returned: a clone counts against
        /// the frame and run budgets; a flash or burst path with nothing left (or one that threw) ends
        /// its phase; a saw slot is passed either way, and one that cloned is retired next frame.</summary>
        internal static void Report(ref WeaponVfxPrewarmCursor cursor, WeaponVfxPrewarmAction action, bool cloned)
        {
            switch (action)
            {
                case WeaponVfxPrewarmAction.CloneFlash:
                case WeaponVfxPrewarmAction.CloneBurst:
                    if (!cloned)
                    {
                        cursor.Phase = NextPhase((int)cursor.Phase, out cursor.Done);
                        return;
                    }
                    if (action == WeaponVfxPrewarmAction.CloneFlash)
                        cursor.Flashes++;
                    else
                        cursor.Bursts++;
                    cursor.ClonesThisFrame++;
                    return;
                case WeaponVfxPrewarmAction.WarmSaw:
                    if (cloned)
                    {
                        cursor.SawContacts++;
                        cursor.ClonesThisFrame++;
                        cursor.SawActiveMask |= 1 << cursor.SawSlot;
                    }
                    cursor.SawSlot++;
                    return;
            }
        }

        /// <summary>The first frame-paced step after <paramref name="afterStep"/> in <see cref="Order"/>
        /// (-1 for the first); <paramref name="done"/> when there is none.</summary>
        private static WeaponVfxPrewarmStep NextPhase(int afterStep, out bool done)
        {
            bool passed = afterStep < 0;
            for (int i = 0; i < Order.Length; i++)
            {
                if (passed && OverFrames(Order[i]))
                {
                    done = false;
                    return Order[i];
                }
                if ((int)Order[i] == afterStep)
                    passed = true;
            }
            done = true;
            return WeaponVfxPrewarmStep.SawContacts;
        }
    }
}
