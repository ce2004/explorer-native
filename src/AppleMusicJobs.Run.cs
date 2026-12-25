using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ExplorerNative
{
    internal static partial class AppleMusicJobs
    {
        /// <summary>One job, from reading to reporting.</summary>
        private sealed class Run
        {
            private readonly AppleMusicClient _client;
            private readonly Asked _asked;
            private readonly Action<string> _progress;
            private readonly CancellationToken _token;
            private string? _log;

            public Run(AppleMusicClient client, Asked asked, Action<string> progress, CancellationToken token) =>
                (_client, _asked, _progress, _token) = (client, asked, progress, token);

            private string Given(int at) => _asked.Given[at];
            private string DryWords => _asked.DryRun ? "Dry run, nothing was changed. " : "";

            /// <summary>Whatever stops a job that has begun changing things, where its record is gets said.</summary>
            public async Task<Outcome> GoAsync()
            {
                try { return await WorkAsync().ConfigureAwait(false); }
                catch (AppleMusicException ex) when (_log != null)
                {
                    throw new AppleMusicException(ex.Message + LogSentence, ex.SignIn) { NotFound = ex.NotFound, Status = ex.Status };
                }
            }

            private Task<Outcome> WorkAsync() => _asked.Job.Name switch
            {
                "apple-list-playlists" => ListPlaylistsAsync(),
                "apple-export-playlist" => ExportPlaylistAsync(),
                "apple-export-library" => ExportLibraryAsync(),
                "apple-export-favorites" => ExportFavoritesAsync(),
                "apple-compare" => CompareAsync(),
                "apple-copy-playlist" => CopyAsync(),
                "apple-add-from-file" => AddFromFileAsync(),
                "apple-find-duplicates" => FindDuplicatesAsync(),
                "apple-remove-duplicates" => RemoveDuplicatesAsync(),
                "apple-swap-videos" => SwapVideosAsync(),
                "apple-export-history" => HistoryAsync(),
                "apple-undo" => UndoAsync(),
                _ => throw new AppleMusicException($"{_asked.Job.Name} is not an Apple Music command."),
            };

            // ------------------------------------------------ reading

            private async Task<AppleMusicPlaylist> PlaylistAsync(string wanted) =>
                Pick(await _client.PlaylistsAsync(_token).ConfigureAwait(false), wanted);

            private static void MustEdit(AppleMusicPlaylist p)
            {
                if (!p.CanEdit) throw new AppleMusicException($"{p.Name} can't be changed: Apple doesn't let it be edited. Nothing was done.");
            }

            private Task<List<AppleMusicTrack>> ReadAsync(AppleMusicPlaylist p) =>
                _client.PlaylistTracksAsync(p.Id, (done, total) => _progress($"Reading {p.Name}: {done} of {total}"), _token);

            private static Outcome Wrote(string summary, string file, int count = 0) =>
                new($"{summary} Written to {file}.", Array.Empty<string>(), count);

            private async Task<Outcome> ListPlaylistsAsync()
            {
                var all = await _client.PlaylistsAsync(_token).ConfigureAwait(false);
                var rows = all.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Select(p => new[] { p.Name, p.Id, p.Songs < 0 ? "" : Number(p.Songs), p.CanEdit ? "yes" : "no" })
                    .Prepend(new[] { "name", "id", "songs", "can be edited" }).ToList();
                var summary = all.Count == 1 ? "1 playlist." : $"{all.Count} playlists.";
                if (_asked.Given.Length == 0) return new Outcome(summary, rows.Select(Csv.Line).ToList());
                Csv.Write(Given(0), rows);
                return Wrote(summary, Given(0));
            }

            private static Outcome Export(string name, List<AppleMusicTrack> tracks, string file)
            {
                Csv.Write(file, tracks.Select(Row).Prepend(TrackColumns));
                int videos = tracks.Count(t => t.IsVideo);
                return Wrote($"{name}: {Rows(tracks.Count)}{(videos > 0 ? $", {(videos == 1 ? "1 of them a music video" : videos + " of them music videos")}" : "")}.", file, tracks.Count);
            }

            private async Task<Outcome> ExportPlaylistAsync()
            {
                var p = await PlaylistAsync(Given(0)).ConfigureAwait(false);
                return Export(p.Name, await ReadAsync(p).ConfigureAwait(false), Given(1));
            }

            private async Task<Outcome> ExportLibraryAsync()
            {
                // Newest first: songs carry no date, so that order is all Apple says about when.
                var songs = await _client.TracksAsync("/v1/me/library/songs?sort=-dateAdded",
                    (done, total) => _progress($"Reading your library: {done} of {total}"), _token).ConfigureAwait(false);
                var videos = await _client.TracksAsync("/v1/me/library/music-videos", null, _token).ConfigureAwait(false);
                foreach (var v in videos) v.Position += songs.Count;
                return Export("Your library", songs.Concat(videos).ToList(), Given(0));
            }

            private async Task<Outcome> ExportFavoritesAsync()
            {
                var p = (await _client.PlaylistsAsync(_token).ConfigureAwait(false)).FirstOrDefault(p => p.IsFavorites)
                    ?? throw new AppleMusicException("Apple Music has no Favorite Songs playlist for this account. It makes one when the first song is favorited.");
                return Export(p.Name, await ReadAsync(p).ConfigureAwait(false), Given(0));
            }

            private async Task<Outcome> CompareAsync()
            {
                var all = await _client.PlaylistsAsync(_token).ConfigureAwait(false);
                AppleMusicPlaylist a = Pick(all, Given(0)), b = Pick(all, Given(1));
                var missing = Missing(await ReadAsync(a).ConfigureAwait(false), await ReadAsync(b).ConfigureAwait(false));
                var sure = missing.Where(m => m.Maybe == null).ToList();
                var maybe = missing.Where(m => m.Maybe != null).ToList();
                Csv.Write(Given(2), sure.Select(m => Row(m.Track).Prepend("missing").Concat(new[] { "", "", "", "" }).ToArray())
                    .Concat(maybe.Select(m => Row(m.Track).Prepend("maybe the same")
                        .Concat(new[] { Number(m.Maybe!.Position), m.Maybe.Album, m.Maybe.LibraryId, m.Maybe.CatalogId }).ToArray()))
                    .Prepend(TrackColumns.Prepend("status")
                        .Concat(new[] { "other position", "other album", "other library song id", "other catalog id" }).ToArray()));
                return Wrote($"{Songs(sure.Count)} in {a.Name} {(sure.Count == 1 ? "is" : "are")} missing from {b.Name}. " +
                    $"{maybe.Count} more may be there already under another id.", Given(2), missing.Count);
            }

            private async Task<Outcome> FindDuplicatesAsync()
            {
                var p = await PlaylistAsync(Given(0)).ConfigureAwait(false);
                var rows = await ReadAsync(p).ConfigureAwait(false);
                List<List<AppleMusicTrack>> exact = ExactDuplicates(rows), possible = PossibleDuplicates(rows);
                int group = 0;
                List<string[]> Lines(string kind, List<List<AppleMusicTrack>> groups) => groups.SelectMany(g =>
                {
                    var number = Number(++group);
                    return g.Select(t => Row(t).Prepend(number).Prepend(kind).ToArray());
                }).ToList();
                var lines = Lines("exact", exact);
                lines.AddRange(Lines("possible", possible));
                Csv.Write(Given(1), lines.Prepend(TrackColumns.Prepend("group").Prepend("kind").ToArray()));
                int extra = exact.Sum(g => g.Count - 1);
                return Wrote($"{p.Name}: {Songs(exact.Count)} with exact duplicates, {Rows(extra)} more than needed. " +
                    $"{possible.Count} possible duplicates, same title and artist under different ids.", Given(1), extra);
            }

            private async Task<Outcome> HistoryAsync()
            {
                var heard = await _client.HistoryAsync(_progress, _token).ConfigureAwait(false);
                Csv.Write(Given(0), heard.Select(h => new[]
                {
                    h.Section, h.Period, Number(h.Rank), h.Kind, h.Title, h.Artist, h.Album,
                    h.Plays?.ToString() ?? "", h.Minutes?.ToString() ?? "", h.FirstPlayed, h.LastPlayed, h.CatalogId,
                }).Prepend(new[] { "section", "year", "rank", "kind", "title", "artist", "album", "play count", "minutes", "first played", "last played", "id" }));
                var years = heard.Where(h => h.Section == "Replay total").Select(h => h.Period).ToList();
                return Wrote($"{heard.Count(h => h.Section == "Recently played")} recently played, {heard.Count(h => h.Section == "Heavy rotation")} in heavy rotation, " +
                    (years.Count == 0 ? "and no Replay for this account." : $"and Replay for {string.Join(", ", years)}."), Given(0), heard.Count);
            }

            // ------------------------------------------------ changing, the parts

            /// <summary>Written before each request goes, so it is there whatever happens next.</summary>
            private void Log(string what, AppleMusicPlaylist p, IEnumerable<AppleMusicTrack> tracks)
            {
                try
                {
                    bool fresh = _log == null;
                    if (fresh) Directory.CreateDirectory(ChangesFolder);
                    var file = _log ?? Path.Combine(ChangesFolder, $"{DateTime.Now:yyyy-MM-dd HH-mm-ss-fff} {_asked.Job.Name} {FileName(p.Name)}.csv");
                    // A playlist called "Mix (undone)" is not a change already undone.
                    if (file.EndsWith(UndoneEnd, StringComparison.OrdinalIgnoreCase)) file = file[..^4] + "_.csv";
                    var lines = tracks.Select(t => Csv.Line(Row(t).Prepend(p.Id).Prepend(what)));
                    if (fresh) lines = lines.Prepend(Csv.Line(TrackColumns.Prepend("playlist id").Prepend("change")));
                    File.AppendAllLines(file, lines, new UTF8Encoding(fresh));
                    _log = file;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new AppleMusicException("The record of changes couldn't be written, so nothing more was changed. " + ex.Message);
                }
            }

            private string LogSentence => _log == null ? "" : $" The record of changes is {_log}.";

            /// <summary>One job on a playlist at a time, and not while the menu's Add to playlist is adding to it.</summary>
            private async Task<Outcome> AloneAsync(AppleMusicPlaylist p, Func<Task<Outcome>> work)
            {
                var gate = AppleMusic.GateFor(p.Id);
                await gate.WaitAsync(_token).ConfigureAwait(false);
                try { return await work().ConfigureAwait(false); }
                finally { gate.Release(); if (_log != null) AppleMusic.ForgetPlaylist(p.Id); }
            }

            /// <summary>Reads the playlist until it is as expected or the waits run out. Never cancelled: a change is always checked.</summary>
            private async Task<(List<AppleMusicTrack> Rows, bool AsExpected)> LookAsync(AppleMusicPlaylist p, Func<List<AppleMusicTrack>, bool> expected)
            {
                List<AppleMusicTrack>? last = null;
                AppleMusicException? failed = null;
                foreach (int wait in LookAgain)
                {
                    await AppleMusicClient.Pause(wait, CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        last = await _client.PlaylistTracksAsync(p.Id, null, CancellationToken.None).ConfigureAwait(false);
                        failed = null;
                    }
                    catch (AppleMusicException ex)
                    {
                        failed = ex;
                        if (ex.SignIn) break;   // it won't mend by waiting
                        continue;
                    }
                    if (expected(last)) return (last, true);
                }
                if (last == null || failed != null)
                    throw new AppleMusicException($"{p.Name} was changed but couldn't be read again to check. {failed?.Message}", failed?.SignIn ?? false);
                return (last, false);
            }

            /// <summary>Rows that were there and are not any more, counted by library id.</summary>
            private static List<AppleMusicTrack> Lost(IEnumerable<AppleMusicTrack> before, IEnumerable<AppleMusicTrack> after)
            {
                var left = after.GroupBy(t => t.LibraryId).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
                var lost = new List<AppleMusicTrack>();
                foreach (var t in before)
                {
                    int n = left.GetValueOrDefault(t.LibraryId);
                    if (n <= 0) lost.Add(t);
                    else left[t.LibraryId] = n - 1;
                }
                return lost;
            }

            private sealed record Added(List<AppleMusicTrack> After, List<AppleMusicTrack> In, List<(AppleMusicTrack Track, string Why)> Failed, string Trouble);

            /// <summary>
            /// Adds songs in batches, then reads the playlist to see which are
            /// really in it: Apple has answered "done" to adds it ignored. A
            /// batch that failed is looked for first, and only what is not there
            /// is tried again, one song at a time.
            /// </summary>
            private async Task<Added> AddAsync(AppleMusicPlaylist p, List<AppleMusicTrack> before, List<AppleMusicTrack> plan)
            {
                const string stopped = "Cancelled before the rest were added.";
                var sent = new List<AppleMusicTrack>();
                var refused = new Dictionary<AppleMusicTrack, string>();
                string trouble = "";
                foreach (var batch in plan.Chunk(AppleMusicClient.AddAtOnce))
                {
                    if (_token.IsCancellationRequested) { trouble = stopped; break; }
                    _progress($"Adding to {p.Name}: {sent.Count} of {plan.Count}");
                    Log("add", p, batch);
                    sent.AddRange(batch);
                    try { await _client.AddTracksAsync(p.Id, batch, CancellationToken.None).ConfigureAwait(false); }
                    catch (AppleMusicException ex)
                    {
                        foreach (var t in batch) refused[t] = ex.Message;
                        if (ex.SignIn) { trouble = ex.Message; break; }
                    }
                }
                if (sent.Count == 0) return new Added(before, new(), new(), trouble);

                _progress($"Checking {p.Name}");
                var (after, _) = await LookAsync(p, rows => rows.Count >= before.Count + sent.Count).ConfigureAwait(false);
                var not = NotIn(after);
                var again = not.Where(refused.ContainsKey).ToList();
                if (again.Count > 0 && trouble.Length == 0)
                {
                    int tried = 0, taken = 0;
                    foreach (var t in again)
                    {
                        if (_token.IsCancellationRequested) { trouble = stopped; break; }
                        _progress($"Adding one at a time: {tried++} of {again.Count}");
                        try { await _client.AddTracksAsync(p.Id, new[] { t }, CancellationToken.None).ConfigureAwait(false); taken++; }
                        catch (AppleMusicException ex)
                        {
                            refused[t] = ex.Message;
                            if (ex.SignIn) { trouble = ex.Message; break; }
                        }
                    }
                    if (taken > 0)
                    {
                        int expected = after.Count + taken;
                        (after, _) = await LookAsync(p, rows => rows.Count >= expected).ConfigureAwait(false);
                    }
                    not = NotIn(after);
                }
                if (not.Count > 0) Log("not added", p, not);   // for apple-undo
                return new Added(after, sent.Except(not).ToList(),
                    not.Select(t => (t, refused.GetValueOrDefault(t) ?? "Apple Music took it, but it isn't in the playlist.")).ToList(), trouble);

                List<AppleMusicTrack> NotIn(List<AppleMusicTrack> rows)
                {
                    // Each needs a new row of its own. Undo puts a copy back beside a twin
                    // that never left, and the twin is no sign that the copy went in.
                    var byKey = new Dictionary<string, Queue<AppleMusicTrack>>(StringComparer.Ordinal);
                    var byTitle = new Dictionary<(string, string), Queue<AppleMusicTrack>>();
                    foreach (var row in Lost(rows, before))
                    {
                        foreach (var key in row.Keys()) Put(byKey, key, row);
                        Put(byTitle, TitleAndArtist(row), row);
                    }
                    var used = new HashSet<AppleMusicTrack>();
                    // Apple may file a catalogue song under another of its ids: then its title is new.
                    return sent.Where(t => !t.Keys().Any(key => Take(byKey.GetValueOrDefault(key))) &&
                        !(t.LibraryId.Length == 0 && Take(byTitle.GetValueOrDefault(TitleAndArtist(t))))).ToList();

                    static void Put<T>(Dictionary<T, Queue<AppleMusicTrack>> under, T key, AppleMusicTrack row) where T : notnull
                    {
                        if (!under.TryGetValue(key, out var queue)) under[key] = queue = new();
                        queue.Enqueue(row);
                    }

                    bool Take(Queue<AppleMusicTrack>? from)
                    {
                        while (from is { Count: > 0 }) if (used.Add(from.Dequeue())) return true;
                        return false;
                    }
                }
            }

            /// <summary>The counts every adding job ends with, and whether anything that was there has gone.</summary>
            private Outcome AddOutcome(string what, AppleMusicPlaylist p, List<AppleMusicTrack> before, Added added, IEnumerable<string> lines)
            {
                var lost = Lost(before, added.After);
                var said = $"{what} Before: {Rows(before.Count)}. Added: {added.In.Count}. After: {Rows(added.After.Count)}. Failed: {added.Failed.Count}.";
                if (added.Trouble.Length > 0) said += " " + added.Trouble;
                if (lost.Count > 0) said += $" Warning: {Rows(lost.Count)} that {p.Name} had before can't be found in it now.";
                return new Outcome(said + LogSentence,
                    added.Failed.Select(f => $"Failed: {f.Track.Spoken}. {f.Why}").Concat(lost.Select(t => "Gone: " + t.Spoken)).Concat(lines).ToList(),
                    added.In.Count, added.Failed.Count > 0 || lost.Count > 0 || added.Trouble.Length > 0);
            }

            private sealed record Removed(List<AppleMusicTrack> After, int Count, List<AppleMusicTrack> Gone, string Trouble);

            /// <summary>
            /// Takes rows out, the last copy of each id first, a few at a time,
            /// and checks the whole playlist, row for row, after every request.
            /// The first request takes one row only. Anything unexpected stops
            /// it, and a song found to have lost its last row is put back.
            /// Nothing is ever sent twice: that would take the copy that stays.
            /// </summary>
            private async Task<Removed> RemoveAsync(AppleMusicPlaylist p, List<AppleMusicTrack> now, List<AppleMusicTrack> extra, ISet<string> mayGo)
            {
                var original = now;
                var waiting = extra.OrderByDescending(t => t.Position).ToList();
                int removed = 0;
                string trouble = "";
                while (waiting.Count > 0)
                {
                    if (_token.IsCancellationRequested) { trouble = "Cancelled before the rest were removed."; break; }
                    bool videos = waiting[0].IsVideo;
                    var batch = waiting.Where(t => t.IsVideo == videos).DistinctBy(t => t.LibraryId).Take(removed == 0 ? 1 : 25).ToList();
                    var ids = batch.Select(t => t.LibraryId).ToList();
                    if (Without(now, ids, mayGo) is not { } expected)
                    {
                        trouble = "Stopped, because the next row to remove was the only one left of its song.";
                        break;
                    }
                    _progress($"Removing from {p.Name}: {removed} of {extra.Count}");
                    Log("remove", p, batch);
                    string failure = "";
                    try { await _client.RemoveLastCopiesAsync(p.Id, ids, videos, CancellationToken.None).ConfigureAwait(false); }
                    catch (AppleMusicException ex)
                    {
                        if (ex.SignIn) { trouble = ex.Message; Log("not removed", p, batch); break; }
                        failure = ex.Message;
                    }

                    var order = expected.Select(t => t.LibraryId).ToList();
                    var (after, ok) = await LookAsync(p, rows => rows.Select(t => t.LibraryId).SequenceEqual(order)).ConfigureAwait(false);
                    removed += Math.Max(0, now.Count - after.Count);
                    if (!ok && batch.Where(t => after.Count(r => r.LibraryId == t.LibraryId) >= now.Count(r => r.LibraryId == t.LibraryId)).ToList() is { Count: > 0 } still)
                        Log("not removed", p, still);   // for apple-undo
                    now = after;
                    if (!ok)
                    {
                        trouble = $"Stopped, because {p.Name} did not read as expected after the last step. " +
                            (failure.Length > 0 ? failure : "It may have been changed on another device.");
                        break;
                    }
                    waiting = waiting.Except(batch).ToList();
                }

                // Every song still there at least once, or put back.
                var gone = Absent(now);
                if (gone.Count > 0)
                {
                    Log("put back", p, gone);
                    try
                    {
                        await _client.AddTracksAsync(p.Id, gone, CancellationToken.None).ConfigureAwait(false);
                        int want = now.Count + gone.Count;
                        (now, _) = await LookAsync(p, rows => rows.Count >= want).ConfigureAwait(false);
                    }
                    catch (AppleMusicException ex) { trouble += " " + ex.Message; }
                    trouble += $" {Songs(gone.Count)} had no copy left, and {gone.Count - Absent(now).Count} of them went back in at the end.";
                }
                return new Removed(now, removed, Absent(now), trouble.Trim());

                List<AppleMusicTrack> Absent(List<AppleMusicTrack> rows)
                {
                    var keys = rows.SelectMany(t => t.Keys()).ToHashSet(StringComparer.Ordinal);
                    return original.Where(t => !mayGo.Contains(t.LibraryId) && !t.Keys().Any(keys.Contains)).DistinctBy(t => t.LibraryId).ToList();
                }
            }

            // ------------------------------------------------ changing, the jobs

            private async Task<Outcome> CopyAsync()
            {
                var all = await _client.PlaylistsAsync(_token).ConfigureAwait(false);
                AppleMusicPlaylist from = Pick(all, Given(0)), to = Pick(all, Given(1));
                if (from.Id == to.Id) throw new AppleMusicException("Those are the same playlist.");
                MustEdit(to);
                return await AloneAsync(to, async () =>
                {
                    var source = await ReadAsync(from).ConfigureAwait(false);
                    var before = await ReadAsync(to).ConfigureAwait(false);
                    var missing = Missing(source, before);
                    var maybe = missing.Where(m => m.Maybe != null).Select(m => m.Track).ToHashSet();
                    var plan = missing.Select(m => m.Track).Where(t => !_asked.SkipMaybe || !maybe.Contains(t)).ToList();
                    var note = maybe.Count == 0 ? ""
                        : $" {maybe.Count} of those missing may be there already under another id{(_asked.SkipMaybe ? ", and were left out" : "")}.";
                    string Line(string verb, AppleMusicTrack t) => $"{verb}: {t.Spoken}{(maybe.Contains(t) ? " (maybe there already under another id)" : "")}";
                    var skipped = _asked.SkipMaybe ? maybe.Select(t => Line("Left out", t)).ToList() : new List<string>();
                    if (_asked.DryRun || plan.Count == 0)
                        return new Outcome($"{DryWords}{Songs(plan.Count)} from {from.Name} {(_asked.DryRun ? "would be" : "needed to be")} added to {to.Name}, which has {Rows(before.Count)}.{note}",
                            plan.Select(t => Line("Would add", t)).Concat(skipped).ToList(), plan.Count);
                    var added = await AddAsync(to, before, plan).ConfigureAwait(false);
                    return AddOutcome($"Copied {from.Name} to {to.Name}.{note}", to, before, added, added.In.Select(t => Line("Added", t)).Concat(skipped));
                }).ConfigureAwait(false);
            }

            private async Task<Outcome> AddFromFileAsync()
            {
                string file = Given(1), text;
                try { text = await File.ReadAllTextAsync(file, _token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new AppleMusicException($"{file} couldn't be read. {ex.Message}"); }
                var wanted = ReadWanted(text);
                var p = await PlaylistAsync(Given(0)).ConfigureAwait(false);
                MustEdit(p);
                return await AloneAsync(p, async () =>
                {
                    var before = await ReadAsync(p).ConfigureAwait(false);
                    var found = await LookUpAllAsync(wanted, before).ConfigureAwait(false);

                    var seen = before.SelectMany(t => t.Keys()).ToHashSet(StringComparer.Ordinal);
                    var planned = new HashSet<string>(StringComparer.Ordinal);
                    var plan = new List<Found>();
                    foreach (var f in found)
                    {
                        if (f.Match is not { } t) continue;
                        if (t.Keys().Any(seen.Contains)) f.Status = "already there";
                        else if (t.Keys().Any(planned.Contains)) f.Status = "repeated in the file";
                        else { plan.Add(f); planned.UnionWith(t.Keys()); f.Status = "would add"; }
                    }

                    Added? added = null;
                    string trouble = "";
                    if (!_asked.DryRun && plan.Count > 0)
                    {
                        added = await AddAsync(p, before, plan.Select(f => f.Match!).ToList()).ConfigureAwait(false);
                        foreach (var f in plan)
                        {
                            f.Status = added.In.Contains(f.Match!) ? "added" : "not added";
                            if (f.Status != "added") f.Note = added.Failed.FirstOrDefault(x => x.Track == f.Match).Why ?? added.Trouble;
                        }
                    }

                    var report = FreeName(Path.Combine(Path.GetDirectoryName(file) ?? "", Path.GetFileNameWithoutExtension(file) + (_asked.DryRun ? " dry run report" : " report")));
                    try
                    {
                        Csv.Write(report, found.Select(f => new[]
                        {
                            Number(f.Wanted.Line), f.Status, f.Wanted.Title, f.Wanted.Artist,
                            f.Match?.Title ?? "", f.Match?.Artist ?? "", f.Match?.Album ?? "", f.Match?.CatalogId ?? "", f.Note,
                        }).Prepend(new[] { "line", "status", "title", "artist", "matched title", "matched artist", "matched album", "catalog id", "note" }));
                    }
                    catch (AppleMusicException ex) { trouble = ex.Message; }   // the songs are in; that is still said

                    int Count(string status) => found.Count(f => f.Status == status);
                    int repeated = Count("repeated in the file");
                    var counts = $"{plan.Count} {(_asked.DryRun ? "would be added" : "to add")}, {Count("already there")} already there, {Count("not found")} not found, " +
                        $"{Count("more than one possible match")} with more than one possible match{(repeated > 0 ? $", {repeated} repeated in the file" : "")}.";
                    var where = trouble.Length > 0 ? " " + trouble : $" The report is {report}.";
                    var outcome = added == null
                        ? new Outcome($"{DryWords}{Songs(wanted.Count)} listed for {p.Name}, which has {Rows(before.Count)}: {counts}",
                            plan.Select(f => "Would add: " + f.Match!.Spoken).ToList(), plan.Count)
                        : AddOutcome($"{Songs(wanted.Count)} listed for {p.Name}: {counts}", p, before, added, added.In.Select(t => "Added: " + t.Spoken));
                    return outcome with { Summary = outcome.Summary + where, Failed = outcome.Failed || trouble.Length > 0 };
                }).ConfigureAwait(false);
            }

            /// <summary>A line of the file, and what it turned out to be.</summary>
            private sealed class Found
            {
                public required Wanted Wanted;
                public AppleMusicTrack? Match;
                public string Status = "";
                public string Note = "";
            }

            private async Task<List<Found>> LookUpAllAsync(List<Wanted> wanted, List<AppleMusicTrack> there)
            {
                Task<Dictionary<string, AppleMusicTrack>> ById(bool videos) => _client.CatalogTracksAsync(
                    wanted.Where(w => w.CatalogId.Length > 0 && w.IsVideo == videos).Select(w => w.CatalogId), videos, _token);
                var songs = await ById(false).ConfigureAwait(false);
                var videos = await ById(true).ConfigureAwait(false);
                var titles = there.Where(t => !t.IsVideo).ToLookup(t => AppleMusicMatching.Title(t.Title));
                var catalog = there.Where(t => t.CatalogId.Length > 0).ToLookup(t => t.CatalogId);

                var found = wanted.Select(w => new Found { Wanted = w }).ToList();
                int looked = 0;
                using var four = new SemaphoreSlim(4);
                await Task.WhenAll(found.Select(async f =>
                {
                    await four.WaitAsync(_token).ConfigureAwait(false);
                    try { await LookUpAsync(f).ConfigureAwait(false); }
                    finally { four.Release(); }
                    _progress($"Looking up songs: {Interlocked.Increment(ref looked)} of {wanted.Count}");
                })).ConfigureAwait(false);
                return found;

                async Task LookUpAsync(Found f)
                {
                    var w = f.Wanted;
                    if (w.CatalogId.Length > 0)
                    {
                        f.Match = (w.IsVideo ? videos : songs).GetValueOrDefault(w.CatalogId);
                        if (f.Match == null) (f.Status, f.Note) = ("not found", "Apple's catalog doesn't have this id in your country.");
                        return;
                    }
                    if (w.LibraryId.Length > 0)
                    {
                        // An upload of your own: it has no catalogue id.
                        f.Match = new AppleMusicTrack { LibraryId = w.LibraryId, Title = w.Title, Artist = w.Artist, Album = w.Album, IsVideo = w.IsVideo };
                        return;
                    }
                    if (w.Isrc.Length > 0 && await _client.SongsByIsrcAsync(w.Isrc, _token).ConfigureAwait(false) is { Count: > 0 } recording)
                    {
                        // One recording, under an id for each album it was put out on.
                        f.Match = recording.SelectMany(t => catalog[t.CatalogId]).FirstOrDefault()
                            ?? recording.FirstOrDefault(t => w.Album.Length > 0 && AppleMusicMatching.Fold(t.Album) == AppleMusicMatching.Fold(w.Album))
                            ?? recording[0];
                        return;
                    }
                    if (w.Title.Length == 0 || w.Artist.Length == 0)
                    {
                        (f.Status, f.Note) = ("not found", "The line needs a title and an artist.");
                        return;
                    }
                    f.Match = titles[AppleMusicMatching.Title(w.Title)].FirstOrDefault(t => AppleMusicMatching.SameArtist(w.Artist, t.Artist));
                    if (f.Match != null) return;
                    var matches = AppleMusicMatching.Matches(w.Title, w.Artist, w.Album, w.DurationMs,
                        await _client.SearchSongsAsync(AppleMusicMatching.SearchTerm(w.Title, w.Artist), _token).ConfigureAwait(false));
                    if (matches.Count == 1) { f.Match = matches[0]; return; }
                    f.Status = matches.Count == 0 ? "not found" : "more than one possible match";
                    f.Note = string.Join("; ", matches.Select(m => $"{m.CatalogId}: {m.Title} by {m.Artist}, {m.Album}, {Length(m.DurationMs)}{(m.Explicit ? ", explicit" : "")}"));
                }
            }

            private static string FreeName(string stem)
            {
                for (int n = 1; ; n++)
                {
                    var path = stem + (n == 1 ? "" : $" ({n})") + ".csv";
                    if (!File.Exists(path)) return path;
                }
            }

            private async Task<Outcome> RemoveDuplicatesAsync()
            {
                var p = await PlaylistAsync(Given(0)).ConfigureAwait(false);
                MustEdit(p);
                return await AloneAsync(p, async () =>
                {
                    var before = await ReadAsync(p).ConfigureAwait(false);
                    var groups = ExactDuplicates(before);
                    var extra = groups.SelectMany(g => g.Skip(1)).ToList();
                    var lines = groups.Select(g => $"{g[0].Spoken}: {g.Count} copies, rows {string.Join(", ", g.Select(t => t.Position))}").ToList();
                    if (extra.Count == 0) return new Outcome($"{DryWords}{p.Name} has no exact duplicates in its {Rows(before.Count)}.", lines);
                    if (_asked.DryRun)
                        return new Outcome($"{DryWords}{Rows(extra.Count)} would be removed from {p.Name}, which has {Rows(before.Count)}. One copy of each song stays.", lines, extra.Count);

                    var done = await RemoveAsync(p, before, extra, new HashSet<string>()).ConfigureAwait(false);
                    return new Outcome($"{p.Name}. Before: {Rows(before.Count)}. Removed: {done.Count}. After: {Rows(done.After.Count)}. " +
                        (done.Gone.Count == 0 ? "Every song is still there." : $"Warning: {Songs(done.Gone.Count)} missing.") +
                        (done.Trouble.Length > 0 ? " " + done.Trouble : "") + LogSentence,
                        done.Gone.Select(t => "Missing: " + t.Spoken).Concat(lines).ToList(), done.Count, done.Trouble.Length > 0 || done.Gone.Count > 0);
                }).ConfigureAwait(false);
            }

            /// <summary>
            /// Puts back what a job took out, then takes out what it put in: in
            /// that order, so a swapped song is never in neither form. Only one
            /// copy of each song it added goes, so one added again since stays.
            /// </summary>
            private async Task<Outcome> UndoAsync()
            {
                string file = _asked.Given.Length > 0 ? Given(0)
                    : LastRecord() ?? throw new AppleMusicException("There is no change to undo.");
                if (file.EndsWith(UndoneEnd, StringComparison.OrdinalIgnoreCase)) throw new AppleMusicException("That change has been undone already.");
                string text;
                try { text = await File.ReadAllTextAsync(file, _token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new AppleMusicException($"{file} couldn't be read. {ex.Message}"); }
                var (id, put, taken) = ReadRecord(text);
                var p = (await _client.PlaylistsAsync(_token).ConfigureAwait(false)).FirstOrDefault(x => x.Id == id)
                    ?? throw new AppleMusicException("The playlist that was changed isn't in your library any more, so it can't be undone.");
                MustEdit(p);
                return await AloneAsync(p, async () =>
                {
                    var before = await ReadAsync(p).ConfigureAwait(false);
                    var here = before.Select(t => t.LibraryId).ToHashSet(StringComparer.Ordinal);
                    // A library id may stop working once its last row has gone; the catalogue id goes on.
                    var backFrom = taken.OrderBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
                    var back = backFrom.Select(t => new AppleMusicTrack
                    {
                        LibraryId = here.Contains(t.LibraryId) || t.CatalogId.Length == 0 ? t.LibraryId : "",
                        CatalogId = t.CatalogId, Title = t.Title, Artist = t.Artist, Album = t.Album, IsVideo = t.IsVideo,
                    }).ToList();
                    List<AppleMusicTrack> ToTake(List<AppleMusicTrack> rows)
                    {
                        var left = rows.ToList();
                        var found = new List<AppleMusicTrack>();
                        foreach (var t in put)
                        {
                            int at = left.FindLastIndex(r => r.IsVideo == t.IsVideo && r.Keys().Intersect(t.Keys()).Any());
                            if (at < 0) continue;
                            found.Add(left[at]);
                            left.RemoveAt(at);
                        }
                        return found;
                    }
                    var take = ToTake(before);
                    var name = Path.GetFileName(file);
                    int changes = back.Count + take.Count;
                    var lines = back.Select(t => "Back in: " + t.Spoken).Concat(take.Select(t => "Out again: " + t.Spoken)).ToList();
                    var missing = put.Count > take.Count ? $" {Songs(put.Count - take.Count)} it added {(put.Count - take.Count == 1 ? "is" : "are")} gone already." : "";
                    if (_asked.DryRun || changes == 0)
                        return new Outcome($"{DryWords}Undoing {name} {(changes == 0 ? "has nothing left to do" : $"would put back {Songs(back.Count)} at the end of {p.Name} and take out {Songs(take.Count)}")}. It has {Rows(before.Count)}.{missing}", lines, changes);

                    var now = before;
                    string trouble = "";
                    if (back.Count > 0)
                    {
                        var added = await AddAsync(p, before, back).ConfigureAwait(false);
                        now = added.After;
                        // Counted, not looked for: a copy put back beside its twin looks the same as no copy.
                        if (now.Count != before.Count + back.Count || added.Trouble.Length > 0)
                        {
                            trouble = $"Stopped, because only {Math.Max(0, now.Count - before.Count)} of {Songs(back.Count)} went back in. {added.Trouble}".Trim();
                            // Noted in the record being undone, so undoing it again adds only the rest.
                            var isIn = added.In.ToHashSet();
                            var noted = backFrom.Where((_, i) => isIn.Contains(back[i])).Select(t => Csv.Line(Row(t).Prepend(id).Prepend("put back"))).ToList();
                            try { if (noted.Count > 0) File.AppendAllLines(file, noted, new UTF8Encoding(false)); }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                trouble += " Which ones couldn't be written down, so undoing it again would add them twice. " + ex.Message;
                            }
                        }
                    }
                    int restored = Math.Max(0, now.Count - before.Count);
                    var done = new Removed(now, 0, new(), trouble);
                    if (trouble.Length == 0 && take.Count > 0)
                    {
                        take = ToTake(now);
                        done = await RemoveAsync(p, now, take, take.Select(t => t.LibraryId).ToHashSet(StringComparer.Ordinal)).ConfigureAwait(false);
                    }
                    bool failed = done.Trouble.Length > 0 || done.Gone.Count > 0;
                    if (!failed)
                    {
                        // So the next undo is of the change before this one.
                        try { File.Move(file, Path.Combine(Path.GetDirectoryName(file) ?? "", Path.GetFileNameWithoutExtension(file) + UndoneEnd)); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            (done, failed) = (done with { Trouble = "It is undone, but its record couldn't be marked so; don't undo it again. " + ex.Message }, true);
                        }
                    }
                    return new Outcome($"Undid {name}. {p.Name} before: {Rows(before.Count)}. Put back: {restored}. Taken out: {done.Count}. After: {Rows(done.After.Count)}.{missing}" +
                        (done.Trouble.Length > 0 ? " " + done.Trouble : "") + LogSentence,
                        done.Gone.Select(t => "Missing: " + t.Spoken).Concat(lines).ToList(), restored + done.Count, failed);
                }).ConfigureAwait(false);
            }

            private async Task<Outcome> SwapVideosAsync()
            {
                var p = await PlaylistAsync(Given(0)).ConfigureAwait(false);
                MustEdit(p);
                return await AloneAsync(p, async () =>
                {
                    var before = await ReadAsync(p).ConfigureAwait(false);
                    var videos = before.Where(t => t.IsVideo).DistinctBy(t => t.LibraryId).ToList();
                    if (videos.Count == 0) return new Outcome($"{DryWords}{p.Name} has no music videos in its {Rows(before.Count)}.", Array.Empty<string>());

                    var swaps = new List<(AppleMusicTrack Video, AppleMusicTrack Song, bool Here)>();
                    var none = new List<AppleMusicTrack>();
                    foreach (var v in videos)
                    {
                        _progress($"Looking for songs: {swaps.Count + none.Count} of {videos.Count}");
                        if (v.Title.Length == 0 || v.Artist.Length == 0) { none.Add(v); continue; }
                        var here = before.FirstOrDefault(t => !t.IsVideo && AppleMusicMatching.SameSong(v.Title, v.Artist, t.Title, t.Artist));
                        if (here != null) { swaps.Add((v, here, true)); continue; }
                        var found = AppleMusicMatching.Matches(v.Title, v.Artist, "", v.DurationMs,
                            await _client.SearchSongsAsync(AppleMusicMatching.SearchTerm(v.Title, v.Artist), _token).ConfigureAwait(false));
                        // Several recordings: the one nearest the video's length.
                        if (found.OrderBy(f => Math.Abs(f.DurationMs - v.DurationMs)).FirstOrDefault() is { } song) swaps.Add((v, song, false));
                        else none.Add(v);
                    }
                    var left = none.Select(v => $"Left alone, no song found: {v.Spoken}").ToList();
                    string Line((AppleMusicTrack Video, AppleMusicTrack Song, bool Here) s) =>
                        $"{s.Video.Spoken}: " + (s.Here ? "the song is already in the playlist" : $"{s.Song.Spoken}, from {s.Song.Album}, {Length(s.Song.DurationMs)}");
                    if (_asked.DryRun || swaps.Count == 0)
                        return new Outcome($"{DryWords}{p.Name} has {(videos.Count == 1 ? "1 music video" : videos.Count + " music videos")}. {swaps.Count} would be changed for the song. {none.Count} have no song and stay.",
                            swaps.Select(s => "Would change " + Line(s)).Concat(left).ToList(), swaps.Count);

                    var plan = swaps.Where(s => !s.Here).Select(s => s.Song).DistinctBy(s => s.CatalogId).ToList();
                    var added = plan.Count == 0 ? new Added(before, new(), new(), "") : await AddAsync(p, before, plan).ConfigureAwait(false);
                    var arrived = added.In.Select(t => t.CatalogId).ToHashSet(StringComparer.Ordinal);
                    var ready = swaps.Where(s => s.Here || arrived.Contains(s.Song.CatalogId)).ToList();
                    var go = ready.Select(s => s.Video.LibraryId).ToHashSet(StringComparer.Ordinal);
                    var trouble = added.Trouble;
                    if (trouble.Length == 0 && Lost(before, added.After).Count > 0)
                        trouble = $"No video was removed, because {p.Name} is being changed somewhere else.";
                    var done = trouble.Length > 0 || go.Count == 0 ? new Removed(added.After, 0, new(), trouble)
                        : await RemoveAsync(p, added.After, added.After.Where(t => t.IsVideo && go.Contains(t.LibraryId)).ToList(), go).ConfigureAwait(false);
                    return new Outcome($"{p.Name}. Before: {Rows(before.Count)}. Songs added: {added.In.Count}. Music videos removed: {done.Count}. After: {Rows(done.After.Count)}. " +
                        $"Left alone with no song: {none.Count}. Songs that failed: {added.Failed.Count}." + (done.Trouble.Length > 0 ? " " + done.Trouble : "") +
                        (added.In.Count > 0 ? " The new songs are at the end of the playlist." : "") + LogSentence,
                        added.Failed.Select(f => $"Failed, video kept: {f.Track.Spoken}. {f.Why}").Concat(done.Gone.Select(t => "Missing: " + t.Spoken))
                            .Concat(ready.Select(s => (done.Trouble.Length > 0 ? "Song is in: " : "Changed ") + Line(s))).Concat(left).ToList(),
                        added.In.Count + done.Count, added.Failed.Count > 0 || done.Trouble.Length > 0 || done.Gone.Count > 0);
                }).ConfigureAwait(false);
            }
        }
    }
}
