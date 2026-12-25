using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ExplorerNative
{
    /// <summary>
    /// Whether two songs written differently are the same one: Spotify says
    /// "Wake Me Up - Remastered 2011" where Apple says "Wake Me Up (2011
    /// Remaster)". What makes it another recording (live, a remix, slowed) has
    /// to agree; what does not (featured artists, remasters, "Official Video")
    /// is left out.
    /// </summary>
    internal static class AppleMusicMatching
    {
        private static readonly Regex Bracketed = new(@"[\(\[]([^\(\)\[\]]*)[\)\]]", RegexOptions.CultureInvariant);
        private static readonly Regex BareFeature = new(@"\s(feat\.?|ft\.?|featuring)\s.*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex NotAVersion = new(
            @"^(feat|ft|featuring|with|prod|from) |remaster|\b(official|video|visuali[sz]er|lyrics?|audio|explicit|clean|bonus track)\b|^(album version|single version|original mix|original version|hd|hq|4k)$",
            RegexOptions.CultureInvariant);
        private static readonly Regex BetweenArtists = new(
            @"\s*(?:[,;/&+]|\bfeat\.?|\bft\.?|\bfeaturing\b|\band\b|\bx\b|\bwith\b)\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Letters and digits in lower case without accents, one space between words.</summary>
        public static string Fold(string text)
        {
            var kept = new StringBuilder(text.Length);
            bool gap = false;
            foreach (char c in TypeAhead.Fold(text.Replace("&", " and ")).ToLowerInvariant())
            {
                if (c is '\'' or '’' or '‘' or '`') continue;   // Don't and Dont
                if (char.IsLetterOrDigit(c) || char.IsSurrogate(c))
                {
                    if (gap && kept.Length > 0) kept.Append(' ');
                    kept.Append(c);
                    gap = false;
                }
                else gap = true;
            }
            // A title of nothing but signs ("???") is itself, never equal to every other one.
            return kept.Length > 0 ? kept.ToString() : text.Trim();
        }

        /// <summary>The title without its extras, and the extras that make it a recording of its own.</summary>
        public static (string Base, string Versions) Title(string title)
        {
            var versions = new SortedSet<string>(StringComparer.Ordinal);
            void Extra(string words)
            {
                var folded = Fold(words);
                if (folded.Length > 0 && !NotAVersion.IsMatch(folded)) versions.Add(folded);
            }
            var rest = Bracketed.Replace(title, m => { Extra(m.Groups[1].Value); return " "; });
            int dash = rest.IndexOf(" - ", StringComparison.Ordinal);
            if (dash > 0) { Extra(rest[(dash + 3)..]); rest = rest[..dash]; }
            rest = BareFeature.Replace(rest, "");
            return string.IsNullOrWhiteSpace(rest) ? (Fold(title), "") : (Fold(rest), string.Join("|", versions));
        }

        private static HashSet<string> Artists(string artist)
        {
            var names = BetweenArtists.Split(artist).Select(Bare).Where(n => n.Length > 0).ToHashSet(StringComparer.Ordinal);
            if (artist.Trim().Length > 0) names.Add(Bare(artist));
            return names;
            static string Bare(string name) { var f = Fold(name); return f.StartsWith("the ", StringComparison.Ordinal) ? f[4..] : f; }
        }

        public static bool SameArtist(string a, string b) => Artists(a).Overlaps(Artists(b));

        public static bool SameSong(string titleA, string artistA, string titleB, string artistB) =>
            Title(titleA) == Title(titleB) && SameArtist(artistA, artistB);

        /// <summary>The words to search Apple for.</summary>
        public static string SearchTerm(string title, string artist)
        {
            var plain = Bracketed.Replace(title, m => NotAVersion.IsMatch(Fold(m.Groups[1].Value)) ? " " : " " + m.Groups[1].Value + " ");
            plain = BareFeature.Replace(plain, "");
            int dash = plain.IndexOf(" - ", StringComparison.Ordinal);
            if (dash > 0 && NotAVersion.IsMatch(Fold(plain[(dash + 3)..]))) plain = plain[..dash];
            var first = BetweenArtists.Split(artist).FirstOrDefault(n => n.Trim().Length > 0) ?? artist;
            return Regex.Replace($"{plain.Replace(" - ", " ")} {first}", @"\s+", " ").Trim();
        }

        /// <summary>
        /// What the catalogue has for a song: none, one, or several different
        /// recordings (the caller reports those and adds none). The same
        /// recording on a single, an album and a compilation is one: same ISRC,
        /// or the same length to two seconds and the same explicit mark.
        /// </summary>
        public static List<AppleMusicTrack> Matches(string title, string artist, string album, long durationMs, IEnumerable<AppleMusicTrack> found)
        {
            var same = found.Where(f => f.CatalogId.Length > 0 && SameSong(title, artist, f.Title, f.Artist)).ToList();
            if (durationMs > 0 && same.Where(f => Math.Abs(f.DurationMs - durationMs) <= 3000).ToList() is { Count: > 0 } asLong) same = asLong;
            if (album.Length > 0 && same.Where(f => Title(f.Album).Base == Title(album).Base).ToList() is { Count: > 0 } onAlbum) same = onAlbum;

            var recordings = new List<AppleMusicTrack>();
            foreach (var f in same)
                if (!recordings.Any(r => (r.Isrc.Length > 0 && r.Isrc == f.Isrc) ||
                                         (r.Explicit == f.Explicit && Math.Abs(r.DurationMs - f.DurationMs) <= 2000)))
                    recordings.Add(f);
            return recordings;
        }
    }

    /// <summary>Comma separated files: quoted as RFC 4180 says, UTF-8 with a mark so Excel reads the accents.</summary>
    internal static class Csv
    {
        public static string Line(IEnumerable<string> fields) => string.Join(",", fields.Select(f =>
            f.AsSpan().IndexOfAny(",\"\r\n") >= 0 || (f.Length > 0 && (f[0] == ' ' || f[^1] == ' ')) ? "\"" + f.Replace("\"", "\"\"") + "\"" : f));

        /// <summary>Writes the whole file or leaves the old one: beside it first, then put in its place.</summary>
        public static void Write(string path, IEnumerable<string[]> rows)
        {
            var part = path + "." + Guid.NewGuid().ToString("N")[..8] + ".part";
            try
            {
                File.WriteAllLines(part, rows.Select(Line), new UTF8Encoding(true));
                File.Move(part, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                try { File.Delete(part); } catch { }
                throw new AppleMusicException($"{path} couldn't be written. {ex.Message}");
            }
        }

        /// <summary>Commas, semicolons or tabs, whichever the first line uses most.</summary>
        /// <param name="lines">Filled with the line of the file each row starts on: blank lines give no row, and a quoted field can hold several lines.</param>
        public static List<string[]> Parse(string text, List<int>? lines = null)
        {
            text = text.TrimStart('﻿');
            var first = text.TrimStart('\r', '\n');
            int end = first.IndexOfAny(new[] { '\r', '\n' });
            if (end >= 0) first = first[..end];
            char separator = new[] { ',', ';', '\t' }.OrderByDescending(s => first.Count(c => c == s)).First();

            var rows = new List<string[]>();
            var row = new List<string>();
            var field = new StringBuilder();
            bool quoted = false;
            int line = 1, rowLine = 1;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\r' || (c == '\n' && (i == 0 || text[i - 1] != '\r'))) line++;
                if (quoted)
                {
                    if (c != '"') field.Append(c);
                    else if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else quoted = false;
                }
                else if (c == '"' && field.Length == 0) quoted = true;
                else if (c == separator) { row.Add(field.ToString()); field.Clear(); }
                else if (c is '\r' or '\n')
                {
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    EndRow();
                }
                else field.Append(c);
            }
            if (field.Length > 0 || row.Count > 0) EndRow();
            return rows;

            void EndRow()
            {
                row.Add(field.ToString());
                field.Clear();
                if (row.Any(f => f.Trim().Length > 0))
                {
                    rows.Add(row.ToArray());
                    lines?.Add(rowLine);
                }
                row.Clear();
                rowLine = line;
            }
        }
    }
}
