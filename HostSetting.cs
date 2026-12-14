using System.Collections.Generic;
using BepInEx.Configuration;

namespace BetterArmory
{
    /// <summary>
    /// A gameplay setting a lobby client takes from its host (<see cref="ArmoryHostSettings"/>).
    /// The entry itself is never written: the host's value lives beside it, in memory, until the
    /// client leaves.
    /// </summary>
    internal abstract class HostSetting
    {
        /// <summary>This player's own entry, as bound in its config file.</summary>
        internal abstract ConfigEntryBase EntryBase { get; }

        /// <summary>The value the game reads (<see cref="HostSetting{T}.Value"/>), boxed.</summary>
        internal abstract object BoxedValue { get; }

        /// <summary>Uses <paramref name="value"/>, already of the setting's type, as the host's value.
        /// True when it differs from the value the game reads.</summary>
        internal abstract bool UseHost(object value);

        /// <summary>Drops the host's value. True when this player's own value differs from the value
        /// the game reads, which for a pinned key includes an edit of its entry since its last pass.</summary>
        internal abstract bool UseOwn();
    }

    /// <summary>
    /// One gameplay <see cref="ConfigEntry{T}"/> and the host's value for it. The value in use is the
    /// host's while one is in use, else the entry's own. A key the catalog pass reads
    /// (<see cref="Apply"/>) is pinned: <see cref="Value"/> then returns what that pass applied until
    /// the next pass, so every reader plays the value the catalogs hold, even after the entry is
    /// edited. Any other key's <see cref="Value"/> is the value in use, read live. There is no
    /// setter, so nothing can write a host value into the player's file.
    /// </summary>
    internal sealed class HostSetting<T> : HostSetting
    {
        private readonly ConfigEntry<T> _entry;
        private T _host;
        private bool _usingHost;
        private T _applied;
        private bool _pinned;

        internal HostSetting(ConfigEntry<T> entry)
        {
            _entry = entry;
        }

        /// <summary>This player's own entry.</summary>
        internal ConfigEntry<T> Entry => _entry;

        internal override ConfigEntryBase EntryBase => _entry;

        /// <summary>The value the game uses: the last catalog pass's value once pinned, else the
        /// host's in a lobby that sent one, else this player's own.</summary>
        internal T Value => _pinned ? _applied : (_usingHost ? _host : _entry.Value);

        internal override object BoxedValue => Value;

        /// <summary>True while the host's value is the value in use, set by the last snapshot that
        /// carried this key.</summary>
        internal bool UsingHost => _usingHost;

        /// <summary>For the catalog pass only: the value in use (the host's, else the entry's), which
        /// <see cref="Value"/> returns from now until the next pass.</summary>
        internal T Apply()
        {
            _applied = _usingHost ? _host : _entry.Value;
            _pinned = true;
            return _applied;
        }

        internal override bool UseHost(object value)
        {
            T before = Value;
            _host = (T)value;
            _usingHost = true;
            return !EqualityComparer<T>.Default.Equals(before, _host);
        }

        internal override bool UseOwn()
        {
            T before = Value;
            _usingHost = false;
            _host = default;
            return !EqualityComparer<T>.Default.Equals(before, _entry.Value);
        }
    }
}
