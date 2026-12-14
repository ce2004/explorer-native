using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace ExplorerNative
{
    /// <summary>
    /// Apple Music as a place in the panes: a row under the drives, folders for
    /// the library, search, stations and recently played, and songs that play
    /// in Apple's own player (AppleMusicPlayer), never written to disk.
    ///
    /// Every row has a path under "::applemusic", so the panes' ordinary
    /// navigation (Enter, Backspace, landing on the row you came from) works on
    /// it. What each path stands for is kept here, in memory, for the session.
    /// Song paths carry no extension: nothing that handles files may take one
    /// for an audio file. Enter on a song is routed here by AppleMusic.Is.
    /// </summary>
    internal static class AppleMusic
    {
        public const string Root = "::applemusic";
        public const string RootName = "Apple Music";
        public const string SearchFolder = Root + "\\Search";

        private static readonly object Gate = new();
        private static AppleMusicClient? _client;
        private static string _token = "";

        /// <summary>What each path stands for.</summary>
        private static readonly Dictionary<string, AppleMusicItem> Items = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Each folder's rows, as last listed, in order.</summary>
        private static readonly Dictionary<string, List<Row>> Listings = new(StringComparer.OrdinalIgnoreCase);

        internal readonly record struct Row(string Path, string Name, bool IsFolder, string Detail);

        public static bool Is(string? path) =>
            path != null && (path.Equals(Root, StringComparison.OrdinalIgnoreCase) ||
                             path.StartsWith(Root + "\\", StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// An Apple Music path typed into Go to path, or null. The "::applemusic"
        /// form anywhere; the form shown ("Apple Music\Library") only when typed
        /// inside Apple Music, where a folder on disk of that name cannot be meant.
        /// </summary>
        public static string? FromTyped(string typed, bool displayForm)
        {
            typed = typed.Trim().TrimEnd('\\');
            if (Is(typed)) return typed;
            if (displayForm && typed.StartsWith(RootName, StringComparison.OrdinalIgnoreCase) &&
                (typed.Length == RootName.Length || typed[RootName.Length] == '\\'))
                return Root + typed.Substring(RootName.Length);
            return null;
        }

        /// <summary>The path as shown and said: "Apple Music\Library\Albums".</summary>
        public static string DisplayPath(string path) =>
            Is(path) ? RootName + path.Substring(Root.Length) : path;

        /// <summary>True once a sign-in has been set up in Preferences.</summary>
        public static bool IsSetUp
        {
            get { lock (Gate) return _token.Length > 0; }
        }

        /// <summary>The media-user-token in use now, for telling one sign-in's expiry from the next.</summary>
        internal static string SignInToken
        {
            get { lock (Gate) return _token; }
        }

        /// <summary>Preferences, Apple Music, Autoplay: whether a finished list plays on.</summary>
        public static volatile bool Autoplay = true;

        /// <summary>From settings, at start and whenever Preferences are saved. True when the sign-in changed.</summary>
        public static bool Configure(string userToken)
        {
            lock (Gate)
            {
                userToken ??= "";
                if (userToken == _token) return false;
                _token = userToken;
                _client = userToken.Length > 0 ? new AppleMusicClient(userToken) : null;
                _account++;
                Items.Clear();
                Listings.Clear();
                Displayed.Clear();
                Fetched.Clear();
                Favorited.Clear();
                RatingKnown.Clear();
                Searches.Clear();
                _playlists = null; _playlistsAt = 0; _playlistsLoading = null;
                AddedTo.Clear();
            }
            return true;
        }

        /// <summary>
        /// Moves on with every sign-in change. Anything fetched for the old
        /// account that lands after the change is dropped, not cached: old rows,
        /// favorites and playlists used to come back after switching.
        /// </summary>
        private static int _account;

        /// <summary>Searches made this session, newest first, for the Search folder.</summary>
        private static readonly List<string> Searches = new();

        private static AppleMusicClient Client()
        {
            lock (Gate)
                return _client ?? throw new AppleMusicException(
                    "Apple Music isn't set up. Add your sign-in in Preferences, Apple Music.", signIn: true);
        }

        /// <summary>The signed-in client, for AppleMusicJobs.</summary>
        internal static AppleMusicClient ClientForJobs() => Client();

        /// <summary>The song or container a path stands for, or null.</summary>
        public static AppleMusicItem? ItemAt(string path)
        {
            lock (Gate) return Items.TryGetValue(path, out var item) ? item : null;
        }

        /// <summary>"Title by Artist", what is said for a song that is playing.</summary>
        public static string? SpokenName(string path)
        {
            var item = ItemAt(path);
            if (item == null) return null;
            return item.Subtitle.Length > 0 ? $"{item.Name} by {item.Subtitle}" : item.Name;
        }

        /// <summary>
        /// What Song properties says for an Apple Music song, which has no file
        /// to show: "Apathy by Someone, from Some Album, 3:12, released 2020".
        /// Null when the path is not a song.
        /// </summary>
        public static string? Details(string path)
        {
            var item = ItemAt(path);
            if (item == null || !item.IsSong) return null;
            var parts = new List<string> { item.Subtitle.Length > 0 ? $"{item.Name} by {item.Subtitle}" : item.Name };
            if (item.AlbumName.Length > 0) parts.Add("from " + item.AlbumName);
            if (item.DurationMs > 0) parts.Add(Duration(item.DurationMs));
            if (item.ReleaseDate.Length >= 4) parts.Add("released " + item.ReleaseDate.Substring(0, 4));
            return string.Join(", ", parts);
        }

        /// <summary>Forget a folder's listing, so the next visit asks Apple again (F5).</summary>
        public static void Forget(string folder)
        {
            folder = folder.TrimEnd('\\');
            lock (Gate) { Listings.Remove(folder); Fetched.Remove(folder); }
        }

        // ---- Folders ----

        private static readonly (string Name, string Path)[] TopFolders =
        {
            ("Search", "/search"),
            ("Library", ""),
            ("Recently played", "/v1/me/recent/played?limit=10"),
            ("Stations", "/stations"),
        };

        /// <summary>
        /// Songs and albums are asked for newest-added first: songs carry no
        /// date of their own, so that order is the only record of it.
        /// </summary>
        private static readonly (string Name, string Path)[] LibraryFolders =
        {
            ("Recently added", "/v1/me/library/recently-added?limit=10"),
            ("Playlists", "/v1/me/library/playlists?limit=100"),
            ("Albums", "/v1/me/library/albums?limit=100&sort=-dateAdded"),
            ("Artists", "/v1/me/library/artists?limit=100"),
            ("Songs", "/v1/me/library/songs?limit=100&sort=-dateAdded"),
        };

        private static readonly string[] SearchKinds = { "Songs", "Albums", "Artists", "Playlists", "Stations" };

        /// <summary>The path for a search. Opening it asks Apple.</summary>
        public static string SearchPath(string term) => SearchFolder + "\\" + Safe(term.Trim());

        /// <summary>
        /// The rows of a folder. From memory when it has been listed this session
        /// (unless <paramref name="fresh"/>), otherwise from Apple. Throws
        /// AppleMusicException with a sentence to say.
        /// </summary>
        /// <remarks>
        /// <paramref name="firstPageFirst"/> is for showing a folder: a long
        /// list comes back as its first page (a hundred rows) at once, and the
        /// whole of it follows by <see cref="Grew"/>. Everything else (Play all,
        /// the queue, a refresh) gets the whole list, waiting for it if it is
        /// still arriving.
        /// </remarks>
        public static async Task<List<Row>> ListAsync(string folder, bool fresh, CancellationToken token, bool firstPageFirst = false)
        {
            folder = folder.TrimEnd('\\');
            // The Search folder is made from the searches themselves, every time:
            // kept like other folders, it went on showing the searches made
            // before it was first opened.
            bool searchFolder = folder.Equals(SearchFolder, StringComparison.OrdinalIgnoreCase) ||
                                folder.Equals(Root, StringComparison.OrdinalIgnoreCase);   // Now playing changes
            int account;
            Task<List<Row>>? filling;
            lock (Gate)
            {
                account = _account;
                Filling.TryGetValue(folder, out filling);
                if (!fresh && !searchFolder && Listings.TryGetValue(folder, out var known) && (filling == null || firstPageFirst))
                    return known;
            }
            // Its first page is shown and the rest is on its way: that is the answer, whole.
            if (filling != null)
            {
                try { return await filling.WaitAsync(token).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { Diag.Note(ex); }   // the rest never came: asked for again below
            }

            long began = Environment.TickCount64;
            Task<List<Row>>? later = null;
            var rows = await BuildAsync(folder, token, firstPageFirst ? t => later = t : null).ConfigureAwait(false);
            AppleMusic.Trace?.Invoke($"rows for {folder}: {rows.Count}{(later != null ? " to begin with" : "")} in {Environment.TickCount64 - began}ms");
            lock (Gate)
            {
                if (account != _account) return rows;   // signed in as someone else meanwhile
                Listings[folder] = rows;
                Fetched[folder] = Environment.TickCount64;
                if (later != null) Filling[folder] = later;
            }
            if (later != null) _ = FillAsync(folder, later, account);
            // Which are favorited comes after, so the list is not held up for it.
            _ = RateAsync(folder);
            if (folder.Equals(Root + "\\Library\\Playlists", StringComparison.OrdinalIgnoreCase))
            {
                List<AppleMusicItem> shown;
                lock (Gate) shown = rows.Select(r => Items.TryGetValue(r.Path, out var i) ? i : null).Where(i => i != null).Select(i => i!).ToList();
                KeepPlaylists(shown);
            }
            return rows;
        }

        /// <summary>When each folder was last asked of Apple, for <see cref="CanRefresh"/>.</summary>
        private static readonly Dictionary<string, long> Fetched = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Quiet refreshes of one folder at most this often.</summary>
        internal const int RefreshAfterMs = 30_000;

        /// <summary>True when this folder's rows are already in memory, so showing it asks nothing of Apple.</summary>
        public static bool HasCached(string folder)
        {
            lock (Gate) return Listings.ContainsKey(folder.TrimEnd('\\'));
        }

        /// <summary>
        /// Whether a folder shown from memory should be asked of Apple again
        /// behind it, so a playlist changed elsewhere is noticed: the library
        /// lists, albums, playlists, artists and recently played, once they are
        /// half a minute old. Not the fixed menus, which never change; not a
        /// search, whose answer is the question's; and not a station, which is a
        /// stream that asking again would replace with a different handful.
        /// </summary>
        public static bool CanRefresh(string folder)
        {
            folder = folder.TrimEnd('\\');
            if (!Is(folder) || IsFixedFolder(folder)) return false;
            if (folder.StartsWith(SearchFolder + "\\", StringComparison.OrdinalIgnoreCase)) return false;
            if (ItemAt(folder)?.Kind == "station") return false;
            lock (Gate)
                return !Fetched.TryGetValue(folder, out var at) || Environment.TickCount64 - at >= RefreshAfterMs;
        }

        /// <summary>Folders whose first page is on screen while the whole list arrives, and that whole list.</summary>
        private static readonly Dictionary<string, Task<List<Row>>> Filling = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The whole of a list whose first page was shown: it takes the first
        /// page's place in memory, and panes showing it are told (they put the
        /// rest in without a word, the cursor staying on its row). If it never
        /// comes, what is shown stays and the folder is asked for again next time.
        /// </summary>
        private static async Task FillAsync(string folder, Task<List<Row>> later, int account)
        {
            List<Row>? whole = null;
            try { whole = await later.ConfigureAwait(false); }
            catch (Exception ex) { AppleMusic.Trace?.Invoke($"the rest of {folder} did not come: {ex.Message}"); }
            lock (Gate)
            {
                if (Filling.TryGetValue(folder, out var mine) && ReferenceEquals(mine, later)) Filling.Remove(folder);
                if (account != _account) return;
                if (whole == null) { Listings.Remove(folder); Fetched.Remove(folder); return; }
                Listings[folder] = whole;
                Fetched[folder] = Environment.TickCount64;
            }
            AppleMusic.Trace?.Invoke($"rows for {folder}: all {whole.Count} now");
            try { Grew?.Invoke(folder); } catch (Exception ex) { Diag.Note(ex); }
            WholeListArrived?.Invoke(folder);
            _ = RateAsync(folder);
        }

        /// <param name="later">
        /// Given when a first page will do for now: called with the whole list,
        /// still on its way, when there is more than the page returned.
        /// </param>
        private static async Task<List<Row>> BuildAsync(string folder, CancellationToken token, Action<Task<List<Row>>>? later = null)
        {
            if (folder.Equals(Root, StringComparison.OrdinalIgnoreCase))
            {
                var top = TopFolders.Select(f => new Row(Root + "\\" + f.Name, f.Name, true, "")).ToList();
                // Conner (5.5.0): the song playing, first, so nobody has to go
                // back into the station or album to find it. Its path is the
                // song's own, so Shift+F10 works on it like on any song row.
                var (playing, paused) = NowPlaying?.Invoke() ?? ("", false);
                if (playing.Length > 0 && ItemAt(playing) is { IsSong: true } song)
                    lock (Gate)
                    {
                        _nowPaused = paused;
                        top.Insert(0, new Row(playing, RowName(song, Root), false, ""));
                    }
                return top;
            }

            var rel = folder.Substring(Root.Length + 1);
            var client = Client();

            if (rel.Equals("Library", StringComparison.OrdinalIgnoreCase))
                return LibraryFolders.Select(f => new Row(folder + "\\" + f.Name, f.Name, true, "")).ToList();

            if (rel.Equals("Search", StringComparison.OrdinalIgnoreCase))
            {
                // Earlier searches this session, newest first.
                lock (Gate)
                    return Searches.Select(k => new Row(k, k.Substring(SearchFolder.Length + 1), true, "")).ToList();
            }

            var parts = rel.Split('\\');

            // A search: one folder per kind of result that has any.
            if (parts[0].Equals("Search", StringComparison.OrdinalIgnoreCase) && parts.Length == 2)
            {
                var term = parts[1];
                var found = await client.ListAsync(
                    "/v1/catalog/{sf}/search?term=" + Uri.EscapeDataString(term) +
                    "&types=songs,albums,artists,playlists,stations&limit=25", token, most: 125).ConfigureAwait(false);
                var rows = new List<Row>();
                foreach (var kind in SearchKinds)
                {
                    string k = Singular(kind);
                    var these = found.Where(i => i.Kind == k).ToList();
                    if (these.Count == 0) continue;
                    var sub = folder + "\\" + kind;
                    lock (Gate) Listings[sub] = RowsFor(sub, these, sort: false);
                    rows.Add(new Row(sub, kind, true, Count(these.Count, k)));
                }
                lock (Gate)
                {
                    Searches.RemoveAll(s => s.Equals(folder, StringComparison.OrdinalIgnoreCase));
                    Searches.Insert(0, folder);
                }
                return rows;
            }

            // One kind of a search's results (Search\term\Songs): asked for again
            // by running the search, which lists every kind at once. Without this
            // F5 in one of them said the folder was not there any more.
            if (parts[0].Equals("Search", StringComparison.OrdinalIgnoreCase) && parts.Length == 3)
            {
                var search = SearchFolder + "\\" + parts[1];
                var kinds = await BuildAsync(search, token).ConfigureAwait(false);
                lock (Gate)
                {
                    Listings[search] = kinds;
                    if (Listings.TryGetValue(folder, out var these)) return these;
                }
                return new List<Row>();
            }

            if (parts[0].Equals("Library", StringComparison.OrdinalIgnoreCase) && parts.Length == 2)
            {
                var top = LibraryFolders.FirstOrDefault(f => f.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase));
                if (top.Path != null)
                {
                    bool ranked = top.Path.Contains("dateAdded", StringComparison.Ordinal);
                    List<Row> Made(List<AppleMusicItem> got)
                    {
                        if (ranked) for (int i = 0; i < got.Count; i++) got[i].AddedRank = i;
                        return RowsFor(folder, got, sort: false);
                    }
                    if (top.Path.Contains("recently-added", StringComparison.Ordinal))
                        return Made(await client.ListAsync(top.Path, token, most: 100).ConfigureAwait(false));
                    // Not the list of playlists: the Add to playlist menu is made from it, whole.
                    if (later == null || parts[1].Equals("Playlists", StringComparison.OrdinalIgnoreCase))
                        return Made(await client.ListAllAsync(top.Path, token).ConfigureAwait(false));
                    var (firstPage, wholeList) = await client.ListStartAsync(top.Path, token, CancellationToken.None).ConfigureAwait(false);
                    var firstRows = Made(firstPage);
                    if (wholeList != null) later(WholeAsync(wholeList, Made));
                    return firstRows;
                }
            }

            if (parts.Length == 1)
            {
                var top = TopFolders.FirstOrDefault(f => f.Name.Equals(parts[0], StringComparison.OrdinalIgnoreCase));
                if (top.Name != null && top.Path == "/stations")
                    return RowsFor(folder, await client.StationsAsync(token).ConfigureAwait(false), sort: false);
                if (top.Name != null && top.Path.StartsWith("/v1/", StringComparison.Ordinal))
                    return RowsFor(folder, await client.ListAsync(top.Path, token, most: 50).ConfigureAwait(false), sort: false);
            }

            // An album, playlist, artist or station.
            var item = ItemAt(folder) ?? throw new AppleMusicException("That folder isn't there any more. Go back and open it again.");
            if (item.Kind == "station")
                return RowsFor(folder, await client.StationTracksAsync(item, token).ConfigureAwait(false), sort: false, numbered: false);
            var path = client.ChildrenPath(item);
            if (path.Length == 0) throw new AppleMusicException("That can't be opened.");
            List<AppleMusicItem> children;
            Task<List<AppleMusicItem>>? rest = null;
            try
            {
                if (later == null) children = await client.ListAllAsync(path, token).ConfigureAwait(false);
                else (children, rest) = await client.ListStartAsync(path, token, CancellationToken.None).ConfigureAwait(false);
            }
            catch (AppleMusicException ex) when (ex.NotFound && item.Kind == "playlist")
            {
                // Apple answers an empty playlist with "not found".
                children = new List<AppleMusicItem>();
            }
            bool numbered = item.Kind == "album";
            var listed = RowsFor(folder, children, sort: false, numbered: numbered);
            if (rest != null) later!(WholeAsync(rest, got => RowsFor(folder, got, sort: false, numbered: numbered)));
            return listed;
        }

        /// <summary>
        /// The whole list's rows, once it is in. Made after the first page's rows
        /// are the folder's listing, so every song of that page keeps its path.
        /// </summary>
        private static async Task<List<Row>> WholeAsync(Task<List<AppleMusicItem>> whole, Func<List<AppleMusicItem>, List<Row>> made)
        {
            var got = await whole.ConfigureAwait(false);
            await Task.Yield();
            return made(got);
        }

        /// <summary>A station's next handful, added to the end of its folder. For playing on past the end.</summary>
        public static async Task<List<Row>> MoreFromStationAsync(string folder, CancellationToken token)
        {
            var item = ItemAt(folder);
            if (item == null || item.Kind != "station") return new List<Row>();
            var more = await Client().StationTracksAsync(item, token).ConfigureAwait(false);
            var added = AppendToStation(folder, more);
            if (added.Count > 0) { Grew?.Invoke(folder); _ = RateAsync(folder); }
            return added;
        }

        /// <summary>
        /// Adds a station's next handful to its listing and to the order last shown,
        /// so Previous and play-on keep walking it when no pane shows the station.
        /// </summary>
        internal static List<Row> AppendToStation(string folder, List<AppleMusicItem> more)
        {
            lock (Gate)
            {
                var have = Listings.TryGetValue(folder, out var known) ? known : new List<Row>();
                var added = RowsFor(folder, more, sort: false, numbered: false, startAt: have.Count, taken: have);
                Listings[folder] = have.Concat(added).ToList();
                // A station plays in Apple's order; a pane showing it re-sorts through Grew anyway.
                if (Displayed.TryGetValue(folder, out var shown))
                    Displayed[folder] = shown.Concat(added.Select(r => r.Path)).ToList();
                return added;
            }
        }

        /// <summary>
        /// Autoplay (Conner, 4.1.4): where songs play on from once a playlist or
        /// album ends. A station Apple makes from the last song ("ra." and its
        /// catalogue id), kept as a folder of its own that no list shows, so it
        /// plays on and tops itself up like any station.
        /// </summary>
        public static string AutoplayFolder => Root + "\\Autoplay";

        /// <summary>The catalogue id that plays a row, or null when it can't be played.</summary>
        public static string? CatalogIdOrNull(string path)
        {
            try { return CatalogIdForPlaying(path); }
            catch (AppleMusicException) { return null; }
        }

        /// <summary>Starts autoplay from the song a list ended on: its first handful of songs, or none.</summary>
        public static async Task<List<Row>> StartAutoplayAsync(string lastSong, CancellationToken token)
        {
            var catalogId = CatalogIdForPlaying(lastSong);
            var station = new AppleMusicItem { Kind = "station", Id = "ra." + catalogId, Name = "Autoplay" };
            var tracks = await Client().StationTracksAsync(station, token).ConfigureAwait(false);
            var folder = AutoplayFolder;
            List<Row> rows;
            lock (Gate)
            {
                Items[folder] = station;
                Listings.Remove(folder);
                Displayed.Remove(folder);
                rows = RowsFor(folder, tracks, sort: false, numbered: false);
                Listings[folder] = rows;
            }
            if (rows.Count > 0) { Grew?.Invoke(folder); _ = RateAsync(folder); }
            return rows;
        }

        /// <summary>Where a station started from a song (Start station) is kept: a folder no list shows.</summary>
        public static string SongStationFolder => Root + "\\Song station";

        /// <summary>
        /// Start station on a song (5.1.0): Apple's station made from it, the
        /// same "ra." one Autoplay uses. Returns its first songs, which play on
        /// and top themselves up like any station.
        /// </summary>
        public static async Task<List<Row>> StartSongStationAsync(string songPath, CancellationToken token)
        {
            var song = ItemAt(songPath);
            if (song == null || !song.IsSong) throw new AppleMusicException("That isn't a song.");
            var catalogId = CatalogIdForPlaying(songPath);
            var station = new AppleMusicItem { Kind = "station", Id = "ra." + catalogId, Name = "Station from " + song.Name };
            var tracks = await Client().StationTracksAsync(station, token).ConfigureAwait(false);
            var folder = SongStationFolder;
            List<Row> rows;
            lock (Gate)
            {
                Items[folder] = station;
                Listings.Remove(folder);
                Displayed.Remove(folder);
                rows = RowsFor(folder, tracks, sort: false, numbered: false);
                Listings[folder] = rows;
            }
            if (rows.Count == 0) throw new AppleMusicException($"Apple Music has no station for {song.Name} right now.");
            Grew?.Invoke(folder); _ = RateAsync(folder);
            return rows;
        }

        /// <summary>True for a row that Play all can play: an album, a playlist or an artist.</summary>
        public static bool CanPlayAll(string? path) =>
            path != null && ItemAt(path) is { Kind: "album" or "playlist" or "artist" };

        /// <summary>
        /// Every song of an album, playlist or artist row, without opening it:
        /// its name, its songs in Apple's order, and the folder they are in (null
        /// for an artist, whose songs are spread over its albums).
        /// </summary>
        public static async Task<(string Name, List<string> Songs, string? Folder)> SongsOfAsync(string path, CancellationToken token)
        {
            path = path.TrimEnd('\\');
            var item = ItemAt(path);
            if (item == null || !CanPlayAll(path)) throw new AppleMusicException("That isn't an album, a playlist or an artist.");
            var rows = await ListAsync(path, fresh: false, token).ConfigureAwait(false);
            var songs = new List<string>();
            if (item.Kind == "artist")
            {
                foreach (var album in rows.Where(r => r.IsFolder && ItemAt(r.Path) is { Kind: "album" }))
                {
                    var tracks = await ListAsync(album.Path, fresh: false, token).ConfigureAwait(false);
                    songs.AddRange(tracks.Where(r => !r.IsFolder).Select(r => r.Path));
                }
            }
            else songs.AddRange(rows.Where(r => !r.IsFolder).Select(r => r.Path));
            if (songs.Count == 0) throw new AppleMusicException($"There are no songs in {item.Name}.");
            return (item.Name, songs, item.Kind == "artist" ? null : path);
        }

        /// <summary>
        /// The lyrics of a song (5.1.0), as plain lines with a blank line between
        /// verses, or null when Apple has none for it.
        /// </summary>
        public static async Task<List<string>?> LyricsAsync(string songPath, CancellationToken token)
        {
            var id = CatalogIdForPlaying(songPath);
            var ttml = await Client().LyricsTtmlAsync(id, token).ConfigureAwait(false);
            if (ttml == null) return null;
            var lines = LyricsLines(ttml);
            return lines.Count == 0 ? null : lines;
        }

        /// <summary>
        /// Apple's TTML lyrics as plain lines: one per &lt;p&gt; (a &lt;br/&gt;
        /// breaks it), a blank line between verses (&lt;div&gt;), timings, word
        /// spans and the head's credits dropped.
        /// </summary>
        internal static List<string> LyricsLines(string ttml)
        {
            var lines = new List<string>();
            System.Xml.Linq.XDocument doc;
            try { doc = System.Xml.Linq.XDocument.Parse(ttml, System.Xml.Linq.LoadOptions.PreserveWhitespace); }
            catch (System.Xml.XmlException)
            {
                // Not well formed: tags out, one line per line break.
                var text = System.Text.RegularExpressions.Regex.Replace(ttml, "<br\\s*/?>|</p>", "\n");
                text = System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(text, "<[^>]+>", ""));
                return text.Split('\n').Select(Tidy).Where(l => l.Length > 0).ToList();
            }
            var body = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "body");
            if (body == null) return lines;
            var verses = body.Descendants().Where(e => e.Name.LocalName == "div").ToList();
            foreach (var verse in verses.Count > 0 ? verses : new List<System.Xml.Linq.XElement> { body })
            {
                bool any = false;
                foreach (var p in verse.Descendants().Where(e => e.Name.LocalName == "p"))
                {
                    var line = new System.Text.StringBuilder();
                    foreach (var node in p.DescendantNodes())
                    {
                        if (node is System.Xml.Linq.XText t) line.Append(t.Value);
                        else if (node is System.Xml.Linq.XElement { Name.LocalName: "br" })
                        {
                            AddLine(line.ToString());
                            line.Clear();
                        }
                    }
                    AddLine(line.ToString());
                }
                if (any) lines.Add("");

                void AddLine(string raw)
                {
                    var l = Tidy(raw);
                    if (l.Length == 0) return;
                    if (!any && lines.Count > 0 && lines[^1].Length > 0) lines.Add("");
                    lines.Add(l);
                    any = true;
                }
            }
            while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
            return lines;

            static string Tidy(string s) => System.Text.RegularExpressions.Regex.Replace(s, "\\s+", " ").Trim();
        }

        /// <summary>"Playing Abbey Road, 17 songs", and the like for Shuffle and Play next.</summary>
        public static string PlayAllSaid(string how, string name, int count)
        {
            var songs = count == 1 ? "1 song" : $"{count} songs";
            return how switch
            {
                "shuffle" => $"Shuffling {name}, {songs}",
                "next" => $"{name} plays next, {songs}",
                _ => $"Playing {name}, {songs}",
            };
        }

        /// <summary>
        /// A folder's rows in memory grew without anyone opening it (a station
        /// playing on past its end), so a pane showing it can put them on screen.
        /// Raised on whichever thread did the fetching.
        /// </summary>
        public static event Action<string>? Grew;

        /// <summary>A line for the player's log (EXPLORERNATIVE_APPLEMUSICLOG): how long sign-in and each list took.</summary>
        internal static Action<string>? Trace;

        /// <summary>A list shown from its first page is whole now: the player adds the rest to a queue made from that page.</summary>
        internal static Action<string>? WholeListArrived;

        private static List<Row> RowsFor(string folder, List<AppleMusicItem> items, bool sort, bool numbered = false,
            int startAt = 0, List<Row>? taken = null)
        {
            if (sort) items = items.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (taken != null) foreach (var r in taken) used.Add(r.Path);
            var rows = new List<Row>(items.Count);
            lock (Gate)
            {
                // A song (or album) keeps the path it had in this folder's last
                // listing. Handed out afresh, two songs of one name swapped " (2)"
                // when another was added, and the cursor, play-on and "what is
                // playing" silently moved to the other song.
                var kept = new string?[items.Count];
                if (taken == null && Listings.TryGetValue(folder, out var before))
                {
                    var byId = new Dictionary<string, Queue<string>>(StringComparer.Ordinal);
                    foreach (var r in before)
                        if (Items.TryGetValue(r.Path, out var was) && was.Id.Length > 0)
                        {
                            var key = was.Kind + ":" + was.Id;
                            if (!byId.TryGetValue(key, out var q)) byId[key] = q = new Queue<string>();
                            q.Enqueue(r.Path);
                        }
                    for (int i = 0; i < items.Count; i++)
                        if (items[i].Id.Length > 0 && byId.TryGetValue(items[i].Kind + ":" + items[i].Id, out var q) && q.Count > 0)
                        {
                            var p = q.Dequeue();
                            if (used.Add(p)) kept[i] = p;
                        }
                }
                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    string name = RowName(item, folder);
                    string? path = kept[i];
                    if (path == null)
                    {
                        string leaf = Safe(item.Name);
                        path = folder + "\\" + leaf;
                        for (int n = 2; used.Contains(path); n++)
                            path = folder + "\\" + leaf + $" ({n})";
                        used.Add(path);
                    }
                    Items[path] = item;
                    string detail = item.IsSong && item.DurationMs > 0 ? Duration(item.DurationMs)
                        : item.Kind is "album" or "playlist" && item.Subtitle.Length > 0 ? item.Subtitle : "";
                    rows.Add(new Row(path, name, !item.IsSong, detail));
                }
            }
            return rows;
        }

        /// <summary>
        /// A song as a row: just the title inside an album (the artist is the
        /// album's), artist then title everywhere else, so typing an artist's
        /// first letters moves through their songs (Conner's request, 4.0.2).
        /// </summary>
        private static string SongName(AppleMusicItem song, string folder)
        {
            var parent = ItemAt(folder);
            string name = parent?.Kind == "album" || song.Subtitle.Length == 0 ? song.Name : song.Subtitle + ", " + song.Name;
            // At the end, so it never gets in the way of moving by artist (Conner, 4.1.0).
            var id = CatalogKey(song);
            if (id.Length > 0 && Favorited.Contains(id)) name += ", favorited";
            return name;
        }

        /// <summary>The player's song and whether it is paused, set by the tray. Empty when nothing is loaded.</summary>
        public static Func<(string Path, bool Paused)>? NowPlaying { get; set; }

        /// <summary>Paused when the Now playing row was last made. Under Gate.</summary>
        private static bool _nowPaused;

        /// <summary>True when this row of the top folder is the Now playing row.</summary>
        public static bool IsNowPlayingRow(string? folder, string? path) =>
            folder != null && path != null && folder.TrimEnd('\\').Equals(Root, StringComparison.OrdinalIgnoreCase) &&
            ItemAt(path) is { IsSong: true };

        /// <summary>"Now playing, Apathy by Someone, from Some Album, 3:12, favorited". Called under Gate.</summary>
        private static string NowPlayingName(AppleMusicItem song)
        {
            var parts = new List<string> { _nowPaused ? "Paused" : "Now playing" };
            parts.Add(song.Subtitle.Length > 0 ? $"{song.Name} by {song.Subtitle}" : song.Name);
            if (song.AlbumName.Length > 0) parts.Add("from " + song.AlbumName);
            if (song.DurationMs > 0) parts.Add(Duration(song.DurationMs));
            var id = CatalogKey(song);
            if (id.Length > 0 && Favorited.Contains(id)) parts.Add("favorited");
            return string.Join(", ", parts);
        }

        /// <summary>The song's address on music.apple.com, or null for an upload Apple's catalogue doesn't have.</summary>
        public static string? SongLink(string path)
        {
            var song = ItemAt(path);
            if (song == null || !song.IsSong) return null;
            var id = song.CatalogId.Length > 0 ? song.CatalogId : song.IsLibrary ? "" : song.Id;
            if (id.Length == 0) return null;
            string storefront;
            lock (Gate) storefront = _client?.Storefront ?? "us";
            return $"https://music.apple.com/{storefront}/song/{Uri.EscapeDataString(id)}";
        }

        /// <summary>
        /// The playing song as one line for <see cref="Settings.AppleMusicResumeSong"/>:
        /// catalogue id, title, artist, album, length and second, tab separated. Null when it can't come back.
        /// </summary>
        public static string? ResumeLine(string path, double seconds)
        {
            var song = ItemAt(path);
            if (song == null || !song.IsSong) return null;
            var id = song.CatalogId.Length > 0 ? song.CatalogId : song.IsLibrary ? "" : song.Id;
            if (id.Length == 0) return null;
            static string Clean(string s) => s.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
            return string.Join("\t", id, Clean(song.Name), Clean(song.Subtitle), Clean(song.AlbumName),
                song.DurationMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ((long)Math.Max(0, seconds)).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// The song saved by <see cref="ResumeLine"/>, made playable again: its
        /// path, catalogue id and the second to start from. Null when the line is
        /// not one of ours.
        /// </summary>
        public static (string Path, string CatalogId, double Seconds)? FromResumeLine(string line)
        {
            var parts = line.Split('\t');
            if (parts.Length != 6 || parts[0].Length == 0) return null;
            if (!long.TryParse(parts[4], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var ms) ||
                !long.TryParse(parts[5], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var seconds))
                return null;
            var item = new AppleMusicItem
            {
                Kind = "song", Id = parts[0], CatalogId = parts[0], Name = parts[1], Subtitle = parts[2],
                AlbumName = parts[3], DurationMs = Math.Max(0, ms),
            };
            var path = Root + "\\Resumed\\" + Safe(parts[0]);
            lock (Gate) Items[path] = item;
            return (path, parts[0], Math.Max(0, seconds));
        }

        /// <summary>What a row says. Called under Gate.</summary>
        private static string RowName(AppleMusicItem item, string folder)
        {
            if (item.IsSong && folder.Equals(Root, StringComparison.OrdinalIgnoreCase)) return NowPlayingName(item);
            string name = item.IsSong ? SongName(item, folder)
                : item.Kind == "album" && item.Subtitle.Length > 0 && ItemAt(folder)?.Kind != "artist"
                    ? item.Subtitle + ", " + item.Name
                    : item.Name;
            if (item.Kind == "station" && item.IsLive) name += ", live";
            return name;
        }

        // ---- Favorites ----

        /// <summary>Catalogue songs Apple says are favorited, and every catalogue song asked about.</summary>
        private static readonly HashSet<string> Favorited = new(StringComparer.Ordinal);
        private static readonly HashSet<string> RatingKnown = new(StringComparer.Ordinal);

        /// <summary>The id Apple keeps a favorite on: the catalogue song's. Blank for an upload, which can't be favorited.</summary>
        private static string CatalogKey(AppleMusicItem song) =>
            song.CatalogId.Length > 0 ? song.CatalogId : song.IsLibrary ? "" : song.Id;

        /// <summary>True or false once Apple has said; null when not known yet, or not a song that can be favorited.</summary>
        public static bool? IsFavorite(string path)
        {
            lock (Gate)
            {
                if (!Items.TryGetValue(path, out var item) || !item.IsSong) return null;
                var id = CatalogKey(item);
                if (id.Length == 0 || !RatingKnown.Contains(id)) return null;
                return Favorited.Contains(id);
            }
        }

        /// <summary>
        /// Asks Apple which songs in a folder (and, for a search, its kinds) are
        /// favorited, after the rows are already showing, then renames the rows
        /// that changed and raises <see cref="Grew"/> so they are put on screen
        /// silently. A failure here costs only the word "favorited".
        /// </summary>
        private static async Task RateAsync(string folder)
        {
            try
            {
                List<string> ids; int account;
                lock (Gate)
                {
                    account = _account;
                    ids = Listings
                        .Where(l => l.Key.Equals(folder, StringComparison.OrdinalIgnoreCase) ||
                                    (folder.StartsWith(SearchFolder + "\\", StringComparison.OrdinalIgnoreCase) &&
                                     l.Key.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase)))
                        .SelectMany(l => l.Value)
                        .Select(r => Items.TryGetValue(r.Path, out var i) && i.IsSong ? CatalogKey(i) : "")
                        .Where(id => id.Length > 0)
                        .Distinct()
                        .ToList();
                }
                if (ids.Count == 0) return;
                var (favorites, answered) = await Client().FavoritesAmongAsync(ids, CancellationToken.None).ConfigureAwait(false);
                lock (Gate)
                {
                    if (account != _account) return;
                    foreach (var id in answered)
                    {
                        RatingKnown.Add(id);
                        if (favorites.Contains(id)) Favorited.Add(id); else Favorited.Remove(id);
                    }
                }
                RenameAll();
            }
            catch (AppleMusicException ex) { Diag.Note(ex); }
            catch (OperationCanceledException) { }
        }

        /// <summary>Re-reads every listed song's name (after a favorite changed) and says which folders changed.</summary>
        private static void RenameAll()
        {
            var changed = new List<string>();
            lock (Gate)
            {
                foreach (var key in Listings.Keys.ToList())
                {
                    var rows = Listings[key];
                    List<Row>? renamed = null;
                    for (int i = 0; i < rows.Count; i++)
                    {
                        if (!Items.TryGetValue(rows[i].Path, out var item) || !item.IsSong) continue;
                        var name = RowName(item, key);
                        if (name == rows[i].Name) continue;
                        renamed ??= new List<Row>(rows);
                        renamed[i] = rows[i] with { Name = name };
                    }
                    if (renamed == null) continue;
                    Listings[key] = renamed;
                    changed.Add(key);
                }
            }
            foreach (var folder in changed) Grew?.Invoke(folder);
        }

        /// <summary>Favorites a song or takes the favorite off, at Apple, then renames its rows. Returns what to say.</summary>
        public static async Task<string> SetFavoriteAsync(string path, bool favorite, CancellationToken token)
        {
            var item = ItemAt(path);
            if (item == null || !item.IsSong) throw new AppleMusicException("That isn't a song.");
            var id = CatalogKey(item);
            if (id.Length == 0) throw new AppleMusicException("Apple Music can't favorite that song.");
            await Client().SetFavoriteAsync(id, favorite, token).ConfigureAwait(false);
            lock (Gate)
            {
                RatingKnown.Add(id);
                if (favorite) Favorited.Add(id); else Favorited.Remove(id);
            }
            RenameAll();
            return favorite ? "Favorited " + item.Name : "Unfavorited " + item.Name;
        }

        // ---- Playlists you can add to ----

        private static List<AppleMusicItem>? _playlists;
        private static long _playlistsAt;

        /// <summary>Per playlist: one add at a time, and the songs added to it this session.</summary>
        private static readonly Dictionary<string, SemaphoreSlim> PlaylistGates = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, Dictionary<string, long>> AddedTo = new(StringComparer.Ordinal);
        private const int AddedTrustMs = 60_000;

        /// <summary>Everything that names this song: its catalogue id and its library id. Two rows are the same song when any match.</summary>
        internal static HashSet<string> SongKeys(AppleMusicItem song)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (song.CatalogId.Length > 0) keys.Add("c:" + song.CatalogId);
            if (song.IsLibrary && song.Id.Length > 0) keys.Add("l:" + song.Id);
            else if (!song.IsLibrary && song.Id.Length > 0) keys.Add("c:" + song.Id);
            return keys;
        }
        private static Task? _playlistsLoading;

        /// <summary>Your own playlists by name, for Add to playlist; null until they have been fetched.</summary>
        public static IReadOnlyList<AppleMusicItem>? EditablePlaylists
        {
            get { lock (Gate) return _playlists; }
        }

        /// <summary>Fetches your playlists in the background, unless fetched in the last five minutes.</summary>
        public static void LoadPlaylistsSoon()
        {
            lock (Gate)
            {
                if (!IsSetUp || _playlistsLoading is { IsCompleted: false }) return;
                if (_playlists != null && Environment.TickCount64 - _playlistsAt < 5 * 60_000) return;
                int account = _account;
                _playlistsLoading = Task.Run(async () =>
                {
                    try
                    {
                        var all = await Client().ListAllAsync("/v1/me/library/playlists?limit=100", CancellationToken.None).ConfigureAwait(false);
                        lock (Gate) if (account != _account) return;
                        KeepPlaylists(all);
                    }
                    catch (AppleMusicException ex) { Diag.Note(ex); }
                    catch (OperationCanceledException) { }
                });
            }
        }

        private static void KeepPlaylists(List<AppleMusicItem> all)
        {
            var mine = all.Where(p => p.Kind == "playlist" && p.CanEdit)
                .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            lock (Gate) { _playlists = mine; _playlistsAt = Environment.TickCount64; }
        }

        /// <summary>Adds a song to one of your playlists at Apple; that playlist is asked again next time it opens. Returns what to say.</summary>
        public static async Task<string> AddToPlaylistAsync(string path, AppleMusicItem playlist, CancellationToken token)
        {
            var item = ItemAt(path);
            if (item == null || !item.IsSong) throw new AppleMusicException("That isn't a song.");

            // A song goes in a playlist once (Conner, 4.1.1). One add per playlist
            // at a time, so a second press while the first is on its way waits for
            // it and is then refused, not sent twice.
            var gate = GateFor(playlist.Id);
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var keys = SongKeys(item);
                // What was added in the last minute counts too: Apple's listing
                // takes a few seconds to show a song just added. After that Apple's
                // word is taken, so a song taken out on the phone can go back in.
                bool added;
                long now = Environment.TickCount64;
                lock (Gate)
                    added = AddedTo.TryGetValue(playlist.Id, out var mine) &&
                            keys.Any(k => mine.TryGetValue(k, out var at) && now - at < AddedTrustMs);
                if (!added)
                {
                    try
                    {
                        var songs = await Client().PlaylistSongsAsync(playlist.Id, token).ConfigureAwait(false);
                        added = songs.Any(s => SongKeys(s).Overlaps(keys));
                        if (!added) await Client().AddToPlaylistAsync(playlist.Id, item, token).ConfigureAwait(false);
                    }
                    catch (AppleMusicException ex) when (ex.NotFound)
                    {
                        // Deleted on another device since the menu was made.
                        // A new list, never the shared one changed in place (see CreatePlaylistAsync).
                        lock (Gate)
                            if (_playlists != null) _playlists = _playlists.Where(p => p.Id != playlist.Id).ToList();
                        throw new AppleMusicException($"{playlist.Name} isn't in your library any more");
                    }
                }
                if (added) throw new AppleMusicException($"{item.Name} is already in {playlist.Name}");

                lock (Gate)
                {
                    if (!AddedTo.TryGetValue(playlist.Id, out var set)) AddedTo[playlist.Id] = set = new Dictionary<string, long>(StringComparer.Ordinal);
                    foreach (var k in keys) set[k] = Environment.TickCount64;
                }
            }
            finally { gate.Release(); }

            ForgetPlaylist(playlist.Id);
            return $"Added {item.Name} to {playlist.Name}";
        }

        /// <summary>One change to a playlist at a time, from the menu or a job (AppleMusicJobs).</summary>
        internal static SemaphoreSlim GateFor(string playlistId)
        {
            lock (Gate)
            {
                if (!PlaylistGates.TryGetValue(playlistId, out var gate))
                    PlaylistGates[playlistId] = gate = new SemaphoreSlim(1, 1);
                return gate;
            }
        }

        /// <summary>A playlist changed at Apple: it is asked for again next time it opens.</summary>
        internal static void ForgetPlaylist(string playlistId)
        {
            lock (Gate)
                foreach (var key in Listings.Keys.ToList())
                    if (Items.TryGetValue(key, out var shown) && shown.Kind == "playlist" && shown.Id == playlistId)
                    {
                        Listings.Remove(key); Fetched.Remove(key);
                    }
        }

        /// <summary>A playlist was deleted: out of the menu's list and the Playlists folder.</summary>
        internal static void ForgetDeletedPlaylist(string playlistId)
        {
            ForgetPlaylist(playlistId);
            lock (Gate)
            {
                // A new list, never the shared one changed in place (see CreatePlaylistAsync).
                if (_playlists != null) _playlists = _playlists.Where(p => p.Id != playlistId).ToList();
                Listings.Remove(Root + "\\Library\\Playlists");
                Fetched.Remove(Root + "\\Library\\Playlists");
            }
        }

        // ---- Go to album or artist, library, new playlist (Conner, 4.1.6) ----

        /// <summary>
        /// The folder for a song's album or artist, ready to open: inside the
        /// folder the song is in, so Backspace goes back to it. Library songs go
        /// to what you have of it, other songs to Apple's catalogue.
        /// </summary>
        public static async Task<string> GoToAsync(string songPath, bool album, CancellationToken token)
        {
            var song = ItemAt(songPath);
            if (song == null || !song.IsSong) throw new AppleMusicException("That isn't a song.");
            var (foundAlbum, foundArtist) = await Client().SongHomeAsync(song, token).ConfigureAwait(false);
            var target = album ? foundAlbum : foundArtist;
            if (target == null)
                throw new AppleMusicException(album ? $"Apple Music doesn't say which album {song.Name} is on." : $"Apple Music doesn't say who {song.Name} is by.");
            var folder = Path.GetDirectoryName(songPath) ?? Root;
            lock (Gate)
            {
                // Its own name, unless a row of this folder already has that path.
                string leaf = Safe(target.Name), path = folder + "\\" + leaf;
                for (int n = 2; Items.TryGetValue(path, out var there) && !(there.Kind == target.Kind && there.Id == target.Id); n++)
                    path = folder + "\\" + leaf + $" ({n})";
                Items[path] = target;
                return path;
            }
        }

        /// <summary>True when the song is one of your library's (Remove from library), false for one from Apple's catalogue (Add to library).</summary>
        public static bool? InLibrary(string path)
        {
            var item = ItemAt(path);
            return item is { IsSong: true } ? item.IsLibrary : null;
        }

        /// <summary>Adds a song to your library. Returns what to say.</summary>
        public static async Task<string> AddToLibraryAsync(string path, CancellationToken token)
        {
            var item = ItemAt(path);
            if (item == null || !item.IsSong) throw new AppleMusicException("That isn't a song.");
            var id = CatalogKey(item);
            if (id.Length == 0) throw new AppleMusicException($"{item.Name} is already in your library.");
            await Client().AddToLibraryAsync(id, token).ConfigureAwait(false);
            ForgetLibraryLists();
            return $"Added {item.Name} to your library";
        }

        /// <summary>Takes a song out of your library, and its row out of every list showing it. Returns what to say.</summary>
        public static async Task<string> RemoveFromLibraryAsync(string path, CancellationToken token)
        {
            var item = ItemAt(path);
            if (item == null || !item.IsSong) throw new AppleMusicException("That isn't a song.");
            string? libraryId = item.IsLibrary ? item.Id
                : item.CatalogId.Length > 0 ? await Client().LibraryIdOfAsync(item.CatalogId, token).ConfigureAwait(false) : null;
            if (libraryId == null) throw new AppleMusicException($"{item.Name} isn't in your library.");
            await Client().RemoveFromLibraryAsync(libraryId, token).ConfigureAwait(false);

            // Gone from the library's lists and your playlists at once; a playlist
            // is asked again next time it opens.
            var changed = new List<string>();
            lock (Gate)
            {
                foreach (var key in Listings.Keys.ToList())
                {
                    var rows = Listings[key];
                    var kept = rows.Where(r => !(Items.TryGetValue(r.Path, out var i) && i.IsSong && i.IsLibrary && i.Id == libraryId)).ToList();
                    if (kept.Count == rows.Count) continue;
                    Listings[key] = kept;
                    if (Displayed.TryGetValue(key, out var shown))
                    {
                        var keptPaths = new HashSet<string>(kept.Select(r => r.Path), StringComparer.OrdinalIgnoreCase);
                        Displayed[key] = shown.Where(keptPaths.Contains).ToList();
                    }
                    changed.Add(key);
                }
            }
            ForgetLibraryLists();
            foreach (var folder in changed) Grew?.Invoke(folder);
            return $"Removed {item.Name} from your library";
        }

        /// <summary>Library lists are asked again on their next visit, after the library changed.</summary>
        private static void ForgetLibraryLists()
        {
            lock (Gate)
                foreach (var name in new[] { "Recently added", "Albums", "Artists", "Songs" })
                    Fetched.Remove(Root + "\\Library\\" + name);
        }

        /// <summary>A new playlist of yours holding this song. Returns what to say.</summary>
        public static async Task<string> CreatePlaylistAsync(string path, string name, CancellationToken token)
        {
            var item = ItemAt(path);
            if (item == null || !item.IsSong) throw new AppleMusicException("That isn't a song.");
            name = name.Trim();
            if (name.Length == 0) throw new AppleMusicException("A playlist needs a name.");
            var made = await Client().CreatePlaylistAsync(name, item, token).ConfigureAwait(false);
            lock (Gate)
            {
                if (_playlists != null)
                {
                    // A new list, never the shared one changed in place: the menu
                    // may be reading it on the UI thread right now.
                    _playlists = _playlists.Append(made).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                }
                if (!AddedTo.TryGetValue(made.Id, out var set)) AddedTo[made.Id] = set = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var k in SongKeys(item)) set[k] = Environment.TickCount64;
                Listings.Remove(Root + "\\Library\\Playlists");
                Fetched.Remove(Root + "\\Library\\Playlists");
            }
            return $"Made the playlist {made.Name} with {item.Name} in it";
        }

        /// <summary>A folder's songs in the order shown (or listed), for the player's queue. Null when it was never listed.</summary>
        public static List<string>? SongsShown(string folder)
        {
            folder = folder.TrimEnd('\\');
            lock (Gate)
            {
                if (Displayed.TryGetValue(folder, out var shown))
                    return shown.Where(p => Items.TryGetValue(p, out var i) && i.IsSong).ToList();
                return Listings.TryGetValue(folder, out var rows) ? rows.Where(r => !r.IsFolder).Select(r => r.Path).ToList() : null;
            }
        }

        internal static string Duration(long ms)
        {
            var t = TimeSpan.FromMilliseconds(ms);
            return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
        }

        private static string Singular(string kind) => kind.TrimEnd('s').ToLowerInvariant();

        private static string Count(int n, string kind) => n == 1 ? "1 " + kind : $"{n} {kind}s";

        /// <summary>A name that is safe as one part of a path.</summary>
        internal static string Safe(string name)
        {
            var s = name.Replace('\\', '-').Replace('/', '-').Trim();
            return s.Length == 0 ? "Untitled" : s;
        }

        // ---- Sorting ----

        /// <summary>
        /// The orders an Apple Music folder can be put in, from File, Sort this
        /// folder by. Which ones a folder offers depends on what is in it.
        /// </summary>
        internal enum Sort { Apple, Name, RecentlyAdded, RecentlyUpdated, Artist, Album, ReleaseDate, Length }

        /// <summary>The words for an order, as the menu and the announcement say them.</summary>
        internal static string SortName(Sort sort) => sort switch
        {
            Sort.Name => "name",
            Sort.RecentlyAdded => "recently added",
            Sort.RecentlyUpdated => "recently updated",
            Sort.Artist => "artist",
            Sort.Album => "album",
            Sort.ReleaseDate => "release date",
            Sort.Length => "length",
            _ => "Apple's order",
        };

        /// <summary>Dates start newest first, everything else A to Z or shortest first.</summary>
        internal static bool StartsAscending(Sort sort) => sort is not (Sort.RecentlyAdded or Sort.RecentlyUpdated or Sort.ReleaseDate);

        /// <summary>
        /// What Apple's own order is called in this folder ("Track order" in an
        /// album), or null when the folder's own order is by name (the library's
        /// lists, which Apple gives in no useful order of their own).
        /// </summary>
        internal static string? AppleOrderName(string folder)
        {
            var kind = ItemAt(folder)?.Kind;
            if (kind == "album") return "Track order";
            if (kind == "playlist") return "Playlist order";
            if (kind == "station") return "Station order";
            if (kind == "artist") return "Apple's order";
            var rel = folder.Length > Root.Length ? folder.Substring(Root.Length + 1) : "";
            if (rel.StartsWith("Search\\", StringComparison.OrdinalIgnoreCase)) return "Best match";
            if (rel.Equals("Library\\Recently added", StringComparison.OrdinalIgnoreCase)) return "Recently added";
            if (rel.StartsWith("Library\\", StringComparison.OrdinalIgnoreCase)) return null;
            return "Apple's order";
        }

        /// <summary>
        /// The orders this folder offers, for its Sort menu. Empty for folders of
        /// folders that have nothing to sort (the top, Library, Search).
        /// </summary>
        internal static List<Sort> SortsFor(string folder)
        {
            var sorts = new List<Sort>();
            List<Row>? rows;
            lock (Gate) rows = Listings.TryGetValue(folder.TrimEnd('\\'), out var r) ? r : null;
            if (rows == null || rows.Count == 0 || IsFixedFolder(folder)) return sorts;

            var items = rows.Select(row => ItemAt(row.Path)).Where(i => i != null).Select(i => i!).ToList();
            if (items.Count == 0) return sorts;
            bool songs = items.Any(i => i.IsSong);
            bool albums = items.Any(i => i.Kind == "album");
            bool playlists = items.Any(i => i.Kind == "playlist");

            if (AppleOrderName(folder) != null) sorts.Add(Sort.Apple);
            sorts.Add(Sort.Name);
            if (items.Any(i => i.AddedRank >= 0 || i.DateAdded.Length > 0) &&
                !string.Equals(AppleOrderName(folder), "Recently added", StringComparison.Ordinal))
                sorts.Add(Sort.RecentlyAdded);
            if (playlists && items.Any(i => i.LastModified.Length > 0)) sorts.Add(Sort.RecentlyUpdated);
            if ((songs || albums) && items.Any(i => i.Subtitle.Length > 0) && ItemAt(folder)?.Kind != "album")
                sorts.Add(Sort.Artist);
            if (songs && items.Any(i => i.AlbumName.Length > 0) && ItemAt(folder)?.Kind != "album")
                sorts.Add(Sort.Album);
            if ((songs || albums) && items.Any(i => i.ReleaseDate.Length > 0) && ItemAt(folder)?.Kind != "album")
                sorts.Add(Sort.ReleaseDate);
            if (songs && items.Any(i => i.DurationMs > 0)) sorts.Add(Sort.Length);
            return sorts.Count > 1 ? sorts : new List<Sort>();
        }

        /// <summary>The top, Library and Search hold only our own folders, in our own order.</summary>
        private static bool IsFixedFolder(string folder)
        {
            folder = folder.TrimEnd('\\');
            return folder.Equals(Root, StringComparison.OrdinalIgnoreCase) ||
                   folder.Equals(Root + "\\Library", StringComparison.OrdinalIgnoreCase) ||
                   folder.Equals(SearchFolder, StringComparison.OrdinalIgnoreCase) ||
                   (folder.StartsWith(SearchFolder + "\\", StringComparison.OrdinalIgnoreCase) &&
                    folder.IndexOf('\\', SearchFolder.Length + 1) < 0);
        }

        /// <summary>The order a folder starts in when nothing has been chosen for it.</summary>
        internal static (Sort By, bool Ascending) DefaultSort(string folder)
        {
            if (AppleOrderName(folder) != null || IsFixedFolder(folder)) return (Sort.Apple, true);
            // Songs and albums read artist first, so they start in artist order,
            // where typing an artist's first letters lands on all of theirs together.
            return SortsFor(folder).Contains(Sort.Artist) ? (Sort.Artist, true) : (Sort.Name, true);
        }

        /// <summary>
        /// The folder's rows in the order given, and remembered as the order on
        /// screen, which is the order an album or playlist plays on in.
        /// </summary>
        internal static List<Row> Ordered(string folder, List<Row> rows, Sort by, bool ascending)
        {
            folder = folder.TrimEnd('\\');
            List<Row> result;
            if (by == Sort.Apple || IsFixedFolder(folder))
            {
                result = new List<Row>(rows);
                if (!ascending && by == Sort.Apple && !IsFixedFolder(folder)) result.Reverse();
            }
            else
            {
                var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < rows.Count; i++) index[rows[i].Path] = i;
                Comparison<Row> compare = (a, b) =>
                {
                    var x = ItemAt(a.Path);
                    var y = ItemAt(b.Path);
                    int c = x == null || y == null ? 0 : Compare(by, x, y);
                    if (!ascending) c = -c;
                    if (c == 0) c = string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
                    if (c == 0) c = index[a.Path].CompareTo(index[b.Path]);
                    return c;
                };
                result = new List<Row>(rows);
                result.Sort(compare);
            }
            lock (Gate) Displayed[folder] = result.Select(r => r.Path).ToList();
            return result;
        }

        /// <summary>Ascending meaning: A to Z, oldest first, shortest first.</summary>
        private static int Compare(Sort by, AppleMusicItem x, AppleMusicItem y)
        {
            int Text(string a, string b) =>
                a.Length == 0 && b.Length > 0 ? 1 : b.Length == 0 && a.Length > 0 ? -1
                    : string.Compare(a, b, StringComparison.CurrentCultureIgnoreCase);
            switch (by)
            {
                case Sort.Name: return Text(x.Name, y.Name);
                case Sort.Artist:
                    int c = Text(x.Subtitle, y.Subtitle);
                    if (c == 0) c = Text(x.AlbumName, y.AlbumName);
                    if (c == 0) c = (x.DiscNumber * 1000 + x.TrackNumber).CompareTo(y.DiscNumber * 1000 + y.TrackNumber);
                    return c;
                case Sort.Album:
                    int d = Text(x.AlbumName, y.AlbumName);
                    if (d == 0) d = (x.DiscNumber * 1000 + x.TrackNumber).CompareTo(y.DiscNumber * 1000 + y.TrackNumber);
                    return d;
                case Sort.ReleaseDate: return string.CompareOrdinal(x.ReleaseDate, y.ReleaseDate);
                case Sort.Length: return x.DurationMs.CompareTo(y.DurationMs);
                case Sort.RecentlyUpdated: return string.CompareOrdinal(x.LastModified, y.LastModified);
                case Sort.RecentlyAdded:
                    // A rank counts down from newest; a date counts up.
                    if (x.AddedRank >= 0 && y.AddedRank >= 0) return y.AddedRank.CompareTo(x.AddedRank);
                    return string.CompareOrdinal(x.DateAdded, y.DateAdded);
                default: return 0;
            }
        }

        /// <summary>Each folder's rows in the order last shown.</summary>
        private static readonly Dictionary<string, List<string>> Displayed = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The song after this one in its folder, as shown, for playing on. Null at the end.</summary>
        public static string? NextSongAfter(string path)
        {
            var folder = Path.GetDirectoryName(path);
            if (folder == null) return null;
            lock (Gate)
            {
                if (Displayed.TryGetValue(folder, out var shown))
                {
                    int i = shown.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
                    for (int j = i + 1; i >= 0 && j < shown.Count; j++)
                        if (Items.TryGetValue(shown[j], out var next) && next.IsSong) return shown[j];
                    if (i >= 0) return null;
                }
                if (!Listings.TryGetValue(folder, out var rows)) return null;
                int at = rows.FindIndex(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
                for (int i = at + 1; at >= 0 && i < rows.Count; i++)
                    if (!rows[i].IsFolder) return rows[i].Path;
            }
            return null;
        }

        /// <summary>The song before this one in its folder, as shown. Null at the start.</summary>
        public static string? PreviousSongBefore(string path)
        {
            var folder = Path.GetDirectoryName(path);
            if (folder == null) return null;
            lock (Gate)
            {
                if (Displayed.TryGetValue(folder, out var shown))
                {
                    int i = shown.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
                    for (int j = i - 1; i > 0 && j >= 0; j--)
                        if (Items.TryGetValue(shown[j], out var prev) && prev.IsSong) return shown[j];
                    if (i >= 0) return null;
                }
                if (!Listings.TryGetValue(folder, out var rows)) return null;
                int at = rows.FindIndex(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
                for (int k = at - 1; at > 0 && k >= 0; k--)
                    if (!rows[k].IsFolder) return rows[k].Path;
            }
            return null;
        }

        /// <summary>True when the song's folder is a station, which always has more.</summary>
        public static bool InStation(string path)
        {
            var folder = Path.GetDirectoryName(path);
            return folder != null && ItemAt(folder)?.Kind == "station";
        }

        // ---- Playing ----

        /// <summary>
        /// Apple's own catalogue id for a song, which is what plays it in the
        /// MusicKit player (AppleMusicPlayer). Throws AppleMusicException with a
        /// sentence to say when the row is not a playable song.
        /// </summary>
        public static string CatalogIdForPlaying(string path)
        {
            var song = ItemAt(path) ?? throw new AppleMusicException("That song isn't there any more. Open its folder again.");
            if (!song.IsSong) throw new AppleMusicException("That isn't a song.");
            var id = song.CatalogId.Length > 0 ? song.CatalogId : song.Id;
            if (id.Length == 0) throw new AppleMusicException("Apple Music can't play that song.");
            return id;
        }

        /// <summary>The developer token for the MusicKit player, scraped and cached like the browsing one.</summary>
        public static Task<string> DeveloperTokenAsync(CancellationToken token) => Client().DeveloperTokenForPlayerAsync(token);

        /// <summary>The media-user-token set in Preferences, which is also MusicKit's music user token.</summary>
        public static string UserToken { get { lock (Gate) return _token; } }

        // ---- Test seams (no network) ----

        internal static void ResetForTests()
        {
            lock (Gate)
            {
                _token = ""; _client = null; Items.Clear(); Listings.Clear(); Displayed.Clear(); Fetched.Clear();
                Favorited.Clear(); RatingKnown.Clear(); _playlists = null; AddedTo.Clear();
            }
        }

        /// <summary>Marks catalogue songs as favorited (and every other one as known not to be), as if Apple had said.</summary>
        internal static void SetFavoritesForTests(IEnumerable<string> favorited, IEnumerable<string> notFavorited)
        {
            lock (Gate)
            {
                foreach (var id in favorited) { Favorited.Add(id); RatingKnown.Add(id); }
                foreach (var id in notFavorited) { Favorited.Remove(id); RatingKnown.Add(id); }
            }
            RenameAll();
        }

        /// <summary>Your playlists as if Apple had listed them.</summary>
        internal static void SetPlaylistsForTests(List<AppleMusicItem> all) => KeepPlaylists(all);

        /// <summary>Signs in with a fake token so the offline folders (top, Library) list.</summary>
        internal static void ConfigureForTests(string token = "test-token") => Configure(token);

        /// <summary>Puts a folder's rows in memory as if Apple had listed them, for sort and play-on tests.</summary>
        internal static List<Row> SeedForTests(string folder, List<AppleMusicItem> items, bool numbered = false)
        {
            var rows = RowsFor(folder.TrimEnd('\\'), items, sort: false, numbered: numbered);
            lock (Gate) Listings[folder.TrimEnd('\\')] = rows;
            return rows;
        }

        /// <summary>Marks what a folder itself is (an album, an artist), for the row-naming and sort rules.</summary>
        internal static void SetContainerForTests(string folder, AppleMusicItem item)
        {
            lock (Gate) Items[folder.TrimEnd('\\')] = item;
        }

        /// <summary>
        /// The media-user-token in a cookies.txt (or a pasted bare token), or null.
        /// Lets Preferences take the file the person exported for gamdl as-is.
        /// </summary>
        public static string? TokenFromCookiesText(string text) => AppleMusicClient.TokenFromCookies(text);

        /// <summary>
        /// Checks a token with Apple: that it signs in and the subscription is
        /// active. Says the storefront on success. Throws AppleMusicException.
        /// </summary>
        public static async Task<string> CheckSignInAsync(string token, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(token)) throw new AppleMusicException("There's no sign-in to check yet.");
            var client = new AppleMusicClient(token);
            await client.StartAsync(ct).ConfigureAwait(false);
            return $"Signed in to Apple Music ({client.Storefront.ToUpperInvariant()} store).";
        }
    }
}
