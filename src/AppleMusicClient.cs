using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ExplorerNative
{
    /// <summary>One row in an Apple Music listing: a song to play, or something to open.</summary>
    internal sealed class AppleMusicItem
    {
        /// <summary>song, album, playlist, artist, station, or a folder of ours ("node").</summary>
        public string Kind = "";
        public string Id = "";
        public string Name = "";
        /// <summary>Artist for songs and albums, curator for playlists. Blank when there is none.</summary>
        public string Subtitle = "";
        public bool IsLibrary;
        /// <summary>The catalogue id of a library song, which is what plays it. Blank for uploads.</summary>
        public string CatalogId = "";
        public long DurationMs;
        /// <summary>For our own folders: the API path that lists them.</summary>
        public string ListPath = "";
        public bool IsLive;
        public string AlbumName = "";
        /// <summary>yyyy-mm-dd, or blank. Compared as text.</summary>
        public string ReleaseDate = "";
        /// <summary>ISO time, or blank (library songs don't carry one; see AddedRank).</summary>
        public string DateAdded = "";
        public string LastModified = "";
        /// <summary>Place in a library list Apple gave newest-added first, or -1.</summary>
        public int AddedRank = -1;
        public int TrackNumber;
        public int DiscNumber;
        /// <summary>A playlist you can add songs to (your own; not Favorite Songs or Apple's).</summary>
        public bool CanEdit;

        public bool IsSong => Kind == "song";
    }

    /// <summary>
    /// Apple Music's web API, signed in with the media-user-token cookie that
    /// music.apple.com sets (the one gamdl reads from cookies.txt). The
    /// developer token comes from the web player's own script, as gamdl does.
    /// Everything goes through GoogleNet's connection pool, like the rest of
    /// the app's online work.
    /// </summary>
    internal sealed partial class AppleMusicClient
    {
        private const string AmpApi = "https://amp-api.music.apple.com";
        private const string Home = "https://music.apple.com";

        private static readonly HttpClient Http = new(GoogleNet.Handler, disposeHandler: false)
        {
            Timeout = TimeSpan.FromSeconds(30),
        };

        private readonly string _userToken;
        private string? _developerToken;
        private string? _storefront;
        private readonly SemaphoreSlim _startGate = new(1, 1);

        public AppleMusicClient(string mediaUserToken) => _userToken = mediaUserToken.Trim();

        public string Storefront => _storefront ?? "us";

        /// <summary>
        /// The media-user-token in a Netscape cookies.txt (what browser
        /// extensions export and gamdl reads), or null when it has none.
        /// A pasted bare token is returned as it is.
        /// </summary>
        public static string? TokenFromCookies(string text)
        {
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.StartsWith("#HttpOnly_", StringComparison.Ordinal)) line = line.Substring(10);
                if (line.Length == 0 || line[0] == '#') continue;
                var parts = line.Split('\t');
                if (parts.Length >= 7 && parts[5] == "media-user-token"
                    && parts[0].EndsWith("music.apple.com", StringComparison.OrdinalIgnoreCase)
                    && parts[6].Trim().Length > 0)
                    return parts[6].Trim();
            }
            var bare = text.Trim();
            if (bare.Length > 40 && !bare.Contains('\t') && !bare.Contains('\n') && !bare.Contains(' '))
                return bare;
            return null;
        }

        /// <summary>Signs in: developer token, then the account (which says the storefront). Throws AppleMusicException.</summary>
        public async Task StartAsync(CancellationToken token)
        {
            await _startGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_developerToken != null && _storefront != null) return;
                long began = Environment.TickCount64;
                _developerToken ??= await DeveloperTokenAsync(token).ConfigureAwait(false);
                long tokenAt = Environment.TickCount64;
                using var doc = await GetAsync("/v1/me/account?meta=subscription", token).ConfigureAwait(false);
                AppleMusic.Trace?.Invoke($"sign-in: token {tokenAt - began}ms, account {Environment.TickCount64 - tokenAt}ms");
                var sub = doc.RootElement.TryGetProperty("meta", out var meta) && meta.TryGetProperty("subscription", out var s) ? s : default;
                if (sub.ValueKind == JsonValueKind.Object)
                {
                    if (sub.TryGetProperty("active", out var active) && active.ValueKind == JsonValueKind.False)
                        throw new AppleMusicException("Your Apple Music subscription isn't active.");
                    if (sub.TryGetProperty("storefront", out var sf) && sf.ValueKind == JsonValueKind.String)
                        _storefront = sf.GetString();
                }
                _storefront ??= "us";
            }
            finally { _startGate.Release(); }
        }

        private static async Task<string> DeveloperTokenAsync(CancellationToken token)
        {
            if (FakeForTests != null) return "test-developer-token";
            string page;
            try { page = await Http.GetStringAsync(Home, token).ConfigureAwait(false); }
            catch (HttpRequestException ex) { throw new AppleMusicException("Apple Music couldn't be reached. " + GoogleNet.Reason(ex)); }
            catch (TaskCanceledException) when (!token.IsCancellationRequested) { throw new AppleMusicException("Apple Music took too long to answer."); }
            var script = Regex.Match(page, "/(assets/index[~-][^/\"]+\\.js)");
            if (!script.Success) throw new AppleMusicException("Apple Music's web player has changed, and the app can't sign in to it.");
            string js;
            try { js = await Http.GetStringAsync(Home + "/" + script.Groups[1].Value, token).ConfigureAwait(false); }
            catch (HttpRequestException ex) { throw new AppleMusicException("Apple Music couldn't be reached. " + GoogleNet.Reason(ex)); }
            catch (TaskCanceledException) when (!token.IsCancellationRequested) { throw new AppleMusicException("Apple Music took too long to answer."); }
            var jwt = Regex.Match(js, "\"(eyJ[A-Za-z0-9\\-_]+\\.eyJ[A-Za-z0-9\\-_]+\\.[A-Za-z0-9\\-_]+)\"");
            if (!jwt.Success) throw new AppleMusicException("Apple Music's web player has changed, and the app can't sign in to it.");
            return jwt.Groups[1].Value;
        }

        private HttpRequestMessage Request(HttpMethod method, string url)
        {
            var req = new HttpRequestMessage(method, url);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _developerToken);
            req.Headers.TryAddWithoutValidation("Origin", Home);
            req.Headers.TryAddWithoutValidation("Cookie", "media-user-token=" + _userToken);
            req.Headers.TryAddWithoutValidation("media-user-token", _userToken);
            return req;
        }

        private async Task<JsonDocument> GetAsync(string path, CancellationToken token)
        {
            using var req = Request(HttpMethod.Get, AmpApi + path);
            return await SendAsync(req, token).ConfigureAwait(false);
        }

        /// <summary>Tests only: answers every request instead of Apple, and skips the developer token's fetch.</summary>
        internal static Func<HttpRequestMessage, HttpResponseMessage>? FakeForTests;

        /// <summary>
        /// What is said when Apple stops taking the media-user-token. The
        /// cookies.txt sign-in lasts months, then silently stops working, and
        /// every list and play failed with a sentence that did not say why.
        /// </summary>
        public const string ExpiredSentence =
            "Your Apple Music sign-in has expired. Load a new cookies file in Preferences, Apple Music.";

        /// <summary>How Apple answered a request, as far as the app cares.</summary>
        internal enum Answer { Ok, SignInRejected, NotFound, Failed }

        /// <summary>
        /// Apple's status code read as an answer. 401 and 403 both mean the
        /// sign-in was refused: amp-api answers an expired or revoked
        /// media-user-token with either, and the developer token scraped from
        /// the web player is fetched afresh with each sign-in.
        /// </summary>
        internal static Answer Judge(int status) => status switch
        {
            401 or 403 => Answer.SignInRejected,
            404 => Answer.NotFound,
            >= 200 and < 300 => Answer.Ok,
            _ => Answer.Failed,
        };

        /// <summary>
        /// Raised, from whichever thread asked, each time Apple refuses the
        /// sign-in, with the refused media-user-token. The tray asks once per
        /// token whether to open Preferences, Apple Music (<see cref="OncePerSignIn"/>).
        /// </summary>
        public static event Action<string>? SignInRejected;

        /// <summary>Says that Apple refused <paramref name="userToken"/>. Never throws.</summary>
        internal static void ReportSignInRejected(string userToken)
        {
            try { SignInRejected?.Invoke(userToken); }
            catch (Exception ex) { Diag.Note(ex); }
        }

        private async Task<JsonDocument> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            HttpResponseMessage resp;
            var fake = FakeForTests;
            try { resp = fake != null ? fake(req) : await Http.SendAsync(req, token).ConfigureAwait(false); }
            catch (HttpRequestException ex) { throw new AppleMusicException("Apple Music couldn't be reached. " + GoogleNet.Reason(ex)); }
            catch (TaskCanceledException) when (!token.IsCancellationRequested) { throw new AppleMusicException("Apple Music took too long to answer."); }
            using (resp)
            {
                var body = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                switch (Judge((int)resp.StatusCode))
                {
                    case Answer.SignInRejected:
                        ReportSignInRejected(_userToken);
                        throw new AppleMusicException(ExpiredSentence, signIn: true);
                    case Answer.NotFound:
                        throw new AppleMusicException("Apple Music says that isn't there any more.") { NotFound = true };
                    case Answer.Failed:
                        throw new AppleMusicException($"Apple Music answered with an error ({(int)resp.StatusCode}).") { Status = (int)resp.StatusCode };
                }
                // A change (PUT, DELETE, POST) is often answered with no body at all.
                if (string.IsNullOrWhiteSpace(body)) return JsonDocument.Parse("{}");
                try { return JsonDocument.Parse(body); }
                catch (JsonException) { throw new AppleMusicException("Apple Music sent back something the app can't read."); }
            }
        }

        // ---- Listings ----

        /// <summary>Every item at an API path, following "next" up to <paramref name="most"/>.</summary>
        public async Task<List<AppleMusicItem>> ListAsync(string path, CancellationToken token, int most = 2000)
        {
            await StartAsync(token).ConfigureAwait(false);
            var items = new List<AppleMusicItem>();
            string? next = path.Replace("{sf}", Storefront);
            while (next != null && items.Count < most)
            {
                using var doc = await GetAsync(next, token).ConfigureAwait(false);
                next = null;
                var root = doc.RootElement;
                if (root.TryGetProperty("results", out var results))
                {
                    // Search: one block per type, in the order asked for.
                    foreach (var block in results.EnumerateObject())
                        if (block.Value.TryGetProperty("data", out var data))
                            foreach (var d in data.EnumerateArray()) Add(items, d);
                }
                else if (root.TryGetProperty("data", out var data))
                {
                    foreach (var d in data.EnumerateArray())
                    {
                        // A view of an artist or a chart wraps its items.
                        if (d.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Array)
                            foreach (var x in inner.EnumerateArray()) Add(items, x);
                        else Add(items, d);
                    }
                }
                if (root.TryGetProperty("next", out var n) && n.ValueKind == JsonValueKind.String)
                {
                    // Apple's "next" drops the page size that was asked for.
                    var s = n.GetString()!;
                    var limit = Regex.Match(path, "[?&](limit=\\d+)");
                    next = limit.Success && !s.Contains("limit=") ? s + (s.Contains('?') ? "&" : "?") + limit.Groups[1].Value : s;
                }
            }
            return items;
        }

        /// <summary>
        /// Everything at a library or catalogue path. The first page says how
        /// many there are; the rest are then asked for eight at a time, so a
        /// library of ten thousand songs takes seconds rather than a minute.
        /// </summary>
        public async Task<List<AppleMusicItem>> ListAllAsync(string path, CancellationToken token, int most = 50000)
        {
            var (first, whole) = await ListStartAsync(path, token, token, most).ConfigureAwait(false);
            return whole == null ? first : await whole.ConfigureAwait(false);
        }

        /// <summary>How many pages are asked for at once.</summary>
        internal const int PagesAtOnce = 16;

        /// <summary>
        /// The first page of a list, and the whole of it still on its way (null
        /// when the first page was all there is). A long playlist is shown from
        /// its first page while the rest arrives (Conner, 6.2.0: "I want loading a
        /// playlist to be fast"; a playlist of 4,770 songs took six seconds to
        /// show anything). <paramref name="rest"/> cancels the rest: not the
        /// navigation's own token when the list is being kept for later.
        /// </summary>
        public async Task<(List<AppleMusicItem> First, Task<List<AppleMusicItem>>? Whole)> ListStartAsync(
            string path, CancellationToken token, CancellationToken rest, int most = 50000)
        {
            await StartAsync(token).ConfigureAwait(false);
            path = path.Replace("{sf}", Storefront);
            long began = Environment.TickCount64;
            var first = await PageAsync(path, token).ConfigureAwait(false);
            long firstMs = Environment.TickCount64 - began;
            if (first.Next == null)
            {
                AppleMusic.Trace?.Invoke($"list {path}: {first.Items.Count} in one page, {firstMs}ms");
                return (first.Items, null);
            }
            if (first.Total <= first.Raw || first.Raw == 0)
                return (first.Items, ListAsync(path, rest, most));

            return (first.Items, RestAsync());

            async Task<List<AppleMusicItem>> RestAsync()
            {
                // Apple's page size, counted before anything was dropped: a playlist's
                // music video is skipped by Parse, and paging by what was kept made
                // every page start one early, so songs showed twice and played twice.
                int pageSize = first.Raw;
                int total = Math.Min(first.Total, most);
                var offsets = new List<int>();
                for (int o = pageSize; o < total; o += pageSize) offsets.Add(o);
                var pages = new List<AppleMusicItem>[offsets.Count];
                using var gate = new SemaphoreSlim(PagesAtOnce);
                string sep = path.Contains('?') ? "&" : "?";
                await Task.WhenAll(offsets.Select(async (offset, index) =>
                {
                    await gate.WaitAsync(rest).ConfigureAwait(false);
                    try { pages[index] = (await PageAsync($"{path}{sep}offset={offset}", rest).ConfigureAwait(false)).Items; }
                    finally { gate.Release(); }
                })).ConfigureAwait(false);
                var all = new List<AppleMusicItem>(total);
                all.AddRange(first.Items);
                foreach (var page in pages) all.AddRange(page);
                AppleMusic.Trace?.Invoke($"list {path}: {all.Count} of {first.Total}, page size {pageSize}, first page {firstMs}ms, {offsets.Count} more pages, {Environment.TickCount64 - began}ms in all");
                return all;
            }
        }

        private async Task<(List<AppleMusicItem> Items, string? Next, int Total, int Raw)> PageAsync(string path, CancellationToken token)
        {
            using var doc = await GetAsync(path, token).ConfigureAwait(false);
            var items = new List<AppleMusicItem>();
            var root = doc.RootElement;
            int raw = 0;
            if (root.TryGetProperty("data", out var data))
                foreach (var d in data.EnumerateArray()) { raw++; Add(items, d); }
            string? next = root.TryGetProperty("next", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            int total = root.TryGetProperty("meta", out var meta) && meta.TryGetProperty("total", out var t) && t.TryGetInt32(out var tv) ? tv : -1;
            return (items, next, total, raw);
        }

        /// <summary>Your own station first, then the stations you played lately, then Apple's live radio.</summary>
        public async Task<List<AppleMusicItem>> StationsAsync(CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            var all = await GatherStationsAsync(new Func<Task<List<AppleMusicItem>>>[]
            {
                () => ListAsync("/v1/catalog/{sf}/stations?filter[identity]=personal", token, most: 30),
                () => ListAsync("/v1/me/recent/radio-stations?limit=10", token, most: 30),
                () => ListAsync("/v1/catalog/{sf}/stations?filter[featured]=apple-music-live-radio", token, most: 30),
            }).ConfigureAwait(false);
            var seen = new HashSet<string>();
            return all.Where(s => s.Kind == "station" && seen.Add(s.Id)).ToList();
        }

        /// <summary>
        /// Asks each source in turn. One source missing (no personal station) is fine,
        /// but when none answered at all (offline, Apple timing out) the first failure
        /// is thrown, so the folder says why instead of "empty" and nothing empty is cached.
        /// </summary>
        internal static async Task<List<AppleMusicItem>> GatherStationsAsync(IReadOnlyList<Func<Task<List<AppleMusicItem>>>> sources)
        {
            var all = new List<AppleMusicItem>();
            int answered = 0;
            AppleMusicException? failed = null;
            foreach (var source in sources)
            {
                try { all.AddRange(await source().ConfigureAwait(false)); answered++; }
                catch (AppleMusicException ex) when (!ex.SignIn)
                {
                    if (ex.NotFound) answered++;   // Apple's "none" is an answer
                    else failed ??= ex;
                }
            }
            if (answered == 0 && failed != null) throw failed;
            return all;
        }

        private static void Add(List<AppleMusicItem> items, JsonElement d)
        {
            var item = Parse(d);
            if (item != null) items.Add(item);
        }

        internal static AppleMusicItem? Parse(JsonElement d)
        {
            if (d.ValueKind != JsonValueKind.Object) return null;
            string type = d.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
            string id = d.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() ?? "" : "";
            if (!d.TryGetProperty("attributes", out var a) || a.ValueKind != JsonValueKind.Object || id.Length == 0) return null;
            string Str(string name) => a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

            var item = new AppleMusicItem
            {
                Id = id, Name = Str("name"), IsLibrary = type.StartsWith("library-", StringComparison.Ordinal),
                AlbumName = Str("albumName"), ReleaseDate = Str("releaseDate"),
                DateAdded = Str("dateAdded"), LastModified = Str("lastModifiedDate"),
            };
            if (a.TryGetProperty("trackNumber", out var tn) && tn.TryGetInt32(out var tnv)) item.TrackNumber = tnv;
            if (a.TryGetProperty("discNumber", out var dn) && dn.TryGetInt32(out var dnv)) item.DiscNumber = dnv;
            string kind = item.IsLibrary ? type.Substring(8) : type;
            switch (kind)
            {
                case "songs":
                    item.Kind = "song";
                    item.Subtitle = Str("artistName");
                    if (a.TryGetProperty("durationInMillis", out var ms) && ms.TryGetInt64(out var dur)) item.DurationMs = dur;
                    if (a.TryGetProperty("playParams", out var pp))
                    {
                        if (pp.TryGetProperty("catalogId", out var c) && c.ValueKind == JsonValueKind.String) item.CatalogId = c.GetString() ?? "";
                        else if (pp.TryGetProperty("purchasedId", out var p) && p.ValueKind == JsonValueKind.String) item.CatalogId = p.GetString() ?? "";
                    }
                    else if (!item.IsLibrary) { /* not playable here */ }
                    if (!item.IsLibrary) item.CatalogId = id;
                    break;
                case "albums": item.Kind = "album"; item.Subtitle = Str("artistName"); break;
                case "playlists":
                    item.Kind = "playlist"; item.Subtitle = Str("curatorName");
                    item.CanEdit = a.TryGetProperty("canEdit", out var ce) && ce.ValueKind == JsonValueKind.True;
                    break;
                case "artists": item.Kind = "artist"; break;
                case "stations":
                    item.Kind = "station";
                    item.IsLive = a.TryGetProperty("isLive", out var live) && live.ValueKind == JsonValueKind.True;
                    break;
                default: return null;
            }
            if (item.Name.Length == 0) return null;
            return item;
        }

        /// <summary>The API path that lists what is inside an album, playlist, artist or station.</summary>
        public string ChildrenPath(AppleMusicItem item)
        {
            string lib = item.IsLibrary ? "/v1/me/library" : "/v1/catalog/{sf}";
            return item.Kind switch
            {
                "album" => $"{lib}/albums/{Uri.EscapeDataString(item.Id)}/tracks?limit=300",
                "playlist" => $"{lib}/playlists/{Uri.EscapeDataString(item.Id)}/tracks?limit=100",
                "artist" => item.IsLibrary
                    ? $"/v1/me/library/artists/{Uri.EscapeDataString(item.Id)}/albums?limit=100"
                    : $"/v1/catalog/{{sf}}/artists/{Uri.EscapeDataString(item.Id)}/albums?limit=100",
                _ => "",
            };
        }

        /// <summary>The next songs a station plays. Each call gives the next handful.</summary>
        public async Task<List<AppleMusicItem>> StationTracksAsync(AppleMusicItem station, CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            if (station.IsLive) throw new AppleMusicException("Live radio can't be played yet. Stations based on songs and artists can.");
            using var req = Request(HttpMethod.Post, $"{AmpApi}/v1/me/stations/next-tracks/{Uri.EscapeDataString(station.Id)}?limit=10");
            req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var doc = await SendAsync(req, token).ConfigureAwait(false);
            var items = new List<AppleMusicItem>();
            if (doc.RootElement.TryGetProperty("data", out var data))
                foreach (var d in data.EnumerateArray()) Add(items, d);
            return items;
        }

        /// <summary>A catalogue song's lyrics as Apple's TTML, or null when it has none.</summary>
        public async Task<string?> LyricsTtmlAsync(string catalogId, CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            JsonDocument doc;
            try { doc = await GetAsync($"/v1/catalog/{Storefront}/songs/{Uri.EscapeDataString(catalogId)}/lyrics", token).ConfigureAwait(false); }
            catch (AppleMusicException ex) when (ex.NotFound) { return null; }
            using (doc)
            {
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return null;
                foreach (var d in data.EnumerateArray())
                    if (d.TryGetProperty("attributes", out var a) && a.TryGetProperty("ttml", out var t) &&
                        t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                        return t.GetString();
                return null;
            }
        }

        // ---- Favorites and playlists ----

        /// <summary>Song ratings asked for per request; one answer covers 300 in about 0.4s.</summary>
        private const int RatingsPerRequest = 200;

        /// <summary>
        /// Which of these catalogue songs are favorited. Apple keeps a favorite as
        /// a rating of 1 on the catalogue song (library ids answer nothing). The
        /// answer lists only rated songs, so every id asked about and not
        /// returned is not a favorite.
        /// </summary>
        public async Task<(HashSet<string> Favorites, HashSet<string> Answered)> FavoritesAmongAsync(IReadOnlyCollection<string> catalogIds, CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            var favorites = new HashSet<string>(StringComparer.Ordinal);
            var answered = new HashSet<string>(StringComparer.Ordinal);
            var batches = catalogIds.Distinct().Chunk(RatingsPerRequest).ToList();
            using var gate = new SemaphoreSlim(4);
            // Each batch stands alone: one that fails leaves only its own songs
            // unknown (one failure used to leave the whole list unknown, and
            // Favorite missing from every song's menu).
            await Task.WhenAll(batches.Select(async batch =>
            {
                await gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    using var doc = await GetAsync("/v1/me/ratings/songs?ids=" + string.Join(",", batch.Select(Uri.EscapeDataString)), token).ConfigureAwait(false);
                    lock (favorites) answered.UnionWith(batch);
                    if (!doc.RootElement.TryGetProperty("data", out var data)) return;
                    foreach (var d in data.EnumerateArray())
                    {
                        if (!d.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() is not { } sid) continue;
                        if (d.TryGetProperty("attributes", out var a) && a.TryGetProperty("value", out var v) &&
                            v.TryGetInt32(out var value) && value == 1)
                            lock (favorites) favorites.Add(sid);
                    }
                }
                catch (AppleMusicException ex) when (ex.NotFound)
                {
                    lock (favorites) answered.UnionWith(batch);   // none of them rated
                }
                catch (AppleMusicException ex) { Diag.Note(ex); }   // these stay unknown; the next listing asks again
                finally { gate.Release(); }
            })).ConfigureAwait(false);
            return (favorites, answered);
        }

        /// <summary>Favorites a catalogue song, or takes the favorite off.</summary>
        public async Task SetFavoriteAsync(string catalogId, bool favorite, CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            var url = $"{AmpApi}/v1/me/ratings/songs/{Uri.EscapeDataString(catalogId)}";
            using var req = Request(favorite ? HttpMethod.Put : HttpMethod.Delete, url);
            if (favorite)
                req.Content = new StringContent("{\"type\":\"rating\",\"attributes\":{\"value\":1}}", Encoding.UTF8, "application/json");
            using var _ = await SendAsync(req, token).ConfigureAwait(false);
        }

        /// <summary>Every song in one of your playlists, as Apple has it now. Empty for an empty playlist (which Apple answers with 404).</summary>
        public async Task<List<AppleMusicItem>> PlaylistSongsAsync(string playlistId, CancellationToken token)
        {
            try
            {
                return await ListAllAsync($"/v1/me/library/playlists/{Uri.EscapeDataString(playlistId)}/tracks?limit=100", token).ConfigureAwait(false);
            }
            catch (AppleMusicException ex) when (ex.NotFound) { return new List<AppleMusicItem>(); }
        }

        /// <summary>Adds a song to the end of one of your playlists.</summary>
        public async Task AddToPlaylistAsync(string playlistId, AppleMusicItem song, CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            // A library song goes in as itself; a catalogue song (search, an
            // album you don't have) by its catalogue id.
            var (id, type) = song.IsLibrary ? (song.Id, "library-songs") : (song.CatalogId.Length > 0 ? song.CatalogId : song.Id, "songs");
            using var req = Request(HttpMethod.Post, $"{AmpApi}/v1/me/library/playlists/{Uri.EscapeDataString(playlistId)}/tracks");
            req.Content = new StringContent(JsonSerializer.Serialize(new { data = new[] { new { id, type } } }), Encoding.UTF8, "application/json");
            using var _ = await SendAsync(req, token).ConfigureAwait(false);
        }

        // ---- Going to a song's album or artist, and the library (4.1.6) ----

        /// <summary>
        /// The album and the artist a song belongs to: from the library for a
        /// library song (what you have of it), otherwise from the catalogue. Either
        /// may be null. Measured live: a library song answers its own
        /// /albums and /artists; a catalogue song its relationships with include.
        /// </summary>
        public async Task<(AppleMusicItem? Album, AppleMusicItem? Artist)> SongHomeAsync(AppleMusicItem song, CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            AppleMusicItem? album = null, artist = null;
            if (song.IsLibrary)
            {
                var id = Uri.EscapeDataString(song.Id);
                try { album = (await ListAsync($"/v1/me/library/songs/{id}/albums", token, most: 1).ConfigureAwait(false)).FirstOrDefault(); }
                catch (AppleMusicException ex) when (!ex.SignIn) { }
                try { artist = (await ListAsync($"/v1/me/library/songs/{id}/artists", token, most: 1).ConfigureAwait(false)).FirstOrDefault(); }
                catch (AppleMusicException ex) when (!ex.SignIn) { }
                if ((album != null && artist != null) || song.CatalogId.Length == 0) return (album, artist);
            }
            var catalogId = song.CatalogId.Length > 0 ? song.CatalogId : song.Id;
            using var doc = await GetAsync($"/v1/catalog/{Storefront}/songs/{Uri.EscapeDataString(catalogId)}?include=albums,artists", token).ConfigureAwait(false);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0 &&
                data[0].TryGetProperty("relationships", out var rel))
            {
                AppleMusicItem? First(string name) =>
                    rel.TryGetProperty(name, out var r) && r.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Array && d.GetArrayLength() > 0
                        ? Parse(d[0]) : null;
                album ??= First("albums");
                artist ??= First("artists");
            }
            return (album, artist);
        }

        /// <summary>Adds a catalogue song to your library. Apple takes it a moment later (it answers 202).</summary>
        public async Task AddToLibraryAsync(string catalogId, CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            using var req = Request(HttpMethod.Post, $"{AmpApi}/v1/me/library?ids[songs]={Uri.EscapeDataString(catalogId)}");
            using var _ = await SendAsync(req, token).ConfigureAwait(false);
        }

        /// <summary>The library id of a catalogue song you have, or null when it isn't in your library.</summary>
        public async Task<string?> LibraryIdOfAsync(string catalogId, CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            using var doc = await GetAsync($"/v1/catalog/{Storefront}/songs/{Uri.EscapeDataString(catalogId)}?relate=library", token).ConfigureAwait(false);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0 &&
                data[0].TryGetProperty("relationships", out var rel) && rel.TryGetProperty("library", out var lib) &&
                lib.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Array && d.GetArrayLength() > 0 &&
                d[0].TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                return id.GetString();
            return null;
        }

        /// <summary>Takes a song out of your library, by its library id. Its playlists lose it too, as in Apple Music.</summary>
        public async Task RemoveFromLibraryAsync(string libraryId, CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            using var req = Request(HttpMethod.Delete, $"{AmpApi}/v1/me/library/songs/{Uri.EscapeDataString(libraryId)}");
            using var _ = await SendAsync(req, token).ConfigureAwait(false);
        }

        /// <summary>Makes a new playlist in your library holding one song, and returns it.</summary>
        public async Task<AppleMusicItem> CreatePlaylistAsync(string name, AppleMusicItem song, CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            var (id, type) = song.IsLibrary ? (song.Id, "library-songs") : (song.CatalogId.Length > 0 ? song.CatalogId : song.Id, "songs");
            using var req = Request(HttpMethod.Post, $"{AmpApi}/v1/me/library/playlists");
            req.Content = new StringContent(JsonSerializer.Serialize(new
            {
                attributes = new { name },
                relationships = new { tracks = new { data = new[] { new { id, type } } } },
            }), Encoding.UTF8, "application/json");
            using var doc = await SendAsync(req, token).ConfigureAwait(false);
            var made = doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0
                ? Parse(data[0]) : null;
            if (made == null) throw new AppleMusicException("Apple Music didn't say whether the playlist was made. Look in Library, Playlists.");
            made.CanEdit = true;
            return made;
        }

        // ---- Playing ----

        /// <summary>
        /// The developer token for the MusicKit player in the WebView2 host. The
        /// same token this client already scraped to talk to the API, so a sign-in
        /// and a first browse mean it is ready without another round trip.
        /// </summary>
        public async Task<string> DeveloperTokenForPlayerAsync(CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            return _developerToken!;
        }
    }

    internal sealed class AppleMusicException : Exception
    {
        /// <summary>True when setting up again in Preferences is the fix.</summary>
        public bool SignIn { get; }
        /// <summary>Apple answered 404. An empty playlist's tracks answer this too.</summary>
        public bool NotFound { get; init; }
        /// <summary>The status Apple answered with, or 0 when no answer came.</summary>
        public int Status { get; init; }
        public AppleMusicException(string message, bool signIn = false) : base(message) => SignIn = signIn;
    }

    /// <summary>
    /// Whether to ask about an expired Apple Music sign-in: once for each
    /// sign-in, not on every request that fails with it (a library listing
    /// asks Apple sixteen pages at a time). Loading a new cookies file is a new
    /// sign-in, so when that one expires too it is asked about again.
    /// </summary>
    internal sealed class OncePerSignIn
    {
        private readonly object _gate = new();
        private string? _askedAbout;

        /// <summary>True the first time <paramref name="userToken"/> is refused; false after that, and for no sign-in at all.</summary>
        public bool First(string? userToken)
        {
            if (string.IsNullOrEmpty(userToken)) return false;
            lock (_gate)
            {
                if (string.Equals(_askedAbout, userToken, StringComparison.Ordinal)) return false;
                _askedAbout = userToken;
                return true;
            }
        }
    }
}
