using System;
using System.Collections.Generic;

namespace ExplorerNative
{
    /// <summary>
    /// What folders on network drives held when they were last read, so going
    /// into or back out of one shows it at once (7.5.3, Conner: "navigating
    /// samba shares is slow af"). On a share reached over the internet every
    /// step waits for two trips to the server, 0.1 to 0.25 s measured, and
    /// Windows forgets a listing after 10 s. What is shown from here is always
    /// read again straight away and corrected silently.
    ///
    /// One per tab, UI thread only. Bounded in folders, rows and age.
    /// </summary>
    public sealed class ListingMemory<T>
    {
        public const int MaxFolders = 64;

        /// <summary>A bigger folder is not kept: it is sorted again on the UI thread when shown.</summary>
        public const int MaxRows = 5000;

        public const long GoodForMs = 10 * 60_000;

        private readonly Dictionary<string, (List<T> Rows, string View, long At)> _byFolder =
            new(StringComparer.OrdinalIgnoreCase);

        public int Count => _byFolder.Count;

        /// <param name="view">What decides which files are listed (hidden, system): another view is not this listing.</param>
        public void Remember(string folder, List<T> rows, string view, long now)
        {
            _byFolder.Remove(folder);

            // An empty folder has no row to land on, so there is nothing to gain.
            if (rows.Count == 0 || rows.Count > MaxRows) return;

            if (_byFolder.Count >= MaxFolders)
            {
                string? oldest = null;
                long at = long.MaxValue;
                foreach (var kept in _byFolder)
                    if (kept.Value.At < at) { at = kept.Value.At; oldest = kept.Key; }
                if (oldest != null) _byFolder.Remove(oldest);
            }
            _byFolder[folder] = (new List<T>(rows), view, now);
        }

        /// <summary>The folder's rows as a list of the caller's own, or null.</summary>
        public List<T>? Recall(string folder, string view, long now) =>
            Has(folder, view, now, GoodForMs) ? new List<T>(_byFolder[folder].Rows) : null;

        /// <summary>Whether the folder was read within the last <paramref name="withinMs"/>.</summary>
        public bool Has(string folder, string view, long now, long withinMs) =>
            _byFolder.TryGetValue(folder, out var kept) && kept.View == view && now - kept.At <= withinMs;

        public void Forget(string folder) => _byFolder.Remove(folder);
    }
}
