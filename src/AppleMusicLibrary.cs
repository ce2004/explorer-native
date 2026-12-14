using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ExplorerNative
{
    /// <summary>
    /// One row of a playlist or the library, as the bulk jobs need it
    /// (<see cref="AppleMusicJobs"/>). Unlike <see cref="AppleMusicItem"/> it
    /// keeps music videos and songs Apple no longer describes: a job that
    /// counts rows must never drop one.
    /// </summary>
    internal sealed class AppleMusicTrack
    {
        /// <summary>The library id ("i."), or blank for a song that only came from the catalogue.</summary>
        public string LibraryId = "";
        public string CatalogId = "";
        public string Title = "";
        public string Artist = "";
        public string Album = "";
        public string Isrc = "";
        public bool Explicit;
        public long DurationMs;
        public bool IsVideo;
        /// <summary>Null when Apple did not say.</summary>
        public bool? Favorited;
        public string DateAdded = "";
        /// <summary>Place in the list it was read from, from 1.</summary>
        public int Position;

        /// <summary>Everything that names it. Two rows are the same song when any match.</summary>
        public IEnumerable<string> Keys()
        {
            if (LibraryId.Length > 0) yield return "l:" + LibraryId;
            if (CatalogId.Length > 0) yield return "c:" + CatalogId;
        }

        /// <summary>The id and type Apple takes it by when it is added to a playlist.</summary>
        public (string Id, string Type) ForAdding() =>
            LibraryId.Length > 0 ? (LibraryId, IsVideo ? "library-music-videos" : "library-songs")
                                 : (CatalogId, IsVideo ? "music-videos" : "songs");

        public string Spoken => Artist.Length > 0 ? $"{Title} by {Artist}" : Title;
    }

    internal sealed record AppleMusicPlaylist(string Id, string Name, int Songs, bool CanEdit, bool CanDelete)
    {
        /// <summary>Favorite Songs: the one list Apple lets nobody edit or delete, whatever it is called in your language.</summary>
        public bool IsFavorites => !CanEdit && !CanDelete;
    }

    /// <summary>The client's bulk half: whole lists, batches and the listening history. All measured live, 14 December 2026.</summary>
    internal sealed partial class AppleMusicClient
    {
        /// <summary>Waits between tries. Tests make it nothing.</summary>
        internal static Func<int, CancellationToken, Task> Pause = (ms, token) => Task.Delay(ms, token);

        /// <summary>A question (never a change) asked again when Apple is busy or the answer is lost.</summary>
        private async Task<JsonDocument> AskAsync(string path, CancellationToken token)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { return await GetAsync(path, token).ConfigureAwait(false); }
                catch (AppleMusicException ex) when (attempt < 4 && !ex.SignIn && !ex.NotFound && (ex.Status is 0 or 429 or >= 500))
                {
                    await Pause((ex.Status == 429 ? 4000 : 1000) << attempt, token).ConfigureAwait(false);
                }
            }
        }

        private static string Text(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        private static bool? Flag(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
                ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null;

        private static long Number(JsonElement e, string name, long without = 0) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : without;

        private static IEnumerable<JsonElement> Data(JsonElement e) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Array
                ? d.EnumerateArray() : Enumerable.Empty<JsonElement>();

        internal static AppleMusicTrack ParseTrack(JsonElement d)
        {
            string id = Text(d, "id"), type = Text(d, "type");
            var a = d.TryGetProperty("attributes", out var attributes) ? attributes : default;
            var play = a.ValueKind == JsonValueKind.Object && a.TryGetProperty("playParams", out var pp) ? pp : default;
            bool library = type.StartsWith("library-", StringComparison.Ordinal);
            var catalog = Text(play, "catalogId");
            if (catalog.Length == 0) catalog = Text(play, "purchasedId");
            return new AppleMusicTrack
            {
                LibraryId = library ? id : "",
                CatalogId = library ? catalog : id,
                Title = Text(a, "name"), Artist = Text(a, "artistName"), Album = Text(a, "albumName"),
                Isrc = Text(a, "isrc"), Explicit = Text(a, "contentRating") == "explicit",
                DurationMs = Number(a, "durationInMillis"),
                IsVideo = type.EndsWith("music-videos", StringComparison.Ordinal),
                Favorited = Flag(a, "inFavorites"), DateAdded = Text(a, "dateAdded"),
            };
        }

        /// <summary>
        /// Every row of a list, in order, checked against the total Apple gives.
        /// A list that does not add up is read again and then refused: the jobs
        /// decide what to remove from it, so "most of it" is not good enough.
        /// </summary>
        public async Task<List<AppleMusicTrack>> TracksAsync(string path, Action<int, int>? progress, CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            const int page = 100;
            path += (path.Contains('?') ? "&" : "?") + $"limit={page}&extend=inFavorites";
            for (int attempt = 0; ; attempt++)
            {
                if (await ReadAsync().ConfigureAwait(false) is { } whole) return whole;
                if (attempt == 2) throw new AppleMusicException("Apple Music's list didn't add up, so nothing was done with it. It may be changing on another device. Try again in a minute.");
                await Pause(3000, token).ConfigureAwait(false);
            }

            async Task<List<AppleMusicTrack>?> ReadAsync()
            {
                int total;
                var pages = new SortedDictionary<int, List<AppleMusicTrack>>();
                try
                {
                    using var first = await AskAsync(path, token).ConfigureAwait(false);
                    pages[0] = Data(first.RootElement).Select(ParseTrack).ToList();
                    total = first.RootElement.TryGetProperty("meta", out var meta) ? (int)Number(meta, "total", -1) : -1;
                    bool more = Text(first.RootElement, "next").Length > 0;
                    if (total < 0)
                    {
                        if (more) throw new AppleMusicException("Apple Music didn't say how long the list is, so nothing was done with it.");
                        total = pages[0].Count;
                    }
                }
                catch (AppleMusicException ex) when (ex.NotFound) { return new List<AppleMusicTrack>(); }   // an empty playlist
                progress?.Invoke(pages[0].Count, total);

                int got = pages[0].Count;
                if (got > 0 && got < total)
                {
                    using var gate = new SemaphoreSlim(8);
                    var offsets = new List<int>();
                    for (int at = got; at < total; at += got) offsets.Add(at);
                    int done = got;
                    await Task.WhenAll(offsets.Select(async at =>
                    {
                        await gate.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            using var doc = await AskAsync($"{path}&offset={at}", token).ConfigureAwait(false);
                            var rows = Data(doc.RootElement).Select(ParseTrack).ToList();
                            lock (pages) { pages[at] = rows; done += rows.Count; progress?.Invoke(done, total); }
                        }
                        catch (AppleMusicException ex) when (ex.NotFound) { lock (pages) pages[at] = new(); }   // got shorter meanwhile
                        finally { gate.Release(); }
                    })).ConfigureAwait(false);
                }
                var all = pages.Values.SelectMany(p => p).ToList();
                for (int i = 0; i < all.Count; i++) all[i].Position = i + 1;
                return all.Count == total ? all : null;
            }
        }

        private static string PlaylistPath(string id) => "/v1/me/library/playlists/" + Uri.EscapeDataString(id);

        public Task<List<AppleMusicTrack>> PlaylistTracksAsync(string id, Action<int, int>? progress, CancellationToken token) =>
            TracksAsync(PlaylistPath(id) + "/tracks", progress, token);

        /// <summary>Every playlist in the library, with how many songs each holds.</summary>
        public async Task<List<AppleMusicPlaylist>> PlaylistsAsync(CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            var all = new List<AppleMusicPlaylist>();
            while (true)
            {
                using var doc = await AskAsync($"/v1/me/library/playlists?limit=100&extend=trackCount&offset={all.Count}", token).ConfigureAwait(false);
                int before = all.Count;
                foreach (var d in Data(doc.RootElement))
                {
                    var a = d.TryGetProperty("attributes", out var attributes) ? attributes : default;
                    all.Add(new AppleMusicPlaylist(Text(d, "id"), Text(a, "name"), (int)Number(a, "trackCount", -1),
                        Flag(a, "canEdit") == true, Flag(a, "canDelete") == true));
                }
                if (all.Count == before || Text(doc.RootElement, "next").Length == 0) return all;
            }
        }

        /// <summary>How many songs go in one request. 200 were taken at once when tried.</summary>
        internal const int AddAtOnce = 100;

        /// <summary>Adds rows to the end of a playlist, in order, in one request. Never sent twice by itself.</summary>
        public async Task AddTracksAsync(string playlistId, IEnumerable<AppleMusicTrack> tracks, CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            using var req = Request(HttpMethod.Post, AmpApi + PlaylistPath(playlistId) + "/tracks");
            req.Content = new StringContent(JsonSerializer.Serialize(new
            {
                data = tracks.Select(t => t.ForAdding()).Select(t => new { id = t.Id, type = t.Type }).ToArray(),
            }), Encoding.UTF8, "application/json");
            using var _ = await SendAsync(req, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Takes the LAST row of each of these library ids out of a playlist, and
        /// only that one. mode=last is the point: mode=all, which the web player
        /// sends, takes every copy. Asked again after one copy is left, it
        /// would take that too, so <see cref="AppleMusicJobs"/> reads the
        /// playlist between requests and nothing here is ever sent twice.
        /// </summary>
        public async Task RemoveLastCopiesAsync(string playlistId, IReadOnlyCollection<string> libraryIds, bool videos, CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            if (libraryIds.Count == 0 || libraryIds.Any(id => !id.StartsWith("i.", StringComparison.Ordinal)) || libraryIds.Distinct().Count() != libraryIds.Count)
                throw new ArgumentException("Each library id once, and nothing else.", nameof(libraryIds));
            var ids = string.Join(",", libraryIds.Select(Uri.EscapeDataString));
            using var req = Request(HttpMethod.Delete,
                $"{AmpApi}{PlaylistPath(playlistId)}/tracks?ids[{(videos ? "library-music-videos" : "library-songs")}]={ids}&mode=last");
            using var _ = await SendAsync(req, token).ConfigureAwait(false);
        }

        /// <summary>Deletes a whole playlist. Only ever from the question the window asks.</summary>
        public async Task DeletePlaylistAsync(string playlistId, CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            if (!playlistId.StartsWith("p.", StringComparison.Ordinal)) throw new ArgumentException("Not a playlist id.", nameof(playlistId));
            using var req = Request(HttpMethod.Delete, AmpApi + PlaylistPath(playlistId));
            using var _ = await SendAsync(req, token).ConfigureAwait(false);
        }

        /// <summary>Songs the catalogue finds for some words, best first.</summary>
        public async Task<List<AppleMusicTrack>> SearchSongsAsync(string term, CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            using var doc = await AskAsync($"/v1/catalog/{Storefront}/search?types=songs&limit=25&term={Uri.EscapeDataString(term)}", token).ConfigureAwait(false);
            return doc.RootElement.TryGetProperty("results", out var results) && results.TryGetProperty("songs", out var songs)
                ? Data(songs).Select(ParseTrack).ToList() : new();
        }

        /// <summary>The recordings with this ISRC, the number Spotify and Apple both file a recording under.</summary>
        public async Task<List<AppleMusicTrack>> SongsByIsrcAsync(string isrc, CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            try
            {
                using var doc = await AskAsync($"/v1/catalog/{Storefront}/songs?filter[isrc]={Uri.EscapeDataString(isrc)}", token).ConfigureAwait(false);
                return Data(doc.RootElement).Select(ParseTrack).ToList();
            }
            catch (AppleMusicException ex) when (ex.NotFound) { return new(); }
        }

        /// <summary>Catalogue songs (or videos) by id. Ids Apple doesn't have are missing from the answer.</summary>
        public async Task<Dictionary<string, AppleMusicTrack>> CatalogTracksAsync(IEnumerable<string> ids, bool videos, CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            var found = new Dictionary<string, AppleMusicTrack>(StringComparer.Ordinal);
            foreach (var batch in ids.Distinct().Chunk(100))
            {
                try
                {
                    using var doc = await AskAsync($"/v1/catalog/{Storefront}/{(videos ? "music-videos" : "songs")}?ids={string.Join(",", batch.Select(Uri.EscapeDataString))}", token).ConfigureAwait(false);
                    foreach (var t in Data(doc.RootElement).Select(ParseTrack)) found[t.CatalogId] = t;
                }
                catch (AppleMusicException ex) when (ex.NotFound) { }
            }
            return found;
        }

        // ---- Listening history ----

        /// <summary>One line of the history: what it came from, its place there, and the figures Apple gives for it.</summary>
        internal sealed record Heard(string Section, string Period, int Rank, string Kind, string Title, string Artist, string Album,
            long? Plays, long? Minutes, string FirstPlayed, string LastPlayed, string CatalogId);

        /// <summary>Recently played (as far back as Apple goes), heavy rotation, then every year Replay has.</summary>
        public async Task<List<Heard>> HistoryAsync(Action<string>? progress, CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            var all = new List<Heard>();

            progress?.Invoke("Reading recently played");
            await PagesAsync("/v1/me/recent/played/tracks?limit=30", d =>
            {
                var t = ParseTrack(d);
                all.Add(new Heard("Recently played", "", 0, t.IsVideo ? "music video" : "song", t.Title, t.Artist, t.Album, null, null, "", "", t.CatalogId));
            }, token).ConfigureAwait(false);

            progress?.Invoke("Reading heavy rotation");
            await PagesAsync("/v1/me/history/heavy-rotation?limit=10", d =>
            {
                var a = d.TryGetProperty("attributes", out var attributes) ? attributes : default;
                var kind = Text(d, "type").Replace("library-", "").TrimEnd('s');
                all.Add(new Heard("Heavy rotation", "", 0, kind, Text(a, "name"), Text(a, "artistName"), "", null, null, "", "", Text(d, "id")));
            }, token).ConfigureAwait(false);

            var years = new List<string>();
            await PagesAsync("/v1/me/music-summaries/search?period=year", d =>
            {
                var a = d.TryGetProperty("attributes", out var attributes) ? attributes : default;
                years.Add(Text(d, "id"));
                all.Add(new Heard("Replay total", Text(a, "name"), 0, "year", $"{Number(a, "uniqueSongCount")} different songs, {Number(a, "uniqueArtistCount")} artists, {Number(a, "uniqueAlbumCount")} albums",
                    "", "", null, Number(a, "listenTimeInMinutes"), "", "", ""));
            }, token).ConfigureAwait(false);

            foreach (var year in years)
            {
                progress?.Invoke("Reading Replay " + year.Replace("year-", ""));
                // 100 a page is taken for songs; more than 30 is refused for the others.
                foreach (var (view, kind, most) in new[] { ("top-songs", "song", 100), ("top-artists", "artist", 30), ("top-albums", "album", 30) })
                    await PagesAsync($"/v1/me/music-summaries/{Uri.EscapeDataString(year)}/view/{view}?limit={most}", d =>
                    {
                        var a = d.TryGetProperty("attributes", out var attributes) ? attributes : default;
                        var of = d.TryGetProperty("relationships", out var rel) && rel.TryGetProperty(kind, out var r) ? Data(r).FirstOrDefault() : default;
                        var about = of.ValueKind == JsonValueKind.Object && of.TryGetProperty("attributes", out var oa) ? oa : default;
                        long plays = Number(a, "playCount", -1), minutes = Number(a, "listenTimeInMinutes", -1);
                        all.Add(new Heard("Replay top " + kind + "s", Text(a, "year"), 0, kind, Text(about, "name"), Text(about, "artistName"), "",
                            plays < 0 ? null : plays, minutes < 0 ? null : minutes, Text(a, "firstPlayed"), Text(a, "lastPlayed"), Text(of, "id")));
                    }, token).ConfigureAwait(false);
            }

            // Replay names its songs by id alone.
            var named = await CatalogTracksAsync(all.Where(h => h.Kind == "song" && h.Title.Length == 0 && h.CatalogId.Length > 0).Select(h => h.CatalogId), videos: false, token).ConfigureAwait(false);
            var ranks = new Dictionary<(string, string), int>();
            return all.Select(h =>
            {
                int rank = ranks[(h.Section, h.Period)] = ranks.GetValueOrDefault((h.Section, h.Period)) + 1;
                if (h.Title.Length == 0 && named.TryGetValue(h.CatalogId, out var t)) h = h with { Title = t.Title, Artist = t.Artist, Album = t.Album };
                return h with { Rank = rank };
            }).ToList();
        }

        /// <summary>Each item of a short list, following "next". A list this account doesn't have is empty.</summary>
        private async Task PagesAsync(string path, Action<JsonElement> each, CancellationToken token)
        {
            string? next = path;
            for (int pages = 0; next != null && pages < 50; pages++)
            {
                JsonDocument doc;
                try { doc = await AskAsync(next, token).ConfigureAwait(false); }
                catch (AppleMusicException ex) when (ex.NotFound) { return; }
                using (doc)
                {
                    foreach (var d in Data(doc.RootElement)) each(d);
                    var following = Text(doc.RootElement, "next");
                    int limit = path.IndexOf("limit=", StringComparison.Ordinal);
                    next = following.Length == 0 ? null
                        : limit >= 0 && !following.Contains("limit=") ? following + (following.Contains('?') ? "&" : "?") + path[limit..] : following;
                }
            }
        }
    }
}
