using System;
using System.Collections.Generic;
using System.IO;
using Y4NGZUpgrades;

namespace BetterArmory
{
    /// <summary>
    /// Bookkeeping for the one-time setting updates in <see cref="ArmoryConfigMigration"/> (#820):
    /// which ones already ran on this profile, kept in <c>BetterArmory.state.txt</c> beside the
    /// player's config file so the player's file holds settings only.
    ///
    /// The file is <c>Key = value</c> lines with integer values; <c>#</c> lines and blank lines are
    /// ignored, and every key read is written back on the next save, including keys this version
    /// does not know. A missing file is an empty state. A file that exists but cannot be read is an
    /// empty state with <see cref="LoadFailed"/> set, and is never written, so the stamps it holds
    /// survive. Plain C# apart from the failed-load log line, so a console check can link it.
    /// </summary>
    internal sealed class ArmoryConfigState
    {
        internal const string FileName = "BetterArmory.state.txt";

        private const string Header =
            "# Better Armory bookkeeping: records which one-time setting updates have already run on\r\n" +
            "# this profile so they never run again. These are not settings.\r\n";

        private readonly string _path;

        // Raw values in file order, so a key this version does not parse survives a rewrite.
        private readonly List<KeyValuePair<string, string>> _lines = new List<KeyValuePair<string, string>>();

        private ArmoryConfigState(string path)
        {
            _path = path;
        }

        /// <summary>The state file this instance reads and writes.</summary>
        internal string FilePath => _path;

        /// <summary>The file exists but could not be read. Its stamps are unknown this session, so
        /// <see cref="Set"/> never writes and the one-time updates must not run.</summary>
        internal bool LoadFailed { get; private set; }

        /// <summary>Reads <paramref name="path"/>. Never throws: a missing file gives an empty
        /// state that saves to <paramref name="path"/>; an unreadable one gives an empty state with
        /// <see cref="LoadFailed"/> set.</summary>
        internal static ArmoryConfigState Load(string path)
        {
            var state = new ArmoryConfigState(path);
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                    return state;

                foreach (string rawLine in File.ReadAllLines(path))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line[0] == '#')
                        continue;

                    int split = line.IndexOf('=');
                    if (split <= 0)
                        continue;

                    string key = line.Substring(0, split).Trim();
                    if (key.Length == 0)
                        continue;

                    state.Put(key, line.Substring(split + 1).Trim());
                }
            }
            catch (Exception exception)
            {
                state._lines.Clear();
                state.LoadFailed = true;
                if (LogGate.Once("BetterArmory.ConfigState.load:" + path, LogScope.Session))
                {
                    Plugin.Log?.LogError(
                        $"[BetterArmory.ConfigState] Could not read {path}: {exception.GetType().Name}: {exception.Message}; " +
                        "the one-time setting updates (config migrations) are skipped this session and the file is left as it is; " +
                        "check that the file is readable and not held open by another program.");
                    Plugin.Log?.LogDebug(exception.ToString());
                }
            }

            return state;
        }

        internal bool TryGet(string key, out int value)
        {
            int index = IndexOf(key);
            if (index >= 0 && int.TryParse(_lines[index].Value, out value))
                return true;

            value = 0;
            return false;
        }

        /// <summary>The stored value, or 0 when the key is absent or not an integer.</summary>
        internal int Get(string key) => TryGet(key, out int value) ? value : 0;

        /// <summary>
        /// Stores <paramref name="value"/> and rewrites the whole file when it changed: written to
        /// <c>&lt;path&gt;.tmp</c> first, then swapped in, so a crash cannot leave a cut file.
        /// Returns false when the file could not be written; the value is still held for this
        /// session, and the caller logs the failure. After <see cref="LoadFailed"/> it returns false
        /// and changes nothing, in memory or on disk.
        /// </summary>
        internal bool Set(string key, int value)
        {
            if (LoadFailed || string.IsNullOrWhiteSpace(key))
                return false;

            return !Store(key, value) || Save();
        }

        /// <summary>As <see cref="Set"/> for several keys, with at most one rewrite of the file.</summary>
        internal bool SetAll(IEnumerable<KeyValuePair<string, int>> values)
        {
            if (LoadFailed || values == null)
                return false;

            bool changed = false;
            bool stored = true;
            foreach (KeyValuePair<string, int> pair in values)
            {
                if (string.IsNullOrWhiteSpace(pair.Key))
                    stored = false;
                else
                    changed |= Store(pair.Key, pair.Value);
            }

            return (!changed || Save()) && stored;
        }

        /// <summary>Holds <paramref name="value"/> in memory; returns whether it changed.</summary>
        private bool Store(string key, int value)
        {
            if (TryGet(key, out int current) && current == value)
                return false;

            Put(key.Trim(), value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return true;
        }

        private void Put(string key, string value)
        {
            int index = IndexOf(key);
            if (index >= 0)
                _lines[index] = new KeyValuePair<string, string>(_lines[index].Key, value);
            else
                _lines.Add(new KeyValuePair<string, string>(key, value));
        }

        private int IndexOf(string key)
        {
            if (key == null)
                return -1;

            string trimmed = key.Trim();
            for (int i = 0; i < _lines.Count; i++)
            {
                if (string.Equals(_lines[i].Key, trimmed, StringComparison.OrdinalIgnoreCase))
                    return i;
            }

            return -1;
        }

        private bool Save()
        {
            if (string.IsNullOrWhiteSpace(_path))
                return false;

            string temp = _path + ".tmp";
            try
            {
                var text = new System.Text.StringBuilder(Header);
                foreach (KeyValuePair<string, string> line in _lines)
                    text.Append(line.Key).Append(" = ").Append(line.Value).Append("\r\n");

                string directory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                File.WriteAllText(temp, text.ToString());
                if (File.Exists(_path))
                    File.Replace(temp, _path, null);
                else
                    File.Move(temp, _path);
                return true;
            }
            catch (Exception)
            {
                try
                {
                    if (File.Exists(temp))
                        File.Delete(temp);
                }
                catch (Exception)
                {
                    // The leftover .tmp is harmless: Load never reads it and the next save overwrites it.
                }

                return false;
            }
        }
    }
}
