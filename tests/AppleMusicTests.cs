using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace ExplorerNative
{
    /// <summary>
    /// Apple Music as a place in the panes: the folder tree, the paths, the
    /// cookies.txt sign-in, the smart Sort menu (which orders a folder offers
    /// and what each one does), and play-on from one song to the next. All of
    /// it offline: the network calls (library, search, stations) are proven
    /// against the real account by hand, not here.
    /// </summary>
    internal static class AppleMusicTests
    {
        public static async Task RunAll(Action<string, bool, string?> check, Action<string, string, string> equal)
        {
            Console.WriteLine("Apple Music:");
            AppleMusic.ResetForTests();
            AppleMusic.ConfigureForTests();

            Paths(check, equal);
            await Folders(check, equal);
            Cookies(check, equal);
            Sorting(check, equal);
            Naming(check, equal);
            PlayOn(check, equal);
            Refreshing(check, equal);
            await NowPlayingRow(check, equal);
            Wiring(check);

            AppleMusic.ResetForTests();
            await AppleMusicJobsTests.RunAll(check, equal);
        }

        /// <summary>
        /// 4.0.0 shipped with song rows ending ".m4a", and the file player took
        /// them for files: "Cannot play Apathy.m4a, opening it instead".
        /// </summary>
        private static void Refreshing(Action<string, bool, string?> check, Action<string, string, string> equal)
        {
            const string songs = "::applemusic\\Library\\Songs";
            var rows = AppleMusic.SeedForTests(songs, new List<AppleMusicItem> { Song("Apathy", "ap1", artist: "Someone") });
            check("a song's path has no extension", System.IO.Path.GetExtension(rows[0].Path).Length == 0, rows[0].Path);
            check("a song is not an audio file to the file player",
                !AudioFiles.IsAudio(rows[0].Path, AudioFiles.DefaultExtensions), rows[0].Path);
            check("a song with a dot in its title has no extension either",
                AppleMusic.SeedForTests(songs, new List<AppleMusicItem> { Song("Mr. Brightside", "mb") })[0].Path
                    .EndsWith("\\Mr. Brightside", StringComparison.Ordinal), null);

            check("a seeded list counts as in memory", AppleMusic.HasCached(songs), null);
            check("a library list is refreshed behind its cached view", AppleMusic.CanRefresh(songs), null);
            check("the top is never refreshed", !AppleMusic.CanRefresh("::applemusic"), null);
            check("Library itself is never refreshed", !AppleMusic.CanRefresh("::applemusic\\Library"), null);
            check("Search is never refreshed", !AppleMusic.CanRefresh(AppleMusic.SearchFolder), null);
            check("a search's results are never refreshed", !AppleMusic.CanRefresh(AppleMusic.SearchPath("x") + "\\Songs"), null);

            const string station = "::applemusic\\Stations\\Chill";
            AppleMusic.SetContainerForTests(station, new AppleMusicItem { Kind = "station", Name = "Chill", Id = "st" });
            check("a station is never refreshed (it would swap the songs)", !AppleMusic.CanRefresh(station), null);

            AppleMusic.Forget(songs);
            check("F5's Forget drops the list from memory", !AppleMusic.HasCached(songs), null);
        }

        /// <summary>
        /// The 4.0.0 bugs were all in MainForm wiring that the model tests could
        /// not see: Enter never reached the Apple Music handler, the four-second
        /// "is this folder still there" probe took every Apple Music list for a
        /// missing folder and went back to the drives, F5 and F1 treated the list
        /// as a folder on disk, and the Sort submenu had no items until it opened,
        /// so it had no arrow and could not be opened.
        /// </summary>
        private static void Wiring(Action<string, bool, string?> check)
        {
            var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !System.IO.Directory.Exists(System.IO.Path.Combine(dir.FullName, "src"))) dir = dir.Parent;
            string? main = null;
            try { if (dir != null) main = SourceFiles.Read(System.IO.Path.Combine(dir.FullName, "src", "MainForm.cs")); }
            catch { }
            if (main == null) { check("MainForm.cs can be read", false, null); return; }

            string Body(string signature, int length = 4000)
            {
                int at = main.IndexOf(signature, StringComparison.Ordinal);
                return at < 0 ? "" : main.Substring(at, Math.Min(length, main.Length - at));
            }

            var activate = Body("private void ActivateFocused(bool openExternally)");
            int apple = activate.IndexOf("AppleMusic.Is(entry.Path)", StringComparison.Ordinal);
            int player = activate.IndexOf("Program.PlayAudioFile", StringComparison.Ordinal);
            check("Enter sends an Apple Music row to its own handler", apple >= 0 &&
                activate.IndexOf("OpenAppleMusicRow(entry)", StringComparison.Ordinal) > apple, null);
            check("...before the file player could take it", apple >= 0 && player > apple, null);

            var probe = Body("private async void CheckCurrentPathStillExists()", 2500);
            int guard = probe.IndexOf("AppleMusic.Is(path)", StringComparison.Ordinal);
            int exists = probe.IndexOf("DirectoryExistsAsync(path)", StringComparison.Ordinal);
            check("the folder-still-there probe leaves Apple Music alone", guard >= 0 && exists > guard, null);

            check("F5 in Apple Music asks Apple again",
                Body("private async void Refresh_()").Contains("AppleMusic.Forget(", StringComparison.Ordinal), null);
            check("F1 in Apple Music searches Apple",
                Body("private async void SearchHere()").Contains("AskAppleMusicSearch()", StringComparison.Ordinal), null);

            var sort = Body("private ToolStripMenuItem BuildSortMenu()");
            int added = sort.IndexOf("menu.DropDownItems.AddRange(fileItems);", StringComparison.Ordinal);
            int opening = sort.IndexOf("menu.DropDownOpening +=", StringComparison.Ordinal);
            check("the Sort submenu has its items before it is first opened (so it has an arrow)",
                added >= 0 && opening > added, null);
            check("in Apple Music the item says Sort by", main.Contains("\"Sort &by\"", StringComparison.Ordinal), null);
            check("the empty-search hint names a key that exists",
                !main.Contains("or Ctrl+F, to search Apple Music", StringComparison.Ordinal), null);
            check("opening a menu applies the list's held-back name (or NVDA says a folder left long ago)",
                main.Contains("menu.MenuActivate += (_, _) => { _menuOpen = true; foreach (var p in _panes) ApplyPendingName(p); };", StringComparison.Ordinal), null);
            check("a folder changed from a menu names the list at once (NVDA said the folder just left)",
                main.Contains("if (pane.List.Focused && !menuMoment)", StringComparison.Ordinal) &&
                main.Contains("menu.MenuDeactivate += (_, _) => { _menuOpen = false;", StringComparison.Ordinal), null);
            check("an Apple song's details are said after the menu closes, not cut off by it",
                Body("private void ShowSongProperties()", 2500).Contains("AnnounceAfterMenu(\"applemusic.details\"", StringComparison.Ordinal), null);

            string? Other(string name)
            {
                try { return SourceFiles.Read(System.IO.Path.Combine(dir!.FullName, "src", name)); }
                catch { return null; }
            }
            var tray = Other("TrayApplicationContext.cs") ?? "";
            var page = Other("AppleMusicPlayer.cs") ?? "";
            check("Enter on a song does not stop an empty file player (it said \"Nothing is loaded\")",
                tray.Contains("if (_audio.HasTrack) _audio.Stop();", StringComparison.Ordinal), null);
            check("quitting closes Apple's player and deletes its profile",
                tray.Contains("AppleMusicPlayer.Shutdown()", StringComparison.Ordinal), null);
            check("the player page is visible to Chromium (hidden, the media never loaded)",
                page.Contains("_controller.IsVisible = true;", StringComparison.Ordinal), null);
            check("the player page is served under the origin the web player's token works from",
                page.Contains("PageHost = \"music.apple.com\"", StringComparison.Ordinal), null);
            check("the player may start sound without a click",
                page.Contains("--autoplay-policy=no-user-gesture-required", StringComparison.Ordinal), null);
            check("an end is reported once per play, never while switching songs",
                page.Contains("(s !== 5 && s !== 10) || switching || endedFor === current", StringComparison.Ordinal), null);
            check("with a song queued, an end waits to see whether Apple's player went on to it",
                page.Contains("if (queuedNext !== null) setTimeout(tell, 2500); else tell();", StringComparison.Ordinal) &&
                page.Contains("moves !== advances", StringComparison.Ordinal), null);

            // 4.0.2: Conner, "it says last to first, it should be oldest added, and then most recently added".
            check("added orders say oldest added first and most recently added first, oldest listed first",
                main.Contains("ascending ? \"most recently added first\" : \"oldest added first\"", StringComparison.Ordinal) &&
                main.Contains("AppleMusic.Sort.RecentlyAdded => ascending ? \"oldest added first\" : \"most recently added first\"", StringComparison.Ordinal) &&
                main.Contains("menu.DropDownItems.Add(newestUp ? down : up);", StringComparison.Ordinal), null);

            // 4.1.2: "when you click a station, it should just start playing" and
            // "a previous and next keyboard shortcut, no preset set by default".
            check("Enter on a station plays it",
                main.Contains("if (AppleMusic.ItemAt(entry.Path) is { Kind: \"station\" }) { PlayAppleStation(entry.Path); return; }", StringComparison.Ordinal), null);
            var fresh = new Settings();
            check("Next and Previous track exist as shortcuts with no key set",
                AudioActions.All.Any(a => a.Action == AudioAction.NextTrack) &&
                AudioActions.All.Any(a => a.Action == AudioAction.PreviousTrack) &&
                fresh.AudioNextTrackShortcut == "" && fresh.AudioPreviousTrackShortcut == "", null);
            check("older actions keep their hotkey ids (new ones go at the end)",
                (int)AudioAction.SilenceDialog == 22 && (int)AudioAction.NextTrack == 23 && (int)AudioAction.PreviousTrack == 24, null);
            check("both players answer Next and Previous",
                tray.Contains("AudioAction.NextTrack => AppleMusicPlayer.SkipToNext(),", StringComparison.Ordinal) &&
                tray.Contains("AudioAction.NextTrack => PlayNeighbourFile(+1),", StringComparison.Ordinal), null);

            // 4.1.0: Shift+F10 on a song.
            var menu = Body("private void ShowOurContextMenu()", 8000);
            check("Shift+F10 on a song offers Play next",
                menu.Contains("_playNextItem.Visible = appleSong;", StringComparison.Ordinal), null);
            check("Favorite or Unfavorite shows only once known, saying what it will do",
                menu.Contains("_favoriteItem.Visible = favorite != null;", StringComparison.Ordinal) &&
                menu.Contains("favorite == true ? \"Unfa&vorite\" : \"Fa&vorite\"", StringComparison.Ordinal), null);
            // 4.1.6: New playlist is always in it, so it shows on every song.
            check("Add to playlist is on every song, starting with New playlist",
                menu.Contains("_addToPlaylistItem.Visible = appleSong;", StringComparison.Ordinal) &&
                menu.Contains("\"&New playlist…\"", StringComparison.Ordinal), null);
            check("Go to artist and Go to album are on every song",
                menu.Contains("_goToArtistItem.Visible = _goToAlbumItem.Visible = appleSong;", StringComparison.Ordinal), null);
            check("Up next is offered only while Apple Music plays",
                menu.Contains("_appleUpNextItem.Visible = inApple && AppleMusicPlayer.IsActive;", StringComparison.Ordinal), null);
            check("nothing queued after a song is told to the page (Up next cleared, repeat one)",
                page.Contains("case \"clearnext\":", StringComparison.Ordinal), null);
            check("Play next replaces what Apple's player had queued",
                page.Contains("music.queue.clearAfterCurrent();", StringComparison.Ordinal), null);

            // 4.0.2: Conner, "the apple music doesn't follow the selected audio device".
            check("the Output device list works while Apple Music plays",
                tray.Contains("AudioAction.DeviceDialog => ShowDeviceDialog(),", StringComparison.Ordinal) &&
                !System.Text.RegularExpressions.Regex.IsMatch(tray, @"or AudioAction\.DeviceDialog or AudioAction\.LimiterDialog\s*\r?\n\s*or AudioAction\.EqualiserDialog[^;]*isn't available"), null);
            check("choosing a device moves Apple's player too",
                tray.Contains("AppleMusicPlayer.SetOutputDevice(NameOf(id));", StringComparison.Ordinal), null);
            check("the player page plays to the chosen device", page.Contains("a.setSinkId(id)", StringComparison.Ordinal), null);
            check("the page can name devices but never listens",
                page.Contains("CoreWebView2PermissionKind.Microphone", StringComparison.Ordinal) &&
                page.Contains("getUserMedia = () => Promise.reject", StringComparison.Ordinal) &&
                page.Contains("e.State = CoreWebView2PermissionState.Deny", StringComparison.Ordinal), null);

            // 4.0.2: "the music takes forever to play", "skipping lags".
            check("entering Apple Music starts the player in the background",
                Body("private async Task<bool> ShowAppleMusicFolderAsync(", 1500).Contains("AppleMusicPlayer.Warm();", StringComparison.Ordinal), null);
            check("the next song is queued in Apple's player so it goes straight on",
                page.Contains("if (c.next) items.push(item(c.next));", StringComparison.Ordinal) &&
                page.Contains("kind: \"advanced\"", StringComparison.Ordinal), null);
            check("a skip inside the downloaded audio moves it directly",
                page.Contains("if (a && inBuffer(a, t)) { seekWant = null; a.currentTime = t; return; }", StringComparison.Ordinal), null);
            check("a held skip sends one seek at a time, the newest",
                page.Contains("Interlocked.Exchange(ref _seekQueued, 1) == 0", StringComparison.Ordinal), null);
            check("the page reports only whole-second changes (CPU)",
                page.Contains("if (key === lastState) return;", StringComparison.Ordinal), null);
            check("a crashed player is restarted where the song was",
                page.Contains("core.ProcessFailed += (_, e) => OnProcessFailed(e.ProcessFailedKind);", StringComparison.Ordinal), null);
        }

        private static AppleMusicItem Song(string name, string id, string artist = "", string album = "",
            long ms = 0, string release = "", string added = "", int track = 0, int addedRank = -1) =>
            new()
            {
                Kind = "song", Name = name, Id = id, CatalogId = id, Subtitle = artist, AlbumName = album,
                DurationMs = ms, ReleaseDate = release, DateAdded = added, TrackNumber = track, AddedRank = addedRank,
            };

        private static void Paths(Action<string, bool, string?> check, Action<string, string, string> equal)
        {
            check("root is Apple Music", AppleMusic.Is("::applemusic"), null);
            check("a song path is Apple Music", AppleMusic.Is("::applemusic\\Library\\Songs\\A.m4a"), null);
            check("a drive is not", !AppleMusic.Is("C:\\Users"), null);
            check("null is not", !AppleMusic.Is(null), null);
            equal("display path", AppleMusic.DisplayPath("::applemusic\\Library\\Albums"), "Apple Music\\Library\\Albums");
            check("search path is under Search", AppleMusic.SearchPath("hello").StartsWith("::applemusic\\Search\\"), null);
            check("search path keeps the words", AppleMusic.SearchPath("daft punk").EndsWith("daft punk"), null);
            check("a slash in a search term can't make a sub-folder",
                !AppleMusic.SearchPath("ac/dc").Substring("::applemusic\\Search\\".Length).Contains('\\'), null);
        }

        private static async Task Folders(Action<string, bool, string?> check, Action<string, string, string> equal)
        {
            var top = await AppleMusic.ListAsync("::applemusic", fresh: true, CancellationToken.None);
            var names = top.Select(r => r.Name).ToList();
            check("top has Search", names.Contains("Search"), string.Join(", ", names));
            check("top has Library", names.Contains("Library"), null);
            check("top has Stations", names.Contains("Stations"), null);
            check("top rows are folders", top.All(r => r.IsFolder), null);

            var lib = await AppleMusic.ListAsync("::applemusic\\Library", fresh: true, CancellationToken.None);
            var libNames = lib.Select(r => r.Name).ToList();
            check("library has Recently added", libNames.Contains("Recently added"), string.Join(", ", libNames));
            check("library has Playlists, Albums, Artists, Songs",
                new[] { "Playlists", "Albums", "Artists", "Songs" }.All(libNames.Contains), null);
        }

        private static void Cookies(Action<string, bool, string?> check, Action<string, string, string> equal)
        {
            // A Netscape cookies.txt line, tab-separated, like browser extensions export.
            var line = "#HttpOnly_.music.apple.com\tTRUE\t/\tTRUE\t0\tmedia-user-token\tAbCdEf123456789secretvalue";
            equal("token read from cookies.txt", AppleMusic.TokenFromCookiesText(line) ?? "(null)", "AbCdEf123456789secretvalue");

            var withOthers = "#\tcomment\n.music.apple.com\tTRUE\t/\tFALSE\t0\tgeo\tus\n" +
                             ".music.apple.com\tTRUE\t/\tTRUE\t0\tmedia-user-token\tTOKEN_HERE_long_enough_value";
            equal("token found among other cookies", AppleMusic.TokenFromCookiesText(withOthers) ?? "(null)", "TOKEN_HERE_long_enough_value");

            check("no token in an unrelated file is null", AppleMusic.TokenFromCookiesText("just some text\nno cookies here") == null, null);
            check("a pasted bare token is taken",
                AppleMusic.TokenFromCookiesText("ArDf09averyLONGtokenvaluewithnospacesorsuch1234567890") == "ArDf09averyLONGtokenvaluewithnospacesorsuch1234567890", null);
        }

        private static void Sorting(Action<string, bool, string?> check, Action<string, string, string> equal)
        {
            const string folder = "::applemusic\\Library\\Songs";
            var items = new List<AppleMusicItem>
            {
                Song("Bravo", "2", artist: "Zeta", album: "Mango", ms: 200000, release: "2020-01-01", addedRank: 1),
                Song("alpha", "1", artist: "Alpha", album: "Nectar", ms: 100000, release: "2024-06-01", addedRank: 0),
                Song("Charlie", "3", artist: "Mike", album: "Apple", ms: 300000, release: "2010-03-03", addedRank: 2),
            };
            var rows = AppleMusic.SeedForTests(folder, items);

            var sorts = AppleMusic.SortsFor(folder);
            check("songs offer a name sort", sorts.Contains(AppleMusic.Sort.Name), string.Join(",", sorts));
            check("songs offer recently added", sorts.Contains(AppleMusic.Sort.RecentlyAdded), null);
            check("songs offer artist", sorts.Contains(AppleMusic.Sort.Artist), null);
            check("songs offer release date", sorts.Contains(AppleMusic.Sort.ReleaseDate), null);
            check("songs offer length", sorts.Contains(AppleMusic.Sort.Length), null);

            string[] Order(AppleMusic.Sort by, bool asc) =>
                AppleMusic.Ordered(folder, rows, by, asc).Select(r => AppleMusic.ItemAt(r.Path)!.Name).ToArray();


            equal("by name is case-insensitive A to Z", string.Join(",", Order(AppleMusic.Sort.Name, true)), "alpha,Bravo,Charlie");
            // Recently added defaults to descending (StartsAscending is false), which is newest first.
            check("recently added starts newest first", !AppleMusic.StartsAscending(AppleMusic.Sort.RecentlyAdded), null);
            equal("recently added, newest first", string.Join(",", Order(AppleMusic.Sort.RecentlyAdded, false)), "alpha,Bravo,Charlie");
            equal("by artist A to Z", string.Join(",", Order(AppleMusic.Sort.Artist, true)), "alpha,Charlie,Bravo");
            equal("by release date, oldest first", string.Join(",", Order(AppleMusic.Sort.ReleaseDate, true)), "Charlie,Bravo,alpha");
            equal("by length, shortest first", string.Join(",", Order(AppleMusic.Sort.Length, true)), "alpha,Bravo,Charlie");
            equal("by length, longest first", string.Join(",", Order(AppleMusic.Sort.Length, false)), "Charlie,Bravo,alpha");

            // A fixed folder (Library) offers no sort and keeps its order.
            AppleMusic.SeedForTests("::applemusic\\Library", new List<AppleMusicItem>());
            check("the Library folder itself offers no sort", AppleMusic.SortsFor("::applemusic\\Library").Count == 0, null);

            // An album sorts by track order (Apple's), and that is its default.
            const string album = "::applemusic\\Search\\x\\Albums\\Some Album";
            AppleMusic.SetContainerForTests(album, new AppleMusicItem { Kind = "album", Name = "Some Album", Id = "a1" });
            AppleMusic.SeedForTests(album, new List<AppleMusicItem>
            {
                Song("Track C", "c", album: "Some Album", track: 3),
                Song("Track A", "a", album: "Some Album", track: 1),
                Song("Track B", "b", album: "Some Album", track: 2),
            }, numbered: true);
            equal("an album defaults to Apple's track order", AppleMusic.DefaultSort(album).By.ToString(), "Apple");
            check("an album offers a track-order name", AppleMusic.AppleOrderName(album) == "Track order", AppleMusic.AppleOrderName(album));
        }

        /// <summary>
        /// 5.5.0 (Conner): the song playing is the first row of Apple Music,
        /// with its title, artist and album, and only while something is loaded.
        /// Its path is the song's, so Shift+F10 acts on the song itself.
        /// </summary>
        private static async Task NowPlayingRow(Action<string, bool, string?> check, Action<string, string, string> equal)
        {
            const string songs = "::applemusic\\Library\\Songs";
            var rows = AppleMusic.SeedForTests(songs, new List<AppleMusicItem>
                { Song("Apathy", "1440", artist: "Someone", album: "Some Album", ms: 192_000) });
            var song = rows[0].Path;
            try
            {
                AppleMusic.NowPlaying = () => ("", false);
                var top = await AppleMusic.ListAsync(AppleMusic.Root, fresh: false, CancellationToken.None);
                equal("nothing playing: Search is first", top[0].Name, "Search");

                AppleMusic.NowPlaying = () => (song, false);
                top = await AppleMusic.ListAsync(AppleMusic.Root, fresh: false, CancellationToken.None);
                equal("the playing song is the first row", top[0].Path, song);
                equal("it says title, artist and album", top[0].Name, "Now playing, Apathy by Someone, from Some Album, 3:12");
                check("Search comes after it", top[1].Name == "Search", top[1].Name);
                check("it is the Now playing row", AppleMusic.IsNowPlayingRow(AppleMusic.Root, song), null);
                check("not in another folder", !AppleMusic.IsNowPlayingRow(songs, song), null);

                AppleMusic.NowPlaying = () => (song, true);
                top = await AppleMusic.ListAsync(AppleMusic.Root, fresh: false, CancellationToken.None);
                check("paused says so", top[0].Name.StartsWith("Paused, Apathy", StringComparison.Ordinal), top[0].Name);

                equal("song link", AppleMusic.SongLink(song) ?? "", "https://music.apple.com/us/song/1440");
                var upload = AppleMusic.SeedForTests(songs, new List<AppleMusicItem>
                    { new() { Kind = "song", Name = "Demo", Id = "i.abc", IsLibrary = true } })[0].Path;
                check("an upload has no link", AppleMusic.SongLink(upload) == null, null);
            }
            finally { AppleMusic.NowPlaying = null; }

            // 5.6.0: the song playing at quit comes back at the next start, from where it was.
            var line = AppleMusic.ResumeLine(song, 83.7);
            check("a playing song is saved", line != null, null);
            var back = AppleMusic.FromResumeLine(line ?? "");
            check("and read back", back != null, line);
            if (back is { } r)
            {
                equal("from the same second", r.Seconds.ToString(), "83");
                equal("with its catalogue id", r.CatalogId, "1440");
                equal("and named as before", AppleMusic.SpokenName(r.Path) ?? "", "Apathy by Someone");
                check("as a song", AppleMusic.ItemAt(r.Path) is { IsSong: true }, null);
            }
            check("a line that isn't ours is refused", AppleMusic.FromResumeLine("garbage") == null, null);
        }

        private static void Naming(Action<string, bool, string?> check, Action<string, string, string> equal)
        {
            // In an album, a song shows its title alone; elsewhere, title and artist.
            const string album = "::applemusic\\Library\\Albums\\Record";
            AppleMusic.SetContainerForTests(album, new AppleMusicItem { Kind = "album", Name = "Record", Id = "r" });
            var inAlbum = AppleMusic.SeedForTests(album, new List<AppleMusicItem> { Song("The Song", "s1", artist: "The Band", album: "Record", track: 1) }, numbered: true);
            equal("a song in an album is just its title", inAlbum[0].Name, "The Song");

            const string songs = "::applemusic\\Library\\Songs";
            var loose = AppleMusic.SeedForTests(songs, new List<AppleMusicItem> { Song("The Song", "s1", artist: "The Band") });
            // Artist first, so typing an artist's first letters moves by artist (Conner, 4.0.2).
            equal("a song in a list says its artist first", loose[0].Name, "The Band, The Song");
            equal("a songs list starts in artist order", AppleMusic.DefaultSort(songs).By.ToString(), "Artist");

            const string albums = "::applemusic\\Library\\Albums";
            var albumRows = AppleMusic.SeedForTests(albums, new List<AppleMusicItem>
            {
                new AppleMusicItem { Kind = "album", Name = "Record", Subtitle = "The Band", Id = "al1" },
            });
            equal("an album in a list says its artist first", albumRows[0].Name, "The Band, Record");

            // 4.1.0: "it should say favorited at the end of a title if it's favorited".
            check("a song's favorite is unknown until Apple has said", AppleMusic.IsFavorite(loose[0].Path) == null, null);
            AppleMusic.SetFavoritesForTests(new[] { "s1" }, Array.Empty<string>());
            var renamed = AppleMusic.ListAsync(songs, fresh: false, CancellationToken.None).GetAwaiter().GetResult();
            equal("a favorited song says so at the end", renamed[0].Name, "The Band, The Song, favorited");
            check("and is known to be one", AppleMusic.IsFavorite(loose[0].Path) == true, null);
            var albumNow = AppleMusic.ListAsync(album, fresh: false, CancellationToken.None).GetAwaiter().GetResult();
            equal("in an album too, after the title", albumNow[0].Name, "The Song, favorited");
            AppleMusic.SetFavoritesForTests(Array.Empty<string>(), new[] { "s1" });
            var unrenamed = AppleMusic.ListAsync(songs, fresh: false, CancellationToken.None).GetAwaiter().GetResult();
            equal("unfavorited, the word goes", unrenamed[0].Name, "The Band, The Song");
            check("and is known not to be one", AppleMusic.IsFavorite(loose[0].Path) == false, null);

            // 4.1.1: "adding a song to a playlist many times... it shouldn't let you".
            var mine = new AppleMusicItem { Kind = "song", Name = "X", Id = "i.abc", CatalogId = "123", IsLibrary = true };
            var found = new AppleMusicItem { Kind = "song", Name = "X", Id = "123", CatalogId = "123" };
            var inList = new AppleMusicItem { Kind = "song", Name = "X", Id = "i.abc", IsLibrary = true };
            var other = new AppleMusicItem { Kind = "song", Name = "X", Id = "999", CatalogId = "999" };
            check("a library song and the same song found in search are one song",
                AppleMusic.SongKeys(mine).Overlaps(AppleMusic.SongKeys(found)), null);
            check("a playlist entry naming only the library id is the same song",
                AppleMusic.SongKeys(mine).Overlaps(AppleMusic.SongKeys(inList)), null);
            check("a different song with the same title is not",
                !AppleMusic.SongKeys(mine).Overlaps(AppleMusic.SongKeys(other)), null);

            // 4.1.1: a refresh must not move a path to another song of the same name.
            const string mix = "::applemusic\\Library\\Playlists\\Mix";
            var firstRows = AppleMusic.SeedForTests(mix, new List<AppleMusicItem> { Song("Intro", "A"), Song("Intro", "B") });
            string pathOf(List<AppleMusic.Row> rows, string id) => rows.First(r => AppleMusic.ItemAt(r.Path)!.Id == id).Path;
            string aBefore = pathOf(firstRows, "A"), bBefore = pathOf(firstRows, "B");
            var secondRows = AppleMusic.SeedForTests(mix, new List<AppleMusicItem> { Song("Intro", "C"), Song("Intro", "A"), Song("Intro", "B") });
            equal("a song keeps its path when another of the same name arrives", pathOf(secondRows, "A"), aBefore);
            equal("and so does the other one", pathOf(secondRows, "B"), bBefore);
            check("the new one gets a path of its own",
                pathOf(secondRows, "C") != aBefore && pathOf(secondRows, "C") != bBefore, pathOf(secondRows, "C"));
        }

        private static void PlayOn(Action<string, bool, string?> check, Action<string, string, string> equal)
        {
            const string folder = "::applemusic\\Library\\Albums\\Disc";
            AppleMusic.SetContainerForTests(folder, new AppleMusicItem { Kind = "album", Name = "Disc", Id = "d" });
            var rows = AppleMusic.SeedForTests(folder, new List<AppleMusicItem>
            {
                Song("One", "1", album: "Disc", track: 1),
                Song("Two", "2", album: "Disc", track: 2),
                Song("Three", "3", album: "Disc", track: 3),
            }, numbered: true);
            // Lay out the shown order (what Ordered records), then walk it.
            AppleMusic.Ordered(folder, rows, AppleMusic.Sort.Apple, true);

            var first = rows[0].Path;
            var second = AppleMusic.NextSongAfter(first);
            equal("next after the first is the second", AppleMusic.ItemAt(second ?? "")?.Name ?? "(none)", "Two");
            var last = rows[2].Path;
            check("nothing after the last", AppleMusic.NextSongAfter(last) == null, null);
            equal("before the last is the middle", AppleMusic.ItemAt(AppleMusic.PreviousSongBefore(last) ?? "")?.Name ?? "(none)", "Two");
            check("nothing before the first", AppleMusic.PreviousSongBefore(first) == null, null);
        }
    }

    // ---- merged from Sweep500AppleMusicTests.cs (7.1.0: tests are filed by feature, not by fix round) ----

    /// <summary>
    /// The 5.0.0 sweep of Apple Music.
    /// </summary>
    internal static class Sweep500AppleMusicTests
    {
        private static Action<string, bool, string?> _check = null!;
        private static Action<string, string, string> _equal = null!;

        internal static void Check(string what, bool ok, string? detail = null) => _check(what, ok, detail);
        internal static void Equal(string what, string expected, string actual) => _equal(what, expected, actual);

        public static async Task RunAll(Action<string, bool, string?> check, Action<string, string, string> equal)
        {
            _check = check;
            _equal = equal;

            Console.WriteLine("Sweep 5.0.0, Apple Music:");
            StationPreviousAfterMoreSongs();
            await StationsOfflineSaySo();
            SeekWhileStartingIsKept();
            OutsidePauseBecomesTheWish();
        }

        private static string Root()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src"))) dir = dir.Parent;
            return dir?.FullName ?? "";
        }

        private static AppleMusicItem Song(string name, string id) =>
            new AppleMusicItem { Kind = "song", Name = name, Id = id, CatalogId = id };

        private static string NameAt(string? path) => AppleMusic.ItemAt(path ?? "")?.Name ?? "(none)";

        /// <summary>Bug 1: a station's next handful joins the shown order, so Previous and play-on keep walking it.</summary>
        private static void StationPreviousAfterMoreSongs()
        {
            AppleMusic.ResetForTests();
            try
            {
                const string station = "::applemusic\\Stations\\Sweep500";
                AppleMusic.SetContainerForTests(station, new AppleMusicItem { Kind = "station", Id = "ra.x", Name = "S" });
                var rows = AppleMusic.SeedForTests(station, new List<AppleMusicItem> { Song("A", "s1"), Song("B", "s2"), Song("C", "s3") });
                // What PlayAppleStation does: records the first handful as shown.
                AppleMusic.Ordered(station, rows, AppleMusic.Sort.Apple, true);
                var added = AppleMusic.AppendToStation(station, new List<AppleMusicItem> { Song("D", "s4"), Song("E", "s5") });
                Equal("a station's next handful is added", "2", added.Count.ToString());
                if (added.Count < 2) return;
                Equal("Previous on the first fetched song goes back to the last of the first handful", "C", NameAt(AppleMusic.PreviousSongBefore(added[0].Path)));
                Equal("Previous on the second fetched song goes back to the first fetched", "D", NameAt(AppleMusic.PreviousSongBefore(added[1].Path)));
                Equal("play-on from the last of the first handful goes to the fetched songs, not another fetch", "D", NameAt(AppleMusic.NextSongAfter(rows[2].Path)));
            }
            finally { AppleMusic.ResetForTests(); }
        }

        /// <summary>Bug 2: Stations with every source failing says why instead of an empty list (and caches nothing).</summary>
        private static async Task StationsOfflineSaySo()
        {
            const string down = "Apple Music couldn't be reached. Check the internet connection.";
            Task<List<AppleMusicItem>> Fails() => throw new AppleMusicException(down);
            Task<List<AppleMusicItem>> One(string id) => Task.FromResult(new List<AppleMusicItem> { new AppleMusicItem { Kind = "station", Id = id, Name = id } });
            Task<List<AppleMusicItem>> None() => throw new AppleMusicException("Apple Music says that isn't there any more.") { NotFound = true };
            Task<List<AppleMusicItem>> Empty() => Task.FromResult(new List<AppleMusicItem>());

            string? thrown = null;
            try { await AppleMusicClient.GatherStationsAsync(new Func<Task<List<AppleMusicItem>>>[] { Fails, Fails, Fails }); }
            catch (AppleMusicException ex) { thrown = ex.Message; }
            Equal("stations with no source answering say Apple couldn't be reached, not empty", down, thrown ?? "(no failure, an empty list)");

            var partly = await AppleMusicClient.GatherStationsAsync(new Func<Task<List<AppleMusicItem>>>[] { Fails, () => One("a"), () => One("b") });
            Equal("one source failing still lists the others' stations", "2", partly.Count.ToString());

            string? emptyThrew = null;
            try
            {
                var none = await AppleMusicClient.GatherStationsAsync(new Func<Task<List<AppleMusicItem>>>[] { None, Empty, Empty });
                Equal("an account that answers with no stations is truly empty", "0", none.Count.ToString());
            }
            catch (AppleMusicException ex) { emptyThrew = ex.Message; }
            Check("Apple's 'none' counts as an answer, not a failure", emptyThrew == null, emptyThrew);

            string? allNone = null;
            try { await AppleMusicClient.GatherStationsAsync(new Func<Task<List<AppleMusicItem>>>[] { None, None, None }); }
            catch (AppleMusicException ex) { allNone = ex.Message; }
            Check("every source answering 'none' is an empty list, not a failure", allNone == null, allNone);

            var src = File.ReadAllText(Path.Combine(Root(), "src", "AppleMusicClient.cs"));
            int at = src.IndexOf("Task<List<AppleMusicItem>> StationsAsync(", StringComparison.Ordinal);
            int end = at < 0 ? -1 : src.IndexOf("\n        }", at, StringComparison.Ordinal);
            Check("StationsAsync gathers through the helper that reports a total failure",
                at >= 0 && end > at && src.Substring(at, end - at).Contains("GatherStationsAsync"), null);
        }

        private static string PlayerSource() =>
            File.ReadAllText(Path.Combine(Root(), "src", "AppleMusicPlayer.cs"));

        private static string MethodBody(string src, string signature)
        {
            int at = src.IndexOf(signature, StringComparison.Ordinal);
            if (at < 0) return "";
            int end = src.IndexOf("\n        }", at, StringComparison.Ordinal);
            return end < 0 ? src.Substring(at) : src.Substring(at, end - at);
        }

        /// <summary>Bug 3: a seek pressed while the player is starting is where the song starts.</summary>
        private static void SeekWhileStartingIsKept()
        {
            var start = MethodBody(PlayerSource(), "private static void Start(");
            int ready = start.IndexOf("ReadyAsync", StringComparison.Ordinal);
            int play = start.IndexOf("CallAsync(\"play\"", StringComparison.Ordinal);
            Check("Start sends play after the page is ready", ready >= 0 && play > ready, null);
            if (ready < 0 || play < 0) return;
            int seekRead = start.IndexOf("_seekTarget", ready, StringComparison.Ordinal);
            Check("Start reads the seek target after the page is ready and before sending play", seekRead > ready && seekRead < play, null);
            int close = start.IndexOf(')', play);
            var args = start.Substring(play, Math.Max(0, close - play)).Split(',').Select(a => a.Trim()).ToArray();
            Check("play is not sent with the place Start began with alone (a seek while starting would be lost)",
                args.Length >= 5 && args[4] != "startAt", string.Join(", ", args));
        }

        /// <summary>Bug 4: a pause or resume from outside the app becomes what Play/Pause goes by.</summary>
        private static void OutsidePauseBecomesTheWish()
        {
            Check("an outside pause after the song made sound becomes the wish (next press resumes)",
                AppleMusicPlayState.WishFromPage(3, started: true, 5000) == false, null);
            Check("an outside resume becomes the wish (next press pauses)",
                AppleMusicPlayState.WishFromPage(2, started: true, 5000) == true, null);
            Check("right after Enter, before any sound, what was asked for decides",
                AppleMusicPlayState.WishFromPage(3, started: false, 5000) == null, null);
            Check("right after our own press the page's report may predate it and is not trusted",
                AppleMusicPlayState.WishFromPage(2, started: true, 200) == null, null);
            Check("ended, waiting and seeking change nothing",
                AppleMusicPlayState.WishFromPage(5, true, 5000) == null && AppleMusicPlayState.WishFromPage(8, true, 5000) == null
                && AppleMusicPlayState.WishFromPage(6, true, 5000) == null, null);

            var src = PlayerSource();
            int stateCase = src.IndexOf("case \"state\":", StringComparison.Ordinal);
            int next = stateCase < 0 ? -1 : src.IndexOf("case \"ended\":", stateCase, StringComparison.Ordinal);
            Check("the page's state report goes through WishFromPage",
                stateCase >= 0 && next > stateCase && src.Substring(stateCase, next - stateCase).Contains("WishFromPage"), null);
            Check("Play/Pause notes when it was pressed",
                MethodBody(src, "public static string TogglePlayPause(").Contains("_toggledAt"), null);
        }
    }

    // ---- merged from Release510AppleMusicTests.cs (7.1.0: tests are filed by feature, not by fix round) ----

    /// <summary>
    /// 5.1.0: Apple Music: albums from their row, lyrics and stations.
    /// </summary>
    internal static class Release510AppleMusicTests
    {
        private static Action<string, bool, string?> _check = null!;
        private static Action<string, string, string> _equal = null!;

        internal static void Check(string what, bool ok, string? detail = null) => _check(what, ok, detail);
        internal static void Equal(string what, string expected, string actual) => _equal(what, expected, actual);

        public static async Task RunAll(Action<string, bool, string?> check, Action<string, string, string> equal)
        {
            _check = check;
            _equal = equal;

            Console.WriteLine("5.1.0, Apple Music: albums from their row, lyrics and stations:");
            try
            {
                await PlaylistGoneMakesNewList();
                LoadingSongIsNotPaused();
                LateErrorIsQuiet();
                await PlayAllFromRow();
                await StationFromSong();
                await Lyrics();
                await LongListShowsItsFirstPageFirst();
                EffectsReachApplesPlayer();
            }
            finally
            {
                AppleMusicClient.FakeForTests = null;
                AppleMusic.ResetForTests();
            }
        }

        private static string SourceText(string name)
        {
            var at = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
            while (at != null && !System.IO.Directory.Exists(System.IO.Path.Combine(at.FullName, "src"))) at = at.Parent;
            var path = at == null ? "" : System.IO.Path.Combine(at.FullName, "src", name);
            return path.Length > 0 && System.IO.File.Exists(path) ? SourceFiles.Read(path) : "";
        }

        private static HttpResponseMessage Answer(HttpStatusCode code, string body = "{}") =>
            new(code) { Content = new StringContent(body) };

        private static AppleMusicItem Song(string name, string id, string artist = "Someone") =>
            new() { Kind = "song", Id = id, CatalogId = id, Name = name, Subtitle = artist };

        private static string SongsJson(string type, params (string Id, string Name)[] songs) =>
            "{\"data\":[" + string.Join(",", songs.Select(s =>
                $"{{\"id\":\"{s.Id}\",\"type\":\"{type}\",\"attributes\":{{\"name\":\"{s.Name}\",\"artistName\":\"The Beatles\",\"playParams\":{{\"catalogId\":\"c{s.Id}\"}}}}}}")) + "]}";

        /// <summary>A fake Apple: the account, then whatever <paramref name="answer"/> gives for a path ("{}" otherwise).</summary>
        private static void FakeApple(Func<string, string?> answer, List<string>? asked = null) =>
            AppleMusicClient.FakeForTests = req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                lock (asked ?? new List<string>()) asked?.Add(req.Method + " " + path);
                if (path.Contains("/me/account")) return Answer(HttpStatusCode.OK, "{\"meta\":{\"subscription\":{\"active\":true,\"storefront\":\"us\"}}}");
                return Answer(HttpStatusCode.OK, answer(path) ?? "{}");
            };

        /// <summary>Feature A: an album, playlist or artist's songs from its row, without opening it.</summary>
        private static async Task PlayAllFromRow()
        {
            AppleMusic.ResetForTests();
            AppleMusic.ConfigureForTests();
            FakeApple(path => path switch
            {
                _ when path.EndsWith("/albums/l.ab/tracks") => SongsJson("library-songs", ("i.1", "Come Together"), ("i.2", "Something"), ("i.3", "Oh! Darling")),
                _ when path.EndsWith("/artists/r.1/albums") =>
                    "{\"data\":[{\"id\":\"l.a1\",\"type\":\"library-albums\",\"attributes\":{\"name\":\"Help!\",\"artistName\":\"The Beatles\"}}," +
                    "{\"id\":\"l.a2\",\"type\":\"library-albums\",\"attributes\":{\"name\":\"Revolver\",\"artistName\":\"The Beatles\"}}]}",
                _ when path.EndsWith("/albums/l.a1/tracks") => SongsJson("library-songs", ("i.4", "Help"), ("i.5", "Yesterday")),
                _ when path.EndsWith("/albums/l.a2/tracks") => SongsJson("library-songs", ("i.6", "Taxman")),
                _ => null,
            });
            var albums = AppleMusic.SeedForTests("::applemusic\\Library\\Albums", new List<AppleMusicItem>
                { new() { Kind = "album", Id = "l.ab", Name = "Abbey Road", Subtitle = "The Beatles", IsLibrary = true } });
            var artists = AppleMusic.SeedForTests("::applemusic\\Library\\Artists", new List<AppleMusicItem>
                { new() { Kind = "artist", Id = "r.1", Name = "The Beatles", IsLibrary = true } });
            var songRow = AppleMusic.SeedForTests("::applemusic\\Library\\Songs", new List<AppleMusicItem> { Song("Yesterday", "y1") })[0].Path;

            Check("an album row can be played whole", AppleMusic.CanPlayAll(albums[0].Path), albums[0].Path);
            Check("an artist row can be played whole", AppleMusic.CanPlayAll(artists[0].Path), null);
            Check("a song row is not offered Play all", !AppleMusic.CanPlayAll(songRow), null);

            var (name, songs, folder) = await AppleMusic.SongsOfAsync(albums[0].Path, CancellationToken.None);
            Equal("an album's name is said", "Abbey Road", name);
            Equal("an album's songs come in its order", "Come Together, Something, Oh! Darling",
                string.Join(", ", songs.Select(s => AppleMusic.ItemAt(s)!.Name)));
            Equal("an album's songs refill from the album", albums[0].Path, folder ?? "(none)");

            var artist = await AppleMusic.SongsOfAsync(artists[0].Path, CancellationToken.None);
            Equal("an artist's songs are every album's, album by album", "Help, Yesterday, Taxman",
                string.Join(", ", artist.Songs.Select(s => AppleMusic.ItemAt(s)!.Name)));
            Check("an artist's songs have no one folder to refill from", artist.Folder == null, artist.Folder);

            Equal("Play all says what is playing", "Playing Abbey Road, 17 songs", AppleMusic.PlayAllSaid("play", "Abbey Road", 17));
            Equal("Shuffle all says so", "Shuffling Abbey Road, 1 song", AppleMusic.PlayAllSaid("shuffle", "Abbey Road", 1));
            Equal("Play all next says so", "Abbey Road plays next, 3 songs", AppleMusic.PlayAllSaid("next", "Abbey Road", 3));

            // Menu access keys stay unique among what an album row and a song row show in Apple Music.
            var main = SourceText("MainForm.cs");
            Check("the menu has Play all, Shuffle all and Play all next",
                main.Contains("\"&Play all\"") && main.Contains("\"S&huffle all\"") && main.Contains("\"Play all ne&xt\""), null);
        }

        /// <summary>
        /// 6.2.0: a long playlist is shown from its first page, the whole of it
        /// follows, the first page's songs keep their paths, and anything that
        /// needs every song (Play all) gets every song.
        /// </summary>
        private static async Task LongListShowsItsFirstPageFirst()
        {
            AppleMusic.ResetForTests();
            AppleMusic.ConfigureForTests();
            const int total = 250;
            var asked = new List<string>();
            AppleMusicClient.FakeForTests = req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path.Contains("/me/account")) return Answer(HttpStatusCode.OK, "{\"meta\":{\"subscription\":{\"active\":true,\"storefront\":\"us\"}}}");
                if (!path.EndsWith("/playlists/p.big/tracks")) return Answer(HttpStatusCode.OK);
                var offsetAt = System.Text.RegularExpressions.Regex.Match(req.RequestUri.Query, "offset=(\\d+)");
                int offset = offsetAt.Success ? int.Parse(offsetAt.Groups[1].Value) : 0;
                lock (asked) asked.Add("offset " + offset);
                var page = Enumerable.Range(offset, Math.Min(100, total - offset)).Select(i => ("i." + i, "Song " + i)).ToArray();
                var body = SongsJson("library-songs", page);
                string next = offset + 100 < total ? $",\"next\":\"/v1/me/library/playlists/p.big/tracks?offset={offset + 100}\"" : "";
                return Answer(HttpStatusCode.OK, body.Substring(0, body.Length - 1) + next + $",\"meta\":{{\"total\":{total}}}}}");
            };
            var folder = AppleMusic.SeedForTests("::applemusic\\Library\\Playlists", new List<AppleMusicItem>
                { new() { Kind = "playlist", Id = "p.big", Name = "Big", IsLibrary = true } })[0].Path;

            var grew = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnGrew(string f) { if (string.Equals(f, folder, StringComparison.OrdinalIgnoreCase)) grew.TrySetResult(f); }
            AppleMusic.Grew += OnGrew;
            try
            {
                var first = await AppleMusic.ListAsync(folder, fresh: false, CancellationToken.None, firstPageFirst: true);
                Equal("a long playlist is shown from its first page", "100", first.Count.ToString());
                Check("the whole playlist follows, and panes showing it are told",
                    await Task.WhenAny(grew.Task, Task.Delay(5000)) == grew.Task, null);

                var whole = await AppleMusic.ListAsync(folder, fresh: false, CancellationToken.None, firstPageFirst: true);
                Equal("then the folder is the whole playlist", total.ToString(), whole.Count.ToString());
                Check("the songs of the first page keep their paths",
                    first.Select(r => r.Path).SequenceEqual(whole.Take(100).Select(r => r.Path)), null);
                Equal("in Apple's order to the end", "Song 249", AppleMusic.ItemAt(whole[^1].Path)?.Name ?? "(none)");
                Equal("every page was asked for once", "offset 0; offset 100; offset 200",
                    string.Join("; ", asked.OrderBy(a => a.Length).ThenBy(a => a)));
            }
            finally { AppleMusic.Grew -= OnGrew; }

            // Play all on a row never opened: every song, not a first page.
            AppleMusic.ResetForTests();
            AppleMusic.ConfigureForTests();
            folder = AppleMusic.SeedForTests("::applemusic\\Library\\Playlists", new List<AppleMusicItem>
                { new() { Kind = "playlist", Id = "p.big", Name = "Big", IsLibrary = true } })[0].Path;
            var all = await AppleMusic.SongsOfAsync(folder, CancellationToken.None);
            Equal("Play all plays the whole playlist", total.ToString(), all.Songs.Count.ToString());
        }

        /// <summary>6.2.0: the built-in player's effects are handed to Apple's player, and its page does them.</summary>
        private static void EffectsReachApplesPlayer()
        {
            var tray = SourceText("TrayApplicationContext.cs");
            var player = SourceText("AppleMusicPlayer.cs");
            Check("nothing says an effect is not available for Apple Music any more",
                !tray.Contains("That isn't available for Apple Music"), null);
            foreach (var dialog in new[] { "ShowSpeedDialog()", "ShowLimiterDialog()", "ShowEqualiserDialog()", "ShowPitchDialog()", "ShowSilenceDialog()" })
            {
                int apple = tray.IndexOf("if (AppleMusicPlayer.IsActive)\r\n            {\r\n                if (action == AudioAction.ToggleRepeat)", StringComparison.Ordinal);
                if (apple < 0) apple = tray.IndexOf("if (AppleMusicPlayer.IsActive)\n            {\n                if (action == AudioAction.ToggleRepeat)", StringComparison.Ordinal);
                int end = apple < 0 ? -1 : tray.IndexOf("string message = action switch", apple, StringComparison.Ordinal);
                Check("Apple Music opens " + dialog, apple >= 0 && end > apple && tray.Substring(apple, end - apple).Contains(dialog), null);
            }
            Check("every effect change is handed to Apple's player",
                System.Text.RegularExpressions.Regex.Matches(tray, "PushAppleEffects\\(\\);").Count >= 8, null);
            Check("the page has the effects worklet and takes the effects command",
                player.Contains("registerProcessor(\"fx\", Fx)") && player.Contains("case \"effects\":"), null);
            Check("the effects run at interactive latency",
                player.Contains("new AudioContext({ latencyHint: \"interactive\" })") && !player.Contains("new AudioContext({ latencyHint: \"playback\" })"), null);
            Check("MusicKit's seek no longer throws the downloaded song away",
                player.Contains("SourceBuffer.prototype.remove = function (from, to)"), null);
            Check("pause and play are settled one at a time",
                player.Contains("case \"pause\": holdPaused = true; await settle(); break;") &&
                player.Contains("case \"resume\": holdPaused = false; await settle(); break;"), null);

            // The worklet's equaliser is the built-in player's: same centres, same Q.
            Check("the worklet's bands are the equaliser's bands",
                player.Contains("const FREQ = [" + string.Join(", ", Equaliser.Frequencies) + "];"), null);
        }

        /// <summary>Feature C: Start station on a song plays Apple's "ra." station made from it.</summary>
        private static async Task StationFromSong()
        {
            AppleMusic.ResetForTests();
            AppleMusic.ConfigureForTests();
            var asked = new List<string>();
            FakeApple(path => path.Contains("/stations/next-tracks/")
                ? SongsJson("songs", ("s1", "Let It Be"), ("s2", "Hey Jude")) : null, asked);
            var song = AppleMusic.SeedForTests("::applemusic\\Library\\Songs", new List<AppleMusicItem> { Song("Yesterday", "y1") })[0].Path;
            var rows = await AppleMusic.StartSongStationAsync(song, CancellationToken.None);
            Check("the station is made from the song's catalogue id", asked.Any(a => a.Contains("/stations/next-tracks/ra.y1")), string.Join("; ", asked));
            Equal("the station's first songs are ready to play", "2", rows.Count.ToString());
            Check("its songs play on as a station", AppleMusic.InStation(rows[0].Path), rows[0].Path);
            Check("a station is never refreshed under the player", !AppleMusic.CanRefresh(AppleMusic.SongStationFolder), null);
        }

        private const string SampleTtml =
            "<tt xmlns=\"http://www.w3.org/ns/ttml\" xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\" xmlns:ttm=\"http://www.w3.org/ns/ttml#metadata\" itunes:timing=\"Word\">" +
            "<head><metadata><ttm:agent type=\"person\" xml:id=\"v1\"/><iTunesMetadata><songwriters><songwriter>Lennon</songwriter></songwriters></iTunesMetadata></metadata></head>" +
            "<body dur=\"2:05\"><div begin=\"0.5\" end=\"20\" itunes:songPart=\"Verse\">" +
            "<p begin=\"0.5\" end=\"4\" ttm:agent=\"v1\"><span begin=\"0.5\" end=\"1\">Yesterday,</span> <span begin=\"1\" end=\"2\">all</span> <span begin=\"2\" end=\"3\">my</span> <span begin=\"3\" end=\"4\">troubles</span></p>" +
            "<p begin=\"4\" end=\"8\">Seemed so far &amp; away<br/>Now it looks</p>" +
            "</div><div begin=\"20\" end=\"30\"><p begin=\"20\" end=\"25\">Suddenly</p></div></body></tt>";

        /// <summary>Feature B: lyrics from Apple's TTML as plain lines, and "none" when Apple has none.</summary>
        private static async Task Lyrics()
        {
            var lines = AppleMusic.LyricsLines(SampleTtml);
            Equal("TTML becomes plain lines, a blank line between verses",
                "Yesterday, all my troubles|Seemed so far & away|Now it looks||Suddenly", string.Join("|", lines));
            Check("the head's credits are not lyrics", !lines.Any(l => l.Contains("Lennon")), null);
            Equal("broken TTML still gives its lines", "One|Two",
                string.Join("|", AppleMusic.LyricsLines("<tt><body><p>One<br>Two</p></body>")));

            AppleMusic.ResetForTests();
            AppleMusic.ConfigureForTests();
            var song = AppleMusic.SeedForTests("::applemusic\\Library\\Songs", new List<AppleMusicItem> { Song("Yesterday", "y1") })[0].Path;
            var asked = new List<string>();
            FakeApple(path => path.EndsWith("/songs/y1/lyrics")
                ? "{\"data\":[{\"id\":\"y1\",\"type\":\"lyrics\",\"attributes\":{\"ttml\":" + System.Text.Json.JsonSerializer.Serialize(SampleTtml) + "}}]}"
                : null, asked);
            var got = await AppleMusic.LyricsAsync(song, CancellationToken.None);
            Equal("a song's lyrics come from the catalogue's lyrics endpoint", "5", (got?.Count ?? 0).ToString());
            Check("asked of the catalogue song", asked.Any(a => a == "GET /v1/catalog/us/songs/y1/lyrics"), string.Join("; ", asked));

            AppleMusicClient.FakeForTests = req => req.RequestUri!.AbsolutePath.Contains("/me/account")
                ? Answer(HttpStatusCode.OK, "{\"meta\":{\"subscription\":{\"active\":true,\"storefront\":\"us\"}}}")
                : Answer(HttpStatusCode.NotFound);
            Check("a song with no lyrics gives none (said as such)", await AppleMusic.LyricsAsync(song, CancellationToken.None) == null, null);

            var tray = SourceText("TrayApplicationContext.cs");
            Check("no lyrics is said in plain words", tray.Contains("\"Apple Music has no lyrics for this song.\""), null);
            Check("lyrics with nothing playing says so", tray.Contains("\"Nothing from Apple Music is playing\""), null);
            Check("Lyrics comes after every older action, so saved shortcuts keep their meaning",
                (int)AudioAction.Lyrics > (int)AudioAction.UpNext, null);
            Check("Lyrics has no key until one is chosen", new Settings().AudioLyricsShortcut.Length == 0, null);
        }

        /// <summary>Bug 3: after Stop or a failure, a late page error with no play number was still spoken.</summary>
        private static void LateErrorIsQuiet()
        {
            Check("an error with nothing loaded is not said", !AppleMusicPlayState.ErrorMatters(""), null);
            Check("an error while a song is loaded is said", AppleMusicPlayState.ErrorMatters("::applemusic\\Library\\Songs\\x"), null);
            // The player is not in the suite (WebView2), so its wiring is read.
            var src = SourceText("AppleMusicPlayer.cs");
            int errorCase = src.IndexOf("case \"error\":", StringComparison.Ordinal);
            int guard = src.IndexOf("AppleMusicPlayState.ErrorMatters(", errorCase, StringComparison.Ordinal);
            int fail = src.IndexOf("Fail(failed,", errorCase, StringComparison.Ordinal);
            Check("the page's error report asks whether a song is loaded before speaking", errorCase > 0 && guard > errorCase && guard < fail, null);
        }

        /// <summary>Bug 2: a song still loading was said as "Paused" with no length.</summary>
        private static void LoadingSongIsNotPaused()
        {
            AppleMusic.ResetForTests();
            AppleMusic.ConfigureForTests();
            var song = Song("Yesterday", "y1", "The Beatles");
            song.DurationMs = 125_000;
            var path = AppleMusic.SeedForTests("::applemusic\\Library\\Songs", new List<AppleMusicItem> { song })[0].Path;
            var said = AppleMusicPlayState.DescribeNow(path, "Yesterday by The Beatles", 0, 0, playing: true);
            Check("a loading song asked to play is not said as paused", !said.StartsWith("Paused", StringComparison.Ordinal), said);
            Check("a loading song's length comes from the catalogue", said.Contains(" of "), said);
            Equal("the catalogue length is used until the page says", "125", AppleMusicPlayState.LengthOf(path, 0).ToString());
            Equal("the page's own length wins once known", "130", AppleMusicPlayState.LengthOf(path, 130).ToString());
            Check("a real pause still says Paused",
                AppleMusicPlayState.DescribeNow(path, "Yesterday", 10, 125, playing: false).StartsWith("Paused, ", StringComparison.Ordinal), null);
        }

        /// <summary>Bug 1: a playlist deleted elsewhere left the shared list changed in place while the menu read it.</summary>
        private static async Task PlaylistGoneMakesNewList()
        {
            AppleMusic.ResetForTests();
            AppleMusic.ConfigureForTests();
            AppleMusicClient.FakeForTests = req => req.RequestUri!.AbsolutePath.Contains("/me/account")
                ? Answer(HttpStatusCode.OK, "{\"meta\":{\"subscription\":{\"active\":true,\"storefront\":\"us\"}}}")
                : Answer(HttpStatusCode.NotFound);
            var gone = new AppleMusicItem { Kind = "playlist", Id = "p.gone", Name = "Gone", CanEdit = true };
            var kept = new AppleMusicItem { Kind = "playlist", Id = "p.kept", Name = "Kept", CanEdit = true };
            AppleMusic.SetPlaylistsForTests(new List<AppleMusicItem> { gone, kept });
            var before = AppleMusic.EditablePlaylists!;
            var rows = AppleMusic.SeedForTests("::applemusic\\Library\\Songs", new List<AppleMusicItem> { Song("Yesterday", "y1") });

            string? said = null;
            try { await AppleMusic.AddToPlaylistAsync(rows[0].Path, gone, CancellationToken.None); }
            catch (AppleMusicException ex) { said = ex.Message; }
            Check("adding to a deleted playlist says it is gone", said?.Contains("isn't in your library") == true, said);
            Equal("the list the menu was reading is left as it was", "2", before.Count.ToString());
            Equal("the deleted playlist is gone from the new list", "Kept",
                string.Join(",", AppleMusic.EditablePlaylists!.Select(p => p.Name)));
        }
    }
}
