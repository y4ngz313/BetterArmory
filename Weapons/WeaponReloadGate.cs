using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Every place a native weapon's magazine can be refilled (#675), one member per decision
    /// <see cref="WeaponReloadGate"/> makes. A new route is added here first: the check project
    /// walks this enum, so a route the gate does not answer fails there.
    /// </summary>
    internal enum WeaponReloadRoute
    {
        /// <summary>The reload key (R), <c>WeaponReloadInput.OnReloadPerformed</c>.</summary>
        ReloadKey,
        /// <summary>The reload branch of <c>Y4NGZWeaponBase.ItemInteractLeftRight</c>.</summary>
        InteractRight,
        /// <summary>A trigger pull on an empty magazine, through <c>RocketRules.ResolveTrigger</c>.</summary>
        EmptyTrigger,
        /// <summary><c>Y4NGZWeaponBase.BeginReload</c>, where the owner's routes meet.</summary>
        BeginReload,
        /// <summary><c>Y4NGZWeaponBase.CommitReloadRounds</c>, the only owner-side write that raises
        /// the magazine.</summary>
        CommitRounds,
        /// <summary>The host receiving a reload message (<c>Y4NGZWeaponNet.OnReloadMessage</c>),
        /// before it relays it.</summary>
        HostReloadMessage,
        /// <summary>The host receiving a state message's magazine (<c>Y4NGZWeaponNet.OnStateMessage</c>),
        /// before it relays it.</summary>
        HostStateMessage,
        /// <summary>A remote peer replaying a relayed reload (<c>Y4NGZWeaponBase.OnRemoteReload</c>).</summary>
        RemoteReloadReplay,
    }

    /// <summary>
    /// The reload refusal for a weapon whose config says <c>CanReload = false</c> (#675), the
    /// Extinguisher: its magazine is a finite charge that nothing may refill. One function per
    /// <see cref="WeaponReloadRoute"/>, each the decision that route calls, so no route can be
    /// forgotten: the owner's three (key, interact, empty trigger) and their shared
    /// <c>BeginReload</c> and commit, plus the host's two message handlers and the remote replay,
    /// because the host must not trust a client that skipped its own checks. With
    /// <c>canReload</c> true every function answers exactly what the route did before. Pure C#,
    /// so a console project can link and exercise it.
    /// </summary>
    internal static class WeaponReloadGate
    {
        /// <summary>The reload key may dispatch a reload.</summary>
        internal static bool AllowsReloadKey(bool canReload) => canReload;

        /// <summary>The interact-right branch may start a reload.</summary>
        internal static bool AllowsInteractReload(bool canReload) => canReload;

        /// <summary>The value fed to <c>RocketRules.ResolveTrigger</c>: an empty trigger pull starts
        /// a reload only on a weapon that can reload and is configured to; otherwise it dry-clicks.</summary>
        internal static bool EmptyTriggerStartsReload(bool canReload, bool configEmptyTriggerStartsReload) =>
            canReload && configEmptyTriggerStartsReload;

        /// <summary><c>BeginReload</c> may run. Checked before the dry click, so a refused reload is
        /// a silent no-op rather than a sound that suggests a reload exists.</summary>
        internal static bool AllowsBeginReload(bool canReload) => canReload;

        /// <summary>Rounds the commit may add: <paramref name="count"/>, or 0 when refused.</summary>
        internal static int CommitCount(bool canReload, int count) => canReload ? count : 0;

        /// <summary>The host accepts a reload message; checked before the relay, so a refused one
        /// reaches no other peer.</summary>
        internal static bool HostAcceptsReloadMessage(bool canReload) => canReload;

        /// <summary>
        /// The magazine a received value may set: <paramref name="incoming"/> as before when the
        /// weapon can reload, otherwise never above <paramref name="current"/>. Used by the host's
        /// state handler (before the relay) and the remote reload replay, so a client's claim can
        /// lower a non-reloadable magazine but never raise it.
        /// </summary>
        internal static int AcceptIncomingMagazine(bool canReload, int current, int incoming) =>
            canReload ? incoming : Math.Min(current, incoming);
    }
}
