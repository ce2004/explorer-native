using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace ExplorerNative
{
    /// <summary>
    /// Owns the tray icon and the global hotkey so the app survives the window
    /// being closed, and rebuilds both when preferences change.
    /// </summary>
    public sealed class TrayApplicationContext : ApplicationContext
    {
        /// <summary>One percent a press, always; holding the key speeds it up.</summary>
        private const int VolumeStepPercent = 1;

        private readonly NotifyIcon _tray;
        private readonly HotkeyManager _hotkeys = new();
        private readonly AudioPlayer _audio = new();

        /// <summary>Warms the head of whatever the cursor is sitting on, so Enter is quick.</summary>
        private readonly AudioPrefetch _browsePrefetch = new();

        /// <summary>Repeats a shortcut for as long as it is held down.</summary>
        private readonly HoldRepeat _hold = new();

        /// <summary>
        /// Google Drive on a drive letter, when it is switched on. Owned here
        /// rather than by the window because the window comes and goes and the
        /// letter must not.
        /// </summary>
        private readonly GoogleDrive _drive = new();
        private readonly DriveMonitor _monitor;
        private ConnectServer? _connect;
        private ConnectStreams? _connectStreams;
        private ConnectClipboard? _connectClipboard;

        /// <summary>The start-up sweeps of what a killed run left behind; see the constructor.</summary>
        private readonly System.Threading.Tasks.Task _sweeps;

        private Settings _settings;
        private MainForm? _form;

        /// <summary>
        /// Marshals work from the single-instance listener onto the UI thread.
        ///
        /// Captured in the constructor, which runs on the UI thread before the
        /// message loop starts. A NotifyIcon has no window handle of its own to
        /// BeginInvoke through, and the form may not exist yet, so the
        /// synchronisation context is the only handle onto the right thread.
        /// </summary>
        private readonly SynchronizationContext _ui;

        /// <param name="loadSettings">
        /// The settings, which are still being read on a worker when this starts.
        /// The menu below needs none of them and is the first use of ToolStrip in
        /// the process, so it is built while they arrive; nothing reads them
        /// before this hands them over.
        /// </param>
        public TrayApplicationContext(Func<Settings> loadSettings)
        {
            _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

            var menu = new ContextMenuStrip();
            menu.Items.Add("&Open", null, (_, _) => ShowWindow());
            // Not over another dialog: the tray menu still works while one is up,
            // and a second on top of the first saved over what the first applied.
            // Every access key in this menu is its own: a letter two items share
            // only moves between them, and P is play or pause, the way to the
            // player when a hotkey is swallowed. Preferences is R, Web app is B.
            menu.Items.Add("P&references", null, (_, _) =>
            {
                if (_audioDialogOpen) { Notify("error.generic", "Close the audio dialog first"); return; }
                if (_form?.PreferencesOpen == true) return;
                ShowWindow();
                _form?.OpenPreferencesExternally();
            });
            menu.Items.Add(new ToolStripSeparator());

            // The way to reach the player when a shortcut does not work, and a
            // shortcut can fail without saying so. RegisterHotKey reports a
            // conflict only against another RegisterHotKey; anything with a
            // low-level keyboard hook above it (a screen reader, a graphics
            // driver) takes the keystroke first and leaves a registration that
            // succeeded and never fires.
            menu.Items.Add("Play or &pause", null, (_, _) => RunAudioAction(AudioAction.PlayPause));
            menu.Items.Add("S&top playing", null, (_, _) => RunAudioAction(AudioAction.Stop));
            menu.Items.Add("&What is playing", null, (_, _) => RunAudioAction(AudioAction.WhatIsPlaying));
            menu.Items.Add(new ToolStripSeparator());

            // Every synced folder at once, without opening the window. Shown
            // only while there are synced folders; the toggle names what it does.
            var syncAll = new ToolStripMenuItem("&Sync all Google Drive folders now", null, (_, _) =>
            {
                if (_monitor != null) Notify("sync.all", _monitor.SyncAllNow());
            });
            var pauseAll = new ToolStripMenuItem("Pa&use all syncing", null, (_, _) =>
            {
                if (_monitor != null) Notify("sync.all", _monitor.PauseAll(!_monitor.AllPaused));
            });
            var syncSeparator = new ToolStripSeparator();
            menu.Items.AddRange(new ToolStripItem[] { syncAll, pauseAll, syncSeparator });
            menu.Opening += (_, _) =>
            {
                bool any = _monitor != null && _monitor.Pairs.Count > 0;
                syncAll.Visible = pauseAll.Visible = syncSeparator.Visible = any;
                if (any) pauseAll.Text = _monitor!.AllPaused ? "Res&ume all syncing" : "Pa&use all syncing";
            };

            // The web app's link, Copy link, status and pairing code all live on
            // Preferences' Web app page; this is the short way there.
            menu.Items.Add("We&b app…", null, (_, _) =>
            {
                if (_audioDialogOpen) { Notify("error.generic", "Close the audio dialog first"); return; }
                if (_form?.PreferencesOpen == true) return;
                ShowWindow();
                _form?.OpenPreferencesExternally("Web app");
            });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("E&xit", null, (_, _) => Quit(ask: true));
            RegisterCommands();

            var settings = loadSettings();
            _settings = settings;

            _tray = new NotifyIcon
            {
                Icon = SystemIcons.Application,
                Text = TrayTooltip(settings),
                ContextMenuStrip = menu,
            };
            _tray.DoubleClick += (_, _) => ShowWindow();

            // Windows notifications (Preferences, Notifications) go out through
            // the tray icon, which Windows shows as an ordinary notification.
            WindowsToasts.Show = (title, text) => PostUi(() =>
            {
                try
                {
                    // Before the icon is up ("is ready" comes first) it waits for it.
                    if (_tray.Visible) _tray.ShowBalloonTip(6000, title, text, ToolTipIcon.Info);
                    else _toastWaiting = (title, text);
                }
                catch (Exception ex) { Diag.Note(ex); }
            });

            // Put in the notification area once the message loop first has
            // nothing to do, which is after the window has painted. Adding an
            // icon is a call into Explorer that waits for its answer, five to ten
            // milliseconds measured, and nobody looks for the icon in the moment
            // the window is appearing. Started minimised, that moment is the
            // first thing the loop does.
            Application.Idle += ShowTrayIcon;

            _hotkeys.HotkeyPressed += OnHotkey;
            // The shortcut page lets the hotkeys go; a held key must not keep repeating.
            _hotkeys.Suspended += () => _hold.Stop();

            // Both of these arrive on a Media Foundation worker thread.
            _audio.Finished += path => PostUi(() => OnTrackFinished(path));
            _audio.Failed += path => PostUi(() => OnTrackFailed(path));

            // The engine is built on this thread and belongs to it, so the
            // player's own timers, the seek coalescer and the volume fade, come
            // back here rather than calling across an apartment boundary.
            _audio.Post = work => PostUi(() => work());

            // Apple Music's player (a WebView2) lives on this UI thread too, and
            // speaks through the same catalogue.
            AppleMusicPlayer.BindUiThread();
            AppleMusicPlayer.Say = (id, msg) => PostUi(() => SayAudio(id, msg));
            AppleMusic.NowPlaying = () => (AppleMusicPlayer.CurrentPath, AppleMusicPlayer.IsActive && !AppleMusicPlayer.IsPlaying);
            AppleMusic.Trace = AppleMusicPlayer.Log;
            AppleMusic.WholeListArrived = AppleMusicPlayer.ListGrew;

            // The four notification hooks the layers below expose. Each is null
            // until something subscribes, and each layer checks that before
            // building a string, the fetch callback alone runs 891 times for one
            // 232MB track, on a thread that is holding up whoever is reading.
            _audio.Notify = OnPlayerNotification;
            _browsePrefetch.Notify = OnPlayerNotification;
            AudioTags.Notify = OnPlayerNotification;
            _drive.Notification += OnDriveNotification;
            // Back online on another letter: panes follow and it is said, as when
            // Preferences moves the letter.
            _drive.LetterMoved += (from, to) => PostUi(() =>
            {
                _form?.DriveLetterMoved(from, to);
                Notify("drive.mounted", $"Google Drive is on {to}");
            });

            // Preferences' account button says Connect, Disconnect or Reconnect
            // from the drive itself, and Disconnect acts on it directly.
            SettingsForm.AccountState = () => SettingsForm.AccountStateOf(
                _settings.GoogleDriveEnabled, GoogleDrive.HasSavedSignIn, _drive.Mounted, _drive.NeedsSignIn);
            // It asks first while files on the letter are still on their way to
            // Google, as quitting does, with Preferences owning the question.
            SettingsForm.DisconnectDrive = owner =>
            {
                if (!ConfirmUnsavedDrive("disconnects", "Disconnect anyway?", owner)) return false;
                _settings.GoogleDriveEnabled = false;
                _settings.Save();
                UnmountInBackground();
                return true;
            };

            // Preferences, Web app: Tailscale Serve on or off, from a worker.
            SettingsForm.WebAppApply = on =>
            {
                int port = _connect?.ListenPort ?? _settings.WebAppPort;
                if (on) return TailscaleWeb.Enable(port);
                TailscaleWeb.Disable(port);
                return new TailscaleWeb.EnableResult(true, null, null);
            };
            SettingsForm.CurrentWebPort = () => _connect?.ListenPort ?? _settings.WebAppPort;

            // The folder monitor: pairs live in settings, saved at once when the
            // monitor dialog changes them.
            _monitor = new DriveMonitor(_drive,
                (id, message) => PostUi(() => Notify(id, message)),
                pairs => PostUi(() =>
                {
                    _settings.DriveSyncPairs = pairs;
                    _settings.Save();
                    DriveMonitor.ForgetRemovedPairs(pairs);
                }));
            _monitor.Reload(_settings.DriveSyncPairs);
            _monitor.LowDiskWarningBytes = () => (long)Math.Max(0, _settings.LowDiskWarningGigabytes) << 30;
            DrivePairForm.DriveMonitorClient = () => _drive.Client;

            // A track on the Drive letter downloads straight from Google.
            AudioPlayer.RangeSourceFor = path => _drive.OpenRange(path);
            // And the warm never practises on it (decided from the path alone).
            AudioPlayer.IsDrivePath = path => _drive.Owns(path);

            // And a track there that would not open while Drive is offline is
            // said as Drive being offline, not as the file having gone.
            AudioPlayer.DriveUnreachable = path => _drive.Owns(path) && !_drive.LetterShown;

            // Apple Music's sign-in; the player reads the token when its page starts.
            AppleMusic.Configure(_settings.AppleMusicUserToken);
            AppleMusic.Autoplay = _settings.AppleMusicAutoplay;
            AppleMusicPlayer.SetModes(_settings.AppleMusicShuffle,
                Enum.TryParse<AppleMusicPlayer.RepeatMode>(_settings.AppleMusicRepeat, true, out var repeatMode) ? repeatMode : AppleMusicPlayer.RepeatMode.Off);

            StartConnect();

            // The file servers (Preferences: SMB server, FTP server, SFTP
            // server). What they say comes back on a worker.
            _fileServers.Said = (id, sentence) => PostUi(() =>
            {
                switch (id)
                {
                    case "server.started": Notify("server.started", sentence); break;
                    case "server.stopped": Notify("server.stopped", sentence); break;
                    default: Notify("server.failed", sentence); break;
                }
            });
            SettingsForm.ServerStatus = _fileServers.StatusOf;
            SettingsForm.ServerFingerprint = () => FileServers.FingerprintOf(_settings);
            ApplyFileServers(announce: false);

            RoboCopyEngine.DownloadFromCloud = _drive.DownloadOutAsync;

            // On a worker, because both are directory walks, deletes and a pass
            // over every drive letter, and none of it is needed to put a window
            // on screen. The mount waits for them; nothing else does.
            var sweepFor = _settings;
            _sweeps = System.Threading.Tasks.Task.Run(() =>
            {
                // Anything left by a run that was killed before it could tidy up.
                try { StreamingSource.SweepOldCopies(); } catch (Exception ex) { Diag.Note(ex); }

                // Files taken out of archives by a run before this one, and
                // copies from them older than a day.
                try { ArchiveBrowser.SweepCache(System.Diagnostics.Process.GetCurrentProcess().StartTime); } catch (Exception ex) { Diag.Note(ex); }

                // Same idea, one layer down: a sync root registration and a drive
                // letter both outlive the process that made them, so a run that was
                // killed rather than closed leaves a letter pointing at a folder full
                // of placeholders with nobody left to hydrate them.
                try { GoogleDrive.SweepOrphans(sweepFor); } catch (Exception ex) { Diag.Note(ex); }
            });

            // Google expires a refresh token after seven days for an app that has
            // not been through verification, and verification for a Drive scope
            // means a third-party security assessment, so this is a weekly fact
            // of life, not a fault. Said once, with the way back in the same
            // sentence.
            // A cloud drive going offline is a Tuesday, not a fault, a lid
            // closed, a tunnel, a router rebooting. Said once when it happens and
            // once when it comes back, rather than once per file that would not
            // open.
            _drive.ConnectionChanged += state => PostUi(() =>
            {
                if (state == DriveState.Offline)
                    Notify("drive.offline",
                        "Google Drive is offline, so " + _drive.Letter + " is hidden until the connection comes back.");
                else if (state == DriveState.Online)
                    Notify("drive.online", "Google Drive is back online.");
            });

            _drive.SignInRequired += () => PostUi(() =>
                Notify("drive.signin.needed",
                    "Google Drive sign-in has expired. Open Preferences, Google Drive, to sign in again."));

            // The registry is the only thing that knows whether a claim actually
            // changed hands, everything here is reconciled on every launch and
            // rewrites entries that were already ours, so the report comes from
            // where the write happens rather than from a comparison of settings.
            ShellRegistration.Changed += OnShellRegistrationChanged;

            // NVDA going away takes every announcement with it, silently. The
            // pump already asks whether it is there before each utterance; this
            // only listens to the answer, and arrives on that thread.
            Speech.Notification += OnSpeechAvailabilityChanged;

            // Without NVDA (JAWS, Narrator, NVDA restarting) messages go out as
            // UI Automation notifications, raised here on the UI thread from the
            // window in front (Speech.UseUiaHost). NVDA itself is never sent one.
            Speech.UseUiaHost(_ui, UiaSpeechTarget);

            // The Apple Music cookies.txt sign-in expires without warning: the
            // first refusal of each sign-in asks whether to load a new one.
            AppleMusicClient.SignInRejected += OnAppleSignInRejected;

            // Signing out, restarting or shutting down Windows quits properly,
            // so files still on their way to Google Drive are sent first; see
            // SessionEndWindow. Made before Drive can mount, on this thread.
            try { _sessionEnd = new SessionEndWindow(() => _drive.UploadNames, () => Quit(sessionEnding: true)); }
            catch (Exception ex) { Diag.Note(ex); }

            if (_settings.GoogleDriveEnabled) MountGoogleDrive(mayConsent: false);
            ApplyAudioSettings();
            if (_settings.AudioPlayerEnabled) WarmAudio();
            ResumeAfterStart();

            RegisterHotkeys();

            // Not against defaults that stand in for a file that could not be
            // opened: that took folders, the context menu and the startup entry
            // away because another program held settings.json for a moment. The
            // file is read again shortly, and the registry is settled then.
            if (_settings.UnreadableOnDisk)
            {
                RetrySettings();
            }
            else
            {
                EnsureInstalledIfTakingOverFolders();
                ShellRegistration.SetStartup(_settings.StartWithWindows);

                // Brings the shell entries in line, and repairs them if they point at
                // an executable that is no longer there.
                if (ShellRegistration.Reconcile(_settings)) _settings.Save();
            }

            // And again while running. A launch-time check missed the copy whose
            // own exe was moved out from under it: the registry still named the
            // old place, and every folder failed with "Application not found"
            // until the next start.
            _registrationWatch.Tick += (_, _) => CheckFolderRegistration();
            _registrationWatch.Start();

            // Automatic updates (7.4.0): looked at every 10 minutes, acted on
            // once 10 hours have passed since the last check.
            _autoUpdateWatch.Tick += (_, _) => AutoUpdateTick();
            _autoUpdateWatch.Start();

            // "Start minimised" is about an unprompted startup, signing in, or
            // the Run key firing. Being handed a folder is a direct request to
            // look at something, so it wins: without this, double-clicking a
            // folder while the app is the default handler started a process that
            // put nothing at all on screen.
            bool askedForAFolder = !string.IsNullOrEmpty(_settings.InitialFolderOverride);
            bool wasOpenBeforeUpdate = ReopenAfterUpdate.Take();
            // Copies an update or a restart stopped carry on, in their windows (5.6.1).
            bool carryingOn = CarryOnTransfers.Waiting();
            if (!_settings.StartMinimised || askedForAFolder || wasOpenBeforeUpdate || carryingOn) ShowWindow();
            if (carryingOn) PostUi(() => _form?.CarryOnAfterRestart());

            // Posted, not said. Everything above is the path to the window, and
            // this application is the shell's handler for every folder on the
            // machine, started afresh on every folder open, ~420ms cold. The
            // catalogue is 167 entries and looking one up builds it, so the
            // lookup waits for the message loop and lands after the folder is on
            // screen. The post itself is a queued delegate and nothing else.
            PostUi(() => Notify("app.started", _settings.DisplayTitle + " is ready"));

            // Files the last run's quit could not get to Google Drive, said once
            // more now that somebody is here: after a sign-out, nobody was.
            // Read on a worker, like everything else on the way to the window.
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                foreach (var message in QuitNotices.TakeFromLastRun())
                    PostUi(() => Notify("drive.save.failed", QuitNotices.AsLastTime(message)));
            });
        }

        private void ShowTrayIcon(object? sender, EventArgs e)
        {
            Application.Idle -= ShowTrayIcon;
            if (_quitting) return;
            _tray.Visible = true;
            if (_toastWaiting is var (title, text))
            {
                _toastWaiting = null;
                try { _tray.ShowBalloonTip(6000, title, text, ToolTipIcon.Info); } catch (Exception ex) { Diag.Note(ex); }
            }
        }

        /// <summary>A Windows notification raised before the tray icon was there to show it.</summary>
        private (string Title, string Text)? _toastWaiting;

        private void OnShellRegistrationChanged(string id, string message) => Notify(id, message);

        private readonly System.Windows.Forms.Timer _registrationWatch = new() { Interval = 30_000 };

        /// <summary>
        /// Repairs folder opening if this application's registration has stopped
        /// working: pointed back at the installed copy when there is one, handed
        /// back to Windows when there is not. Never left opening nothing.
        /// </summary>
        private void CheckFolderRegistration()
        {
            if (_quitting || _settings.UnreadableOnDisk) return;
            try
            {
                if (!ShellRegistration.OurRegistrationIsBroken()) return;
                EnsureInstalledIfTakingOverFolders();
                if (ShellRegistration.Reconcile(_settings)) _settings.Save();
            }
            catch (Exception ex) { Diag.Note(ex); }
        }

        private readonly System.Windows.Forms.Timer _autoUpdateWatch = new() { Interval = 10 * 60_000 };

        private bool _autoUpdating;

        /// <summary>
        /// True when an automatic update has to wait: any file operation (a
        /// copy, move, delete, compress, extract or convert, or one waiting to
        /// carry on), files still on their way to Google Drive, an audio editor
        /// with unsaved work, or a dialog open in front of somebody.
        /// </summary>
        private bool AutoUpdateMustWait()
        {
            if (_form is { IsDisposed: false } form && form.BusyForUpdate) return true;
            if (ProgressForm.Running.Count > 0) return true;
            if (AppleMusicJobs.Current != null) return true;
            if (_drive.UploadNames.Count > 0) return true;
            if (AudioEditorForm.AnyUnsavedOrSaving) return true;
            if (_audioDialogOpen || _askingAppleSignIn) return true;
            foreach (Form open in Application.OpenForms)
                if (!open.IsDisposed && open.Modal) return true;
            return false;
        }

        /// <summary>
        /// Every 10 minutes: when automatic updates are on and 10 hours have
        /// passed since the last check, asks GitHub, and installs a newer release
        /// the way Help, Check for updates does, without asking. A file
        /// operation holds it back; the next tick tries again, so it happens
        /// soon after the operation ends.
        /// </summary>
        private async void AutoUpdateTick()
        {
            if (_quitting || _autoUpdating || !_settings.AutoUpdate || _settings.UnreadableOnDisk) return;
            if (!Updater.AutoUpdateDue(_settings.AutoUpdateCheckedAt, DateTime.UtcNow.Ticks)) return;
            if (AutoUpdateMustWait()) return;

            _autoUpdating = true;
            try
            {
                Updater.Release? release;
                try { release = await Updater.CheckAsync(); }
                catch (Exception ex)
                {
                    // Offline or GitHub busy: tried again in an hour, not every tick.
                    Diag.Note(ex);
                    _settings.AutoUpdateCheckedAt = DateTime.UtcNow.Ticks - (Updater.AutoUpdateEvery - TimeSpan.FromHours(1)).Ticks;
                    _settings.Save();
                    return;
                }

                _settings.AutoUpdateCheckedAt = DateTime.UtcNow.Ticks;
                _settings.Save();
                if (release == null || _quitting || !_settings.AutoUpdate) return;

                var exe = await Updater.DownloadAsync(release);

                // Asked again: an operation may have started during the download.
                // The download is kept for the next try only by the next check.
                while (!_quitting && _settings.AutoUpdate && AutoUpdateMustWait())
                    await System.Threading.Tasks.Task.Delay(TimeSpan.FromMinutes(1));
                if (_quitting || !_settings.AutoUpdate) return;

                Notify("update.auto", $"Updating Explorer Native to version {Updater.Text(release.Version)}. It will restart");
                try { if (_form is { IsDisposed: false } form) form.CaptureStateForUpdate(); }
                catch (Exception ex) { Diag.Note(ex); }
                _settings.Save();

                using var installer = Updater.StartInstall(exe, release);
                await installer.WaitForExitAsync();
                if (installer.ExitCode != 0 && !_quitting)
                    Notify("update.auto.failed", "The automatic update did not work: the new version could not be installed");
            }
            catch (Exception ex)
            {
                // async void off a timer: nothing may escape.
                Diag.Note(ex);
                if (!_quitting) Notify("update.auto.failed", "The automatic update did not work: " + NameRules.PlainUpdateFailure(ex));
            }
            finally { _autoUpdating = false; }
        }

        private System.Threading.Timer? _settingsRetry;
        /// <summary>What a recovery flag switches off.</summary>
        [Flags]
        private enum Released { None = 0, Folders = 1, ContextMenu = 2, Startup = 4 }

        /// <summary>
        /// Settings a recovery flag switched off while settings.json could not be
        /// read, each until it is written down or chosen again. A release is the
        /// default value, so a merge that carries only what differs from the
        /// defaults cannot carry it. Touched on the UI thread only.
        /// </summary>
        private Released _pendingRelease;

        /// <summary>When the last of those arrived, in UTC ticks.</summary>
        private long _releasedAt;

        /// <summary>
        /// The waiting releases, laid over <paramref name="merged"/>. The folder
        /// release gives way to a takeover the command line recorded after it
        /// (<see cref="Settings.FoldersTakenAt"/>), a decision, where the file's
        /// own date is any write at all.
        /// </summary>
        private void ApplyPendingReleases(Settings merged)
        {
            if (merged.FoldersTakenAt > _releasedAt) _pendingRelease &= ~Released.Folders;
            if (_pendingRelease.HasFlag(Released.Folders)) merged.SetAsDefaultFileExplorer = false;
            if (_pendingRelease.HasFlag(Released.ContextMenu)) merged.RegisterContextMenu = false;
            if (_pendingRelease.HasFlag(Released.Startup)) merged.StartWithWindows = false;
        }

        /// <summary>
        /// Reads settings.json again every two seconds, for a minute, until it
        /// opens; then takes it on, with whatever was changed in this session
        /// laid over it.
        /// </summary>
        private void RetrySettings()
        {
            int tries = 0;
            _settingsRetry = new System.Threading.Timer(_ =>
            {
                if (_quitting || ++tries > 30)
                {
                    _settingsRetry?.Dispose();
                    return;
                }

                // Still held: try again. Opened and damaged is an answer too, a
                // copy has been kept aside and the defaults are what there is.
                var fresh = Settings.Load(out bool _);
                if (fresh.UnreadableOnDisk) return;

                _settingsRetry?.Dispose();
                PostUi(() =>
                {
                    // A reload from the command line may have taken the file on
                    // already; merging against the defaults again would undo it.
                    if (!_settings.UnreadableOnDisk) return;

                    var merged = Settings.WithChanges(fresh, new Settings(), _settings);
                    // The file's own pairing code; a new one only if it had none.
                    merged.EnsureConnectCode();
                    ApplyPendingReleases(merged);
                    ApplySettings(merged, reload: true);
                    merged.Save();
                    _pendingRelease = Released.None;
                    EnsureInstalledIfTakingOverFolders();
                });
            }, null, 2000, 2000);
        }

        /// <summary>Set by <see cref="Quit"/>; nothing posted after it runs.</summary>
        private volatile bool _quitting;

        /// <summary>
        /// Runs <paramref name="work"/> on the UI thread, unless the application
        /// is on its way out.
        ///
        /// Workers keep raising things after Quit, a Drive notification, a track
        /// failing as its source is torn down, and posting then either threw on
        /// the worker, which is an unhandled exception during exit, or ran against
        /// a tray icon and a window that had already been disposed.
        /// </summary>
        private void PostUi(Action work)
        {
            if (_quitting) return;
            try
            {
                _ui.Post(_ =>
                {
                    if (_quitting) return;
                    work();
                }, null);
            }
            catch
            {
                // The loop that would have run it has gone.
            }
        }

        /// <summary>
        /// Raised on the speech pump thread, so it comes home before it touches
        /// the tray or the window.
        /// </summary>
        private void OnSpeechAvailabilityChanged(string id, string message) =>
            PostUi(() => Notify(id, message));

        /// <summary>
        /// Where a UI Automation notification is raised from, on the UI thread:
        /// the focused control of our window in front, else that window, else
        /// the main window. Screen readers read notifications from the window
        /// you are in; with none of ours in front (hidden in the tray) the main
        /// window is the best there is. Null when no window has a handle yet.
        /// </summary>
        private Control? UiaSpeechTarget()
        {
            if (Form.ActiveForm is { IsDisposed: false, IsHandleCreated: true } front)
            {
                Control here = front;
                while (here is ContainerControl { ActiveControl: { } inner } && inner != here) here = inner;
                return here.IsHandleCreated && !here.IsDisposed ? here : front;
            }
            return _form is { IsDisposed: false, IsHandleCreated: true } main ? main : null;
        }

        /// <summary>Each sign-in's expiry is asked about once.</summary>
        private readonly OncePerSignIn _appleExpiryAsked = new();
        private bool _askingAppleSignIn;

        /// <summary>
        /// Apple refused the Music sign-in (any thread). The failing request
        /// already says why; this offers to open Preferences, Apple Music, once
        /// per sign-in, as a Yes/No question like the WinFsp one. Not while
        /// Preferences or an audio dialog is up (the person is already there, or
        /// busy), and then it is asked the next time instead.
        /// </summary>
        private void OnAppleSignInRejected(string userToken) => PostUi(() =>
        {
            if (_quitting || _askingAppleSignIn || _audioDialogOpen || _form?.PreferencesOpen == true) return;
            if (!_appleExpiryAsked.First(userToken)) return;
            _askingAppleSignIn = true;
            try
            {
                var answer = ShowDriveMessage(
                    AppleMusicClient.ExpiredSentence + Environment.NewLine + Environment.NewLine +
                    "Open Preferences, Apple Music, now?",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                // A quit inside the question's own message loop is not a Yes.
                if (_quitting) return;
                if (answer != DialogResult.Yes)
                {
                    if (_form is { IsDisposed: false, Visible: true } window) window.RestoreListFocusExternally();
                    return;
                }
                if (_audioDialogOpen || _form?.PreferencesOpen == true) return;
                ShowWindow();
                _form?.OpenPreferencesExternally("Apple Music");
            }
            catch (Exception ex) { Diag.Note(ex); }
            finally { _askingAppleSignIn = false; }
        });

        /// <summary>
        /// Google Drive's messages, from whichever thread raised them. While
        /// quitting, PostUi drops everything, and the one message that must not
        /// be dropped comes exactly then: the drain naming the files that did
        /// not reach Drive. Those are held for <see cref="DeliverHeldDriveMessages"/>.
        /// </summary>
        private void OnDriveNotification(string id, string message)
        {
            if (_quitting && _quitNotices.Hold(id, message)) return;
            PostUi(() => Notify(id, message));
        }

        private readonly QuitNotices _quitNotices = new();

        /// <summary>
        /// Says what the Drive drain left behind, on the way out: logged, spoken
        /// (given time to reach NVDA before Program's Speech.Shutdown clears the
        /// queue), and left for the next start to say again, which after a
        /// restart, an update or a sign-out is the first time anybody is there
        /// to hear it. No balloon: the tray icon goes a moment later and takes
        /// it with it.
        /// </summary>
        private void DeliverHeldDriveMessages()
        {
            var held = _quitNotices.TakeHeld();
            if (held.Count == 0) return;
            foreach (var message in held) Program.WriteLog("Google Drive", message);
            QuitNotices.SaveForNextStart(held);
            if (_settings.SpeakEnabled &&
                Notifications.ChannelsFor("drive.save.failed", _settings) == NotificationChannel.Speech)
            {
                foreach (var message in held) Speech.Speak(message);
                Speech.WaitUntilSpoken(TimeSpan.FromSeconds(3));
            }
        }

        /// <summary>
        /// Delivers a message under its catalogue id: to the status bar always,
        /// and spoken as well when Preferences says so.
        ///
        /// An id the catalogue does not know still gets through. A message that
        /// exists in the code and not in the catalogue is a gap in the
        /// catalogue, and swallowing it would hide the very thing that says so.
        /// </summary>
        private void Notify(string id, string message)
        {
            if (string.IsNullOrEmpty(message)) return;

            // An id nothing knows is shown and not spoken, which is what it was
            // before: a gap in the catalogue should be visible without being
            // able to interrupt anybody.
            bool speak = Notifications.ChannelsFor(id, _settings) == NotificationChannel.Speech;

            if (_form is { IsDisposed: false, Visible: true }) _form.AnnounceAudio(message, speak);
            else if (speak && _settings.SpeakEnabled) Speech.Speak(message, _settings.InterruptSpeech);

            // And a Windows notification, if that message is turned on for one.
            WindowsToasts.Raise(id, message, _settings);
        }

        /// <summary>
        /// Puts Google Drive on a letter, in the background.
        ///
        /// Never on the way in to the UI thread: this signs in over the network
        /// and lists the top of the Drive, and this application is the shell
        /// handler for every folder on the machine, it is started afresh on
        /// every folder open, and nothing that waits on Google belongs in that
        /// path.
        /// </summary>
        /// <summary>Raised by every connect asked for, so a retry loop gives way to a newer one.</summary>
        private int _mountAttempt;

        /// <summary>Ten seconds, doubling, at most two minutes.</summary>
        internal static TimeSpan MountRetryWait(int tries) =>
            TimeSpan.FromSeconds(Math.Min(120, 10 * Math.Pow(2, Math.Min(tries, 4))));

        /// <param name="mayConsent">
        /// False at start-up: nobody asked to connect, so a missing or revoked
        /// sign-in is said, never answered with Google's sign-in page in the browser.
        /// </param>
        private void MountGoogleDrive(bool mayConsent = true)
        {
            int attempt = Interlocked.Increment(ref _mountAttempt);
            var goingDown = _driveGoingDown;
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                // A leftover sync root or letter is cleared before a new one is
                // made, as it was when the sweep ran in the constructor.
                await _sweeps;

                // And a disconnect still sending its files finishes first, so
                // Connect pressed straight after it never stands a second volume
                // up beside the old one.
                await goingDown;
                bool ok = await _drive.Mount(_settings, mayConsent: mayConsent);

                // No network yet (started with Windows, before it was up: "No such
                // host is known") is tried again until Google answers. It was
                // tried once, and Drive and every synced folder stayed off until
                // the app was restarted by hand: a day's sync lost while the PC's
                // disk filled. Only network failures; a sign-in is never retried.
                for (int tries = 0; !ok && _drive.FailedOnNetwork; tries++)
                {
                    if (tries == 0)
                    {
                        var why = _drive.Status.Replace("Could not connect: ", "").TrimEnd('.');
                        PostUi(() => Notify("drive.signin.refused",
                            $"Google Drive could not connect yet: {why}. It keeps trying, and syncs once it is back"));
                    }
                    await System.Threading.Tasks.Task.Delay(MountRetryWait(tries));
                    if (_quitting || !_settings.GoogleDriveEnabled || attempt != Volatile.Read(ref _mountAttempt) ||
                        _drive.Mounted) return;
                    // Never a browser from a retry: it only refreshes a saved sign-in.
                    ok = await _drive.Mount(_settings, silently: true, mayConsent: false);
                    if (!ok && !_drive.FailedOnNetwork && !_settings.GoogleDriveEnabled) return;
                }
                PostUi(() =>
                {
                    // A newer Connect took over (and called this one's browser
                    // sign-in off): it speaks for itself.
                    if (attempt != Volatile.Read(ref _mountAttempt)) return;
                    if (ok)
                    {
                        Notify("drive.mounted", $"Google Drive is on {_drive.Letter}");
                        _monitor.SyncNow();

                        // The pane may already be showing the letter from a
                        // previous session's position memory, in which case it is
                        // sitting on an empty folder that is no longer empty.
                        _form?.RefreshIfShowingDrive(_drive.Letter);
                    }
                    else if (_settings.GoogleDriveEnabled && _drive.NeedsWinFsp)
                    {
                        // The drive is a WinFsp volume (4.3.0). Asked, never done
                        // behind somebody's back: it is a driver, and Windows asks too.
                        OfferWinFsp();
                    }
                    else if (_settings.GoogleDriveEnabled && (mayConsent || !_drive.NeedsSignIn))
                    {
                        // Not when Drive was switched off while this was on its way
                        // up: that is a mount being called off, not failing. Nor
                        // at start-up with no sign-in: "sign-in has expired" was
                        // already said.
                        Notify("drive.signin.refused",
                            "Google Drive did not connect. " + _drive.Status);
                    }
                });
            });
        }

        private bool _offeringWinFsp;

        /// <summary>
        /// Asks whether to install WinFsp, the free driver Google Drive needs to
        /// be a real drive, and installs it with Windows' permission prompt.
        /// No (or an install that fails) turns Google Drive off and says so, with
        /// how to turn it back on (Conner, 4.3.0): connecting again from
        /// Preferences asks again. One question at a time.
        /// </summary>
        private void OfferWinFsp()
        {
            if (_offeringWinFsp || _quitting) return;
            _offeringWinFsp = true;
            bool installing = false;
            try
            {
                var body = "Google Drive needs WinFsp, a free driver that lets Explorer Native show Google Drive " +
                           "as a real drive that every program can open, save to and change." +
                           Environment.NewLine + Environment.NewLine +
                           "Install it now? It comes from the WinFsp project's own website, and Windows will ask " +
                           "for permission." +
                           Environment.NewLine + Environment.NewLine + WinFspSetup.Credit;
                var answer = ShowDriveMessage(body, MessageBoxButtons.YesNo, MessageBoxIcon.Question);

                // A quit that ran inside the question's own message loop (an
                // install's or update's <exit>, Exit in the tray, Ctrl+R) ended it
                // without an answer. That is not No: turning Drive off now saved
                // over Quit's last save, and the next copy started with Drive off.
                if (_quitting) return;
                if (answer != DialogResult.Yes)
                {
                    TurnOffDriveWithoutWinFsp(null);
                    return;
                }

                Notify("drive.winfsp.installing", "Installing WinFsp");
                // Stays set until the install ends, so pressing Connect during a
                // slow download cannot start a second install on the same file.
                installing = true;
                _ = System.Threading.Tasks.Task.Run(async () =>
                {
                    string? problem;
                    try { problem = await WinFspSetup.InstallAsync(GoogleDrive.Trace, CancellationToken.None); }
                    catch (Exception ex) { problem = ex.Message; }
                    PostUi(() =>
                    {
                        _offeringWinFsp = false;
                        if (problem != null) TurnOffDriveWithoutWinFsp(problem);
                        else if (_settings.GoogleDriveEnabled && !_quitting) MountGoogleDrive();
                    });
                });
            }
            finally { if (!installing) _offeringWinFsp = false; }
        }

        /// <summary>
        /// Google Drive switched off because WinFsp is not there: saved, so it is
        /// not asked about at every start, and said in an error the person has
        /// to dismiss, with the way back.
        /// </summary>
        private void TurnOffDriveWithoutWinFsp(string? problem)
        {
            // Never after Quit's last save: an update never changes a setting.
            if (_quitting) return;
            _settings.GoogleDriveEnabled = false;
            try { _settings.Save(); } catch (Exception ex) { Diag.Note(ex); }
            _drive.Unmount();

            var body = (problem == null
                           ? "Google Drive is turned off, because it needs WinFsp to work."
                           : $"WinFsp did not install: {problem}. Google Drive is turned off, because it needs WinFsp to work.") +
                       Environment.NewLine + Environment.NewLine +
                       "Your synced folders are paused until it is back on. You can turn it back on in Preferences, " +
                       "Google Drive: press Connect Google Drive, and Explorer Native offers to install WinFsp again.";
            // A dialog to dismiss rather than a notification: it changed a setting,
            // and NVDA reads the dialog, so saying it as well would say it twice.
            GoogleDrive.Trace("Google Drive turned off: " + (problem ?? "WinFsp was not installed"));
            ShowDriveMessage(body, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        /// <summary>
        /// Files other programs saved on the Drive letter that are still only in
        /// memory (4.3.0 keeps nothing on the disk). Quitting sends them first,
        /// for up to a minute, but a slow connection or a file still being
        /// written can leave one behind, so somebody quitting is told first.
        /// </summary>
        /// <param name="before">What Explorer Native does once they are sent: "closes", "restarts", "disconnects".</param>
        /// <param name="question">The question itself, naming the action: "Quit anyway?".</param>
        /// <param name="owner">The dialog asking (Preferences), which owns the question; null for the window.</param>
        internal bool ConfirmUnsavedDrive(string before, string question, IWin32Window? owner = null)
        {
            var names = _drive.UploadNames;
            if (names.Count == 0) return true;
            var what = names.Count == 1
                ? $"{names[0]} is still on its way to Google Drive."
                : $"{names.Count} files are still on their way to Google Drive, including {string.Join(", ", names.Take(3))}.";
            var text = what + $" Explorer Native finishes sending them before it {before}, which can take up to a minute, " +
                       "but anything still being written by another program will not be saved. " + question;
            var answer = owner != null
                ? MessageBox.Show(owner, text, "Explorer Native", MessageBoxButtons.YesNo, MessageBoxIcon.Warning)
                : ShowDriveMessage(text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (answer == DialogResult.Yes) return true;
            if (owner == null && _form is { IsDisposed: false, Visible: true } window) window.RestoreListFocusExternally();
            return false;
        }

        /// <summary>
        /// The last Drive teardown started by <see cref="UnmountInBackground"/>.
        /// A new mount waits for it, so the old volume is gone before a new one
        /// takes its letter, and Quit waits for it, so its drain is not cut
        /// short by the process ending.
        /// </summary>
        private System.Threading.Tasks.Task _driveGoingDown = System.Threading.Tasks.Task.CompletedTask;

        /// <summary>
        /// Takes Drive off its letter on a worker. Unmounting drains the files
        /// other programs saved there for up to a minute (DriveMount.DrainFor),
        /// and on the UI thread that froze Preferences and the window, with
        /// NVDA silent, for as long. Said when there is something to wait for;
        /// "Google Drive disconnected" follows when it is done.
        /// </summary>
        private void UnmountInBackground()
        {
            var names = _drive.UploadNames;
            if (names.Count > 0)
                Notify("drive.disconnecting", names.Count == 1
                    ? $"Sending {names[0]} to Google Drive before it disconnects"
                    : $"Sending {names.Count} files to Google Drive before it disconnects");
            _driveGoingDown = _driveGoingDown.ContinueWith(_ =>
            {
                try { _drive.Unmount(); } catch (Exception ex) { Diag.Note(ex); }
            }, CancellationToken.None, System.Threading.Tasks.TaskContinuationOptions.None,
                System.Threading.Tasks.TaskScheduler.Default);
        }

        private DialogResult ShowDriveMessage(string body, MessageBoxButtons buttons, MessageBoxIcon icon)
        {
            var owner = _form is { IsDisposed: false, Visible: true } ? _form : null;
            return owner != null
                ? MessageBox.Show(owner, body, "Explorer Native", buttons, icon)
                : MessageBox.Show(body, "Explorer Native", buttons, icon);
        }
        /// <param name="reload">
        /// The file was changed from outside, a command-line flag, rather
        /// than by somebody pressing OK in Preferences. Nothing is announced,
        /// no shortcut dialog is put up again, and Drive is only connected when
        /// the change is what switched it on: a reload used to open a Google
        /// sign-in page from an unattended install.
        /// </param>
        public void ApplySettings(Settings settings, bool reload = false)
        {
            bool driveWasOn = _settings.GoogleDriveEnabled;
            bool webWasOn = _settings.WebAppEnabled;
            int portWas = _connect?.ListenPort ?? _settings.WebAppPort;
            // Only a port setting that changed is acted on. On the fallback port
            // for this session (see StartConnect) the saved port differs from
            // the one listening, and OK on any page tried it, failed, and saved
            // the fallback over it.
            bool portSettingChanged = settings.WebAppPort != _settings.WebAppPort;
            int savedPortWas = _settings.WebAppPort;
            string? letterWas = _settings.GoogleDriveLetter;
            _settings = settings;
            // A new sign-in closes the player's page too: it keeps the token it
            // started with, so every play kept failing on the old one.
            if (AppleMusic.Configure(settings.AppleMusicUserToken)) AppleMusicPlayer.SignInChanged();
            AppleMusic.Autoplay = settings.AppleMusicAutoplay;
            // Import, Reset or an outside reload: the player takes the modes too.
            AppleMusicPlayer.SetModes(settings.AppleMusicShuffle,
                Enum.TryParse<AppleMusicPlayer.RepeatMode>(settings.AppleMusicRepeat, true, out var reloadedRepeat)
                    ? reloadedRepeat : AppleMusicPlayer.RepeatMode.Off);
            bool portMoved = false;
            if (_connect != null && portSettingChanged && settings.WebAppPort != portWas)
            {
                // Preferences checked the port before OK; it can still have been
                // taken since, in which case the old one is kept and said.
                if (_connect.Rebind(settings.WebAppPort)) portMoved = true;
                else if (reload)
                {
                    // The file's port arriving late (settings.json was locked at
                    // startup, or a command-line reload). Busy now, so the port in
                    // use carries on for this session only, exactly as at startup.
                    // Never written back: that wrote the defaults' 47810 over the
                    // port the person chose.
                    Notify("webapp.port.fallback",
                        $"Port {settings.WebAppPort} is in use by another program, so the web app is using port " +
                        $"{portWas} until Explorer Native next starts. Port {settings.WebAppPort} is still your setting");
                }
                else
                {
                    Notify("webapp.port.failed", (_connect.ListenProblem ?? "That port could not be used.") +
                                                 $" The web app stays on port {portWas}.");
                    // What was saved before OK, not the port listening: on this
                    // session's fallback port the two differ, and saving the
                    // fallback lost the person's own port for good.
                    settings.WebAppPort = savedPortWas;
                    settings.Save();
                }
            }
            if (webWasOn != settings.WebAppEnabled || portMoved) ReconcileWebApp(portWas);
            ApplyFileServers(announce: !reload);

            // Switched back on in Preferences since: that choice stands over a
            // release still waiting for the file to open, that one setting,
            // and only when it is on. OK on anything else leaves the rest.
            if (!reload)
            {
                if (settings.SetAsDefaultFileExplorer) _pendingRelease &= ~Released.Folders;
                if (settings.RegisterContextMenu) _pendingRelease &= ~Released.ContextMenu;
                if (settings.StartWithWindows) _pendingRelease &= ~Released.Startup;
            }
            _tray.Text = TrayTooltip(settings);

            // Program's own two dialogs have no Settings to read, so the name is
            // handed forward whenever it changes rather than looked up.
            Program.RememberTitle(settings);

            ApplyAudioSettings();

            // Somebody has just been in Preferences, so what the shortcuts ended
            // up being is an answer rather than chatter.
            RegisterHotkeys(announce: !reload, dialog: !reload);
            // Not against defaults standing in for a file that could not be
            // opened; see the constructor. RetrySettings settles it once it opens.
            if (!_settings.UnreadableOnDisk)
            {
                EnsureInstalledIfTakingOverFolders();
                ShellRegistration.SetStartup(_settings.StartWithWindows);
            }

            // Reconcile records where the executable was when the registry was
            // written, and that has to be saved or it is recomputed as "moved" on
            // every single launch, rewriting the shell entries each time for no
            // reason. The constructor already did this; here it was dropped,
            // because Program.ApplySettings saves *before* calling us.
            if (!_settings.UnreadableOnDisk && ShellRegistration.Reconcile(_settings)) _settings.Save();

            // Reconnecting is what OK on the Google Drive page means. It is also
            // the way back from an expired sign-in, because consent is allowed on
            // a deliberate connect and nowhere else.
            if (_settings.GoogleDriveEnabled)
            {
                if ((!reload || !driveWasOn) && (!_drive.Mounted || _drive.NeedsSignIn)) MountGoogleDrive();

                // A new letter in Preferences moves a mounted drive straight
                // away. It used to wait for the next start, so changing it
                // appeared to do nothing. Only a new letter: OK on anything else
                // left a drive on its fallback letter unmounted and mounted again.
                if (GoogleDrive.LetterSettingChanged(letterWas, _settings.GoogleDriveLetter) &&
                    _drive.MoveLetter(_settings.GoogleDriveLetter) is (string from, string to))
                {
                    _form?.DriveLetterMoved(from, to);
                    Notify("drive.mounted", $"Google Drive is on {to}");
                }

                // The Trash folder comes or goes at once: the root lists again.
                _drive.SetShowTrash(_settings.ShowDriveTrash);
            }
            else
            {
                // Unconditionally: a mount still on its way up is not Mounted yet,
                // and would otherwise arrive after Drive had been switched off.
                // In the background: see UnmountInBackground.
                UnmountInBackground();
            }

            _monitor.Reload(_settings.DriveSyncPairs);
            _form?.ApplyNewSettings(settings);
        }

        /// <summary>
        /// Makes sure there is an installed copy before folders are pointed at
        /// one.
        ///
        /// Ticking the box in Preferences would otherwise register whichever
        /// executable happened to be running, and if that is a build output,
        /// the next rebuild replaces it and the next clean deletes it, taking
        /// every folder on the machine with it. Installing first means the
        /// registry names a copy that only an explicit install ever touches.
        /// </summary>
        private void EnsureInstalledIfTakingOverFolders()
        {
            if (!_settings.SetAsDefaultFileExplorer) return;
            if (AppInstall.IsInstalled) return;

            var result = AppInstall.Install();
            if (result.Ok)
            {
                // Worth saying because it happened without being asked for: the
                // box that was ticked said "open folders with this", and a copy
                // of the application appearing somewhere else on disk is not
                // what that sounds like.
                Notify("install.done", "Installed to " + AppInstall.Directory);
                return;
            }

            Notify("install.failed",
                "Could not install a permanent copy, so folders will open this build instead. " +
                "Rebuilding the project will break that. " + result.Problem);
        }

        /// <summary>
        /// The tray tooltip follows the window title, and is capped: Windows
        /// silently discards a NotifyIcon.Text over 63 characters, tooltip and
        /// all, leaving an icon with no name at all.
        /// </summary>
        private static string TrayTooltip(Settings settings)
        {
            // Cut between whole characters: a plain [..63] could split an emoji.
            return Settings.CutAtCharacter(settings.DisplayTitle, 63);
        }

        /// <summary>
        /// Claims every global shortcut the application wants, and reports the
        /// ones Windows would not give it in a single message.
        ///
        /// One balloon rather than one per failure: changing a modifier in
        /// Preferences can easily invalidate several audio shortcuts at once, and
        /// eight notifications in a row is not a report, it is a punishment.
        ///
        /// <paramref name="announce"/> is false on the way in. What succeeded is
        /// only news when something has just been changed, and the constructor
        /// runs on the path that opens every folder on the machine, a catalogue
        /// lookup per shortcut there would be nine of them before the window.
        /// What *failed* is still reported on both paths, because a shortcut that
        /// was working yesterday and is not today is worth hearing about whether
        /// or not anybody touched it.
        /// </summary>
        private void RegisterHotkeys(bool announce = false, bool dialog = true)
        {
            _hotkeys.UnregisterAll();

            var taken = new List<string>();
            var registered = new List<string>();

            // Two actions given the same keys is not another application's
            // fault, and saying that it is sends somebody hunting for a program
            // that does not exist. The Preferences dialog refuses a duplicate,
            // but settings.json is a text file people are meant to be able to
            // edit, and Settings.Validated deliberately leaves shortcuts alone.
            var claimedBy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var duplicates = new List<string>();

            // Keys Windows was never asked for, because they are not the sort of
            // thing it will take. Kept apart from `taken` for the same reason
            // duplicates are: a bare letter is refused here, by Shortcut
            // .CanRegister, and reporting that as "another application already
            // owns it" sends somebody hunting for a program that does not exist.
            // Preferences will not offer one, but settings.json is a file people
            // are meant to be able to edit and Settings.Validated deliberately
            // leaves shortcuts alone.
            var unusable = new List<string>();

            // Combinations the application will not hand to Windows whatever the
            // settings file says. A global registration is exclusive machine-wide,
            // so a shortcut of Ctrl+C would take copying away from every program
            // on the computer, this one included, whose own Copy would then never
            // see the key. Preferences refuses these as they are typed;
            // settings.json is a text file people are invited to edit, and
            // Settings.Validated deliberately leaves shortcut text alone, so the
            // refusal has to exist here too.
            var reserved = new List<string>();

            // Text in the file that names no key at all ("Ctrl+Alt+KeyCode", a
            // mouse button, a modifier on its own, a typo). Parse gives None for
            // it, which used to be skipped as "not set", so the shortcut the
            // person typed simply never worked and nothing said why.
            var unreadable = new List<string>();

            HotkeyTrace($"RegisterHotkeys: player={_settings.AudioPlayerEnabled} " +
                        $"window={_settings.GlobalHotkeyEnabled}");

            // An unset window shortcut is not one another application has taken.
            if (_settings.GlobalHotkeyEnabled &&
                new Shortcut(_settings.HotkeyModifiers, _settings.HotkeyKey).IsAssigned)
            {
                var window = new Shortcut(_settings.HotkeyModifiers, _settings.HotkeyKey);
                if (window.IsAssigned) claimedBy[window.ToString()] = "show the window";

                if (!Shortcut.IsUsable((Keys)window.Key))
                    unreadable.Add($"{window} (show the window)");
                else if (window.IsAssigned && ReservedShortcuts.OwnerOf(window) is { } windowOwner)
                    reserved.Add($"{window} (show the window) is kept for {windowOwner}");
                else if (window.IsAssigned && !window.CanRegister)
                    unusable.Add($"{window} (show the window)");
                else if (!_hotkeys.Register(HotkeyManager.MainWindowHotkeyId, window))
                    taken.Add(window.IsAssigned ? window.ToString() + " (show the window)" : "the window shortcut");
                else if (window.IsAssigned) registered.Add(window.ToString());
            }

            if (_settings.AudioPlayerEnabled)
            {
                foreach (var action in AudioActions.All)
                {
                    var text = action.Get(_settings);
                    var shortcut = Shortcut.Parse(text);
                    var label = action.Label.ToLowerInvariant();

                    // Not set at all is a choice, not a failure. Only something
                    // the user asked for and did not get is worth reporting.
                    if (!shortcut.IsAssigned)
                    {
                        if (!string.IsNullOrWhiteSpace(text)) unreadable.Add($"\"{text.Trim()}\" ({label})");
                        continue;
                    }

                    var keys = shortcut.ToString();

                    // Compared as text because that is how they are stored and
                    // how Preferences shows them, and because parsing normalises
                    // "ctrl+alt+p" and "Ctrl+Alt+P" to the same thing.
                    if (claimedBy.TryGetValue(keys, out var owner))
                    {
                        duplicates.Add($"{keys} is already used by {owner}, so {label} did not get it.");
                        continue;
                    }
                    claimedBy[keys] = label;

                    // Before anything is offered to Windows, because the whole
                    // problem is that Windows would accept it.
                    if (ReservedShortcuts.OwnerOf(shortcut) is { } spokenFor)
                    {
                        reserved.Add($"{keys} ({label}) is kept for {spokenFor}");
                        continue;
                    }

                    if (!shortcut.CanRegister)
                    {
                        unusable.Add($"{keys} ({label})");
                        continue;
                    }

                    // Not global: claimed only while this application is in front,
                    // so another program owning it cannot be known yet.
                    if (!AudioActions.IsGlobal(_settings, action.Action))
                    {
                        if (_hotkeys.RegisterLocal(AudioActions.HotkeyId(action.Action), shortcut))
                            registered.Add(keys);
                    }
                    else if (!_hotkeys.Register(AudioActions.HotkeyId(action.Action), shortcut))
                        taken.Add($"{keys} ({label})");
                    else registered.Add(keys);
                }
            }

            if (reserved.Count > 0)
                Notify("hotkey.duplicate",
                    string.Join(" ", reserved) +
                    ". A global shortcut is taken from every application on this computer, " +
                    "so these were left unregistered. Pick different keys in Preferences.");

            if (unusable.Count > 0)
                Notify("hotkey.failed",
                    string.Join(", ", unusable) +
                    " cannot be a global shortcut: one needs Control, Alt or the Windows key, or a media key. " +
                    "On its own that key would stop working everywhere else.");

            if (duplicates.Count > 0)
                Notify("hotkey.duplicate",
                    string.Join(" ", duplicates) + " Pick different keys in Preferences.");

            if (unreadable.Count > 0)
                Notify("hotkey.failed",
                    string.Join(", ", unreadable) +
                    " in the settings file is not a key combination, so it was left unregistered. " +
                    "Pick keys in Preferences.");

            // One dialog for all three, never one each. Two of these posted
            // together arrive about ten milliseconds apart, and the second opens
            // *inside the first one's modal loop*, so they stack, and a screen
            // reader announces only the one on top. Measured with NVDA's own
            // speech log: the second dialog was read out in full, title, body and
            // button, and the first was never announced as a dialog at all. It
            // was still there underneath, waiting to be found by somebody who had
            // no way of knowing it existed.
            if (dialog && (reserved.Count > 0 || duplicates.Count > 0 || unusable.Count > 0 || unreadable.Count > 0))
                ShowShortcutDialog(reserved, duplicates, unusable, unreadable);

            if (taken.Count > 0)
                Notify("hotkey.failed",
                    "Another application already owns " + string.Join(", ", taken) +
                    ". They still work while Explorer Native is in front. To use them everywhere, pick different keys in Preferences.");

            if (announce && registered.Count > 0)
                Notify("hotkey.registered", string.Join(", ", registered) + " registered");

            HotkeyTrace($"RegisterHotkeys done: registered={registered.Count} " +
                        $"reserved={reserved.Count} unusable={unusable.Count} " +
                        $"duplicate={duplicates.Count} unreadable={unreadable.Count} taken={taken.Count}");
        }

        /// <summary>
        /// Shortcut registration, written down as it happens.
        ///
        /// Null unless a harness is watching, exactly like
        /// <see cref="PerfCounters"/>. This
        /// path decides what every global key on the machine does and it reports
        /// its outcomes through notifications and a dialog, which is to say,
        /// through the very things that were not appearing when it needed
        /// investigating. Set EXPLORERNATIVE_HOTKEYLOG to a file path.
        /// </summary>
        private static void HotkeyTrace(string line)
        {
            var path = Environment.GetEnvironmentVariable("EXPLORERNATIVE_HOTKEYLOG");
            if (string.IsNullOrEmpty(path)) return;

            try
            {
                System.IO.File.AppendAllText(path,
                    DateTime.Now.ToString("HH:mm:ss.fff") + "  " + line + Environment.NewLine);
            }
            catch
            {
                // A diagnostic that cannot be written is not a reason to stop.
            }
        }

        /// <summary>
        /// Says out loud that a shortcut did not take, in a window that has to be
        /// answered.
        ///
        /// Preferences refuses all three of these as they are typed, so anything
        /// reaching here arrived by editing settings.json, which is the one route
        /// where silence is worst. Somebody who has just hand-edited a file to get
        /// a shortcut they were told they could not have will conclude, from a key
        /// that does nothing, that the edit did not take: and the natural next
        /// move is to try harder, not to look in the status bar. A status line is
        /// gone in four seconds and a tray balloon may never appear at all, and
        /// this is exactly the moment somebody is watching for an answer.
        ///
        /// The duplicate case is the quietest of the three and the most misleading.
        /// One of the two keys works perfectly, so what it looks like is not "my
        /// settings clash" but "this action is broken", and which of the two
        /// survives depends on the order this walks the list, which is nothing
        /// anybody can see from the file.
        ///
        /// **One dialog, never one per problem.** Two posted together arrive about
        /// ten milliseconds apart and the second opens inside the first's modal
        /// loop, so they stack. Measured with NVDA's speech log: the second was
        /// read out in full, title, body, button, and the first was never
        /// announced as a dialog at all, while still sitting underneath waiting to
        /// be found by somebody with no way of knowing it was there.
        ///
        /// `taken` is deliberately not here. Another application owning a key is
        /// not a mistake in the settings file and is not always true twice running,
        /// so it stays a notification: a modal dialog on every single launch,
        /// because something else on the machine claimed a combination first, is
        /// how a warning teaches people to dismiss warnings.
        ///
        /// Posted rather than shown inline. This runs from the constructor, before
        /// there is a window to own a dialog or a message loop to pump one, and a
        /// modal window put up at that point stops the application appearing at
        /// all until it is dismissed, a file manager that looks like it failed to
        /// start, in answer to a shortcut being wrong.
        /// </summary>
        private void ShowShortcutDialog(
            List<string> reserved, List<string> duplicates, List<string> unusable, List<string> unreadable)
        {
            const string Title = "Some shortcuts were not set";

            var lines = new List<string>();
            lines.AddRange(reserved);
            lines.AddRange(duplicates);
            foreach (var one in unusable)
                lines.Add($"{one} has no Control, Alt or Windows key.");
            foreach (var one in unreadable)
                lines.Add($"{one} is not a key combination.");

            // Only the reasons that apply. A paragraph about keys being used
            // twice, in a dialog raised because a key was a function key, is one
            // more thing to listen through before reaching the part that is
            // about you.
            var why = new List<string>();

            if (reserved.Count > 0)
                why.Add("A global shortcut is taken from every application on this computer, " +
                        "this one included. Setting one of these would stop that key doing its " +
                        "usual job everywhere, and nothing would warn you, because as far as " +
                        "Windows is concerned nothing went wrong.");

            if (duplicates.Count > 0)
                why.Add("Windows gives a combination to one registration only, so the second " +
                        "action never receives the key at all. Which one keeps it is decided " +
                        "by the order the settings are read, not by anything you can see.");

            if (unusable.Count > 0)
                why.Add("A global shortcut needs Control, Alt or the Windows key, or else a media key. " +
                        "On its own, a letter would stop typing that letter everywhere else.");

            if (unreadable.Count > 0)
                why.Add("A shortcut is written as modifiers and one key, such as Ctrl+Alt+P. " +
                        "What the settings file has there names no key this application can register.");

            var body =
                (lines.Count == 1
                    ? "This shortcut was not registered:"
                    : "These shortcuts were not registered:") +
                Environment.NewLine + Environment.NewLine +
                "    " + string.Join(Environment.NewLine + "    ", lines) +
                Environment.NewLine + Environment.NewLine +
                string.Join(Environment.NewLine + Environment.NewLine, why) +
                Environment.NewLine + Environment.NewLine +
                "Everything else in the settings file was applied. Press OK to choose different keys.";

            // OK goes straight to where the keys are chosen (Conner's request):
            // the audio shortcuts window, or the Hotkey page when only the
            // window's own shortcut is wrong.
            bool audio = lines.Exists(l => !l.Contains("(show the window)"));

            HotkeyTrace($"dialog queued: {lines.Count} lines " +
                        $"(reserved={reserved.Count} duplicate={duplicates.Count} unusable={unusable.Count} " +
                        $"unreadable={unreadable.Count})");

            PostUi(() =>
            {
                try
                {
                    HotkeyTrace("dialog delegate running");
                    var owner = _form is { IsDisposed: false, Visible: true } ? _form : null;
                    if (owner != null)
                        MessageBox.Show(owner, body, Title,
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    else
                        MessageBox.Show(body, Title,
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    HotkeyTrace("dialog dismissed");

                    if (_quitting || _audioDialogOpen || _form?.PreferencesOpen == true) return;
                    ShowWindow();
                    _form?.OpenPreferencesExternally(audio ? "Audio" : "Hotkey", openShortcuts: audio);
                }
                catch (Exception ex)
                {
                    // A dialog that cannot be shown must not take the startup it
                    // was reporting on down with it. The notification above has
                    // already said the same thing.
                    HotkeyTrace("dialog threw: " + ex);
                }
            });
        }

        private void OnHotkey(int id)
        {
            // Any hotkey press ends the previous key's repeat, including this
            // one's own, a second press is a new hold, not a continuation.
            _hold.Stop();

            if (id == HotkeyManager.MainWindowHotkeyId) { ToggleWindow(); return; }

            var action = AudioActions.ByHotkeyId(id);
            if (action == null) return;

            RunAudioAction(action.Action);

            // Every hotkey is registered with MOD_NOREPEAT, so this press is the
            // only message Windows will send. Holding the key repeats from here.
            if (action.AllowRepeat)
            {
                _hold.Start(
                    Shortcut.Parse(action.Get(_settings)),
                    action.HoldDelayMilliseconds > 0
                        ? action.HoldDelayMilliseconds
                        : HoldRepeat.Delay,
                    action.RepeatMilliseconds > 0
                        ? action.RepeatMilliseconds
                        : HoldRepeat.Interval,
                    repeat => RunAudioAction(action.Action, repeat));
            }
        }

        /// <summary>
        /// One step of a held key, grown by how long it has been held, with the
        /// ceiling taken from the action's own entry, so the list stays the one
        /// place that says how an action behaves.
        /// </summary>
        private int Step(AudioAction action, int step, int repeat)
        {
            // Always accelerating. It was a preference, and without it the
            // repeat rate is beside the point, one percent of volume fifty
            // times a second still takes two seconds to cross the dial. A tap is
            // exactly one step whatever this does, so there was never anything
            // for the switch to protect.
            var info = AudioActions.For(action);
            return AudioActions.Accelerated(step, repeat, accelerate: true,
                info.AccelerationCap, info.AccelerationEvery);
        }

        public void RunAudioAction(AudioAction action) => RunAudioAction(action, 0);

        /// <summary>
        /// <paramref name="repeat"/> is 0 for a press and counts up while the key
        /// is held, so the steps that should accelerate can.
        /// </summary>
        public void RunAudioAction(AudioAction action, int repeat)
        {
            // The dialogs are modal, and global shortcuts still arrive while one
            // is up, so pressing a dialog's key again opened a second on top,
            // and cancelling the outer one then put back values the inner one
            // had just applied and saved. One at a time.
            //
            // And they do not claim the player's messages. A command's thread is
            // marked so the message it causes can replace its generic one; held
            // for the whole of a dialog, that mark swallowed everything the player
            // said in the meantime but the last.
            if (action is AudioAction.SpeedDialog or AudioAction.DeviceDialog or AudioAction.LimiterDialog
                or AudioAction.EqualiserDialog or AudioAction.PitchDialog or AudioAction.SilenceDialog or AudioAction.UpNext
                or AudioAction.AmbienceDialog)
            {
                if (_audioDialogOpen) return;
                if (_form?.PreferencesOpen == true)
                {
                    Notify("error.generic", "Close Preferences first");
                    return;
                }
                _audioDialogOpen = true;
                ExplorerNative.MainForm.AudioDialogOpen = true;
                try { RunAudioActionCore(action, repeat); }
                finally
                {
                    _audioDialogOpen = false;
                    ExplorerNative.MainForm.AudioDialogOpen = false;

                    // Whatever was held back while the dialog was up, a reload,
                    // a track started, goes to the player now.
                    if (_audioApplyPending)
                    {
                        _audioApplyPending = false;
                        ApplyAudioSettings();
                    }
                }
                return;
            }

            // Marks this thread as the one whose notifications belong to this
            // command. Restored rather than cleared, because the tray menu can
            // run an action from inside another one.
            int previousThread = _actionThread;
            _actionThread = Environment.CurrentManagedThreadId;
            long tracedAt = Environment.TickCount64;
            try { RunAudioActionCore(action, repeat); }
            finally
            {
                _actionThread = previousThread;
                // For EXPLORERNATIVE_HOTKEYLOG: how a held key really ran, both players.
                HotkeyTrace($"{action} repeat {repeat} took {Environment.TickCount64 - tracedAt}ms, volume {_audio.VolumePercent}, apple {(AppleMusicPlayer.IsActive ? AppleMusicPlayer.VolumePercent : -1)}");
            }
        }

        private void RunAudioActionCore(AudioAction action, int repeat)
        {
            // A new press starts a new hold: every path below says its edge
            // messages ("maximum", "Nothing is loaded") once per hold.
            if (repeat == 0) _saidThisHold.Clear();

            // Apple Music's shuffle can be set before anything plays, like in Apple Music itself.
            if (action == AudioAction.ToggleShuffle)
            {
                var said = AppleMusicPlayer.ToggleShuffle();
                _settings.AppleMusicShuffle = AppleMusicPlayer.Shuffle;
                SayAudio("applemusic.shuffle", said);
                return;
            }
            if (action == AudioAction.UpNext)
            {
                ShowUpNext();
                return;
            }
            if (action == AudioAction.Lyrics)
            {
                ShowLyrics();
                return;
            }

            // Apple Music plays in its own player, so the same keys drive it while
            // it is the thing playing. The processing (speed, pitch, equaliser,
            // limiter, silence) is the built-in player's own settings, which
            // Apple's player is handed and does to its own sound (6.2.0).
            if (AppleMusicPlayer.IsActive)
            {
                if (action == AudioAction.ToggleRepeat)
                {
                    CycleAppleRepeat();
                    return;
                }
                if (action is AudioAction.SpeedUp or AudioAction.SpeedDown)
                {
                    // Said as the built-in player says it: the finer name
                    // ("Speed normal", "Already at 400 percent") once per hold.
                    string said = StepSpeed(action == AudioAction.SpeedUp ? 1 : -1);
                    var (finer, finerSaid) = TakePlayerNotification();
                    if (finer != null && !_saidThisHold.Add(finer)) SayAudio(null, finerSaid ?? said, speak: false);
                    else SayAudio(finer ?? AudioActions.For(action).NotificationId, finerSaid ?? said);
                    return;
                }
                string m = action switch
                {
                    AudioAction.PlayPause => AppleMusicPlayer.TogglePlayPause(),
                    AudioAction.Stop => AppleMusicPlayer.Stop(),
                    AudioAction.VolumeUp => ChangeAppleVolume(Step(action, VolumeStepPercent, repeat)),
                    AudioAction.VolumeDown => ChangeAppleVolume(-Step(action, VolumeStepPercent, repeat)),
                    AudioAction.SeekBackward => AppleMusicPlayer.Seek(-Step(action, _settings.AudioSeekSeconds, repeat)),
                    AudioAction.SeekForward => AppleMusicPlayer.Seek(Step(action, _settings.AudioSeekSeconds, repeat)),
                    AudioAction.SeekBackwardLong => AppleMusicPlayer.Seek(-Step(action, _settings.AudioLongSeekSeconds, repeat)),
                    AudioAction.SeekForwardLong => AppleMusicPlayer.Seek(Step(action, _settings.AudioLongSeekSeconds, repeat)),
                    AudioAction.RestartTrack => AppleMusicPlayer.SeekToStart(),
                    AudioAction.NextTrack => AppleMusicPlayer.SkipToNext(),
                    AudioAction.PreviousTrack => AppleMusicPlayer.SkipToPrevious(),
                    AudioAction.WhatIsPlaying => AppleMusicPlayer.Describe(),
                    AudioAction.SayElapsed => AppleMusicPlayer.DescribeElapsed(),
                    AudioAction.SayRemaining => AppleMusicPlayer.DescribeRemaining(),
                    AudioAction.SayTotal => AppleMusicPlayer.DescribeTotal(),
                    AudioAction.Mute => AppleMusicPlayer.ToggleMute(),
                    // The output device is the one thing here both players share.
                    AudioAction.DeviceDialog => ShowDeviceDialog(),
                    // The same dialogs, on the same settings; each change is
                    // handed to Apple's player as it is made (PushAppleEffects).
                    AudioAction.SpeedDialog => ShowSpeedDialog(),
                    AudioAction.LimiterDialog => ShowLimiterDialog(),
                    AudioAction.EqualiserDialog => ShowEqualiserDialog(),
                    AudioAction.PitchDialog => ShowPitchDialog(),
                    AudioAction.SilenceDialog => ShowSilenceDialog(),
                    AudioAction.AmbienceDialog => ShowAmbienceDialog(),
                    _ => "",
                };
                if (m.Length == 0) return;
                // File the answer under what happened, as the built-in player
                // does: resumed is not paused, unmuted is not muted, the cap is
                // volume.max, and "Nothing is playing" is said whatever the
                // key's own category is switched to.
                string id = AudioActions.For(action).NotificationId;
                switch (action)
                {
                    case AudioAction.PlayPause:
                        id = m == "Paused" ? "audio.pause" : "audio.resume";
                        break;
                    case AudioAction.Mute:
                        id = m == "Muted" ? "volume.muted" : "volume.unmuted";
                        break;
                    case AudioAction.VolumeUp when AppleMusicPlayer.VolumePercent == AudioPlayer.LoudestPercent:
                        id = "volume.max";
                        break;
                    case AudioAction.VolumeUp when m.Contains("boosted", StringComparison.Ordinal):
                        id = "volume.gain";
                        break;
                    case AudioAction.VolumeDown when AppleMusicPlayer.VolumePercent == 0:
                        id = "volume.min";
                        break;
                    case AudioAction.WhatIsPlaying or AudioAction.SayElapsed
                        or AudioAction.SayRemaining or AudioAction.SayTotal:
                        break;
                    default:
                        if (m == "Nothing is playing") id = "audio.nothing";
                        break;
                }
                // Held at an end, or with nothing loaded, the same sentence came
                // back on every repeat; said once, then only shown.
                if (id is "volume.max" or "volume.min" or "audio.nothing" && !_saidThisHold.Add(id))
                    SayAudio(null, m, speak: false);
                else
                    SayAudio(id, m);
                return;
            }

            // Play on a station that stopped connects to it again. Through the
            // worker every Enter uses: done inline it held the window and every
            // key for as long as the station took to answer, up to 45 seconds.
            if (action == AudioAction.PlayPause && _audio.LiveEnded)
            {
                PlayAudioFile(_audio.NowPlayingPath);
                return;
            }

            string message = action switch
            {
                AudioAction.PlayPause => _audio.TogglePlayPause(),
                AudioAction.Stop => _audio.Stop(),
                AudioAction.VolumeUp => ChangeVolume(Step(action, VolumeStepPercent, repeat)),
                AudioAction.VolumeDown => ChangeVolume(-Step(action, VolumeStepPercent, repeat)),
                AudioAction.Mute => _audio.ToggleMute(),
                AudioAction.SeekBackward => _audio.Seek(-Step(action, _settings.AudioSeekSeconds, repeat)),
                AudioAction.SeekForward => _audio.Seek(Step(action, _settings.AudioSeekSeconds, repeat)),
                AudioAction.SeekBackwardLong => _audio.Seek(-Step(action, _settings.AudioLongSeekSeconds, repeat)),
                AudioAction.SeekForwardLong => _audio.Seek(Step(action, _settings.AudioLongSeekSeconds, repeat)),
                AudioAction.RestartTrack => _audio.SeekToFraction(0),
                AudioAction.NextTrack => PlayNeighbourFile(+1),
                AudioAction.PreviousTrack => PlayNeighbourFile(-1),
                AudioAction.SpeedUp => StepSpeed(1),
                AudioAction.SpeedDown => StepSpeed(-1),
                AudioAction.ToggleRepeat => ToggleRepeat(),
                AudioAction.WhatIsPlaying => _audio.Describe(),
                AudioAction.SayElapsed => _audio.DescribeElapsed(),
                AudioAction.SayRemaining => _audio.DescribeRemaining(),
                AudioAction.SayTotal => _audio.DescribeTotal(),
                AudioAction.SpeedDialog => ShowSpeedDialog(),
                AudioAction.DeviceDialog => ShowDeviceDialog(),
                AudioAction.LimiterDialog => ShowLimiterDialog(),
                AudioAction.EqualiserDialog => ShowEqualiserDialog(),
                AudioAction.PitchDialog => ShowPitchDialog(),
                AudioAction.SilenceDialog => ShowSilenceDialog(),
                AudioAction.AmbienceDialog => ShowAmbienceDialog(),
                _ => "",
            };

            // "Nothing is loaded" is an answer to a command that could not run,
            // not chatter about one that did, it is said whatever the category
            // is switched to, or the key just appears to be broken.
            var info = AudioActions.For(action);

            // The player may have named this event more precisely on the way
            // past, "volume at maximum" rather than "volume up", "the format
            // will not go faster" rather than "speed down". That finer name
            // replaces the action's generic one; announcing both would say the
            // same thing twice, once under each id.
            var (finerId, finerMessage) = TakePlayerNotification();

            if (finerId != null && finerMessage == message)
            {
                // Once per hold, like the separate messages below: held at the
                // top, "Volume 1000 percent, maximum" restarted itself fifty
                // times a second. The repeats only update the status bar (a
                // null id: no speech, no Windows notification).
                if (_saidThisHold.Add(finerId)) SayAudio(finerId, message);
                else SayAudio(null, message, speak: false);
                return;
            }

            SayAudio(info.NotificationId, message);

            // A different sentence is a different event that happened to land
            // during this one, a fade starting, a track finishing, so it is
            // delivered on its own account rather than dropped.
            //
            // Once per hold, by id. Held at the end of a ladder, "Already at 400
            // percent" was raised on every repeat and started itself over eight
            // times a second, and a hold is also when most of these happen, so
            // they are not simply dropped after the first press. (Cleared at
            // the top on repeat 0.)
            if (finerId != null && !string.IsNullOrEmpty(finerMessage) && _saidThisHold.Add(finerId))
                Notify(finerId, finerMessage!);
        }

        /// <summary>The separate messages already delivered during the current hold.</summary>
        private readonly HashSet<string> _saidThisHold = new(StringComparer.Ordinal);

        /// <summary>
        /// The thread currently running a key-driven audio action, or -1.
        ///
        /// The player raises its notifications on whatever thread the event
        /// happened on. One raised synchronously by the command we just called is
        /// a finer name for that command's own answer and must replace it; one
        /// arriving from a Media Foundation worker is a separate event and must
        /// be delivered. Comparing the thread is what tells them apart, a flag
        /// alone would capture a worker's event whenever a key press happened to
        /// be in flight.
        /// </summary>
        private int _actionThread = -1;

        /// <summary>Whether one of the audio dialogs is showing. See RunAudioAction.</summary>
        private bool _audioDialogOpen;
        private bool _audioApplyPending;
        private string? _pendingPlayerId;
        private string? _pendingPlayerMessage;

        private (string? Id, string? Message) TakePlayerNotification()
        {
            var result = (_pendingPlayerId, _pendingPlayerMessage);
            _pendingPlayerId = null;
            _pendingPlayerMessage = null;
            return result;
        }

        /// <summary>
        /// Everything the player, the tag reader and the read-ahead have to say.
        /// Held back only while the command that caused it is still deciding what
        /// to announce; otherwise delivered straight away, on the UI thread.
        /// </summary>
        private void OnPlayerNotification(string id, string message)
        {
            if (Environment.CurrentManagedThreadId == _actionThread)
            {
                _pendingPlayerId = id;
                _pendingPlayerMessage = message;
                return;
            }

            PostUi(() => Notify(id, message));
        }

        private string StepSpeed(int direction)
        {
            var message = _audio.StepSpeed(direction);
            _settings.AudioPlaybackRatePercent = _audio.PlaybackRatePercent;
            PushAppleEffects();
            return message;
        }

        /// <summary>
        /// Hands Apple's player the built-in player's processing as it stands:
        /// speed, pitch, equaliser, limiter, silence shortening and fades. Called
        /// wherever one of them changes (each arrow press in a dialog included),
        /// so Apple Music is heard through the same settings as a file. The
        /// settings live in the built-in player, which holds them with nothing
        /// loaded; nothing is sent when nothing changed.
        /// </summary>
        private void PushAppleEffects()
        {
            AppleMusicPlayer.SetEffects(new AppleMusicPlayer.Effects(
                _audio.PlaybackRatePercent / 100.0,
                Resampler.RatioForSemitones(_audio.PitchSemitones), _audio.PitchMovesTempo,
                _audio.Equaliser, _audio.EqualiserGains,
                _audio.Limiter, _audio.LimiterWholeRange, _audio.LimiterCeilingPercent / 100.0,
                _audio.LimiterAttackMicroseconds / 1_000_000.0, _audio.LimiterReleaseMilliseconds / 1000.0,
                _audio.SilenceReduction, _audio.SilenceThresholdDecibels, _audio.SilenceMinimumMilliseconds,
                _audio.SilenceLeaveMilliseconds, _audio.SilenceFadeOutMilliseconds, _audio.SilenceFadeInMilliseconds,
                _audio.FadeInMilliseconds, _audio.FadeOutMilliseconds));
        }

        /// <summary>
        /// Opens the ambience isolator, whose controls land on the sound as they
        /// move. Opens showing what it is set to and switches nothing on; the
        /// switch is in the dialog.
        /// </summary>
        private string ShowAmbienceDialog()
        {
            using var dialog = new AmbienceForm(_audio.AmbienceSettings, _audio.Ambience, (chosen, on) =>
            {
                _audio.AmbienceSettings = chosen;
                _audio.Ambience = on;
            });

            var answer = _form is { IsDisposed: false, Visible: true }
                ? dialog.ShowDialog(_form)
                : dialog.ShowDialog();

            if (answer == DialogResult.OK)
            {
                _settings.AudioAmbience = _audio.Ambience;
                _audio.AmbienceSettings.WriteTo(_settings);
                _settings.Save();
            }

            _form?.RestoreListFocusExternally();
            return "";
        }

        /// <summary>
        /// Opens the speed list, which applies each speed as it is arrowed onto.
        ///
        /// Returns nothing to announce: the dialog is the feedback, and a screen
        /// reader reads the list entry on every press anyway. The chosen speed is
        /// written back to the settings whichever way the dialog is dismissed,
        /// because cancelling puts the old one back and that is a choice too.
        /// </summary>
        private string ShowSpeedDialog()
        {
            using var dialog = new SpeedForm(
                _audio.PlaybackRatePercent,
                percent => { _audio.PlaybackRatePercent = percent; PushAppleEffects(); });

            if (_form is { IsDisposed: false, Visible: true }) dialog.ShowDialog(_form);
            else dialog.ShowDialog();

            _settings.AudioPlaybackRatePercent = _audio.PlaybackRatePercent;
            PushAppleEffects();

            // Anything modal leaves the keyboard on the form, where no key does
            // anything. Put it back in the list.
            _form?.RestoreListFocusExternally();
            return "";
        }

        /// <summary>
        /// Opens the output device list, which moves the audio as it is arrowed
        /// onto. Same shape as the speed dialog and for the same reason.
        /// </summary>
        /// <summary>The Windows name of a saved output device id, or "" for the system default or one that is gone.</summary>
        private static string OutputDeviceName(string id)
        {
            if (string.IsNullOrEmpty(id)) return "";
            // Asked on every Enter on a song: the devices are listed once per
            // chosen device, not every time (listing them is a COM round trip on
            // the UI thread).
            if (id == _deviceNameFor && _deviceName.Length > 0) return _deviceName;
            try
            {
                var name = AudioPlayer.OutputDevices().Where(d => d.Id == id).Select(d => d.Name).FirstOrDefault() ?? "";
                _deviceNameFor = id; _deviceName = name;
                return name;
            }
            catch { return ""; }
        }

        private static string? _deviceNameFor;
        private static string _deviceName = "";

        /// <summary>Apple Music's Up next: the songs to come, to reorder, take out, play or clear (4.1.6).</summary>
        private bool _lyricsBusy;

        /// <summary>The playing Apple Music song's lyrics, in a window to read line by line (5.1.0).</summary>
        private async void ShowLyrics()
        {
            if (_lyricsBusy) return;
            var path = AppleMusicPlayer.CurrentPath;
            if (!AppleMusicPlayer.IsActive || string.IsNullOrEmpty(path))
            {
                SayAudio("applemusic.lyrics", "Nothing from Apple Music is playing");
                return;
            }
            _lyricsBusy = true;
            try
            {
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(20));
                var lines = await AppleMusic.LyricsAsync(path, cts.Token);
                if (lines == null)
                {
                    SayAudio("applemusic.lyrics", "Apple Music has no lyrics for this song.");
                    return;
                }
                var title = AppleMusic.SpokenName(path) ?? AppleMusicPlayer.CurrentName;
                using var dialog = new LyricsForm(title, lines);
                if (_form is { IsDisposed: false, Visible: true }) dialog.ShowDialog(_form);
                else dialog.ShowDialog();
                _form?.RestoreListFocusExternally();
            }
            catch (AppleMusicException ex) { SayAudio("applemusic.failed", ex.Message); }
            catch (OperationCanceledException) { SayAudio("applemusic.failed", "Apple Music took too long to answer."); }
            catch (Exception ex) { Diag.Note(ex); SayAudio("applemusic.failed", "Apple Music couldn't get the lyrics: " + ex.Message); }
            finally { _lyricsBusy = false; }
        }

        private void ShowUpNext()
        {
            if (!AppleMusicPlayer.IsActive)
            {
                SayAudio("applemusic.upnext", "Nothing is playing in Apple Music");
                return;
            }
            using var dialog = new UpNextForm();
            if (_form is { IsDisposed: false, Visible: true }) dialog.ShowDialog(_form);
            else dialog.ShowDialog();
            _form?.RestoreListFocusExternally();
        }

        private string ShowDeviceDialog()
        {
            // Apple Music's player follows the same choice, by the device's name
            // (its own list knows devices only by name), as it is arrowed onto.
            var devices = AudioPlayer.OutputDevices();
            string NameOf(string id) => string.IsNullOrEmpty(id) ? "" : devices.Where(d => d.Id == id).Select(d => d.Name).FirstOrDefault() ?? "";
            using var dialog = new DeviceForm(
                _audio.OutputDeviceId,
                devices,
                id =>
                {
                    _audio.OutputDeviceId = id;
                    AppleMusicPlayer.SetOutputDevice(NameOf(id));
                });

            var outcome = _form is { IsDisposed: false, Visible: true }
                ? dialog.ShowDialog(_form)
                : dialog.ShowDialog();

            // OK saves what the dialog chose, not what the player happens to hold.
            // They differ exactly when the saved device has been unplugged: the
            // list shows "Follow the system default", nothing was arrowed, and the
            // player still names the missing device, so OK kept it pinned there.
            if (outcome == DialogResult.OK) _audio.OutputDeviceId = dialog.SelectedId;
            _settings.AudioOutputDeviceId = _audio.OutputDeviceId;
            if (outcome == DialogResult.OK) _settings.Save();
            AppleMusicPlayer.SetOutputDevice(NameOf(_audio.OutputDeviceId));

            _form?.RestoreListFocusExternally();
            return "";
        }

        /// <summary>
        /// Opens the limiter's three controls, which take effect on the arrow
        /// press. Same shape again, and here the shape is the whole point: an
        /// attack time means nothing except against music that is playing.
        ///
        /// The limiter is switched on for the duration if it was not already.
        /// Adjusting an effect that is switched off is three lists that do
        /// nothing, and this dialog is only reachable while it is on, but a
        /// shortcut is a shortcut and can be pressed at any moment. Switched
        /// back on the way out, unless OK was pressed.
        /// </summary>
        private string ShowLimiterDialog()
        {
            // Not switched on for the duration any more. The switch is a control
            // in the dialog now rather than a tick box on a preferences page, so
            // there is nothing to work around: it opens showing whatever the
            // limiter is actually set to, and turning it on is one press of a
            // box that is right there.
            using var dialog = new LimiterForm(
                _audio.LimiterAttackMicroseconds,
                _audio.LimiterReleaseMilliseconds,
                _audio.LimiterCeilingPercent,
                _audio.LimiterWholeRange,
                _audio.Limiter,
                (attack, release, ceiling, wholeRange, on) =>
                {
                    _audio.LimiterAttackMicroseconds = attack;
                    _audio.LimiterReleaseMilliseconds = release;
                    _audio.LimiterCeilingPercent = ceiling;
                    _audio.LimiterWholeRange = wholeRange;
                    _audio.Limiter = on;
                    PushAppleEffects();
                });

            var answer = _form is { IsDisposed: false, Visible: true }
                ? dialog.ShowDialog(_form)
                : dialog.ShowDialog();

            if (answer == DialogResult.OK)
            {
                _settings.AudioLimiter = _audio.Limiter;
                _settings.AudioLimiterAttackMicroseconds = _audio.LimiterAttackMicroseconds;
                _settings.AudioLimiterReleaseMilliseconds = _audio.LimiterReleaseMilliseconds;
                _settings.AudioLimiterCeilingPercent = _audio.LimiterCeilingPercent;
                _settings.AudioLimiterWholeRange = _audio.LimiterWholeRange;
                _settings.Save();
            }

            // Nothing to undo on the other branch: the form has already put all
            // five back through the apply callback.

            _form?.RestoreListFocusExternally();
            return "";
        }

        /// <summary>
        /// Opens silence reduction, whose six controls land on the sound as
        /// they are moved.
        ///
        /// Same shape as the limiter and equaliser dialogs beside it, and it
        /// opens showing whatever it is actually set to rather than
        /// switching anything on behind your back, the switch is a tick box
        /// inside the dialog, one press away.
        /// </summary>
        private string ShowSilenceDialog()
        {
            using var dialog = new SilenceForm(
                _audio.SilenceThresholdDecibels,
                _audio.SilenceMinimumMilliseconds,
                _audio.SilenceLeaveMilliseconds,
                _audio.SilenceFadeOutMilliseconds,
                _audio.SilenceFadeInMilliseconds,
                _audio.SilenceReduction,
                (threshold, minimum, leave, fadeOut, fadeIn, on) =>
                {
                    _audio.SilenceThresholdDecibels = threshold;
                    _audio.SilenceMinimumMilliseconds = minimum;
                    _audio.SilenceLeaveMilliseconds = leave;
                    _audio.SilenceFadeOutMilliseconds = fadeOut;
                    _audio.SilenceFadeInMilliseconds = fadeIn;
                    _audio.SilenceReduction = on;
                    PushAppleEffects();
                })
            {
                MaySpeak = () => _settings.SpeakEnabled,
            };

            var answer = _form is { IsDisposed: false, Visible: true }
                ? dialog.ShowDialog(_form)
                : dialog.ShowDialog();

            if (answer == DialogResult.OK)
            {
                _settings.AudioSilenceReduction = _audio.SilenceReduction;
                _settings.AudioSilenceThresholdDecibels = _audio.SilenceThresholdDecibels;
                _settings.AudioSilenceMinimumMilliseconds = _audio.SilenceMinimumMilliseconds;
                _settings.AudioSilenceLeaveMilliseconds = _audio.SilenceLeaveMilliseconds;
                _settings.AudioSilenceFadeOutMilliseconds = _audio.SilenceFadeOutMilliseconds;
                _settings.AudioSilenceFadeInMilliseconds = _audio.SilenceFadeInMilliseconds;
                _settings.Save();
            }

            // Nothing to undo on the other branch: the form has already put all
            // six back through the apply callback.

            _form?.RestoreListFocusExternally();
            return "";
        }

        /// <summary>
        /// Opens the twenty bands, which land on the sound as they are moved.
        ///
        /// It opens showing whatever the equaliser is actually set to, and does
        /// not switch it on behind your back. An earlier version did, the same
        /// trick the limiter used to need, from when its switch lived on a
        /// preferences page, and it is wrong here for the reason it was wrong
        /// there: the switch is a control in this dialog, so there is nothing to
        /// work around, and a window that silently changes the sound on the way
        /// up is a window you cannot use to find out what the sound was.
        /// </summary>
        private string ShowEqualiserDialog()
        {
            using var dialog = new EqualiserForm(
                _audio.EqualiserGains,
                _audio.Equaliser,
                (band, decibels) => { _audio.SetEqualiserBand(band, decibels); PushAppleEffects(); },
                on => { _audio.Equaliser = on; PushAppleEffects(); });

            var answer = _form is { IsDisposed: false, Visible: true }
                ? dialog.ShowDialog(_form)
                : dialog.ShowDialog();

            if (answer == DialogResult.OK)
            {
                _settings.AudioEqualiser = _audio.Equaliser;
                _settings.AudioEqualiserBands = _audio.EqualiserGains;
                _settings.Save();
            }

            // Nothing to undo on the other branch: the form has already put
            // every band and the switch back through the apply callbacks.

            _form?.RestoreListFocusExternally();
            return "";
        }

        /// <summary>
        /// Opens the pitch control, which lands on the sound as it is arrowed.
        ///
        /// Same shape as the speed, limiter and equaliser dialogs, and it opens
        /// showing what the pitch actually is rather than switching anything on
        /// there is nothing to switch on. Zero semitones is already a bypass.
        /// </summary>
        private string ShowPitchDialog()
        {
            using var dialog = new PitchForm(
                _audio.PitchSemitones,
                _audio.PitchMovesTempo,
                (semitones, movesTempo) =>
                {
                    _audio.PitchSemitones = semitones;
                    _audio.PitchMovesTempo = movesTempo;
                    PushAppleEffects();
                });

            var answer = _form is { IsDisposed: false, Visible: true }
                ? dialog.ShowDialog(_form)
                : dialog.ShowDialog();

            if (answer == DialogResult.OK)
            {
                _settings.AudioPitchSemitones = _audio.PitchSemitones;
                _settings.AudioPitchMovesTempo = _audio.PitchMovesTempo;
                _settings.Save();
            }

            // Nothing to undo otherwise: the form has already put both back
            // through the apply callback.

            _form?.RestoreListFocusExternally();
            return "";
        }

        private string ToggleRepeat()
        {
            var message = _audio.ToggleRepeat();
            _settings.AudioRepeatTrack = _audio.RepeatTrack;
            return message;
        }

        public string AudioDiagnostic => _audio.Diagnostic;

        /// <summary>
        /// Which way the sound is actually leaving, and whether the effects
        /// bypass was granted.
        ///
        /// Two of the settings on that page are requests rather than
        /// instructions, the device is allowed to refuse raw mode, and the
        /// direct path stands aside for the media engine whenever the speed is
        /// not normal, so a tick box is not an answer to "is it doing it".
        /// A setting whose effect cannot be seen is one nobody can tell is
        /// broken, which this codebase has now shipped twice.
        /// </summary>
        public string AudioOutputDiagnostic => _audio.OutputDiagnostic;

        /// <summary>Whether the limiter is on, and how much is clipping.</summary>
        public string AudioLevelDiagnostic => _audio.DescribeLevel();

        /// <summary>
        /// The player's volume as a gain, on its own curve, ignoring mute: what
        /// the audio editor plays at, so editing is heard at the level listened at.
        /// </summary>
        public float AudioGain => AudioPlayer.DirectGain(_audio.VolumePercent, _audio.Curve);

        /// <summary>What the Audio menu needs to label itself.</summary>
        public AudioSnapshot AudioState => AppleMusicPlayer.IsActive
            // Apple's player, while a song is loaded in it: the Audio menu's
            // Play/Pause, Mute and "Playing ..." follow the one actually sounding.
            ? new(true, AppleMusicPlayer.IsPlaying, AppleMusicPlayer.VolumePercent == 0, false,
                AppleMusicPlayer.CurrentPath, AppleMusicPlayer.CurrentName)
            // The built-in player: a track still opening counts as the one
            // loaded, so a second Next track during a slow open steps on from
            // it (it used to step from the track before and replay the same
            // one), and the tag editor treats it as playing.
            : AudioStateOf(_audio.OpeningOrPlayingPath);

        private AudioSnapshot AudioStateOf(string path) =>
            new(path.Length > 0, _audio.IsPlaying, _audio.IsMuted, _audio.RepeatTrack, path, _audio.DisplayName);

        /// <summary>
        /// The level is kept in the settings object the window also holds, so it
        /// is written out by whichever of them saves last. Writing settings.json
        /// on every press of the volume key is a file write per keystroke for a
        /// value nobody needs until the next launch.
        /// </summary>
        /// <summary>
        /// Apple's player has one volume with the built-in one: it starts at the
        /// saved level, over the same range and on the same curve, and a change
        /// made while it plays is the level files play at afterwards too.
        /// </summary>
        private string ChangeAppleVolume(int delta)
        {
            // From the level before mute while muted (stepping from 0 saved 0).
            var message = AppleMusicPlayer.SetVolumePercent(AppleMusicPlayer.VolumeToStepFrom + delta);
            _settings.AudioVolumePercent = AppleMusicPlayer.VolumePercent;
            // The file player holds the volume Quit saves; without this the
            // change was put back on the next start.
            _audio.VolumePercent = AppleMusicPlayer.VolumePercent;
            return message;
        }

        private string ChangeVolume(int delta)
        {
            var message = _audio.ChangeVolume(delta);
            _settings.AudioVolumePercent = _audio.VolumePercent;
            return message;
        }

        /// <summary>
        /// Audio feedback goes to the window when there is one, so the status bar
        /// agrees with what happened, and straight to NVDA when there is not,
        /// which is most of the time, this being a player with no window.
        ///
        /// Showing and speaking are separate. A shortcut that is set not to talk
        /// still updates the status bar: writing a line nobody has to listen to
        /// costs nothing, and it is there to be read by anyone who looks.
        ///
        /// The catalogue id supplies the routing and the sentence supplies the
        /// words: the player knows the real volume and the real time, and the
        /// catalogue's own template exists for previewing rather than for saying.
        /// An id set to Off in Preferences is still shown and simply not spoken;
        /// a null id keeps the old behaviour, so nothing goes quiet just because
        /// it has not been catalogued yet.
        ///
        /// It used to return early when the id was set to Off, which contradicts
        /// the paragraph above it: "volume down" is off by default, so holding
        /// the volume key moved the level and left the status bar reading
        /// whatever it said before, the one place a sighted user could have
        /// checked what the level actually was.
        /// </summary>
        private void SayAudio(string? notificationId, string? message, bool speak = true)
        {
            if (string.IsNullOrEmpty(message)) return;

            if (!string.IsNullOrEmpty(notificationId))
            {
                // The catalogue is the one switch for each message.
                speak = speak &&
                    Notifications.ChannelsFor(notificationId, _settings) == NotificationChannel.Speech;

                // The player's messages can be Windows notifications too, like every other.
                WindowsToasts.Raise(notificationId, message, _settings);
            }

            if (_form is { IsDisposed: false, Visible: true })
            {
                _form.AnnounceAudio(message, speak);
                return;
            }

            if (speak && _settings.SpeakEnabled) Speech.Speak(message, _settings.InterruptSpeech);
        }

        /// <summary>
        /// Gets the player ready before anyone asks it for anything.
        ///
        /// Media Foundation is started on a worker, because loading it is a dozen
        /// DLLs and none of that needs this thread.
        ///
        /// The warm itself runs on a worker too: it checks the file and opens and
        /// decodes it, and on the UI thread that held the first folder back (a
        /// sleeping disk or a CD for seconds). It uses no player state of its
        /// own, only a decoder it makes and disposes, so it can run beside a
        /// play. The setting is read on the UI thread, which owns the settings.
        /// </summary>
        private void WarmAudio()
        {
            AudioPlayer.Prewarm();

            PostUi(() =>
            {
                // The last track, if it is still there, gets Media Foundation
                // to resolve a source of the right kind. That cost is
                // per-process, not per-file, so this makes the *next* track
                // start fast whichever one it turns out to be.
                var preload = _settings.AudioLastPath;
                System.Threading.Tasks.Task.Run(() =>
                {
                    try { _audio.Warm(string.IsNullOrEmpty(preload) ? null : preload); }
                    catch (Exception ex) { Diag.Note(ex); }
                });
            });
        }

        /// <summary>
        /// Pushes every audio preference into the player. Called wherever the
        /// settings can have changed, so there is one place that knows the list.
        /// </summary>
        private void ApplyAudioSettings()
        {
            // An effect dialog is applying values as they are arrowed through,
            // and the saved ones put back underneath it, by a track starting,
            // or a reload, were then what its OK saved.
            if (_audioDialogOpen) { _audioApplyPending = true; return; }

            _audio.OutputDeviceId = _settings.AudioOutputDeviceId;
            if (AppleMusicPlayer.IsActive) AppleMusicPlayer.SetOutputDevice(OutputDeviceName(_settings.AudioOutputDeviceId));
            _audio.Limiter = _settings.AudioLimiter;
            _audio.LimiterWholeRange = _settings.AudioLimiterWholeRange;
            _audio.LimiterAttackMicroseconds = _settings.AudioLimiterAttackMicroseconds;
            _audio.LimiterReleaseMilliseconds = _settings.AudioLimiterReleaseMilliseconds;
            _audio.LimiterCeilingPercent = _settings.AudioLimiterCeilingPercent;
            _audio.Equaliser = _settings.AudioEqualiser;
            _audio.EqualiserGains = _settings.AudioEqualiserBands;
            _audio.Ambience = _settings.AudioAmbience;
            _audio.AmbienceSettings = AmbienceSettings.From(_settings);
            _audio.SilenceThresholdDecibels = _settings.AudioSilenceThresholdDecibels;
            _audio.SilenceMinimumMilliseconds = _settings.AudioSilenceMinimumMilliseconds;
            _audio.SilenceLeaveMilliseconds = _settings.AudioSilenceLeaveMilliseconds;
            _audio.SilenceFadeOutMilliseconds = _settings.AudioSilenceFadeOutMilliseconds;
            _audio.SilenceFadeInMilliseconds = _settings.AudioSilenceFadeInMilliseconds;
            _audio.SilenceReduction = _settings.AudioSilenceReduction;
            _audio.PitchSemitones = _settings.AudioPitchSemitones;
            _audio.PitchMovesTempo = _settings.AudioPitchMovesTempo;
            _audio.ReleaseAfter = TimeSpan.FromMinutes(_settings.AudioReleaseAfterMinutes);

            // PreferRawOutput, StreamWhilePlaying and CacheBytes are not pushed
            // in any more. All three had a preference behind them and all three
            // had one right answer, see the notes where those settings used to
            // be in Settings.cs, so the player's own defaults are the whole of
            // it now.

            _audio.VolumePercent = _settings.AudioVolumePercent;
            _audio.Curve = VolumeCurve.Perceptual;
            _audio.FadeInMilliseconds = _settings.AudioFadeInMilliseconds;
            _audio.FadeOutMilliseconds = _settings.AudioFadeOutMilliseconds;
            _audio.RewindOnResumeSeconds = _settings.AudioRewindOnResumeSeconds;
            _audio.PlaybackRatePercent = _settings.AudioPlaybackRatePercent;
            _audio.RepeatTrack = _settings.AudioRepeatTrack;

            // And Apple's player plays through the same ones.
            PushAppleEffects();
        }

        /// <summary>
        /// Starts a file in the built-in player. Returns false if the player is
        /// switched off or unavailable, the caller then opens the file the
        /// ordinary way rather than leaving the user with silence.
        ///
        /// Nothing is announced unless the preference asks for it. Pressing Enter
        /// on a track should play the track; the row was read aloud a moment ago
        /// and the music starting says the rest.
        /// </summary>
        /// <summary>
        /// Starts a file in the built-in player, without waiting for it.
        ///
        /// The waiting is the whole point of this method's shape. Opening a
        /// track means opening a decoder, and opening a decoder on a cloud or
        /// network file means Media Foundation reading a header through a
        /// connection, measured here at 800ms to 2.7 seconds for a cold track
        /// on the Drive letter, and `WasapiPlayback.Start` will wait fifteen
        /// seconds before giving up on one. All of that used to happen on the UI
        /// thread, because Enter called straight through: press Enter on a song
        /// and the window stopped repainting until it began. That is the whole
        /// of "the app lags trying to load an audio file", and it is the same
        /// rule this codebase already applies to enumeration, folder sizing and
        /// existence checks, it had simply never been applied to the one thing
        /// that is guaranteed to touch the network.
        ///
        /// So this answers the only question the caller really needs
        /// synchronously, would the player take this file at all, and does the
        /// opening on a worker. True means "it is being dealt with here", and
        /// the fallback to whatever else owns the extension moves in here with
        /// it, because by the time that is known the caller has long returned.
        /// </summary>
        /// <summary>
        /// Enter on an Apple Music song: Apple's own player takes it. Stops the
        /// built-in player first, so the two never play at once, and says the
        /// song's name the way the built-in player does.
        /// </summary>
        public void PlayAppleMusic(string path)
        {
            if (!_settings.AudioPlayerEnabled)
            {
                Notify("applemusic.failed", "Turn the audio player on in Preferences to play Apple Music");
                return;
            }
            _playRequest = System.Threading.Interlocked.Increment(ref _playRequest);
            _audio.CancelOpening();
            // Only when there is something to stop: with nothing loaded, Stop
            // answers "Nothing is loaded" out loud, and every Enter on a song said it.
            if (_audio.HasTrack) _audio.Stop();
            AppleMusicPlayer.SetOutputDevice(OutputDeviceName(_settings.AudioOutputDeviceId));
            if (AppleMusicPlayer.PlayRow(path, _settings.AudioVolumePercent))
                SayAudio("audio.play", AppleMusic.SpokenName(path) ?? System.IO.Path.GetFileName(path));
        }

        /// <summary>
        /// Next or previous track for files: the audio file after or before the
        /// one loaded, in its folder. In the order a pane shows that folder when
        /// one does; otherwise in name order, read off the UI thread. Returns what
        /// to say: the file's name, or why not ("" when the answer comes later).
        /// </summary>
        private string PlayNeighbourFile(int direction)
        {
            var state = AudioState;
            if (!state.HasTrack || string.IsNullOrEmpty(state.Path)) return "Nothing is loaded";
            var current = state.Path;
            var folder = System.IO.Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(folder)) return "That track has no folder to move through";

            // A station steps to the next station file (5.4.0), a track to the next track.
            bool stations = StreamPlaylists.IsPlaylistName(current);
            var shown = _form?.AudioFilesShown(folder, stations);
            if (shown != null) return PlayNeighbourIn(shown, current, direction);

            int ticket = ++_neighbourTicket;
            int play = System.Threading.Volatile.Read(ref _playRequest);
            var extensions = _settings.AudioExtensions;
            var id = direction > 0 ? "audio.next" : "audio.previous";
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                List<string> files;
                try
                {
                    if (_drive.Owns(folder))
                    {
                        // Never walk the letter from this process: each
                        // placeholder is a request, and an unlisted folder
                        // would call back into us. The mount's listing only.
                        if (!_drive.TryListing(folder, out var placed))
                        {
                            _drive.Populate(folder);
                            _drive.TryListing(folder, out placed);
                        }
                        files = placed?.Where(e => !e.IsFolder && (stations ? StreamPlaylists.IsPlaylistName(e.Name) : AudioFiles.IsAudio(e.Name, extensions)))
                            .Select(e => System.IO.Path.Combine(folder, e.Name))
                            .ToList() ?? new List<string>();
                    }
                    else
                    {
                        files = new System.IO.DirectoryInfo(folder).EnumerateFiles()
                            .Where(f => (f.Attributes & (System.IO.FileAttributes.Hidden | System.IO.FileAttributes.System)) == 0 &&
                                        (stations ? StreamPlaylists.IsPlaylistName(f.FullName) : AudioFiles.IsAudio(f.FullName, extensions)))
                            .Select(f => f.FullName)
                            .ToList();
                    }
                    files.Sort((a, b) => NameRules.CompareNames(System.IO.Path.GetFileName(a), a, System.IO.Path.GetFileName(b), b));
                }
                catch (Exception) { files = new List<string>(); }
                PostUi(() =>
                {
                    // Pressed again meanwhile, or another track (or Apple Music)
                    // was started, or the track was stopped: drop this answer.
                    if (ticket != _neighbourTicket ||
                        play != System.Threading.Volatile.Read(ref _playRequest) ||
                        AppleMusicPlayer.IsActive) return;
                    var now = AudioState;
                    if (!now.HasTrack || !string.Equals(now.Path, current, StringComparison.OrdinalIgnoreCase)) return;
                    var said = PlayNeighbourIn(files, current, direction);
                    if (said.Length > 0) SayAudio(id, said);
                });
            });
            return "";
        }

        private int _neighbourTicket;

        private string PlayNeighbourIn(List<string> files, string current, int direction)
        {
            int at = files.FindIndex(p => string.Equals(p, current, StringComparison.OrdinalIgnoreCase));
            if (at < 0) return "That track isn't in its folder any more";
            int to = at + direction;
            bool stations = StreamPlaylists.IsPlaylistName(current);
            if (to < 0) return stations ? "That's the first station in the folder" : "That's the first audio file in the folder";
            if (to >= files.Count) return stations ? "That's the last station in the folder" : "That's the last audio file in the folder";
            if (!PlayAudioFile(files[to])) return "That file can't be played here";
            return System.IO.Path.GetFileName(files[to]);
        }

        /// <summary>
        /// Play next on an Apple Music song (Shift+F10): after the song playing
        /// now, or straight away when nothing is.
        /// </summary>
        public void CycleAppleRepeat()
        {
            var said = AppleMusicPlayer.CycleRepeat();
            _settings.AppleMusicRepeat = AppleMusicPlayer.Repeat.ToString().ToLowerInvariant();
            Notify("applemusic.repeat", said);
        }

        /// <summary>Play or Shuffle on an album, playlist or artist row (5.1.0): its songs, the first now.</summary>
        public void PlayAppleMusicList(List<string> songs, string? folder, bool shuffle, string said)
        {
            if (!_settings.AudioPlayerEnabled)
            {
                Notify("applemusic.failed", "Turn the audio player on in Preferences to play Apple Music");
                return;
            }
            _playRequest = System.Threading.Interlocked.Increment(ref _playRequest);
            _audio.CancelOpening();
            if (_audio.HasTrack) _audio.Stop();
            AppleMusicPlayer.SetOutputDevice(OutputDeviceName(_settings.AudioOutputDeviceId));
            if (AppleMusicPlayer.PlayList(songs, folder, shuffle, _settings.AudioVolumePercent))
                Notify("applemusic.playall", said);
        }

        /// <summary>Play next on an album, playlist or artist row: after the song playing, or now when nothing is.</summary>
        public void PlayAppleMusicListNext(List<string> songs, string? folder, string said, string saidIfNow)
        {
            if (AppleMusicPlayer.PlayListAfterCurrent(songs)) Notify("applemusic.playall", said);
            else PlayAppleMusicList(songs, folder, shuffle: false, saidIfNow);
        }

        public void PlayAppleMusicNext(string path)
        {
            var said = AppleMusicPlayer.PlayAfterCurrent(path);
            if (said == null) { PlayAppleMusic(path); return; }
            Notify("applemusic.playnext", said);
        }

        /// <summary>
        /// What was playing as the app closed, and where it had got to, for the
        /// next start (5.6.0). Only while its setting is on, and only something
        /// playing: a paused track is not brought back with sound.
        /// </summary>
        private void RememberWhereWeWere()
        {
            try
            {
                _settings.AudioResumePath = "";
                _settings.AudioResumeSeconds = 0;
                _settings.AppleMusicResumeSong = "";
                _settings.ResumeAfterRestart = _quitToComeBack;
                _settings.ResumeAfterRestartAt = _quitToComeBack ? DateTime.UtcNow.Ticks : 0;
                if (AppleMusicPlayer.IsActive)
                {
                    if ((_settings.AppleMusicResumeOnStart || _quitToComeBack) && AppleMusicPlayer.IsPlaying &&
                        AppleMusic.ResumeLine(AppleMusicPlayer.CurrentPath, AppleMusicPlayer.Times.Position) is { } line)
                        _settings.AppleMusicResumeSong = line;
                    return;
                }
                if (!(_settings.AudioResumeOnStart || _quitToComeBack) || !_audio.IsPlaying) return;
                var path = _audio.NowPlayingPath;
                if (string.IsNullOrEmpty(path)) return;
                _settings.AudioResumePath = path;
                // A station has no place to go back to: it just plays again.
                _settings.AudioResumeSeconds = _audio.IsLive ? 0 : (int)Math.Max(0, _audio.PositionSeconds);
            }
            catch (Exception ex) { Diag.Note(ex); }
        }

        /// <summary>
        /// Plays what was playing when the app last closed, from where it was
        /// (5.6.0). A file is waited for up to half a minute, because the Google
        /// Drive letter or a share can still be coming up.
        /// </summary>
        private void ResumeAfterStart()
        {
            if (!_settings.AudioPlayerEnabled) return;
            // Once: the next quit writes it again.
            bool wasRestart = _settings.ResumeAfterRestart;
            bool afterRestart = _settings.ResumeAfterRestartStands(DateTime.UtcNow);
            _settings.ResumeAfterRestart = false;
            _settings.ResumeAfterRestartAt = 0;
            var file = _settings.AudioResumeOnStart || afterRestart ? _settings.AudioResumePath : "";
            int seconds = _settings.AudioResumeSeconds;
            var apple = _settings.AppleMusicResumeOnStart || afterRestart ? _settings.AppleMusicResumeSong : "";
            // Used up, on disk too: a copy that is killed before its next quit
            // must not play the same thing from the same place at every start.
            // What the resume settings keep for themselves stays.
            if (wasRestart)
            {
                if (!_settings.AudioResumeOnStart) { _settings.AudioResumePath = ""; _settings.AudioResumeSeconds = 0; }
                if (!_settings.AppleMusicResumeOnStart) _settings.AppleMusicResumeSong = "";
            }
            if (file.Length == 0 && apple.Length == 0 && !wasRestart) return;
            // Anything chosen from here on wins over the resume, playing yet or not.
            int asked = System.Threading.Volatile.Read(ref _playRequest);

            System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    await System.Threading.Tasks.Task.Delay(1500);
                    if (wasRestart) PostUi(() => { try { if (!_quitting) _settings.Save(); } catch (Exception ex) { Diag.Note(ex); } });
                    if (file.Length == 0 && apple.Length == 0) return;
                    if (apple.Length > 0)
                    {
                        if (!AppleMusic.IsSetUp || AppleMusic.FromResumeLine(apple) is not { } song) return;
                        PostUi(() =>
                        {
                            // Something chosen since the start wins.
                            if (_quitting || AppleMusicPlayer.IsActive || _audio.HasTrack) return;
                            if (System.Threading.Volatile.Read(ref _playRequest) != asked) return;
                            AppleMusicPlayer.SetOutputDevice(OutputDeviceName(_settings.AudioOutputDeviceId));
                            var name = AppleMusic.SpokenName(song.Path) ?? "";
                            AppleMusicPlayer.PlayFrom(song.Path, song.CatalogId, name, _settings.AudioVolumePercent, song.Seconds);
                            SayAudio("audio.play", name);
                        });
                        return;
                    }

                    for (int i = 0; i < 15; i++)
                    {
                        var probe = System.Threading.Tasks.Task.Run(() => System.IO.File.Exists(NameRules.ExactPath(file)));
                        if (await System.Threading.Tasks.Task.WhenAny(probe, System.Threading.Tasks.Task.Delay(5000)) == probe && probe.Result)
                        {
                            PostUi(() =>
                            {
                                if (_quitting || AppleMusicPlayer.IsActive || _audio.HasTrack) return;
                                if (System.Threading.Volatile.Read(ref _playRequest) != asked) return;
                                PlayAudioFile(file, seconds);
                            });
                            return;
                        }
                        await System.Threading.Tasks.Task.Delay(2000);
                    }
                }
                catch (Exception ex) { Diag.Note(ex); }
            });
        }

        public bool PlayAudioFile(string path) => PlayAudioFile(path, 0);

        /// <summary>Plays a file, from <paramref name="startAt"/> seconds in when that is above zero.</summary>
        public bool PlayAudioFile(string path, double startAt)
        {
            if (!_settings.AudioPlayerEnabled) return false;

            // The two players never sound at once: Apple's stops when a file plays.
            if (AppleMusicPlayer.IsActive) AppleMusicPlayer.Stop();

            ApplyAudioSettings();

            // The head of this file is very likely already warm, it is the row
            // the cursor was on, and the player is about to download the rest
            // of it as it plays, so there is nothing left for that one to do.
            _browsePrefetch.Cancel();

            // Which Enter this is. Pressing Enter on three tracks in a row used
            // to be serialised by the UI thread simply because it was the UI
            // thread doing the work; off it, three workers would race to start
            // three tracks on one player. The newest press wins and the older
            // ones give up at the gate rather than queueing, a track nobody is
            // waiting for any more should not be opened at all, let alone opened
            // and then immediately disposed by the next one.
            int mine = System.Threading.Interlocked.Increment(ref _playRequest);

            // The track still opening is not wanted any more either. This one
            // counts as opening from now, for a Next track pressed before the
            // worker gets to it.
            _audio.CancelOpening(path);

            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                string? message;

                lock (_playGate)
                {
                    if (System.Threading.Volatile.Read(ref _playRequest) != mine) return;

                    // From the beginning, always. Enter on a track means play
                    // that track, not resume something you were doing an hour
                    // ago.
                    try
                    {
                        message = _audio.Play(path);
                        if (message != null && startAt > 0 && !_audio.IsLive) _audio.SeekTo(startAt);
                    }
                    catch { message = null; }
                }

                // Nothing here could open it. The player has raised Failed,
                // and OnTrackFailed hands the file to whichever application owns
                // the extension, once. This used to open it as well, so a file
                // the player could not decode opened twice.
                if (message == null) return;

                // Stopped before it opened: nothing to say or remember.
                if (message.Length == 0) return;

                // Back to the thread that owns the settings and the window
                // before touching either.
                PostUi(() =>
                {
                    _settings.AudioLastPath = path;
                    BeginReadingTitle(path);
                    SayAudio("audio.play", message);
                });
            });

            return true;
        }

        /// <summary>Which Enter is the current one, and the gate that lets one through.</summary>
        private int _playRequest;
        private readonly object _playGate = new();

        /// <summary>
        /// Warms the file the cursor has settled on, so that pressing Enter does
        /// not begin by waiting for a network.
        ///
        /// Only the head of it: enough for the engine to open the file and start
        /// decoding, which measured on a NAS is the difference between about 1.3
        /// seconds and about 0.6. Reading the whole thing on the off chance would
        /// be minutes of traffic for a folder somebody is only arrowing through.
        /// </summary>
        public void CancelAudioPrepare()
        {
            try { _audio.CancelPrepare(); } catch { }
        }

        public void PrefetchAudioFile(string path)
        {
            if (!_settings.AudioPlayerEnabled || !_settings.PlayAudioInApp) return;
            if (_settings.AudioPrefetchKilobytes <= 0) return;
            if (AppleMusic.Is(path)) return;   // not a file; Apple's player fetches its own

            // A row that is not a track lets go of the one being readied.
            if (!AudioFiles.IsAudio(path, _settings.AudioExtensions))
            {
                // Inline, so it keeps its place ahead of the next row's Prepare;
                // letting go of a download is a flag and a closed handle.
                try { _audio.CancelPrepare(); } catch { }
                return;
            }

            // Two different things, and only one of them keeps what it reads.
            //
            // For a track that will play through a download, the download itself
            // is started here, so by the time Enter is pressed the head of the
            // file is already in memory rather than needing a fresh network read
            // per header field. Measured on a cold Drive track: 2.7 seconds to
            // open a decoder against 186ms once the bytes were held.
            //
            // The plain read-ahead stays for everything else it covers: a file
            // on a share that will not be streamed, and warming the operating
            // system's own cache. Network drives only, on a local disk it buys
            // nothing worth the reading and competes with everything else that
            // wants the disk, which was measured rather than assumed.
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try { _audio.Prepare(path); } catch { }
            });

            // Not for a track on the Drive letter: Prepare is already
            // downloading it from Google, and reading the letter as well started
            // a second download of the same file.
            if (_drive.Owns(path)) return;

            _browsePrefetch.Begin(path,
                _settings.AudioPrefetchKilobytes * 1024L,
                remoteOnly: true);
        }

        /// <summary>
        /// Fetches the Title tag on a worker and hands it to the player to use as
        /// the track's spoken name.
        ///
        /// On a worker because the property store opens the file, and the file
        /// can be on a share whose server has gone away, the exact case the rest
        /// of this application goes to such lengths to keep off the UI thread.
        /// </summary>
        private void BeginReadingTitle(string path)
        {
            if (!_settings.AudioAnnounceUsesTitleTag) return;

            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                var title = AudioTags.TitleOf(path);
                if (title != null) _audio.SetDisplayName(path, title);
            });
        }

        private void OnTrackFinished(string path)
        {
            SayAudio("audio.ended", "Finished " + _audio.DisplayName);

            if (CdTrackStream.IsCdaName(System.IO.Path.GetExtension(path)))
                PlayNextCdTrack(path);
        }

        /// <summary>
        /// A CD plays through, where a folder of files does not: the disc is an
        /// album and the tracks on it are one recording cut into pieces.
        ///
        /// The listing is read on a worker because it is the disc, and the next
        /// track only starts if nothing else has in the meantime, Enter on
        /// another file, or Stop, is somebody saying they are done with the CD.
        /// </summary>
        private void PlayNextCdTrack(string finished)
        {
            System.Threading.Tasks.Task.Run(() =>
            {
                var next = CdTrackStream.NextTrack(finished);
                if (next == null) return;

                PostUi(() =>
                {
                    if (!string.Equals(_audio.NowPlayingPath, finished, StringComparison.OrdinalIgnoreCase)) return;
                    PlayAudioFile(next);
                });
            });
        }

        /// <summary>
        /// Windows had no decoder for it. The file goes to whichever application
        /// owns the extension, which is where it would have gone had the player
        /// not been switched on, a wrong guess in the extension list costs a
        /// moment, not a file that will not open.
        /// </summary>
        private void OnTrackFailed(string path)
        {
            SayAudio("audio.handedover", $"Cannot play {System.IO.Path.GetFileName(path)}, opening it instead");
            // Off this thread: opening it resolves the folder and may start a
            // process there, and the track failed because that share went away.
            System.Threading.Tasks.Task.Run(() => { try { FileLauncher.Open(path); } catch (Exception ex) { Diag.Note(ex); } });
        }

        /// <summary>
        /// Folders accepted from other launches after quitting had begun. The
        /// launcher has already exited believing they were taken, so they are
        /// opened by a fresh copy once this one has gone.
        /// </summary>
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _unserved = new();

        /// <summary>
        /// The commands that need no window (see <see cref="Commands"/>): every
        /// audio action, and what the tray menu does. Whatever is added to
        /// <see cref="AudioActions.All"/> is a command without anything here
        /// changing; a new tray item needs a line of its own.
        /// </summary>
        private void RegisterCommands()
        {
            foreach (var info in AudioActions.All)
            {
                var action = info.Action;
                Commands.Register(Commands.IdFor(action), info.Label, _ => RunAudioAction(action), window: false);
            }

            Commands.Register("show-window", "Open the Explorer Native window", _ => ShowWindow(), window: false);
            Commands.Register("toggle-window", "Show the window, or put it away when it is in front", _ => ToggleWindow(), window: false);
            foreach (var kind in FileServers.All)
            {
                var server = kind;
                var name = FileServers.NameOf(server);
                Commands.Register(name.ToLowerInvariant() + "-server-on", $"Turn on the {name} server set up in Preferences",
                    _ => SetFileServer(server, true), window: false);
                Commands.Register(name.ToLowerInvariant() + "-server-off", $"Turn off the {name} server",
                    _ => SetFileServer(server, false), window: false);
                Commands.Register(name.ToLowerInvariant() + "-server-status", $"Say whether the {name} server is running, and where",
                    _ => throw new Commands.Answer(_fileServers.StatusOf(server)), window: false);
                Commands.Register(name.ToLowerInvariant() + "-server", $"Open Preferences on the {name} server page", _ =>
                {
                    if (_audioDialogOpen || _form?.PreferencesOpen == true)
                        throw new Commands.Answer("Explorer Native has a dialog open. Close it and try again.", refused: true);
                    ShowWindow();
                    _form?.OpenPreferencesExternally(name + " server");
                }, window: false);
            }
            Commands.Register("sftp-server-fingerprint", "Say the SFTP server's key fingerprint, to check against what a program shows", _ =>
                throw new Commands.Answer(FileServers.FingerprintOf(_settings) is { Length: > 0 } print
                    ? print
                    : "The SFTP server has no key yet. It makes one the first time it is turned on."), window: false);
            Commands.Register("firewall-status", "Say whether Windows Firewall lets other devices reach the file servers", _ =>
                throw new Commands.Answer(FileServers.FirewallAllows(Environment.ProcessPath ?? "")
                    ? "Windows Firewall lets other devices reach Explorer Native's servers."
                    : "Windows Firewall has no rule for Explorer Native's servers. Over Tailscale they are reached without one."),
                window: false);
            Commands.Register("allow-through-firewall", "Let other devices reach the file servers through Windows Firewall (asks for an administrator)",
                _ => ChangeFirewall(allow: true), window: false);
            Commands.Register("remove-from-firewall", "Take the file servers' rule out of Windows Firewall (asks for an administrator)",
                _ => ChangeFirewall(allow: false), window: false);

            // Every preference, by its own name (see SettingCommands).
            Commands.Register("settings", "List every setting and its value", _ => throw new Commands.Answer(SettingCommands.List(_settings)),
                window: false);
            Commands.Register("setting", "Read or change one setting: setting <name> [value]", given =>
            {
                if (given.Length == 0) throw new Commands.Answer(SettingCommands.List(_settings));
                if (given.Length == 1)
                    throw new Commands.Answer(SettingCommands.Read(_settings, given[0]), refused: SettingCommands.Find(given[0]) == null);
                if (_settings.UnreadableOnDisk)
                    throw new Commands.Answer("Nothing was changed, because the settings file cannot be read right now. Try again in a moment.", refused: true);
                if (_form?.PreferencesOpen == true)
                    throw new Commands.Answer("Preferences is open. Close it and try again, or its OK would undo this.", refused: true);
                // Everything after the name is the value, so a path or a title with spaces needs no quotes of its own.
                var changed = SettingCommands.Change(_settings, given[0], string.Join(" ", given.Skip(1)), out var refusal, out var said);
                if (changed == null) throw new Commands.Answer(refusal, refused: true);
                bool saved = Program.ApplySettings(changed);
                throw new Commands.Answer(saved ? said : said + ", for this session only: it could not be saved");
            }, window: false);
            Commands.Register("reset-setting", "Put one setting back to how a new installation has it: reset-setting <name>", given =>
            {
                if (given.Length == 0) throw new Commands.Answer("Say which setting: reset-setting <name>. Run ExplorerNative --do settings for the list.", refused: true);
                if (_settings.UnreadableOnDisk)
                    throw new Commands.Answer("Nothing was changed, because the settings file cannot be read right now. Try again in a moment.", refused: true);
                if (_form?.PreferencesOpen == true)
                    throw new Commands.Answer("Preferences is open. Close it and try again, or its OK would undo this.", refused: true);
                var changed = SettingCommands.Reset(_settings, given[0], out var refusal, out var said);
                if (changed == null) throw new Commands.Answer(refusal, refused: true);
                bool saved = Program.ApplySettings(changed);
                throw new Commands.Answer(saved ? said : said + ", for this session only: it could not be saved");
            }, window: false);
            Commands.Register("sync-all", "Sync all Google Drive folders now",
                _ => { if (_monitor != null) Notify("sync.all", _monitor.SyncAllNow()); }, window: false);
            Commands.Register("pause-all-syncing", "Pause every synced Google Drive folder",
                _ => { if (_monitor != null && !_monitor.AllPaused) Notify("sync.all", _monitor.PauseAll(true)); }, window: false);
            Commands.Register("resume-all-syncing", "Resume every synced Google Drive folder",
                _ => { if (_monitor != null && _monitor.AllPaused) Notify("sync.all", _monitor.PauseAll(false)); }, window: false);
            Commands.Register("web-app", "Open Preferences on the Web app page", _ =>
            {
                if (_audioDialogOpen || _form?.PreferencesOpen == true)
                    throw new Commands.Answer("Explorer Native has a dialog open. Close it and try again.", refused: true);
                ShowWindow();
                _form?.OpenPreferencesExternally("Web app");
            }, window: false);
            Commands.Register("quit", "Quit Explorer Native, asking first when something is unsaved", _ => Quit(ask: true), window: false);
            Commands.Register("play", "Play an audio file or a station: play <file>",
                given =>
                {
                    if (given.Length == 0) throw new Commands.Answer("Say which file: play <file>.", refused: true);
                    if (!PlayAudioFile(given[0]))
                        throw new Commands.Answer("The audio player is turned off in Preferences, so nothing was played.", refused: true);
                }, window: false);
            Commands.Register("repeat", "Apple Music: change repeat between off, all and this song",
                _ => CycleAppleRepeat(), window: false);
            foreach (var each in AppleMusicJobs.All)
            {
                var job = each;
                Commands.RegisterJob(job.Name, $"{job.Does}: {job.Name} {job.Usage}", async (given, progress) =>
                {
                    var outcome = await AppleMusicJobs.RunAsync(job.Name, given, progress).ConfigureAwait(false);
                    return new Commands.Answer(outcome.Whole, refused: outcome.Failed);
                });
            }
            Commands.Register(AppleMusicJobs.CancelName, "Apple Music: stop the export, copy or clean-up that is running, at its next safe place", _ =>
                throw (AppleMusicJobs.Cancel()
                    ? new Commands.Answer("Stopping. It finishes the step it is on and says what was done.")
                    : new Commands.Answer("Nothing from Apple Music is running to stop.", refused: true)), window: false);
        }

        /// <summary>
        /// A command from another launch (ExplorerNative --do name ...): looked
        /// up, run, and answered in the file the sender named. "ok" means it was
        /// started, not that it has finished: most of them say how they went
        /// themselves, as they do from the keyboard.
        /// </summary>
        private void RunCommand(string request)
        {
            if (!Commands.TryDecode(request, out var name, out var given, out var reply)) return;
            if (Commands.Find(name) is { Job: not null } job)
            {
                // Made for the question Quit asks while a job runs; not shown.
                if (_form == null || _form.IsDisposed) _form = new MainForm(_settings) { Drive = _drive };
                _ = RunJobAsync(job, given, reply);
                return;
            }
            string answer;
            try { answer = RunCommand(name, given); }
            catch (Commands.Answer said) { answer = said.Refused ? said.Message : Commands.SaidMark + said.Message; }
            catch (Exception ex) { answer = $"{name} failed: {ex.Message}"; }
            Commands.WriteReply(reply, answer);
        }

        /// <summary>
        /// A command that answers when it has finished. Until then a file beside
        /// the answer says how far it is every few seconds, and the sender waits
        /// for as long as that goes on.
        /// </summary>
        private static async System.Threading.Tasks.Task RunJobAsync(Commands.Command command, string[] given, string? reply)
        {
            string answer;
            string howFar = "";
            Commands.WriteWorking(reply, howFar);
            using (new System.Threading.Timer(_ => Commands.WriteWorking(reply, System.Threading.Volatile.Read(ref howFar)), null, 3000, 3000))
            {
                try
                {
                    var said = await System.Threading.Tasks.Task.Run(() => command.Job!(given, s => System.Threading.Volatile.Write(ref howFar, s))).ConfigureAwait(false);
                    answer = said.Refused ? said.Message : Commands.SaidMark + said.Message;
                }
                catch (AppleMusicException ex) { answer = ex.Message; }
                catch (Exception ex) { Diag.Note(ex); answer = $"{command.Id} failed: {ex.Message}"; }
            }
            Commands.WriteReply(reply, answer);
            Commands.EndWorking(reply);
        }

        private string RunCommand(string name, string[] given)
        {
            // The window's commands exist once the window has been made. Made
            // for this if it has not been, and shown only if the command needs it.
            if (_form == null || _form.IsDisposed) _form = new MainForm(_settings) { Drive = _drive };

            if (Commands.IdFor(name) == Commands.ListName) return Commands.List();

            var command = Commands.Find(name);
            if (command == null)
            {
                var near = Commands.Near(name);
                return $"\"{name}\" is not a command." +
                       (near.Count > 0 ? " Close to it: " + string.Join(", ", near) + "." : "") +
                       " Run ExplorerNative --commands for the whole list.";
            }

            if (!command.NeedsWindow)
            {
                command.Run(given);
                return "ok";
            }

            // Not underneath a dialog: it would run inside the dialog's own wait.
            foreach (Form open in Application.OpenForms)
                if (open.Modal) return "Explorer Native has a dialog open. Close it and try again.";

            if (command.ActsOnItems && Commands.SpreadRefusal(given
                    .Select(g => AppleMusic.Is(g) ? g : NameRules.NormaliseLaunchPath(g)).Where(p => p.Length > 0)) is { } spread)
                return spread;

            ShowWindow();
            _form!.RunCommandFromOutside(command, given);
            return "ok";
        }

        private static bool IsFolderRequest(string request) =>
            request != SingleInstance.ReloadSettingsCommand &&
            request != SingleInstance.ReleaseFoldersCommand &&
            request != SingleInstance.ReleaseAllCommand &&
            request != SingleInstance.ExitCommand &&
            request != SingleInstance.ShowCommand &&
            !Commands.Is(request);

        private static bool IsSettingsRequest(string request) =>
            request == SingleInstance.ReloadSettingsCommand ||
            request == SingleInstance.ReleaseFoldersCommand ||
            request == SingleInstance.ReleaseAllCommand;

        /// <summary>
        /// The settings as a command-line request leaves them: what the file now
        /// says, and for a recovery flag its change applied whatever the file
        /// says, the file may be unreadable, and the flag must hold regardless.
        /// </summary>
        private Settings SettingsAfter(string request, Settings live)
        {
            // Remembered while the file cannot be read, and laid over it when it
            // can: a release is the default value, so a merge that only carries
            // what differs from the defaults would lose it.
            bool release = request == SingleInstance.ReleaseFoldersCommand || request == SingleInstance.ReleaseAllCommand;
            if (live.UnreadableOnDisk && release)
            {
                _pendingRelease |= request == SingleInstance.ReleaseAllCommand
                    ? Released.Folders | Released.ContextMenu | Released.Startup
                    : Released.Folders;
                _releasedAt = DateTime.UtcNow.Ticks;
            }

            var merged = Settings.ReloadOnto(live);
            if (release) Release(merged, request);

            // The file reads again: the waiting releases are carried by this
            // merge, written down, and done with. Left waiting, every later quit
            // applied them over whatever was chosen since, a takeover switched
            // back on was handed back again on the way out.
            if (!merged.UnreadableOnDisk && _pendingRelease != Released.None)
            {
                ApplyPendingReleases(merged);
                merged.Save();
                _pendingRelease = Released.None;
            }
            return merged;
        }

        /// <summary>What a recovery flag changes.</summary>
        private static void Release(Settings settings, string request)
        {
            settings.SetAsDefaultFileExplorer = false;
            if (request == SingleInstance.ReleaseAllCommand)
            {
                settings.RegisterContextMenu = false;
                settings.StartWithWindows = false;
            }
        }

        /// <summary>
        /// A folder handed over by a second launch. Called on the listener thread.
        /// </summary>
        public void HandleExternalRequest(string request)
        {
            if (_quitting)
            {
                // A command is for this copy, not the next one: said, not kept.
                if (Commands.Is(request))
                {
                    if (Commands.TryDecode(request, out _, out _, out var reply))
                        Commands.WriteReply(reply, "Explorer Native is closing. Try again in a moment.");
                    return;
                }
                if (IsFolderRequest(request) || request == SingleInstance.ShowCommand) _unserved.Enqueue(request);
                else if (IsSettingsRequest(request)) _settingsWhileQuitting.Enqueue(request);
                return;
            }

            // Not PostUi, which drops work once quitting has begun. What is in
            // the inbox when quitting ends is opened by the copy that comes
            // after this one, a posted message still queued then is never run.
            _inbox.Enqueue(request);
            try { _ui.Post(_ => DrainInbox(), null); } catch { }
        }

        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _inbox = new();

        /// <summary>
        /// Command-line settings changes that arrived while quitting. Taken on
        /// before the last save, or that save put the old values back, and the
        /// next launch undid, say, a --register-default made a moment earlier.
        /// </summary>
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _settingsWhileQuitting = new();

        /// <summary>
        /// The live settings with every settings request still waiting, in the
        /// inbox, or turned away while quitting, and a plain reload regardless,
        /// which merges only what differs and keeps the live values when the file
        /// cannot be read.
        /// </summary>
        private Settings WithWaitingSettings(Settings live)
        {
            var merged = Settings.ReloadOnto(live);
            foreach (var request in System.Linq.Enumerable.Concat(System.Linq.Enumerable.Where(_inbox, IsSettingsRequest), _settingsWhileQuitting))
                merged = SettingsAfter(request, merged);

            // And the releases made while the file could not be read, which a
            // merge against the defaults cannot carry, whether or not the retry
            // got as far as taking the file on.
            ApplyPendingReleases(merged);
            return merged;
        }

        private void DrainInbox()
        {
            while (!_quitting && _inbox.TryDequeue(out var request)) Serve(request);
        }

        private void Serve(string request)
        {
            {
                try
                {
                    // A settings change made from the command line must not also
                    // put a window on screen, the point of those flags is that
                    // they work without one.
                    if (IsSettingsRequest(request))
                    {
                        ApplySettings(SettingsAfter(request, _settings), reload: true);
                        return;
                    }

                    if (Commands.Is(request))
                    {
                        RunCommand(request);
                        return;
                    }

                    if (request == SingleInstance.ExitCommand)
                    {
                        // An install or update stands this copy down. With the
                        // window open, the new copy opens it again where it was
                        // (5.3.0, Conner); in the tray, it stays in the tray.
                        if (_form is { IsDisposed: false, Visible: true }) ReopenAfterUpdate.Mark();
                        _quitToComeBack = true;   // what is playing carries on in the new copy (5.6.0)
                        Quit();
                        return;
                    }

                    ShowWindow();
                    if (request != SingleInstance.ShowCommand)
                    {
                        _form?.ShowFolderFromOutside(request);

                        // Once this is the default handler, every double-click on
                        // a folder anywhere in Windows comes through here: a
                        // second copy started, found the lock taken, and posted
                        // its folder over rather than opening a window of its own.
                        var leaf = System.IO.Path.GetFileName(
                            request.TrimEnd(System.IO.Path.DirectorySeparatorChar));
                        Notify("instance.handoff", "Opened " + (leaf.Length == 0 ? request : leaf));
                    }
                }
                catch (Exception ex)
                {
                    // This used to swallow everything, which from the outside is
                    // a folder that was double-clicked and then simply never
                    // opened, no window, no message, nothing to go on.
                    try { Notify("error.generic", ex.Message); } catch { }
                }
            }
        }

        /// <summary>
        /// Explorer Native Connect: this machine's drives for the web app, through Tailscale Serve only. Drive folders
        /// come from the listing the mount already holds. A Drive file is read straight from Google through the
        /// player's own range source and download window, one shared per path (ConnectStreams), so a browser
        /// scrubbing a track hits memory instead of starting a download per drag; a local file is read as a
        /// file. The file actions are ConnectFiles, the application's own machinery.
        /// </summary>
        private void StartConnect()
        {
            // Not while settings.json could not be read: the code is in that
            // file, and RetrySettings makes one only if it turns out to have none.
            if (_settings.EnsureConnectCode()) _settings.Save();

            // Built and started on a worker, and handed to the UI thread running.
            // Starting the clipboard watcher waits for its thread to read the
            // clipboard, which another program can hold for as long as it likes,
            // and opening the listener loads the socket stack: 14 to 25
            // milliseconds measured, all of it in front of the window, for a
            // server nobody can reach until Tailscale is asked about it anyway.
            int port = _settings.WebAppPort;
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                ConnectStreams? streams = null;
                ConnectClipboard? clipboard = null;
                ConnectServer? server = null;
                try
                {
                    streams = new ConnectStreams(path => _drive.OpenRange(path), stamp: path => _drive.StampOf(path));
                    var leased = streams;
                    // Its own STA thread and message-only window: never the UI thread.
                    clipboard = new ConnectClipboard();
                    clipboard.Start();
                    server = new ConnectServer(
                        path =>
                        {
                            // A Drive folder nobody has opened this session has no listing yet,
                            // and walking its placeholders reads as empty. Populate asks Drive,
                            // and costs nothing when the listing is already held.
                            if (_drive.Owns(path) && !_drive.TryListing(path, out _)) _drive.Populate(path);
                            return _drive.TryListing(path, out var placed)
                                ? placed.Select(e => new ConnectEntry(e.Name, e.IsFolder, e.Size, e.Modified)).ToList()
                                : null;
                        },
                        // A Drive file is read from Google or not at all: with no lease
                        // (not mounted, not in the listing) the fallback read the
                        // placeholder, from this process, which CLAUDE.md forbids.
                        path => _drive.Owns(path)
                            ? leased.Lease(path) ?? throw new ConnectException(503,
                                "That Google Drive file can't be read right now.")
                            : new FileRangeSource(path),
                        () => _settings.ConnectCode,
                        isDrive: root => _drive.Owns(root),
                        files: new ConnectFiles(_drive, () => _settings), // the live settings, not a snapshot
                        remote: path => _drive.Owns(path) ? leased.Lease(path) : null,
                        clipboard: clipboard,
                        port: port,
                        player: new PcPlayer(this));

                    // Said out loud on the PC, once per guesser: somebody on the tailnet
                    // keeps entering a wrong pairing code, and each try now waits.
                    server.CodeGuessing += who => PostUi(() => Notify("webapp.guessing",
                        $"Someone ({who}) keeps entering a wrong web app pairing code. They are being slowed down."));
                    server.Start();
                }
                catch (Exception ex)
                {
                    try { server?.Dispose(); } catch { }
                    try { streams?.Dispose(); } catch { }
                    try { clipboard?.Dispose(); } catch { }
                    PostUi(() => Notify("webapp.port.failed", "The web app could not start. " + ex.Message));
                    return;
                }

                bool posted = false;
                try
                {
                    _ui.Post(_ => ConnectStarted(server, streams, clipboard, port), null);
                    posted = true;
                }
                catch { }
                if (!posted) DisposeConnect(server, streams, clipboard);
            });
        }

        /// <summary>
        /// The web app's remote for this player. Buttons run the same AudioActions as the tray and the shortcuts,
        /// on the UI thread, so they behave and speak the same.
        /// </summary>
        private sealed class PcPlayer(TrayApplicationContext tray) : IConnectPlayer
        {
            private string _tagsFor = "";
            private SongSummary? _tags;

            public ConnectPlayerState State()
            {
                int seek = tray._settings.AudioSeekSeconds;
                if (AppleMusicPlayer.IsActive)
                {
                    var (at, length) = AppleMusicPlayer.Times;
                    return new(true, AppleMusicPlayer.IsPlaying, AppleMusicPlayer.CurrentName, null, at, length,
                        AppleMusicPlayer.VolumePercent, AppleMusicPlayer.VolumePercent == 0, true, seek);
                }
                var audio = tray._audio;
                var path = audio.OpeningOrPlayingPath;
                if (path.Length == 0) return new(false, false, "", null, 0, 0, audio.VolumePercent, audio.IsMuted, false, seek);
                var tags = TagsOf(path);
                return new(true, audio.IsPlaying, tags?.Title ?? audio.DisplayName, tags?.Artist, audio.PositionSeconds,
                    audio.DurationSeconds, audio.VolumePercent, audio.IsMuted, false, seek);
            }

            /// <summary>Title and artist, read once per track on a worker. Never from the Drive letter.</summary>
            private SongSummary? TagsOf(string path)
            {
                lock (this)
                {
                    if (string.Equals(_tagsFor, path, StringComparison.OrdinalIgnoreCase)) return _tags;
                    _tagsFor = path;
                    _tags = null;
                }
                if (tray._drive.Owns(path)) return null;
                System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                {
                    var read = AudioTags.ReadSummary(path);
                    lock (this) if (string.Equals(_tagsFor, path, StringComparison.OrdinalIgnoreCase)) _tags = read;
                });
                return null;
            }

            private System.Threading.Tasks.Task<T> OnUi<T>(Func<T> work, CancellationToken token)
            {
                var done = new System.Threading.Tasks.TaskCompletionSource<T>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                tray.PostUi(() =>
                {
                    try { done.TrySetResult(work()); }
                    catch (Exception e) { done.TrySetException(e); }
                });
                return done.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            }

            public async System.Threading.Tasks.Task<ConnectPlayerState> RunAsync(AudioAction action, CancellationToken token)
            {
                try { await OnUi(() => { tray.RunAudioAction(action); return true; }, token); }
                catch (TimeoutException) { throw new ConnectException(503, "The PC is busy. Try again in a moment."); }
                // Long enough for the player (or Apple's page) to say what it now is.
                await System.Threading.Tasks.Task.Delay(300, token);
                return State();
            }

            public async System.Threading.Tasks.Task<bool> PlayFileAsync(string path, CancellationToken token)
            {
                try { return await OnUi(() => tray.PlayAudioFile(path), token); }
                catch (TimeoutException) { throw new ConnectException(503, "The PC is busy. Try again in a moment."); }
            }
        }

        private static void DisposeConnect(ConnectServer server, ConnectStreams streams, ConnectClipboard clipboard)
        {
            try { server.Dispose(); } catch { }
            try { streams.Dispose(); } catch { }
            try { clipboard.Dispose(); } catch { }
        }

        /// <summary>
        /// The web app's server, now listening, taken on by the UI thread. On
        /// the way out already, it is closed again instead: Quit has disposed
        /// whatever it found, and this was not there to be found.
        /// </summary>
        private void ConnectStarted(ConnectServer server, ConnectStreams streams, ConnectClipboard clipboard, int startedOn)
        {
            if (_quitting)
            {
                DisposeConnect(server, streams, clipboard);
                return;
            }

            _connectStreams = streams;
            _connectClipboard = clipboard;
            _connect = server;

            // A port chosen while it was starting, which ApplySettings had no
            // server to move yet.
            if (_settings.WebAppPort != startedOn) _connect.Rebind(_settings.WebAppPort);

            // A saved port another program has taken since: the default for this
            // session only, said once. Not saved: the port chosen is still the one
            // asked for, and it was written over with 47810 for good because some
            // other program happened to hold it at one startup.
            if (_connect.ListenProblem != null && _settings.WebAppPort != ConnectServer.Port)
            {
                int wanted = _settings.WebAppPort;
                if (_connect.Rebind(ConnectServer.Port))
                    Notify("webapp.port.fallback",
                        $"Port {wanted} is in use by another program, so the web app is using port " +
                        $"{ConnectServer.Port} until Explorer Native next starts. Port {wanted} is still your setting");
            }
            if (_connect.ListenProblem != null)
                Notify("webapp.port.failed", "The web app could not start. " + _connect.ListenProblem);
            ReconcileWebApp(_connect.ListenPort);
        }

        /// <summary>
        /// Makes Tailscale Serve match the Web app setting, on a worker: on puts the
        /// web app's handler on 443 if it is not there, off takes only ours away.
        /// Run at start and whenever the setting changes.
        /// </summary>
        private void ReconcileWebApp(int previousPort)
        {
            bool on = _settings.WebAppEnabled;
            int port = _connect?.ListenPort ?? _settings.WebAppPort;
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    if (!TailscaleWeb.Installed) return;
                    var serve = TailscaleWeb.ReadServe(port, previousPort);
                    if (on && serve != TailscaleWeb.ServeState.Ours)
                    {
                        var r = TailscaleWeb.Enable(port, previousPort);
                        if (!r.Ok && r.Problem != null) PostUi(() => Notify("webapp.failed", r.Problem));
                    }
                    else if (!on && serve is TailscaleWeb.ServeState.Ours or TailscaleWeb.ServeState.OursOtherPort)
                        TailscaleWeb.Disable(port, previousPort);
                }
                catch (Exception ex)
                {
                    PostUi(() => Notify("webapp.failed", "Tailscale could not be set up for the web app: " + ex.Message));
                }
            });
        }

        /// <summary>The SMB, FTP and SFTP servers of Preferences; see FileServers.</summary>
        private readonly FileServers _fileServers = new() { UseTailscale = true };

        /// <summary>
        /// Starts, stops or restarts the file servers to match the settings.
        /// The keys the encrypted ones need are made here the first time, and
        /// saved, so a server is the same server after every restart.
        /// </summary>
        private void ApplyFileServers(bool announce)
        {
            try
            {
                // Not onto defaults standing in for a file that could not be read.
                if (!_settings.UnreadableOnDisk && FileServers.EnsureKeys(_settings)) _settings.Save();
                _fileServers.Apply(_settings, announce);
            }
            catch (Exception ex)
            {
                Notify("server.failed", "The file servers could not be set up: " + ex.Message);
            }
        }

        /// <summary>
        /// The firewall rule, from a command. Windows asks its question on a
        /// worker (it can sit there a while), and how it went is said when it
        /// is known: the command itself answers that it has asked.
        /// </summary>
        private void ChangeFirewall(bool allow)
        {
            System.Threading.Tasks.Task.Run(() =>
            {
                string? problem;
                try { problem = allow ? FileServers.AllowThroughFirewall() : FileServers.RemoveFromFirewall(); }
                catch (Exception ex) { problem = ex.Message; }
                PostUi(() =>
                {
                    if (problem != null) Notify("server.failed", "Windows Firewall was not changed. " + problem);
                    else if (allow) Notify("server.started", "Windows Firewall now lets other devices reach Explorer Native's servers");
                    else Notify("server.stopped", "Explorer Native's servers are no longer let through Windows Firewall");
                });
            });
            throw new Commands.Answer("Windows is asking for an administrator. Explorer Native says how it went.");
        }

        /// <summary>A server turned on or off from a command; said either way.</summary>
        private void SetFileServer(FileServers.Kind kind, bool on)
        {
            if (_form?.PreferencesOpen == true)
                throw new Commands.Answer("Preferences is open. Close it and try again, or its OK would undo this.", refused: true);
            switch (kind)
            {
                case FileServers.Kind.Smb: _settings.SmbServerEnabled = on; break;
                case FileServers.Kind.Ftp: _settings.FtpServerEnabled = on; break;
                default: _settings.SftpServerEnabled = on; break;
            }
            if (!_settings.UnreadableOnDisk) _settings.Save();
            ApplyFileServers(announce: true);
        }

        private void ShowWindow()
        {
            // Only a window that had gone away can come back. Asked before
            // anything is shown, and false on the first show of the session,
            // which is a start, not a restore, and happens on the way in where a
            // catalogue lookup does not belong.
            bool restoring = _form is { IsDisposed: false } &&
                             (!_form.Visible || _form.WindowState == FormWindowState.Minimized);

            if (_form == null || _form.IsDisposed)
                _form = new MainForm(_settings) { Drive = _drive };

            if (!_form.Visible) _form.Show();
            if (_form.WindowState == FormWindowState.Minimized) _form.WindowState = FormWindowState.Normal;

            _form.Activate();
            _form.BringToFront();
            Foreground.Take(_form);

            if (restoring) Notify("app.restored", _settings.DisplayTitle);
        }

        /// <summary>
        /// Puts a window in front for certain. Windows refuses SetForegroundWindow
        /// from a process that did not get the last key, which is where a
        /// shortcut caught by the keyboard hook leaves us: the window showed, and
        /// the keyboard stayed on the desktop (6.2.1). Joining the input queue of
        /// whoever is in front lifts the refusal; an unassigned key does when
        /// that is refused too.
        /// </summary>
        private static class Foreground
        {
            [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
            [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
            [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr window);
            [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
            [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool AttachThreadInput(uint from, uint to, bool attach);
            [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
            [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

            /// <summary>Unassigned, so no program acts on it; the hook's own mask key.</summary>
            private const byte NoKey = 0xE8;

            public static void Take(MainForm form)
            {
                try
                {
                    if (form.IsDisposed || !form.IsHandleCreated) return;
                    var window = form.Handle;

                    if (GetForegroundWindow() != window)
                    {
                        var front = GetForegroundWindow();
                        uint ours = GetCurrentThreadId();
                        uint theirs = front == IntPtr.Zero ? 0 : GetWindowThreadProcessId(front, out _);
                        bool joined = theirs != 0 && theirs != ours && AttachThreadInput(ours, theirs, true);
                        try
                        {
                            BringWindowToTop(window);
                            SetForegroundWindow(window);
                        }
                        finally
                        {
                            if (joined) AttachThreadInput(ours, theirs, false);
                        }
                    }

                    if (GetForegroundWindow() != window)
                    {
                        keybd_event(NoKey, 0, 0, UIntPtr.Zero);
                        keybd_event(NoKey, 0, 2, UIntPtr.Zero);
                        BringWindowToTop(window);
                        SetForegroundWindow(window);
                    }

                    // In front with the keyboard nowhere is the same complaint.
                    if (GetForegroundWindow() == window && !form.ContainsFocus)
                        form.RestoreListFocusExternally();
                }
                catch (Exception ex) { Diag.Note(ex); }
            }
        }

        private void ToggleWindow()
        {
            // Pressing the hotkey while it already has focus tucks it away again.
            if (_form is { IsDisposed: false, Visible: true } && _form.ContainsFocus)
            {
                if (_settings.CloseToTray) _form.Hide();
                else _form.WindowState = FormWindowState.Minimized;

                // Said after the window has gone, because that is when it is
                // true, and it is why a status-bar-only setting delivers
                // nothing here: there is no bar left to read it from. The two
                // outcomes are different places, so they are different words.
                Notify("app.minimised", _settings.CloseToTray
                    ? "Minimised to the notification area"
                    : "Minimised");
                return;
            }
            ShowWindow();
        }

        /// <summary>Shuts down without the "hide to tray" behaviour, for Ctrl+R.</summary>
        public void QuitImmediately()
        {
            _quitToComeBack = true;   // Ctrl+R: what is playing carries on after the restart
            Quit();
        }

        /// <summary>An update or a restart is closing the app: what is playing comes back whatever the settings say.</summary>
        private bool _quitToComeBack;

        /// <summary>The same quit as the tray's Exit, with its questions.</summary>
        public void QuitAsked() => Quit(ask: true);

        /// <summary>Hears Windows ending the session; null if it could not be made.</summary>
        private SessionEndWindow? _sessionEnd;

        /// <param name="sessionEnding">
        /// Windows is signing out, restarting or shutting down: asked nothing,
        /// relaunches nothing, and finishes before WM_ENDSESSION returns.
        /// </param>
        private void Quit(bool ask = false, bool sessionEnding = false)
        {
            // Once. The end of the session can arrive while a quit is already
            // under way (inside one of its waits), and so can a second Exit.
            if (_quitting) return;

            // Only where somebody chose to quit with the application in front of
            // them. A transfer running in its own window is something quitting
            // destroys, and that was unreachable while a transfer held the file
            // manager modal, it is easy now, with a forty gigabyte upload two
            // thirds through and its window minimised.
            //
            // Deliberately *not* asked on every path into here. The other caller
            // is the exit command a new launch sends down the pipe when it wants
            // this instance to stand down, which is how --install-only replaces
            // the running copy. A modal question on that path is an installer
            // waiting out its thirty seconds against a dialog nobody is looking
            // at, and then reporting that the file is in use.
            if (ask && _form is { IsDisposed: false } window &&
                !window.ConfirmAbandonTransfers("Quit")) return;
            // An audio editor's unsaved edits: quitting ends the process without
            // closing its window, so it never asked for itself.
            if (ask && !AudioEditorForm.ConfirmEndingEditors(_form is { IsDisposed: false } owner ? owner : null, "Quit")) return;
            if (ask && !ConfirmUnsavedDrive("closes", "Quit anyway?")) return;

            // Each question waits in a message loop of its own, where an update's
            // <exit> or the end of the session can do the whole quit. Answering
            // Yes then ran it a second time over what had been disposed.
            if (_quitting) return;

            // First, while the tray icon and the window are both still there to
            // say it with. Anything below this point has already taken away one
            // of the two places it could have gone.
            Notify("app.quitting", "Closing " + _settings.DisplayTitle);

            // Stop answering handoffs first of all.
            //
            // Quitting runs on the UI thread, so from here to the end nothing is
            // pumping, while the pipe listener is still up and still saying yes.
            // A folder double-clicked during those seconds (Drive unmounting and
            // reads coming back is the slow part) was accepted by a copy that
            // could no longer act on it: the launcher took the answer as success
            // and exited, the posted work was discarded with the message loop,
            // and the folder simply never opened. Refusing lets the launcher fall
            // through to its own fallback instead.
            try { SingleInstance.StopServer(); } catch { }
            _quitting = true;

            // And off the screen. A launcher that gets no answer from the pipe
            // looks for this window to bring forward, and finding it, still up
            // for the seconds teardown takes, it raised a window that was
            // closing and never opened the folder it carried.
            try { if (_form is { IsDisposed: false } closing) closing.Hide(); } catch { }

            // Static events outlive the instance that subscribed to them, and
            // the pump these arrive on is still running.
            ShellRegistration.Changed -= OnShellRegistrationChanged;
            Speech.Notification -= OnSpeechAvailabilityChanged;
            Speech.UseUiaHost(null, null);
            AppleMusicClient.SignInRejected -= OnAppleSignInRejected;
            _registrationWatch.Stop();
            _autoUpdateWatch.Stop();

            try
            {
                // The volume, the speed and where the track had got to can all
                // have been changed by a global shortcut with no window ever
                // open, and the window is what normally writes the settings out.
                // Save before anything is torn down.
                _settings.AudioVolumePercent = _audio.VolumePercent;
                _settings.AudioPlaybackRatePercent = _audio.PlaybackRatePercent;
                _settings.AudioRepeatTrack = _audio.RepeatTrack;
                RememberWhereWeWere();

                _settings = WithWaitingSettings(_settings);
                // On its own: at the end of a session WinForms may already have
                // closed the window, and a throw here skipped everything below,
                // the Drive drain included.
                try { _form?.AdoptSettings(_settings); } catch (Exception ex) { Diag.Note(ex); }
                _settings.Save();

                _hold.Dispose();
                _hotkeys.Dispose();
                _browsePrefetch.Dispose();

                // Disposing the player stops the download and deletes whatever
                // had been fetched of the track.
                //
                // A track still opening on a worker is told it is no longer
                // wanted, and given a moment to come out of the gate: disposed
                // underneath it, it went on to install a live player that was
                // still reading the letter when the provider was torn down.
                System.Threading.Interlocked.Increment(ref _playRequest);

                // And an open in progress is called off rather than waited out.
                try { _audio.CancelOpening(); } catch { }
                bool gated = System.Threading.Monitor.TryEnter(_playGate, TimeSpan.FromSeconds(5));
                try { _audio.Dispose(); }
                finally { if (gated) System.Threading.Monitor.Exit(_playGate); }

                // Apple's player too: its browser is closed and its profile in
                // %TEMP% deleted now, not left for the next start to sweep.
                try { AppleMusicPlayer.Shutdown(); } catch (Exception ex) { Diag.Note(ex); }

                // Anything the player had in flight against the letter has to
                // have come back before the provider that answers it goes. The
                // player does not wait for its own download at any other moment,
                // deliberately; here the alternative is worse than a pause.
                StreamingSource.WaitForReads(TimeSpan.FromSeconds(5));

                // An audio editor replacing an original: not ended between the
                // Recycle Bin and the move (the installer's exit never asks).
                AudioEditorForm.WaitForReplaces(TimeSpan.FromSeconds(10));

                // The tracks and files taken out of archives this session, now
                // that the player has let go of them. Bounded like everything
                // else here; what is left is swept on the next launch.
                try { System.Threading.Tasks.Task.Run(ArchiveBrowser.ClearOpened).Wait(TimeSpan.FromSeconds(5)); } catch { }

                // The letter and the sync root both outlive this process, so they
                // are taken down deliberately rather than left for the next launch
                // to sweep, but **after** everything here that reads from them,
                // never before, and that order is the difference between quitting
                // and a process nobody can kill.
                //
                // It used to be the first thing this method did, while the player
                // was still playing a track off the letter. A read of a
                // placeholder is answered by this process, so pulling the provider
                // out from under one leaves a read waiting for an answer that can
                // never come; Windows will not let a process exit with I/O still
                // outstanding, so the process stopped halfway out, exit code set,
                // runtime gone, unkillable, and only a reboot cleared it. The
                // player goes first, and DriveMount.Dispose then waits for any
                // callback still being answered before it disconnects.
                _connect?.Dispose();
                _fileServers.Dispose();
                _connectStreams?.Dispose();
                _connectClipboard?.Dispose();
                _monitor.Dispose();

                // A disconnect from Preferences still draining on its worker:
                // finished first, or the process ending cuts its files off.
                try { _driveGoingDown.Wait(DriveMount.DrainFor + TimeSpan.FromSeconds(15)); } catch { }
                _drive.Dispose();

                // What the drain could not send, by name, while the tray is
                // still here; see OnDriveNotification.
                DeliverHeldDriveMessages();

                _tray.Visible = false;
                _tray.Dispose();

                if (_form is { IsDisposed: false })
                {
                    _form.ForceClose();
                    _form.Dispose();
                }
            }
            catch (Exception ex) { Diag.Note(ex); }

            // Anything handed over while quitting, to a copy that will wait for
            // this one's lock. Through the shell, so it inherits nothing.
            SingleInstance.WaitForServer();

            while (_inbox.TryDequeue(out var waiting))
            {
                if (IsFolderRequest(waiting) || waiting == SingleInstance.ShowCommand) _unserved.Enqueue(waiting);
                else if (IsSettingsRequest(waiting)) _settingsWhileQuitting.Enqueue(waiting);
            }

            // The last write, after the window's own: anything that arrived since
            // the save above, and the file as it now is.
            try { WithWaitingSettings(_settings).Save(); } catch (Exception ex) { Diag.Note(ex); }

            // The session window goes with an ordinary quit. At the end of a
            // session this is running inside that window's WM_ENDSESSION, and it
            // ends with the process; nor does Windows want a new copy started.
            if (!sessionEnding)
            {
                try { _sessionEnd?.Dispose(); } catch { }
            }

            // --restart: the new copy waits for this one's lock rather than
            // handing the folder to a window that is closing. A plain launch,
            // no folder, comes back as a plain start.
            while (!sessionEnding && _unserved.TryDequeue(out var folder))
            {
                try
                {
                    var arguments = folder == SingleInstance.ShowCommand
                        ? "--restart"
                        // A trailing backslash would escape the closing quote.
                        : "--restart \"" + (folder.EndsWith('\\') ? folder + "." : folder) + "\"";
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                        Application.ExecutablePath, arguments)
                    {
                        UseShellExecute = true,
                    });
                }
                catch (Exception ex) { Diag.Note(ex); }
            }

            ExitThread();
        }
    }
}







