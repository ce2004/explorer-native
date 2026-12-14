using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ExplorerNative
{
    /// <summary>
    /// Shift+F10 in Apple Music, Music tools: the bulk jobs (AppleMusicJobs) by
    /// menu. Each asks what it needs, says how far it is as it goes, and says
    /// how it went. One that changes something is tried as a dry run first,
    /// and the question says what it would do.
    /// </summary>
    public sealed partial class MainForm
    {
        private ToolStripMenuItem _appleToolsItem = null!;
        private ToolStripMenuItem _appleStopItem = null!;
        private ToolStripItem[] _applePlaylistTools = Array.Empty<ToolStripItem>();

        private ToolStripMenuItem BuildAppleToolsMenu()
        {
            _applePlaylistTools = new ToolStripItem[]
            {
                Item("&Export playlist to CSV…", Keys.None, () => AppleExport("apple-export-playlist", ofPlaylist: true)),
                Item("&Copy songs to another playlist…", Keys.None, AppleCopySongs),
                Item("Co&mpare with another playlist…", Keys.None, AppleCompare),
                Item("&Add songs from a file…", Keys.None, AppleAddFromFile),
                Item("&Find duplicates…", Keys.None, () => AppleExport("apple-find-duplicates", ofPlaylist: true)),
                Item("&Remove duplicates…", Keys.None, () => AppleChangePlaylist("apple-remove-duplicates")),
                Item("&Swap music videos for songs…", Keys.None, () => AppleChangePlaylist("apple-swap-videos")),
                Item("&Delete playlist…", Keys.None, () => AppleDeletePlaylist(null)),
                new ToolStripSeparator(),
            };
            _appleToolsItem = new ToolStripMenuItem("&Music tools") { Visible = false };
            _appleToolsItem.DropDownItems.AddRange(_applePlaylistTools);
            _appleToolsItem.DropDownItems.Add(Item("Export &library to CSV…", Keys.None, () => AppleExport("apple-export-library", ofPlaylist: false)));
            _appleToolsItem.DropDownItems.Add(Item("Export fa&vorites to CSV…", Keys.None, () => AppleExport("apple-export-favorites", ofPlaylist: false)));
            _appleToolsItem.DropDownItems.Add(Item("Export list of &playlists to CSV…", Keys.None, () => AppleExport("apple-list-playlists", ofPlaylist: false)));
            _appleToolsItem.DropDownItems.Add(Item("Export listening &history to CSV…", Keys.None, () => AppleExport("apple-export-history", ofPlaylist: false)));
            _appleToolsItem.DropDownItems.Add(Item("&Undo last playlist change…", Keys.None, AppleUndo));
            _appleStopItem = Item("S&top the Apple Music job", Keys.None, () =>
                AnnounceAfterMenu("applemusic.job", AppleMusicJobs.Cancel() ? "Stopping" : "Nothing from Apple Music is running to stop."));
            _appleToolsItem.DropDownItems.Add(_appleStopItem);

            Commands.Register("apple-delete-playlist", "Apple Music: delete a playlist, after asking in the window: apple-delete-playlist <playlist>",
                given =>
                {
                    if (given.Length == 1) AppleDeletePlaylist(given[0]);
                    else Announce("Say which playlist: apple-delete-playlist, then its name or id", isError: true);
                }, window: true);
            return _appleToolsItem;
        }

        private void ShowAppleTools(bool inApple)
        {
            _appleToolsItem.Visible = inApple;
            bool playlist = inApple && AppleToolsPlaylist() != null;
            foreach (var item in _applePlaylistTools) item.Visible = playlist;
            _appleStopItem.Visible = AppleMusicJobs.Current != null;
        }

        /// <summary>Your playlist the cursor is on, or the one that is open.</summary>
        private AppleMusicItem? AppleToolsPlaylist()
        {
            foreach (var path in new[] { FocusedPath(), Active.CurrentPath })
                if (path != null && AppleMusic.Is(path) && AppleMusic.ItemAt(path) is { Kind: "playlist", IsLibrary: true } playlist) return playlist;
            return null;
        }

        private AppleMusicItem? AppleToolsPlaylistOrSay()
        {
            var playlist = AppleToolsPlaylist();
            if (playlist == null) AnnounceOperation("applemusic.refused", "Go to one of your Apple Music playlists first");
            return playlist;
        }

        private string? AskAppleCsv(string name)
        {
            using var dialog = new SaveFileDialog
            {
                Title = "Save as",
                FileName = AppleMusicJobs.FileName(name) + ".csv",
                Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                OverwritePrompt = true,
            };
            var shown = dialog.ShowDialog(this);
            RestoreListFocus();
            return shown == DialogResult.OK ? dialog.FileName : null;
        }

        private async void AppleExport(string job, bool ofPlaylist)
        {
            try
            {
                var playlist = ofPlaylist ? AppleToolsPlaylistOrSay() : null;
                if (ofPlaylist && playlist == null) return;
                var name = job switch
                {
                    "apple-find-duplicates" => playlist!.Name + " duplicates",
                    "apple-export-library" => "Apple Music library",
                    "apple-export-favorites" => "Apple Music favorites",
                    "apple-list-playlists" => "Apple Music playlists",
                    "apple-export-history" => "Apple Music listening history",
                    _ => playlist!.Name,
                };
                if (AskAppleCsv(name) is not { } file) return;
                await RunAppleJobAsync(job, playlist == null ? new[] { file } : new[] { playlist.Id, file });
            }
            catch (Exception ex) { AppleJobFailed(ex); }
        }

        private async void AppleCompare()
        {
            try
            {
                if (AppleToolsPlaylistOrSay() is not { } playlist) return;
                if (await PickApplePlaylistAsync("Compare " + playlist.Name, "&With which playlist:", playlist.Id, editable: false) is not { } other) return;
                if (AskAppleCsv($"{playlist.Name} missing from {other.Name}") is not { } file) return;
                await RunAppleJobAsync("apple-compare", new[] { playlist.Id, other.Id, file });
            }
            catch (Exception ex) { AppleJobFailed(ex); }
        }

        private async void AppleCopySongs()
        {
            try
            {
                if (AppleToolsPlaylistOrSay() is not { } playlist) return;
                if (await PickApplePlaylistAsync("Copy songs from " + playlist.Name, "&To which playlist:", playlist.Id, editable: true) is not { } to) return;
                await ChangeAfterAskingAsync("apple-copy-playlist", new[] { playlist.Id, to.Id });
            }
            catch (Exception ex) { AppleJobFailed(ex); }
        }

        private async void AppleAddFromFile()
        {
            try
            {
                if (AppleToolsPlaylistOrSay() is not { } playlist) return;
                string file;
                using (var dialog = new OpenFileDialog
                {
                    Title = "Songs to add to " + playlist.Name,
                    Filter = "CSV and text files (*.csv;*.txt;*.tsv)|*.csv;*.txt;*.tsv|All files (*.*)|*.*",
                    InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                })
                {
                    var shown = dialog.ShowDialog(this);
                    RestoreListFocus();
                    if (shown != DialogResult.OK) return;
                    file = dialog.FileName;
                }
                await ChangeAfterAskingAsync("apple-add-from-file", new[] { playlist.Id, file });
            }
            catch (Exception ex) { AppleJobFailed(ex); }
        }

        private async void AppleChangePlaylist(string job)
        {
            try
            {
                if (AppleToolsPlaylistOrSay() is { } playlist) await ChangeAfterAskingAsync(job, new[] { playlist.Id });
            }
            catch (Exception ex) { AppleJobFailed(ex); }
        }

        private async void AppleUndo()
        {
            try { await ChangeAfterAskingAsync("apple-undo", Array.Empty<string>()); }
            catch (Exception ex) { AppleJobFailed(ex); }
        }

        /// <summary>A dry run, the question with what it found, then the real thing.</summary>
        private async Task ChangeAfterAskingAsync(string job, string[] given)
        {
            if (await AppleJobAsync(job, given.Append("--dry-run").ToArray()) is not { } would || IsDisposed) return;
            if (would.Failed || would.Changes == 0) { SayAppleOutcome(would); return; }
            var answer = MessageBox.Show(this, would.Summary + Environment.NewLine + Environment.NewLine + "Do it now?", "Apple Music",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            RestoreListFocus();
            if (answer == DialogResult.Yes) await RunAppleJobAsync(job, given);
        }

        private async Task RunAppleJobAsync(string job, string[] given)
        {
            if (await AppleJobAsync(job, given) is { } outcome && !IsDisposed) SayAppleOutcome(outcome);
        }

        private void SayAppleOutcome(AppleMusicJobs.Outcome outcome) =>
            AnnounceOperation(outcome.Failed ? "applemusic.failed" : "applemusic.job", outcome.Summary);

        /// <summary>Runs a job off the UI thread, saying how far it is every ten seconds. Null when it could not be done, which has been said.</summary>
        private async Task<AppleMusicJobs.Outcome?> AppleJobAsync(string job, string[] given)
        {
            string howFar = "Working on it";
            var running = Task.Run(() => AppleMusicJobs.RunAsync(job, given, s => Volatile.Write(ref howFar, s)));
            try
            {
                string said = "";
                // Nothing said for one that is over in a second or two.
                for (int wait = 1500; await Task.WhenAny(running, Task.Delay(wait)) != running && !IsDisposed; wait = 10_000)
                {
                    var now = Volatile.Read(ref howFar);
                    if (now != said) AnnounceOperation("applemusic.job", said = now);
                }
                return await running;
            }
            catch (Exception ex) { AppleJobFailed(ex); return null; }
        }

        private void AppleJobFailed(Exception ex)
        {
            if (ex is not AppleMusicException) Diag.Note(ex);
            if (!IsDisposed) AnnounceOperation("applemusic.failed", ex is AppleMusicException ? ex.Message : "Apple Music couldn't do it: " + ex.Message);
        }

        private async Task<AppleMusicPlaylist?> PickApplePlaylistAsync(string title, string label, string notThisOne, bool editable)
        {
            var all = await Task.Run(() => AppleMusic.ClientForJobs().PlaylistsAsync(CancellationToken.None));
            if (IsDisposed) return null;
            var choices = all.Where(p => p.Id != notThisOne && (p.CanEdit || !editable)).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            if (choices.Count == 0) { AnnounceOperation("applemusic.refused", "There is no other playlist to choose"); return null; }
            using var form = new ApplePlaylistForm(title, label, choices);
            var shown = form.ShowDialog(this);
            RestoreListFocus();
            return shown == DialogResult.OK ? form.Chosen : null;
        }

        /// <summary>
        /// Deletes a playlist, only ever after a question whose default is No,
        /// and with its songs written to a file first. The songs stay in the library.
        /// </summary>
        private async void AppleDeletePlaylist(string? wanted)
        {
            try
            {
                wanted ??= AppleToolsPlaylistOrSay()?.Id;
                if (wanted == null) return;
                var client = AppleMusic.ClientForJobs();
                var playlist = AppleMusicJobs.Pick(await Task.Run(() => client.PlaylistsAsync(CancellationToken.None)), wanted);
                if (IsDisposed) return;
                if (!playlist.CanDelete) throw new AppleMusicException($"Apple doesn't let {playlist.Name} be deleted.");

                var answer = MessageBox.Show(this,
                    $"Delete the playlist {playlist.Name}, {AppleMusicJobs.Songs(Math.Max(0, playlist.Songs))}, from Apple Music on all your devices? The songs stay in your library, and a list of them is saved first.",
                    "Delete playlist", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                RestoreListFocus();
                if (answer != DialogResult.Yes) return;

                Directory.CreateDirectory(AppleMusicJobs.ChangesFolder);
                var file = Path.Combine(AppleMusicJobs.ChangesFolder, $"{DateTime.Now:yyyy-MM-dd HH-mm-ss-fff} deleted {AppleMusicJobs.FileName(playlist.Name)}.csv");
                if (await AppleJobAsync("apple-export-playlist", new[] { playlist.Id, file }) is not { } saved) return;
                if (saved.Failed) { if (!IsDisposed) SayAppleOutcome(saved); return; }
                await Task.Run(() => client.DeletePlaylistAsync(playlist.Id, CancellationToken.None));
                AppleMusic.ForgetDeletedPlaylist(playlist.Id);
                if (IsDisposed) return;
                AnnounceOperation("applemusic.job", $"Deleted {playlist.Name}. Its songs are listed in {file}");
                if (AppleMusic.Is(Active.CurrentPath) && AppleMusic.ItemAt(Active.CurrentPath)?.Id == playlist.Id) GoUp();
            }
            catch (Exception ex) { AppleJobFailed(ex); }
        }
    }

    /// <summary>Chooses one of your playlists: a list, arrowed or typed in, Enter takes it.</summary>
    internal sealed class ApplePlaylistForm : Form
    {
        private readonly ListBox _list;
        private readonly List<AppleMusicPlaylist> _playlists;

        public AppleMusicPlaylist? Chosen => _list.SelectedIndex >= 0 ? _playlists[_list.SelectedIndex] : null;

        public ApplePlaylistForm(string title, string label, List<AppleMusicPlaylist> playlists)
        {
            _playlists = playlists;
            Text = title;
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = MaximizeBox = ShowInTaskbar = false;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(10);

            var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
            _list = new ListBox { Width = 420, Height = 280, IntegralHeight = false, AccessibleName = label.Replace("&", "").TrimEnd(':') };
            _list.Items.AddRange(playlists.Select(p => (object)(p.Songs < 0 ? p.Name : $"{p.Name}, {AppleMusicJobs.Songs(p.Songs)}")).ToArray());
            _list.SelectedIndex = 0;
            _list.DoubleClick += (_, _) => DialogResult = DialogResult.OK;

            var ok = new Button { Text = "&OK", AutoSize = true, DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
            var buttons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 8, 0, 0) };
            buttons.Controls.AddRange(new Control[] { ok, cancel });
            AcceptButton = ok;
            CancelButton = cancel;

            layout.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(3, 3, 3, 4) });
            layout.Controls.Add(_list);
            layout.Controls.Add(buttons);
            Controls.Add(layout);
            Shown += (_, _) => _list.Focus();
        }
    }
}
