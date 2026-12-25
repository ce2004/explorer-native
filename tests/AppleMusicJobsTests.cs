using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ExplorerNative
{
    /// <summary>
    /// The bulk jobs (AppleMusicJobs) against a pretend Apple that keeps its
    /// playlists in memory and answers as the real one was measured to: adds go
    /// at the end, mode=last takes one row, a listing may lag.
    /// </summary>
    internal static class AppleMusicJobsTests
    {
        private static Action<string, bool, string?> _check = null!;
        private static Action<string, string, string> _equal = null!;

        private sealed class Apple
        {
            public readonly Dictionary<string, List<string>> Playlists = new();
            private readonly Dictionary<string, (string Name, bool Edit)> _names = new();
            public readonly Dictionary<string, (string Catalog, string Title, string Artist, int Ms, bool Video)> Songs = new();
            public readonly List<(string Id, string Title, string Artist, string Album, int Ms)> Catalog = new();
            public readonly List<string> Changes = new();
            public Func<HttpRequestMessage, HttpResponseMessage?>? Instead;
            /// <summary>Answers "done" and takes every copy, as mode=all does.</summary>
            public bool TakesAll;
            /// <summary>How many listings are given out old after a change.</summary>
            public int Lag;
            private Dictionary<string, List<string>>? _old;
            private int _oldLeft;

            public void Playlist(string id, string name, bool edit, params string[] rows) { Playlists[id] = rows.ToList(); _names[id] = (name, edit); }
            public void Song(string n, string title, string artist = "Someone", int ms = 200000, bool video = false) => Songs["i." + n] = ("c" + n, title, artist, ms, video);

            private static string J(string s) => JsonSerializer.Serialize(s);
            private void Remember() { _old = Playlists.ToDictionary(p => p.Key, p => p.Value.ToList()); _oldLeft = Lag; }

            public HttpResponseMessage Answer(HttpRequestMessage req)
            {
                lock (this)
                {
                    var url = Uri.UnescapeDataString(req.RequestUri!.PathAndQuery);
                    if (url.Contains("/me/account")) return Say(200, "{\"meta\":{\"subscription\":{\"active\":true,\"storefront\":\"us\"}}}");
                    if (req.Method != HttpMethod.Get) Changes.Add(req.Method + " " + url);
                    if (Instead?.Invoke(req) is { } other) return other;

                    var at = Regex.Match(url, @"/library/playlists/(p\.\w+)/tracks");
                    if (at.Success) return Tracks(req, url, at.Groups[1].Value);
                    if (url.Contains("/library/playlists"))
                        return Say(200, "{\"data\":[" + string.Join(",", _names.Select(p =>
                            $"{{\"id\":{J(p.Key)},\"type\":\"library-playlists\",\"attributes\":{{\"name\":{J(p.Value.Name)},\"trackCount\":{Playlists[p.Key].Count}," +
                            $"\"canEdit\":{(p.Value.Edit ? "true" : "false")},\"canDelete\":{(p.Value.Edit ? "true" : "false")}}}}}")) + "]}");
                    if (url.Contains("/search?")) return Say(200, "{\"results\":{\"songs\":{\"data\":[" + string.Join(",", Catalog.Select(Entry)) + "]}}}");
                    if (url.Contains("/songs?ids="))
                        return Say(200, "{\"data\":[" + string.Join(",", Catalog.Where(c => Arg(url, "ids").Split(',').Contains(c.Id)).Select(Entry)) + "]}");
                    return Say(404);
                }
            }

            private static string Entry((string Id, string Title, string Artist, string Album, int Ms) c) =>
                $"{{\"id\":{J(c.Id)},\"type\":\"songs\",\"attributes\":{{\"name\":{J(c.Title)},\"artistName\":{J(c.Artist)},\"albumName\":{J(c.Album)},\"durationInMillis\":{c.Ms}}}}}";

            private static string Arg(string url, string name) => Regex.Match(url, "[?&]" + Regex.Escape(name) + "=([^&]*)").Groups[1].Value;

            private HttpResponseMessage Tracks(HttpRequestMessage req, string url, string id)
            {
                if (req.Method == HttpMethod.Post)
                {
                    Remember();
                    foreach (var add in Added(req)) Playlists[id].Add(add.StartsWith("i.") ? add : LibraryIdOf(add));
                    return Say(204);
                }
                if (req.Method == HttpMethod.Delete)
                {
                    Remember();
                    if (Arg(url, "mode") != "last") return Say(400);
                    foreach (var gone in Arg(url, url.Contains("ids[library-music-videos]") ? "ids[library-music-videos]" : "ids[library-songs]").Split(','))
                        if (TakesAll) Playlists[id].RemoveAll(r => r == gone);
                        else if (Playlists[id].LastIndexOf(gone) is >= 0 and var last) Playlists[id].RemoveAt(last);
                    return Say(204);
                }
                int offset = int.TryParse(Arg(url, "offset"), out var o) ? o : 0;
                var rows = _oldLeft > 0 && _old != null ? _old[id] : Playlists[id];
                if (_oldLeft > 0 && offset == 0 && rows.Count <= 100) _oldLeft--;
                else if (_oldLeft > 0 && offset + 100 >= rows.Count) _oldLeft--;
                if (rows.Count == 0) return Say(404);
                var page = rows.Skip(offset).Take(100).Select(r =>
                {
                    var s = Songs[r];
                    return $"{{\"id\":{J(r)},\"type\":\"library-{(s.Video ? "music-videos" : "songs")}\",\"attributes\":{{\"name\":{J(s.Title)},\"artistName\":{J(s.Artist)}," +
                        $"\"inFavorites\":true,\"durationInMillis\":{s.Ms},\"playParams\":{{\"catalogId\":{J(s.Catalog)}}}}}}}";
                });
                return Say(200, $"{{\"data\":[{string.Join(",", page)}],\"meta\":{{\"total\":{rows.Count}}}{(offset + 100 < rows.Count ? ",\"next\":\"/more\"" : "")}}}");
            }

            private string LibraryIdOf(string catalog)
            {
                if (Songs.FirstOrDefault(s => s.Value.Catalog == catalog).Key is { } known) return known;
                var c = Catalog.First(c => c.Id == catalog);
                Songs["i.new" + catalog] = (c.Id, c.Title, c.Artist, c.Ms, false);
                return "i.new" + catalog;
            }
        }

        private static HttpResponseMessage Say(int status, string body = "") => new((HttpStatusCode)status) { Content = new StringContent(body) };

        private static List<string> Added(HttpRequestMessage req)
        {
            // Read into memory, so it can be read again.
            using var body = JsonDocument.Parse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return body.RootElement.GetProperty("data").EnumerateArray().Select(d => d.GetProperty("id").GetString()!).ToList();
        }

        private static Apple Fresh()
        {
            AppleMusic.ResetForTests();
            AppleMusic.ConfigureForTests();
            var apple = new Apple();
            foreach (var n in new[] { "a", "b", "c", "d" }) apple.Song(n, "Song " + n.ToUpperInvariant());
            AppleMusicClient.FakeForTests = apple.Answer;
            return apple;
        }

        private static Task<AppleMusicJobs.Outcome> Do(string job, params string[] given) => AppleMusicJobs.RunAsync(job, given, null);

        private static async Task<string> Refusal(Func<Task> act)
        {
            try { await act(); return ""; }
            catch (AppleMusicException ex) { return ex.Message; }
        }

        public static async Task RunAll(Action<string, bool, string?> check, Action<string, string, string> equal)
        {
            (_check, _equal) = (check, equal);
            Console.WriteLine("Apple Music jobs:");
            var folder = Path.Combine(Path.GetTempPath(), "EN-applejobs-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var pause = AppleMusicClient.Pause;
            var appData = Settings.OverrideAppDataDir;
            AppleMusicClient.Pause = (_, _) => Task.CompletedTask;
            Settings.OverrideAppDataDir = folder;
            try
            {
                Arguments();
                Matching();
                Files();
                Plans();
                await Reading(folder);
                await Copying();
                await Removing();
                await Swapping();
                await FromFile(folder);
                await Undoing();
                await Cancelling();
                Wired();
            }
            finally
            {
                AppleMusicClient.Pause = pause;
                AppleMusicClient.FakeForTests = null;
                Settings.OverrideAppDataDir = appData;
                AppleMusic.ResetForTests();
                try { Directory.Delete(folder, recursive: true); } catch { }
            }
        }

        private static void Arguments()
        {
            string Why(params string[] given)
            {
                try { AppleMusicJobs.Read("apple-remove-duplicates", given); return ""; }
                catch (AppleMusicException ex) { return ex.Message; }
            }
            _check("apple jobs: --dry-run is read wherever it stands",
                AppleMusicJobs.Read("apple-copy-playlist", new[] { "--dry-run", "A", "B" }) is { DryRun: true, Given.Length: 2 }, null);
            _check("apple jobs: a mistyped --dry-run is refused, never run for real", Why("A", "--dryrun").Contains("nothing was done"), Why("A", "--dryrun"));
            _check("apple jobs: too little or too much given is refused with how to use it", Why().Contains("<playlist>") && Why("Road", "trip").Contains("quotes"), null);
            var sent = AppleMusicJobs.ForSending("apple-compare", new[] { "src", "tests", "out.csv" })!;
            _equal("apple jobs: a playlist's name is never turned into a folder", "src", sent[0]);
            _equal("apple jobs: the file goes as a full path", Path.GetFullPath("out.csv"), sent[2]);
            _check("apple jobs: other commands are left alone", AppleMusicJobs.ForSending("play", new[] { "a.mp3" }) == null, null);
        }

        private static void Matching()
        {
            bool Same(string a, string b, string artistA = "Avicii", string artistB = "Avicii") => AppleMusicMatching.SameSong(a, artistA, b, artistB);
            _check("apple match: a remaster is the same song however it is written",
                Same("Wake Me Up - Remastered 2011", "Wake Me Up (2011 Remaster)") && Same("Wake Me Up", "Wake Me Up - 2011 Remaster"), null);
            _check("apple match: featured artists don't matter", Same("Closer (feat. Halsey)", "Closer") && Same("Closer feat. Halsey", "Closer"), null);
            _check("apple match: live, remixed and slowed are other recordings",
                !Same("Closer (Live)", "Closer") && !Same("Closer - Someone Remix", "Closer") && !Same("Closer (Slowed)", "Closer"), null);
            _check("apple match: the same version matches in either style", Same("Closer - Live", "Closer (Live)"), null);
            _check("apple match: accents, curly quotes and & are nothing", Same("Don’t & Déjà", "Don't and Deja"), null);
            _check("apple match: one artist in common is enough",
                Same("X", "X", "Zedd;Alessia Cara", "Zedd & Alessia Cara") && Same("X", "X", "The Beatles", "Beatles"), null);
            _check("apple match: another artist is another song", !Same("Hello", "Hello", "Adele", "Lionel Richie"), null);
            _check("apple match: titles of signs alone are not all equal", !Same("???", "!!!"), null);

            AppleMusicTrack T(string id, int ms, string album = "") => new() { CatalogId = id, Title = "Closer", Artist = "Avicii", DurationMs = ms, Album = album };
            string Ids(string album, long ms, params AppleMusicTrack[] found) =>
                string.Join(",", AppleMusicMatching.Matches("Closer", "Avicii", album, ms, found).Select(t => t.CatalogId));
            _equal("apple match: the same recording on two albums is one match", "1", Ids("", 0, T("1", 200000), T("2", 201000)));
            _equal("apple match: two lengths are two matches", "1,2", Ids("", 0, T("1", 200000), T("2", 260000)));
            _equal("apple match: the length given picks one", "2", Ids("", 259000, T("1", 200000), T("2", 260000)));
            _equal("apple match: so does the album", "2", Ids("Best", 0, T("1", 200000), T("2", 260000, "Best (Deluxe)")));
        }

        private static void Files()
        {
            var fields = new[] { "a,b", "say \"hi\"", "two\r\nlines", " x" };
            var back = Csv.Parse(Csv.Line(fields) + "\r\n\r\nlast,,,\r\n");
            _check("apple csv: what is written is read back the same", back.Count == 2 && back[0].SequenceEqual(fields), string.Join("|", back[0]));
            var spotify = AppleMusicJobs.ReadWanted("﻿\"Track URI\",\"Track Name\",\"Artist Name(s)\",\"Album Name\",\"Track Duration (ms)\",\"ISRC\"\n" +
                "\"spotify:1\",\"Closer\",\"Zedd, Alessia\",\"Best\",\"200123\",\"US1\"")[0];
            _check("apple csv: Spotify's export is understood",
                spotify is { Title: "Closer", Artist: "Zedd, Alessia", Album: "Best", DurationMs: 200123, Isrc: "US1" }, spotify.ToString());
            var tabs = AppleMusicJobs.ReadWanted("artist\ttitle\tduration\nAdele\tHello\t4:55")[0];
            _check("apple csv: tabs and minutes too", tabs is { Title: "Hello", DurationMs: 295000 }, tabs.ToString());
            var spaced = AppleMusicJobs.ReadWanted("\r\n\r\ntitle\tartist\r\n\r\nHello\tAdele\r\n\"Two\nlines\"\tB\r\n\r\nLast\tC");
            _equal("apple csv: line numbers count blank lines and lines inside quotes", "5,6,9", string.Join(",", spaced.Select(w => w.Line)));
            _equal("apple csv: and plain files still count from the first song on line 2", "2,3",
                string.Join(",", AppleMusicJobs.ReadWanted("title,artist\nA,B\nC,D\n").Select(w => w.Line)));
            string why = "";
            try { AppleMusicJobs.ReadWanted("Hello,Adele\nX,Y"); } catch (AppleMusicException ex) { why = ex.Message; }
            _check("apple csv: no column names is said, not guessed", why.Contains("title and artist"), why);
        }

        private static AppleMusicTrack Row(int at, string lib, string cat, string title = "T") =>
            new() { Position = at, LibraryId = lib, CatalogId = cat, Title = title, Artist = "A" };

        private static string Places(IEnumerable<AppleMusicTrack> rows) => string.Join(",", rows.Select(t => t.Position));

        private static void Plans()
        {
            var rows = new[] { Row(1, "i.1", "c1"), Row(2, "i.2", "c2"), Row(3, "i.1", "c1"), Row(4, "i.3", "c2"), Row(5, "i.4", "c4", "U"), Row(6, "i.5", "c5", "U") };
            _equal("apple duplicates: the same library id or catalog id", "1,3;2,4", string.Join(";", AppleMusicJobs.ExactDuplicates(rows).Select(Places)));
            _check("apple duplicates: same title under other ids is only possible", AppleMusicJobs.PossibleDuplicates(rows).Any(g => Places(g) == "5,6"), null);
            _check("apple duplicates: uploads without a catalog id are not each other's",
                AppleMusicJobs.ExactDuplicates(new[] { Row(1, "i.1", ""), Row(2, "i.2", "") }).Count == 0, null);

            var none = new HashSet<string>();
            _check("apple duplicates: the plan never takes a last copy", AppleMusicJobs.Without(rows, new[] { "i.4" }, none) == null, null);
            _equal("apple duplicates: the last row is the one that goes", "1,2,4,5,6", Places(AppleMusicJobs.Without(rows, new[] { "i.1" }, none)!));
            _check("apple duplicates: a video whose song is in may go", AppleMusicJobs.Without(rows, new[] { "i.4" }, new HashSet<string> { "i.4" }) != null, null);

            var lists = new[]
            {
                new AppleMusicPlaylist("p.1", "Mix", 1, true, true), new AppleMusicPlaylist("p.2", "Mix", 2, true, true),
                new AppleMusicPlaylist("p.3", "Songs for the road.", 2, true, true),
            };
            _equal("apple playlists: found by name whatever its capitals", "p.3", AppleMusicJobs.Pick(lists, "songs for the Road.").Id);
            string why = "";
            try { AppleMusicJobs.Pick(lists, "Mix"); } catch (AppleMusicException ex) { why = ex.Message; }
            _check("apple playlists: two of one name are refused, with their ids", why.Contains("p.1") && why.Contains("p.2"), why);
            _equal("apple playlists: and an id says which", "p.2", AppleMusicJobs.Pick(lists, "p.2").Id);
        }

        private static async Task Reading(string folder)
        {
            var apple = Fresh();
            for (int i = 0; i < 250; i++) apple.Song("n" + i, "Number " + i, video: i == 7);
            apple.Playlist("p.1", "Long", true, Enumerable.Range(0, 250).Select(i => "i.n" + i).ToArray());
            apple.Playlist("p.2", "Short", true, "i.a", "i.n3");
            apple.Playlist("p.f", "Lieblingstitel", false, "i.a");

            var file = Path.Combine(folder, "long.csv");
            var said = await Do("apple-export-playlist", "long", file);
            var rows = Csv.Parse(File.ReadAllText(file));
            _check("apple export: every row, music videos too, in order",
                rows.Count == 251 && rows[1][1] == "Number 0" && rows[250][1] == "Number 249" && rows[8][7] == "yes", said.Summary);
            _equal("apple export: the columns", "position,title,artist,album,duration,library song id,catalog id,music video,favorited,date added", string.Join(",", rows[0]));
            await Do("apple-export-favorites", file);
            _equal("apple export: favorites are found whatever Apple calls them", "2", Csv.Parse(File.ReadAllText(file)).Count.ToString());

            apple.Songs["i.dup"] = ("c999", "Song A", "Someone", 1, false);
            apple.Playlists["p.1"].Add("i.dup");
            said = await Do("apple-compare", "Long", "Short", file);
            rows = Csv.Parse(File.ReadAllText(file));
            _check("apple compare: what is missing, and apart what may be the same",
                rows.Count(r => r[0] == "missing") == 249 && rows.Count(r => r[0] == "maybe the same") == 1, said.Summary);

            var list = await Do("apple-list-playlists");
            _check("apple list: name, id, songs, editable", list.Lines.Contains("Short,p.2,2,yes") && list.Lines.Contains("Lieblingstitel,p.f,1,no"), list.Whole);
            _check("apple reading changes nothing", apple.Changes.Count == 0, string.Join("; ", apple.Changes));

            apple.Instead = req => req.RequestUri!.Query.Contains("offset=100") ? Say(200, "{\"data\":[]}") : null;
            var why = await Refusal(() => Do("apple-export-playlist", "Long", file));
            _check("apple reading: a list that doesn't add up is refused", why.Contains("didn't add up"), why);

            int busy = 0;
            apple.Instead = req => req.RequestUri!.Query.Contains("offset=100") && busy++ < 2 ? Say(429) : null;
            _check("apple reading: asked again when Apple is busy", !(await Do("apple-export-playlist", "Long", file)).Failed, null);
        }

        private static async Task Copying()
        {
            var apple = Fresh();
            for (int i = 0; i < 130; i++) apple.Song("n" + i, "Number " + i);
            apple.Playlist("p.from", "From", true, Enumerable.Range(0, 130).Select(i => "i.n" + i).Append("i.a").Append("i.a").ToArray());
            apple.Playlist("p.to", "To", true, "i.b", "i.n5");
            apple.Playlist("p.fav", "Favorite Songs", false, "i.b");

            var dry = await Do("apple-copy-playlist", "From", "To", "--dry-run");
            _check("apple copy: a dry run changes nothing and says what it would add",
                apple.Changes.Count == 0 && dry.Changes == 130 && dry.Summary.StartsWith("Dry run"), dry.Summary);
            apple.Lag = 2;
            var done = await Do("apple-copy-playlist", "From", "To");
            _check("apple copy: each missing song once, in batches, counted before and after",
                !done.Failed && apple.Playlists["p.to"].Count == 132 && apple.Playlists["p.to"].Distinct().Count() == 132 && apple.Changes.Count == 2 &&
                done.Summary.Contains("Before: 2 rows. Added: 130. After: 132 rows. Failed: 0."), done.Summary);
            var log = Directory.GetFiles(AppleMusicJobs.ChangesFolder, "*apple-copy-playlist*").Single();
            _equal("apple copy: every add is written down", "130", Csv.Parse(File.ReadAllText(log)).Count(r => r[0] == "add" && r[1] == "p.to").ToString());
            apple.Changes.Clear();
            var again = await Do("apple-copy-playlist", "From", "To");
            _check("apple copy: a second time adds nothing", apple.Changes.Count == 0 && !again.Failed, again.Summary);
            var why = await Refusal(() => Do("apple-copy-playlist", "From", "Favorite Songs"));
            _check("apple copy: Favorite Songs is never changed", why.Contains("can't be changed") && apple.Changes.Count == 0, why);

            // Apple takes the batch but the answer is lost: nothing may go in twice.
            apple = Fresh();
            apple.Playlist("p.from", "From", true, "i.a", "i.b");
            apple.Playlist("p.to", "To", true, "i.c");
            var taking = apple;
            apple.Instead = req =>
            {
                if (req.Method != HttpMethod.Post) return null;
                taking.Instead = null;
                taking.Playlists["p.to"].AddRange(Added(req));
                return Say(502);
            };
            done = await Do("apple-copy-playlist", "From", "To");
            _check("apple copy: a lost answer doesn't add songs twice", string.Join(",", apple.Playlists["p.to"]) == "i.c,i.a,i.b" && !done.Failed,
                done.Summary + " " + string.Join(",", apple.Playlists["p.to"]));

            // One bad song spoils its batch: the rest go in one at a time.
            apple = Fresh();
            apple.Playlist("p.from", "From", true, "i.a", "i.b", "i.d");
            apple.Playlist("p.to", "To", true, "i.c");
            apple.Instead = req => req.Method == HttpMethod.Post && Added(req).Contains("i.b") ? Say(400) : null;
            done = await Do("apple-copy-playlist", "From", "To");
            _check("apple copy: the song that failed is named, the others are in",
                done.Failed && string.Join(",", apple.Playlists["p.to"]) == "i.c,i.a,i.d" && done.Lines.Any(l => l.StartsWith("Failed: Song B")), done.Whole);

            // Answered "done", and ignored.
            apple.Instead = req => req.Method == HttpMethod.Post ? Say(204) : null;
            done = await Do("apple-copy-playlist", "From", "To");
            _check("apple copy: an add Apple ignored is not called added", done.Failed && done.Summary.Contains("Added: 0."), done.Summary);
        }

        private static async Task Removing()
        {
            var apple = Fresh();
            apple.Songs["i.a2"] = ("ca", "Song A", "Someone", 1, false);   // another library id, the same catalogue song
            apple.Playlist("p.1", "Mix", true, "i.a", "i.b", "i.a", "i.c", "i.a", "i.a2", "i.b");
            var dry = await Do("apple-remove-duplicates", "Mix", "--dry-run");
            _check("apple remove: a dry run changes nothing", apple.Changes.Count == 0 && dry.Changes == 4, dry.Summary);
            apple.Lag = 3;
            var done = await Do("apple-remove-duplicates", "Mix");
            _equal("apple remove: one of each stays, the first, though the listing lags", "i.a,i.b,i.c", string.Join(",", apple.Playlists["p.1"]));
            _check("apple remove: counts, and every song still there",
                !done.Failed && done.Summary.Contains("Before: 7 rows. Removed: 4. After: 3 rows. Every song is still there."), done.Summary);
            _check("apple remove: only ever mode=last", apple.Changes.All(c => c.Contains("&mode=last")), string.Join("; ", apple.Changes));
            _check("apple remove: the first request takes one row", !apple.Changes[0].Contains(','), apple.Changes[0]);
            var log = Directory.GetFiles(AppleMusicJobs.ChangesFolder, "*apple-remove-duplicates*").Single();
            _equal("apple remove: every row taken is written down", "4", Csv.Parse(File.ReadAllText(log)).Count(r => r[0] == "remove").ToString());

            // Should Apple ever take both, as the web player does: stop after one song, and put it back.
            apple = Fresh();
            apple.TakesAll = true;
            apple.Playlist("p.1", "Mix", true, "i.a", "i.b", "i.a", "i.b", "i.c");
            done = await Do("apple-remove-duplicates", "Mix");
            _check("apple remove: if both copies go, it stops and puts the song back",
                done.Failed && apple.Changes.Count == 2 && new[] { "i.a", "i.b", "i.c" }.All(apple.Playlists["p.1"].Contains),
                done.Summary + " " + string.Join(",", apple.Playlists["p.1"]));

            // The request fails and nothing changed: never sent again.
            apple = Fresh();
            apple.Playlist("p.1", "Mix", true, "i.a", "i.a");
            apple.Instead = req => req.Method == HttpMethod.Delete ? Say(502) : null;
            done = await Do("apple-remove-duplicates", "Mix");
            _check("apple remove: a failed request is never repeated", done.Failed && apple.Changes.Count == 1 && apple.Playlists["p.1"].Count == 2, done.Summary);
        }

        private static async Task Swapping()
        {
            var apple = Fresh();
            apple.Song("v1", "Closer (Official Video)", "Avicii", 210000, video: true);
            apple.Song("v2", "Nobody Has This", "Avicii", 210000, video: true);
            apple.Song("v3", "Song A", "Someone", 210000, video: true);
            apple.Catalog.Add(("900", "Closer (Live)", "Avicii", "Live", 211000));
            apple.Catalog.Add(("901", "Closer", "Avicii", "Best", 200000));
            apple.Playlist("p.1", "Videos", true, "i.v1", "i.a", "i.v2", "i.v3", "i.v1");
            var dry = await Do("apple-swap-videos", "Videos", "--dry-run");
            _check("apple videos: a dry run changes nothing", apple.Changes.Count == 0 && dry.Changes == 2, dry.Whole);
            var done = await Do("apple-swap-videos", "Videos");
            _equal("apple videos: the song goes in and the video out; one without a song stays", "i.a,i.v2,i.new901", string.Join(",", apple.Playlists["p.1"]));
            _check("apple videos: the one left alone is named", !done.Failed && done.Lines.Any(l => l.Contains("no song found") && l.Contains("Nobody Has This")), done.Whole);

            apple = Fresh();
            apple.Song("v1", "Closer", "Avicii", 210000, video: true);
            apple.Catalog.Add(("901", "Closer", "Avicii", "Best", 200000));
            apple.Playlist("p.1", "Videos", true, "i.v1");
            apple.Instead = req => req.Method == HttpMethod.Post ? Say(204) : null;
            done = await Do("apple-swap-videos", "Videos");
            _check("apple videos: the video stays when the song didn't get in",
                done.Failed && apple.Playlists["p.1"].Single() == "i.v1" && !apple.Changes.Any(c => c.StartsWith("DELETE")), done.Whole);
        }

        private static async Task FromFile(string folder)
        {
            var apple = Fresh();
            apple.Catalog.Add(("901", "Closer", "Avicii", "Best", 200000));
            apple.Catalog.Add(("902", "Twice", "Avicii", "One", 200000));
            apple.Catalog.Add(("903", "Twice", "Avicii", "Two", 300000));
            apple.Playlist("p.1", "Mix", true, "i.a");
            var file = Path.Combine(folder, "songs.csv");
            File.WriteAllText(file, "title,artist,catalog id\nCloser - Remastered,Avicii,\nTwice,Avicii,\nMissing,Nobody,\nSong A,Someone,\nCloser,Avicii,901\n,,555\n");
            var dry = await Do("apple-add-from-file", "Mix", file, "--dry-run");
            _check("apple file: a dry run changes nothing", apple.Changes.Count == 0 && dry.Changes == 1, dry.Summary);
            var done = await Do("apple-add-from-file", "Mix", file);
            _equal("apple file: only the sure match is added", "i.a,i.new901", string.Join(",", apple.Playlists["p.1"]));
            var report = Csv.Parse(File.ReadAllText(Path.Combine(folder, "songs report.csv"))).Skip(1).Select(r => r[1]);
            _equal("apple file: the report says what became of every line",
                "added|more than one possible match|not found|already there|repeated in the file|not found", string.Join("|", report));
            _check("apple file: songs that weren't found are not a failure", !done.Failed, done.Summary);
        }

        private static async Task Undoing()
        {
            string Now(Apple a) => string.Join(",", a.Playlists["p.1"]);
            if (Directory.Exists(AppleMusicJobs.ChangesFolder)) Directory.Delete(AppleMusicJobs.ChangesFolder, recursive: true);

            var apple = Fresh();
            _check("apple undo: nothing to undo is said", (await Refusal(() => Do("apple-undo"))).Contains("no change to undo"), null);
            apple.Playlist("p.from", "From", true, "i.a", "i.b", "i.c");
            apple.Playlist("p.1", "Mix", true, "i.d", "i.a", "i.d");
            await Do("apple-copy-playlist", "From", "Mix");
            await Task.Delay(5);
            await Do("apple-remove-duplicates", "Mix");
            _equal("apple undo: two changes made", "i.d,i.a,i.b,i.c", Now(apple));
            apple.Changes.Clear();
            var dry = await Do("apple-undo", "--dry-run");
            _check("apple undo: a dry run changes nothing", apple.Changes.Count == 0 && dry.Changes == 1, dry.Summary);
            apple.Lag = 2;
            var done = await Do("apple-undo");
            _check("apple undo: the last change first, the removed copy is back", !done.Failed && Now(apple) == "i.d,i.a,i.b,i.c,i.d", done.Summary + Now(apple));
            done = await Do("apple-undo");
            _check("apple undo: then the one before it, only what it added goes", !done.Failed && Now(apple) == "i.d,i.a,i.d", done.Summary + Now(apple));
            _check("apple undo: and then there is none left", (await Refusal(() => Do("apple-undo"))).Contains("no change to undo"), null);
            var undone = Directory.GetFiles(AppleMusicJobs.ChangesFolder, "*apple-remove-duplicates*").Single();
            _check("apple undo: an undone one is refused by name too", (await Refusal(() => Do("apple-undo", undone))).Contains("already"), undone);

            // A song that failed to go in, and was put there by hand later, is not the job's to take.
            apple = Fresh();
            apple.Playlist("p.from", "From", true, "i.a", "i.b");
            apple.Playlist("p.1", "Mix", true, "i.c");
            apple.Instead = req => req.Method == HttpMethod.Post && Added(req).Contains("i.b") ? Say(400) : null;
            await Do("apple-copy-playlist", "From", "Mix");
            apple.Instead = null;
            apple.Playlists["p.1"].Add("i.b");
            done = await Do("apple-undo");
            _check("apple undo: a song the job failed to add is left alone", !done.Failed && Now(apple) == "i.c,i.b", done.Summary + Now(apple));

            // A removal that never happened is not put back.
            apple = Fresh();
            apple.Playlist("p.1", "Mix", true, "i.a", "i.a");
            apple.Instead = req => req.Method == HttpMethod.Delete ? Say(502) : null;
            await Do("apple-remove-duplicates", "Mix");
            apple.Instead = null;
            await Do("apple-undo");
            _equal("apple undo: a copy that was never removed is not added", "i.a,i.a", Now(apple));

            // A swap: the video back first, and the song stays if it can't be.
            apple = Fresh();
            apple.Song("v1", "Closer", "Avicii", 210000, video: true);
            apple.Catalog.Add(("901", "Closer", "Avicii", "Best", 200000));
            apple.Playlist("p.1", "Mix", true, "i.v1", "i.a");
            await Do("apple-swap-videos", "Mix");
            apple.Instead = req => req.Method == HttpMethod.Post ? Say(204) : null;
            done = await Do("apple-undo");
            _check("apple undo: the song stays when the video didn't go back", done.Failed && Now(apple) == "i.a,i.new901", done.Summary + Now(apple));
            apple.Instead = null;
            done = await Do("apple-undo");
            _check("apple undo: a swap is turned round", !done.Failed && Now(apple) == "i.a,i.v1", done.Summary + Now(apple));

            // Copies go back beside a twin that is still there: the twin must not be taken for the copy.
            apple = Fresh();
            apple.Playlist("p.1", "Mix", true, "i.a", "i.b", "i.a", "i.b");
            await Do("apple-remove-duplicates", "Mix");
            apple.Instead = req => req.Method == HttpMethod.Post && Added(req).Contains("i.b") ? Say(400) : null;
            done = await Do("apple-undo");
            _check("apple undo: one song Apple refuses doesn't keep the others out", done.Failed && Now(apple) == "i.a,i.b,i.a", done.Summary + Now(apple));
            apple.Instead = null;
            done = await Do("apple-undo");
            _check("apple undo: and undone again, only that one is added", !done.Failed && Now(apple) == "i.a,i.b,i.a,i.b", done.Summary + Now(apple));

            // The same when Apple says done and takes only some of them.
            apple = Fresh();
            apple.Playlist("p.1", "Mix", true, "i.a", "i.b", "i.a", "i.b");
            await Do("apple-remove-duplicates", "Mix");
            apple.Instead = req =>
            {
                if (req.Method != HttpMethod.Post) return null;
                apple.Playlists["p.1"].Add(Added(req)[0]);
                return Say(204);
            };
            done = await Do("apple-undo");
            _check("apple undo: an undo that got only some back in says so", done.Failed && Now(apple) == "i.a,i.b,i.a", done.Summary + Now(apple));
            apple.Instead = null;
            dry = await Do("apple-undo", "--dry-run");
            _check("apple undo: what went back in is not counted again", dry.Changes == 1, dry.Summary);
            done = await Do("apple-undo");
            _check("apple undo: run again, it adds only the rest", !done.Failed && Now(apple) == "i.a,i.b,i.a,i.b", done.Summary + Now(apple));

            // 7.5.6: a playlist's own name can end like the record of an undone change.
            foreach (var called in new[] { "Mix (undone)", "(Undone)" })
            {
                apple = Fresh();
                apple.Playlist("p.1", called, true, "i.a", "i.a");
                await Do("apple-remove-duplicates", called);
                done = await Do("apple-undo");
                _check($"apple undo: a change to a playlist called {called} can be undone", !done.Failed && Now(apple) == "i.a,i.a", done.Summary + Now(apple));
            }

            // 7.5.6: the sign-in ending after the change still says where its record is.
            apple = Fresh();
            apple.Playlist("p.from", "From", true, "i.a");
            apple.Playlist("p.1", "Mix", true, "i.b");
            bool sent = false;
            apple.Instead = req =>
            {
                if (sent) return Say(401);
                sent = req.Method == HttpMethod.Post;
                return null;
            };
            var ended = await Refusal(() => Do("apple-copy-playlist", "From", "Mix"));
            apple.Instead = null;
            _check("apple jobs: a sign-in that ends part-way still says where the record is",
                ended.Contains("sign-in") && ended.Split("The record of changes is ").Length == 2 && ended.Contains("apple-copy-playlist"), ended);

            // The list saved when a playlist is deleted is not a change, whatever the playlist was called.
            apple = Fresh();
            apple.Playlist("p.1", "Mix", true, "i.a", "i.a");
            await Do("apple-remove-duplicates", "Mix");
            File.WriteAllText(Path.Combine(AppleMusicJobs.ChangesFolder, "2999-01-01 00-00-00-000 deleted my apple-pie songs.csv"), "position,title\n1,A\n");
            _check("apple undo: a deleted playlist's list is never taken for the last change",
                AppleMusicJobs.LastRecord() is { } last && last.Contains(" apple-remove-duplicates "), AppleMusicJobs.LastRecord());

            string why = "";
            try { AppleMusicJobs.ReadRecord("title,artist\nA,B"); } catch (AppleMusicException ex) { why = ex.Message; }
            _check("apple undo: any other file is refused", why.Contains("isn't a record"), why);
        }

        private static async Task Cancelling()
        {
            var apple = Fresh();
            apple.Playlist("p.1", "Mix", true, "i.a", "i.b", "i.a", "i.b");
            string second = "";
            apple.Instead = req =>
            {
                if (req.Method == HttpMethod.Delete) AppleMusicJobs.Cancel();
                else if (second.Length == 0) second = Refusal(() => Do("apple-list-playlists")).GetAwaiter().GetResult();
                return null;
            };
            var done = await Do("apple-remove-duplicates", "Mix");
            _check("apple jobs: one at a time", second.Contains("still running"), second);
            _check("apple jobs: cancelled between steps, the step made is checked and counted",
                done.Failed && apple.Playlists["p.1"].Count == 3 && done.Summary.Contains("Removed: 1.") && done.Summary.Contains("Cancelled"), done.Summary);
            _check("apple jobs: none is left running", AppleMusicJobs.Current == null && !AppleMusicJobs.Cancel(), null);
        }

        private static void Wired()
        {
            string Source(string name)
            {
                var at = new DirectoryInfo(AppContext.BaseDirectory);
                while (at != null && !Directory.Exists(Path.Combine(at.FullName, "src"))) at = at.Parent;
                return at == null ? "" : SourceFiles.Read(Path.Combine(at.FullName, "src", name));
            }
            string tray = Source("TrayApplicationContext.cs"), form = Source("MainForm.cs"), client = Source("AppleMusicLibrary.cs"), run = Source("AppleMusicJobs.Run.cs");
            _check("apple jobs: an automatic update waits for one", tray.Contains("if (AppleMusicJobs.Current != null) return true;"), null);
            _check("apple jobs: closing and quitting ask about one", form.Contains("WorkRunning => RunningTransfers + (AppleMusicJobs.Current != null ? 1 : 0)"), null);
            _check("apple jobs: no job deletes a playlist or touches a favorite or the library",
                run.Length > 0 && !run.Contains("DeletePlaylistAsync") && !run.Contains("SetFavoriteAsync") && !run.Contains("RemoveFromLibraryAsync"), null);
            _check("apple jobs: rows are never removed with mode=all", client.Contains("&mode=last") && !client.Contains("&mode=all"), null);
            _check("apple jobs: deleting a playlist asks, and No is the default", form.Contains("MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2"), null);

            var reply = Commands.NewReplyPath();
            Commands.WriteWorking(reply, "Reading Mix: 100 of 250");
            _check("commands: a job says how far it is beside its answer", File.Exists(Commands.WorkingPath(reply)), null);
            Commands.EndWorking(reply);
            _check("commands: and that file goes when it ends", !File.Exists(Commands.WorkingPath(reply)), null);
            var elsewhere = Path.Combine(Path.GetTempPath(), "EN-something.txt");
            Commands.WriteWorking(elsewhere, "x");
            _check("commands: and is never anywhere else", !File.Exists(Commands.WorkingPath(elsewhere)), null);
        }
    }
}
