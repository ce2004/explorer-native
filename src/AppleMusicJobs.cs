using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ExplorerNative
{
    /// <summary>
    /// The bulk work on an Apple Music library that the web player can't do:
    /// exporting, comparing, copying, duplicates. Each is a command
    /// (ExplorerNative --do apple-...) and a menu item, and both run this.
    /// What is here is the commands and the plans, which are pure; the work
    /// itself is in AppleMusicJobs.Run.cs.
    ///
    /// The rules, which are the owner's: no song may be lost, favorites are never
    /// touched, no playlist is deleted from here, everything that changes
    /// something has --dry-run, writes down what it changes before changing it,
    /// and reads the playlist again afterwards.
    /// </summary>
    internal static partial class AppleMusicJobs
    {
        /// <param name="FileAt">Which of what is given is a file, or -1. The sender makes it a full path.</param>
        internal sealed record Info(string Name, string Usage, string Does, int Least, int Most, int FileAt, bool Changes = false);

        internal static readonly Info[] All =
        {
            new("apple-list-playlists", "[file.csv]", "Apple Music: list your playlists with their ids, song counts and whether they can be edited", 0, 1, 0),
            new("apple-export-playlist", "<playlist> <file.csv>", "Apple Music: write a playlist to a CSV file", 2, 2, 1),
            new("apple-export-library", "<file.csv>", "Apple Music: write every song in your library to a CSV file, newest first", 1, 1, 0),
            new("apple-export-favorites", "<file.csv>", "Apple Music: write your favorite songs to a CSV file", 1, 1, 0),
            new("apple-compare", "<playlist A> <playlist B> <file.csv>", "Apple Music: write the songs in A that are missing from B to a CSV file", 3, 3, 2),
            new("apple-copy-playlist", "<from> <to> [--dry-run] [--skip-maybe]", "Apple Music: add the songs of one playlist that another doesn't have", 2, 2, -1, true),
            new("apple-add-from-file", "<playlist> <file.csv> [--dry-run]", "Apple Music: find the songs listed in a file and add them to a playlist", 2, 2, 1, true),
            new("apple-find-duplicates", "<playlist> <file.csv>", "Apple Music: write a playlist's duplicate songs to a CSV file", 2, 2, 1),
            new("apple-remove-duplicates", "<playlist> [--dry-run]", "Apple Music: take the extra copies of a song out of a playlist, keeping one", 1, 1, -1, true),
            new("apple-swap-videos", "<playlist> [--dry-run]", "Apple Music: change a playlist's music videos for the songs", 1, 1, -1, true),
            new("apple-export-history", "<file.csv>", "Apple Music: write recently played, heavy rotation and every year of Replay to a CSV file", 1, 1, 0),
            new("apple-undo", "[record.csv] [--dry-run]", "Apple Music: undo the last change one of these commands made to a playlist, or the one in a record of changes", 0, 1, 0, true),
        };

        public const string CancelName = "apple-cancel";

        internal static Info? Find(string name) =>
            All.FirstOrDefault(i => string.Equals(i.Name, Commands.IdFor(name), StringComparison.Ordinal));

        /// <param name="Summary">What happened, in sentences: spoken, and printed first.</param>
        /// <param name="Lines">The songs it is about, one to a line: printed only.</param>
        /// <param name="Changes">How many changes were made, or would be.</param>
        internal sealed record Outcome(string Summary, IReadOnlyList<string> Lines, int Changes = 0, bool Failed = false)
        {
            public string Whole => Lines.Count == 0 ? Summary : Summary + Environment.NewLine + string.Join(Environment.NewLine, Lines);
        }

        internal sealed record Asked(Info Job, string[] Given, bool DryRun, bool SkipMaybe);

        /// <summary>
        /// The command line read. A switch that is not known is refused: a
        /// mistyped --dry-run must never turn into the real thing.
        /// </summary>
        internal static Asked Read(string name, IReadOnlyList<string> arguments)
        {
            var job = Find(name) ?? throw new AppleMusicException($"{name} is not an Apple Music command.");
            bool dry = false, skip = false;
            var given = new List<string>();
            foreach (var a in arguments)
            {
                if (!a.StartsWith("--", StringComparison.Ordinal)) { given.Add(a); continue; }
                if (a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase)) dry = true;
                else if (a.Equals("--skip-maybe", StringComparison.OrdinalIgnoreCase) && job.Name == "apple-copy-playlist") skip = true;
                else throw new AppleMusicException($"{a} is not a switch {job.Name} knows, so nothing was done. Use it as: {job.Name} {job.Usage}");
            }
            if (given.Count < job.Least || given.Count > job.Most || given.Any(string.IsNullOrWhiteSpace))
                throw new AppleMusicException($"Use it as: {job.Name} {job.Usage}. Put quotes around names with spaces.");
            return new Asked(job, given.ToArray(), dry, skip);
        }

        /// <summary>
        /// What the sender passes on: the file as a full path, because the
        /// running copy is in another folder, and the rest untouched, because a
        /// playlist may have the name of a folder that is here. Null for any other command.
        /// </summary>
        internal static string[]? ForSending(string name, IReadOnlyList<string> arguments)
        {
            if (Find(name) is not { } job) return null;
            int at = 0;
            return arguments.Select(a =>
            {
                if (a.StartsWith("--", StringComparison.Ordinal) || at++ != job.FileAt || string.IsNullOrWhiteSpace(a)) return a;
                try { return Path.GetFullPath(a); } catch { return a; }
            }).ToArray();
        }

        // ------------------------------------------------ one at a time

        private static readonly object Gate = new();
        private static CancellationTokenSource? _running;

        /// <summary>What is running now ("apple-copy-playlist"), or null. Updates, closing and quitting ask.</summary>
        public static string? Current { get; private set; }

        /// <summary>Stops the job at its next safe place. False when none is running.</summary>
        public static bool Cancel()
        {
            CancellationTokenSource? running;
            lock (Gate) running = _running;
            running?.Cancel();
            return running != null;
        }

        public static async Task<Outcome> RunAsync(string name, IReadOnlyList<string> arguments, Action<string>? progress)
        {
            var asked = Read(name, arguments);
            var client = AppleMusic.ClientForJobs();
            var cts = new CancellationTokenSource();   // cancelled, never disposed
            lock (Gate)
            {
                if (Current != null) throw new AppleMusicException($"{Current} is still running. Wait for it, or stop it with {CancelName}.");
                Current = asked.Job.Name;
                _running = cts;
            }
            // Cancelling throws only while reading; once a change is sent, the job
            // finishes checking it and says itself how far it got.
            try { return await new Run(client, asked, progress ?? (_ => { }), cts.Token).GoAsync().ConfigureAwait(false); }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { return new Outcome("Cancelled. Nothing was changed.", Array.Empty<string>(), Failed: true); }
            finally { lock (Gate) { Current = null; _running = null; } }
        }

        // ------------------------------------------------ plans, pure

        internal static string Songs(int count) => count == 1 ? "1 song" : count.ToString("N0", CultureInfo.InvariantCulture) + " songs";
        private static string Rows(int count) => count == 1 ? "1 row" : count.ToString("N0", CultureInfo.InvariantCulture) + " rows";

        /// <summary>
        /// The playlist a name or an id means. Two of the same name are refused:
        /// the wrong one of them would be changed.
        /// </summary>
        internal static AppleMusicPlaylist Pick(IReadOnlyList<AppleMusicPlaylist> all, string wanted)
        {
            wanted = wanted.Trim();
            if (all.FirstOrDefault(p => p.Id == wanted) is { } byId) return byId;
            var named = all.Where(p => p.Name.Trim() == wanted).ToList();
            if (named.Count == 0) named = all.Where(p => string.Equals(p.Name.Trim(), wanted, StringComparison.OrdinalIgnoreCase)).ToList();
            if (named.Count == 1) return named[0];
            throw new AppleMusicException(named.Count == 0
                ? $"There is no playlist called {wanted}. apple-list-playlists lists them."
                : $"There are {named.Count} playlists called {wanted}. Use an id instead: " + string.Join(", ", named.Select(p => $"{p.Id} ({Songs(p.Songs)})")));
        }

        private static (string, string) TitleAndArtist(AppleMusicTrack t) =>
            (AppleMusicMatching.Fold(t.Title), AppleMusicMatching.Fold(t.Artist));

        /// <summary>The rows of one list whose ids are nowhere in the other, each song once, and the row there that may be the same song.</summary>
        internal static List<(AppleMusicTrack Track, AppleMusicTrack? Maybe)> Missing(IReadOnlyList<AppleMusicTrack> from, IReadOnlyList<AppleMusicTrack> to)
        {
            var there = to.SelectMany(t => t.Keys()).ToHashSet(StringComparer.Ordinal);
            var byTitle = new Dictionary<(string, string), AppleMusicTrack>();
            foreach (var t in to) if (t.Title.Length > 0) byTitle.TryAdd(TitleAndArtist(t), t);
            var missing = new List<(AppleMusicTrack, AppleMusicTrack?)>();
            foreach (var t in from)
            {
                var keys = t.Keys().ToList();
                if (keys.Count == 0 || keys.Any(there.Contains)) continue;
                there.UnionWith(keys);
                missing.Add((t, byTitle.GetValueOrDefault(TitleAndArtist(t))));
            }
            return missing;
        }

        /// <summary>Rows that share an id, in playlist order. Only groups of two or more.</summary>
        internal static List<List<AppleMusicTrack>> ExactDuplicates(IReadOnlyList<AppleMusicTrack> rows)
        {
            // A row can tie two groups together: one shares its library id, another its catalogue id.
            var of = new Dictionary<string, List<AppleMusicTrack>>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var groups = row.Keys().Where(of.ContainsKey).Select(k => of[k]).Distinct().ToList();
                var group = groups.FirstOrDefault() ?? new List<AppleMusicTrack>();
                foreach (var other in groups.Skip(1))
                {
                    group.AddRange(other);
                    foreach (var k in other.SelectMany(r => r.Keys())) of[k] = group;
                }
                group.Add(row);
                foreach (var k in row.Keys()) of[k] = group;
            }
            return of.Values.Distinct().Where(g => g.Count > 1)
                .Select(g => g.OrderBy(r => r.Position).ToList()).OrderBy(g => g[0].Position).ToList();
        }

        /// <summary>Rows of the same title and artist whose ids differ: one row for each id.</summary>
        internal static List<List<AppleMusicTrack>> PossibleDuplicates(IReadOnlyList<AppleMusicTrack> rows)
        {
            var extra = ExactDuplicates(rows).SelectMany(g => g.Skip(1)).ToHashSet();
            return rows.Where(r => r.Title.Length > 0 && !extra.Contains(r)).GroupBy(TitleAndArtist)
                .Where(g => g.Count() > 1).Select(g => g.ToList()).ToList();
        }

        /// <summary>
        /// The playlist as it should read once the last row of each of these ids
        /// has gone. Null when that would leave a song with no row at all,
        /// unless it is one of those meant to go (a video whose song is in).
        /// </summary>
        internal static List<AppleMusicTrack>? Without(IReadOnlyList<AppleMusicTrack> rows, IEnumerable<string> libraryIds, ISet<string> mayGo)
        {
            var left = rows.ToList();
            foreach (var id in libraryIds)
            {
                int at = left.FindLastIndex(r => r.LibraryId == id);
                if (at < 0) return null;
                var gone = left[at];
                left.RemoveAt(at);
                if (!mayGo.Contains(id) && !left.Any(r => r.Keys().Intersect(gone.Keys()).Any())) return null;
            }
            return left;
        }

        // ------------------------------------------------ files

        private static readonly string[] TrackColumns =
            { "position", "title", "artist", "album", "duration", "library song id", "catalog id", "music video", "favorited", "date added" };

        private static string Number(int n) => n.ToString(CultureInfo.InvariantCulture);

        private static string Length(long ms) => ms <= 0 ? "" : $"{ms / 60000}:{ms / 1000 % 60:00}";

        private static string[] Row(AppleMusicTrack t) => new[]
        {
            t.Position > 0 ? Number(t.Position) : "", t.Title, t.Artist, t.Album, Length(t.DurationMs), t.LibraryId, t.CatalogId,
            t.IsVideo ? "yes" : "no", t.Favorited switch { true => "yes", false => "no", _ => "" }, t.DateAdded,
        };

        /// <summary>One song of a file given to apple-add-from-file.</summary>
        internal sealed record Wanted(int Line, string Title, string Artist, string Album, long DurationMs, string Isrc, string CatalogId, string LibraryId, bool IsVideo);

        /// <summary>
        /// The songs in a file: ours, Spotify's (Exportify), or anything with
        /// title and artist columns or catalogue ids, in any order.
        /// </summary>
        internal static List<Wanted> ReadWanted(string text)
        {
            var lines = new List<int>();
            var rows = Csv.Parse(text, lines);
            if (rows.Count == 0) throw new AppleMusicException("The file is empty.");
            var head = rows[0].Select(AppleMusicMatching.Fold).ToList();
            int Column(params string[] names) => names.Select(n => head.IndexOf(n)).FirstOrDefault(i => i >= 0, -1);
            int title = Column("title", "track name", "song", "song name", "song title", "name", "track"),
                artist = Column("artist", "artists", "artist name s", "artist names", "artist name"),
                album = Column("album", "album name"), duration = Column("duration", "duration ms", "track duration ms", "length"), isrc = Column("isrc"),
                catalog = Column("catalog id", "catalogue id", "catalog ids", "catalogid", "apple id", "apple music id"),
                library = Column("library song id", "library id"), video = Column("music video");
            if (catalog < 0 && library < 0 && isrc < 0 && (title < 0 || artist < 0))
                throw new AppleMusicException("The file needs a first line naming its columns: title and artist, or catalog id.");

            var wanted = new List<Wanted>();
            for (int i = 1; i < rows.Count; i++)
            {
                string At(int column) => column >= 0 && column < rows[i].Length ? rows[i][column].Trim() : "";
                wanted.Add(new Wanted(lines[i], At(title), At(artist), At(album), Milliseconds(At(duration)), At(isrc), At(catalog),
                    At(library).StartsWith("i.", StringComparison.Ordinal) ? At(library) : "", At(video).Equals("yes", StringComparison.OrdinalIgnoreCase)));
            }
            if (wanted.Count == 0) throw new AppleMusicException("The file has no songs in it.");
            return wanted;
        }

        /// <summary>"3:05", seconds, or thousandths of a second.</summary>
        private static long Milliseconds(string length)
        {
            var parts = length.Split(':');
            if (parts.Length is 2 or 3 && parts.All(p => int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
                return parts.Aggregate(0L, (sum, p) => sum * 60 + int.Parse(p, CultureInfo.InvariantCulture)) * 1000;
            return long.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? (n < 10_000 ? n * 1000 : n) : 0;
        }

        /// <summary>Where each change is written down.</summary>
        internal static string ChangesFolder => Path.Combine(Settings.AppDataDir, "Apple Music changes");

        /// <summary>The end of a record's name once it has been undone.</summary>
        private const string UndoneEnd = " (undone).csv";

        /// <summary>The newest record of a change not undone yet, or null. An undo is not itself undone unless its record is named.</summary>
        internal static string? LastRecord() =>
            !Directory.Exists(ChangesFolder) ? null
            : Directory.EnumerateFiles(ChangesFolder, "*.csv").Where(f =>
                    JobOf(f) is var job && job.StartsWith("apple-", StringComparison.Ordinal) && job != "apple-undo" && !f.EndsWith(UndoneEnd, StringComparison.OrdinalIgnoreCase))
                .MaxBy(f => Path.GetFileName(f), StringComparer.Ordinal);

        /// <summary>What a record is of: the third word of its name, after the date and the time. The playlist's own name follows, and can say anything.</summary>
        private static string JobOf(string record) => Path.GetFileName(record).Split(' ', 4) is { Length: 4 } words ? words[2] : "";

        /// <summary>
        /// What a record of changes says was really done: the rows that went in
        /// and stayed, and the rows that came out and were not put back.
        /// </summary>
        internal static (string PlaylistId, List<AppleMusicTrack> In, List<AppleMusicTrack> Out) ReadRecord(string text)
        {
            var rows = Csv.Parse(text);
            if (rows.Count < 2 || rows[0].Length < 2 + TrackColumns.Length || rows[0][0] != "change" || rows[0][1] != "playlist id")
                throw new AppleMusicException("That file isn't a record of changes. To add the songs in a list to a playlist, use apple-add-from-file.");
            List<AppleMusicTrack> added = new(), removed = new();
            foreach (var r in rows.Skip(1))
            {
                if (r.Length < 2 + TrackColumns.Length || r[1] != rows[1][1]) throw new AppleMusicException("The record of changes is damaged, so nothing was done.");
                var t = new AppleMusicTrack { Title = r[3], Artist = r[4], Album = r[5], LibraryId = r[7], CatalogId = r[8], IsVideo = r[9] == "yes" };
                switch (r[0])
                {
                    case "add": added.Add(t); break;
                    case "remove": removed.Add(t); break;
                    case "not added": TakeBack(added, t); break;
                    case "not removed" or "put back": TakeBack(removed, t); break;
                    default: throw new AppleMusicException("The record of changes is damaged, so nothing was done.");
                }
            }
            return (rows[1][1], added, removed);

            static void TakeBack(List<AppleMusicTrack> from, AppleMusicTrack t)
            {
                int at = from.FindLastIndex(x => x.LibraryId == t.LibraryId && x.CatalogId == t.CatalogId);
                if (at >= 0) from.RemoveAt(at);
            }
        }

        /// <summary>A playlist's name as part of a file name.</summary>
        internal static string FileName(string name)
        {
            var safe = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim(' ', '.');
            return safe.Length > 60 ? safe[..60] : safe;
        }

        /// <summary>Waits between one look at a changed playlist and the next: Apple's listing lags a change by seconds.</summary>
        internal static readonly int[] LookAgain = { 1500, 2000, 3000, 5000, 8000, 10000, 15000 };
    }
}
