using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace ExplorerNative
{
    /// <summary>What the Google Drive account button offers, from the live drive.</summary>
    public enum DriveAccountState
    {
        /// <summary>No saved sign-in, or Drive switched off: the button connects.</summary>
        NotConnected,

        /// <summary>Mounted and working: the button disconnects.</summary>
        Connected,

        /// <summary>Signed in, but Google wants the sign-in again: the button reconnects.</summary>
        NeedsSignIn,

        /// <summary>
        /// Switched on and signed in, but not on its letter: still connecting,
        /// Google out of reach (the tray keeps trying), or something else in
        /// the way. The sign-in is fine, so the button only tries again.
        /// </summary>
        NotConnectedYet,
    }

    /// <summary>
    /// Preferences (Ctrl+P).
    ///
    /// A category list plus a panel, not a TabControl. WinForms re-fires
    /// accessibility events on the tab control every time the selected tab
    /// changes, so a screen reader announces "tab control" on every arrow press
    /// on top of the tab's own name. A ListBox announces only the category and
    /// its position, which is also the shape NVDA's own settings dialog uses.
    /// </summary>
    public sealed class SettingsForm : Form
    {
        private readonly Settings _working;
        private readonly List<Action> _applies = new();

        /// <summary>
        /// The live Google Drive's state, for the account button. Set by the
        /// tray, which owns the drive; null (and so Connect) in tests.
        /// </summary>
        internal static Func<DriveAccountState>? AccountState;

        /// <summary>
        /// The account button's state from the drive's. Not on its letter used to
        /// read as "Google needs you to sign in again" whenever Google simply
        /// could not be reached, which sent people to sign out for nothing.
        /// </summary>
        internal static DriveAccountState AccountStateOf(bool enabled, bool savedSignIn, bool mounted, bool needsSignIn) =>
            !enabled || !savedSignIn ? DriveAccountState.NotConnected
            : needsSignIn ? DriveAccountState.NeedsSignIn
            : mounted ? DriveAccountState.Connected
            : DriveAccountState.NotConnectedYet;

        /// <summary>
        /// Takes the live drive off its letter, keeping the sign-in, after asking
        /// (owned by Preferences) while files are still on their way to Google.
        /// False when the answer was No. Set by the tray.
        /// </summary>
        internal static Func<IWin32Window, bool>? DisconnectDrive;

        /// <summary>Checked before OK closes the dialog; false keeps it open.</summary>
        /// <summary>A refusal shown before OK closes. Replaced by the suite, which cannot press OK on a message box.</summary>
        internal static Action<IWin32Window, string, string> Warn { get; set; } =
            (owner, text, title) => MessageBox.Show(owner, text, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);

        /// <summary>A yes-or-no question (Yes is true). Replaced by the suite, which cannot answer a message box.</summary>
        internal static Func<IWin32Window, string, string, bool> Confirm { get; set; } =
            (owner, text, title) => MessageBox.Show(owner, text, title,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;

        /// <summary>A plain result message. Replaced by the suite.</summary>
        internal static Action<IWin32Window, string, string> Inform { get; set; } =
            (owner, text, title) => MessageBox.Show(owner, text, title, MessageBoxButtons.OK, MessageBoxIcon.Information);

        private readonly List<Func<System.Threading.Tasks.Task<bool>>> _beforeOkChecks = new();

        /// <summary>
        /// Every page's check, in order; false (or a check that throws, which is
        /// said in a message) keeps the dialog open.
        /// </summary>
        private async System.Threading.Tasks.Task<bool> RunBeforeOk()
        {
            foreach (var check in _beforeOkChecks)
            {
                bool ok;
                try { ok = await check(); }
                catch (Exception ex)
                {
                    if (!IsDisposed)
                        MessageBox.Show(this, "Preferences could not be saved: " + ex.Message, "Preferences",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return false;
                }
                if (!ok || IsDisposed) return false;
            }
            return true;
        }

        /// <summary>
        /// What OK does once every check has passed, before the pages' values are
        /// applied: the things that act outside this dialog, such as saving the
        /// Google client. A check only looks. Saving the client from inside its
        /// check meant a later check failing (the port), and then Cancel, left the
        /// new client saved and the sign-in forgotten. False keeps the dialog open.
        /// </summary>
        private readonly List<Func<bool>> _commits = new();

        private bool RunCommits()
        {
            foreach (var commit in _commits)
                if (!commit() || IsDisposed) return false;
            return true;
        }

        /// <summary>Asks Google about a client ID and secret. Replaced by the tests.</summary>
        internal static Func<string, string, System.Threading.CancellationToken, System.Threading.Tasks.Task<string?>>
            CheckClient = GoogleAuth.CheckClientAsync;

        /// <summary>Every page built so far. For the tests.</summary>
        internal IReadOnlyList<Control> Pages => _panels;

        /// <summary>Adds a check that runs after the pages' own. For the tests.</summary>
        internal void AddCheckForTests(Func<System.Threading.Tasks.Task<bool>> check) => _beforeOkChecks.Add(check);

        /// <summary>
        /// What OK does, short of closing: every check, then every commit, then
        /// every page's values. False means something refused and the dialog stays.
        /// </summary>
        internal async System.Threading.Tasks.Task<bool> AcceptAsync()
        {
            if (!await RunBeforeOk()) return false;
            if (!RunCommits()) return false;
            foreach (var apply in _applies) apply();
            return true;
        }

        /// <summary>True while Google is being asked; one check at a time, and no closing.</summary>
        private bool _checkingGoogle;

        /// <summary>Switches to a category page by name.</summary>
        private Action<string>? _showCategory;
        private readonly List<Control> _panels = new();
        private Action? _buildAllPages;

        /// <summary>
        /// Builds every page now. The window builds a page only when it is first
        /// shown; the tests use this to look at every control at once.
        /// </summary>
        internal void BuildAllPages() => _buildAllPages?.Invoke();

        /// <summary>
        /// Creates the window of a hidden page and of everything on it now,
        /// rather than when the page is first shown.
        /// </summary>
        private static void CreateWindows(Control root)
        {
            var pending = new Stack<Control>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                var control = pending.Pop();
                _ = control.Handle;
                foreach (Control child in control.Controls) pending.Push(child);
            }
        }

        /// <summary>
        /// Double-buffers a page and every panel in it, so a page shown for the
        /// first time or scrolled is drawn once rather than piece by piece.
        /// DoubleBuffered is protected, hence the reflection.
        /// </summary>
        private static void BufferDrawing(Control root)
        {
            var property = typeof(Control).GetProperty("DoubleBuffered",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (property == null) return;

            var pending = new Stack<Control>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                var control = pending.Pop();
                if (control is Panel) property.SetValue(control, true);
                foreach (Control child in control.Controls) pending.Push(child);
            }
        }

        public Settings Result => _working;

        /// <summary>
        /// Goes straight on into the audio shortcuts window once this is up: OK
        /// on the startup dialog about refused shortcuts (Conner's request).
        /// OK there, then OK here, saves them.
        /// </summary>
        public bool OpenShortcutsWhenShown { get; init; }

        /// <summary>The window's export, owned by this dialog; null leaves the button doing nothing (the suite).</summary>
        public Action<IWin32Window>? ExportRequested { get; init; }

        /// <summary>
        /// The file chosen with Import settings. The dialog then closes with
        /// DialogResult.Yes and the window imports it, after asking.
        /// </summary>
        public string? ImportPath { get; private set; }

        private void OpenShortcuts()
        {
            using var dialog = new ShortcutsForm(_working);
            dialog.ShowDialog(this);
        }

        public SettingsForm(Settings current, string? startCategory)
        {
            Shown += (_, _) =>
            {
                if (OpenShortcutsWhenShown) BeginInvoke(new Action(OpenShortcuts));
            };
            _working = current.Clone();

            Text = "Explorer Native Preferences";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.SizableToolWindow;
            MinimizeBox = false;
            MaximizeBox = false;
            Width = 720;
            Height = 620;
            DoubleBuffered = true;
            SuspendLayout();

            // Each page is built the first time it is shown, not all of them up
            // front. Building every page made the dialog take half a second to
            // open and stall on the first visit to each category. A page never
            // opened has had nothing changed on it, so it has nothing to apply on
            // OK and nothing to check: its applies and checks are registered by
            // its builder, which simply never ran.
            var categories = new (string Name, Func<Control> Build)[]
            {
                ("Speech", BuildSpeechTab),
                ("Windows notifications", BuildNotificationsTab),
                ("Display", BuildDisplayTab),
                ("Behaviour", BuildBehaviourTab),
                ("Folder sizes", BuildFolderSizeTab),
                ("Hotkey", BuildHotkeyTab),
                ("Audio", BuildAudioTab),
                ("Google Drive", BuildGoogleDriveTab),
                ("Apple Music", BuildAppleMusicTab),
                ("AI image describer", BuildAiTab),
                ("Web app", BuildWebAppTab),
                ("SMB server", () => BuildServerTab(FileServers.Kind.Smb)),
                ("FTP server", () => BuildServerTab(FileServers.Kind.Ftp)),
                ("SFTP server", () => BuildServerTab(FileServers.Kind.Sftp)),
                ("Integration", BuildIntegrationTab),
            };

            var host = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 0, 0, 0) };
            Control?[] pages = new Control?[categories.Length];
            Control? showing = null;

            Control PageAt(int index)
            {
                if (pages[index] is { } built) return built;

                host.SuspendLayout();
                try
                {
                    var page = categories[index].Build();
                    page.Dock = DockStyle.Fill;
                    page.Visible = false;
                    page.AccessibleName = categories[index].Name + " settings";
                    BufferDrawing(page);
                    pages[index] = page;
                    _panels.Add(page);
                    host.Controls.Add(page);
                    return page;
                }
                finally { host.ResumeLayout(false); }
            }

            _buildAllPages = () => { for (int i = 0; i < pages.Length; i++) PageAt(i); };

            // The rest of the pages are built while nobody is waiting: one per
            // idle moment once the window is up, windows and all, so the first
            // visit to a page only has to show it. A page's controls get their
            // windows when it is first made visible otherwise, which for the
            // Audio page was over a tenth of a second on the arrow press.
            // A timer rather than Application.Idle: Windows only delivers a timer
            // message when nothing else is waiting, which is the same thing, and
            // it also works under a plain message pump.
            var prebuild = new System.Windows.Forms.Timer { Interval = 1 };
            prebuild.Tick += (_, _) =>
            {
                int next = Array.FindIndex(pages, p => p == null);
                if (next < 0 || IsDisposed) { prebuild.Stop(); return; }
                try { CreateWindows(PageAt(next)); }
                catch { prebuild.Stop(); }
            };
            Shown += (_, _) => prebuild.Start();
            FormClosed += (_, _) => prebuild.Dispose();

            var list = new ListBox
            {
                Dock = DockStyle.Left,
                Width = 180,
                IntegralHeight = false,
            };
            list.AccessibleName = "Category";
            foreach (var (name, _) in categories) list.Items.Add(name);

            list.SelectedIndexChanged += (_, _) =>
            {
                if (list.SelectedIndex < 0) return;
                var next = PageAt(list.SelectedIndex);
                if (ReferenceEquals(next, showing)) return;

                host.SuspendLayout();
                try
                {
                    next.Visible = true;
                    if (showing != null) showing.Visible = false;
                    showing = next;
                }
                finally { host.ResumeLayout(true); }
            };
            // Opened from the Audio menu, the dialog should already be on the
            // audio page rather than six categories above it.
            int start = startCategory == null
                ? 0
                : Array.FindIndex(categories, c =>
                    string.Equals(c.Name, startCategory, StringComparison.OrdinalIgnoreCase));
            list.SelectedIndex = start >= 0 ? start : 0;

            _showCategory = name =>
            {
                int at = Array.FindIndex(categories, c => c.Name == name);
                if (at >= 0) list.SelectedIndex = at;
            };

            // Nothing closes the dialog while Google is being asked about the
            // client ID and secret: closing mid-check saved (or refused) them
            // after the person had cancelled, on a form already disposed.
            FormClosing += (_, e) =>
            {
                if (!_checkingGoogle) return;
                e.Cancel = true;
                Say("Still checking with Google");
            };

            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                FlowDirection = FlowDirection.RightToLeft,
                Height = 48,
                Padding = new Padding(8),
            };

            var ok = new Button { Text = "&OK", DialogResult = DialogResult.OK, AutoSize = true };
            var cancel = new Button { Text = "&Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
            var reset = new Button { Text = "&Reset to defaults", AutoSize = true };
            reset.Click += (_, _) =>
            {
                // What is kept and what goes back, in plain words. A reset never
                // changes how this PC opens folders, the context-menu entry,
                // Google Drive or the web app (see SettingsReset), so there is
                // nothing outside this application to warn about.
                var warning = "Reset your preferences to their defaults?\n\n" + SettingsReset.KeptSentence;

                if (MessageBox.Show(this, warning, "Reset",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    DialogResult = DialogResult.Retry; // caller treats Retry as "reset"
                    Close();
                }
            };

            buttons.Controls.Add(cancel);
            buttons.Controls.Add(ok);
            buttons.Controls.Add(reset);

            // Export and import, beside Reset (also on the File menu, with access
            // keys there). None here: a key on these would have to be free on every
            // page, and the dialog's own buttons keep O, C and R (SettingsFixTests). Tab reaches them.
            var export = new Button { Text = "Export settings...", AutoSize = true, UseMnemonic = false, AccessibleName = "Export settings" };
            export.Click += (_, _) => ExportRequested?.Invoke(this);
            var import = new Button { Text = "Import settings...", AutoSize = true, UseMnemonic = false, AccessibleName = "Import settings" };
            import.Click += (_, _) =>
            {
                using var pick = new OpenFileDialog
                {
                    Title = "Import settings",
                    Filter = "Settings files (*.json)|*.json|All files (*.*)|*.*",
                    InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    CheckFileExists = true,
                };
                if (pick.ShowDialog(this) != DialogResult.OK) return;
                // The window asks before anything is replaced, once Preferences is closed.
                ImportPath = pick.FileName;
                DialogResult = DialogResult.Yes;
                Close();
            };
            buttons.Controls.Add(export);
            buttons.Controls.Add(import);

            // Not a plain DialogResult button: the Google client ID and secret
            // are checked with Google first, and a refusal keeps the dialog open.
            ok.DialogResult = DialogResult.None;
            bool closing = false;
            ok.Click += async (_, _) =>
            {
                if (closing) return;
                closing = true;
                try
                {
                    if (!await AcceptAsync()) return;
                    DialogResult = DialogResult.OK;
                    Close();
                }
                catch (Exception ex)
                {
                    // An async void handler: anything escaping it would end the application.
                    if (!IsDisposed)
                        MessageBox.Show(this, "Preferences could not be saved: " + ex.Message, "Preferences",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                finally { closing = false; }
            };

            AcceptButton = ok;
            CancelButton = cancel;

            // Tab order puts OK, Cancel and Reset ahead of the category list, so
            // shift-tabbing back from the list reaches them immediately rather
            // than walking the whole settings panel first.
            ok.TabIndex = 0;
            cancel.TabIndex = 1;
            reset.TabIndex = 2;
            buttons.TabIndex = 0;
            list.TabIndex = 1;
            host.TabIndex = 2;

            Controls.Add(host);
            Controls.Add(list);
            Controls.Add(buttons);

            // Focus still starts on the category list so arrowing works at once.
            Shown += (_, _) => list.Focus();
        }

        // ---------- Tab builders ----------

        /// <summary>
        /// Windows notifications: any message in the catalogue can also pop up
        /// in the corner of the screen. Every one is off until turned on.
        /// </summary>
        private FlowLayoutPanel BuildNotificationsTab()
        {
            var panel = NewPage();
            int Count() => WindowsToasts.Parse(_working.WindowsNotifications).Count(id => Notifications.ById(id) != null);
            static bool IsSync(NotificationInfo n) => n.Id.StartsWith("sync.", StringComparison.Ordinal);

            AddInfo(panel,
                "Windows notifications pop up in the corner of the screen and stay in the notification centre " +
                "(Windows+N), where NVDA can read them later. Any message Explorer Native gives can show one, " +
                $"in {Notifications.Categories.Count} categories. Every one is off until you turn it on.");

            AddButton(panel, "Choose &Windows notifications...", () =>
            {
                using var dialog = new SpeechForm(_working, windows: true);
                dialog.ShowDialog(this);
                Say($"{Count()} turned on");
            });

            AddButton(panel, "Turn on every Google Drive &sync notification", () =>
            {
                var on = WindowsToasts.Parse(_working.WindowsNotifications);
                on.UnionWith(Notifications.All.Where(IsSync).Select(n => n.Id));
                _working.WindowsNotifications = WindowsToasts.Format(on);
                Say($"Turned on {Notifications.All.Count(IsSync)} sync notifications, such as when a synced " +
                    "folder finishes, could not sync, or runs out of room");
            });

            AddButton(panel, "Turn all o&ff", () =>
            {
                // Every message this build has, off. Ids it does not know are a
                // newer build's choices, kept for it as the chooser keeps them.
                _working.WindowsNotifications = WindowsToasts.Format(
                    WindowsToasts.Parse(_working.WindowsNotifications).Where(id => Notifications.ById(id) == null));
                Say("All Windows notifications are off");
            });

            AddInfo(panel,
                "Messages are still written to the status bar and spoken as chosen on the Speech page; a " +
                "notification is as well, not instead. Windows can hold notifications back while Do not disturb is on.");
            return panel;
        }

        private FlowLayoutPanel BuildSpeechTab()
        {
            var panel = NewPage();

            // The master switch. It was honoured everywhere in the app but had no
            // control anywhere in this dialog, so the only way to silence the app
            // was to hand-edit settings.json.
            AddCheck(panel, "Enable spoken announcements", _working.SpeakEnabled, v => _working.SpeakEnabled = v);
            AddCheck(panel, "Interrupt current speech for new announcements", _working.InterruptSpeech, v => _working.InterruptSpeech = v);
            AddInfo(panel,
                "Position in the list (\"69 of 2170\") is announced by NVDA itself, at the end of the row. " +
                "This app deliberately does not announce it too, doing so only ever produced an echo. " +
                "Control it in NVDA: Preferences, Settings, Object Presentation, \"Report object position information\".");

            // The whole catalogue, one message at a time. It is the only place a
            // single message is turned on or off: the boxes that used to sit
            // here (operations, errors, progress, opening, tab switching) each
            // shadowed messages in this list, so a message spoke only when both
            // agreed and the list showed "Speak" for things that never spoke.
            int total = Notifications.All.Count;
            int on = Notifications.All.Count(n => n.Default != NotificationChannel.None);

            AddButton(panel, "Choose what is s&poken...", () =>
            {
                using var dialog = new SpeechForm(_working);
                dialog.ShowDialog(this);
            });

            AddInfo(panel,
                $"Every message this application can produce, {total} of them across " +
                $"{Notifications.Categories.Count} categories, with a choice for each of whether it " +
                "is spoken. Everything is written to the status bar either way; that costs nothing " +
                "and interrupts nobody, so it is not a setting.");

            AddInfo(panel,
                $"{on} of the {total} are spoken by default. The rest are silent on purpose: anything " +
                "you can already tell by other means is off, because three things already speak when " +
                "you move and a fourth is an echo. Anything you asked for directly, and anything that " +
                "went wrong, is on.");

            AddInfo(panel,
                "Each one has a Preview button, and it says the message whatever the setting is, " +
                "including when the setting is off, because a preview that refuses to demonstrate the " +
                "thing you are configuring is a broken button. Half of these only happen when " +
                "something has gone wrong, and a setting you cannot check without breaking something " +
                "is a setting nobody trusts.");

            AddInfo(panel, "NVDA controller client: " + Speech.LoadDiagnostic);

            return panel;
        }

        private FlowLayoutPanel BuildDisplayTab()
        {
            var panel = NewPage();

            AddCheck(panel, "Show hidden files", _working.ShowHiddenFiles, v => _working.ShowHiddenFiles = v);
            AddCheck(panel, "Show system files", _working.ShowSystemFiles, v => _working.ShowSystemFiles = v);
            AddCheck(panel, "Show file extensions", _working.ShowExtensions, v => _working.ShowExtensions = v);
            AddCheck(panel, "List folders before files", _working.FoldersFirst, v => _working.FoldersFirst = v);
            AddCheck(panel, "Use two tabs", _working.TwoTabs, v => _working.TwoTabs = v);
            AddInfo(panel, "With two tabs, Tab and Control+Tab switch between them. With one, there is " +
                           "a single list and those keys do not switch.");

            // There is no Type column, so Type is not offered. A file that still
            // says Type shows as Name and keeps saying Type until somebody picks.
            // Picking a column sets the direction it starts in: newest first for dates.
            CheckBox? ascending = null;
            AddEnum<SortColumn>(panel, "Sort by", _working.SortBy, v => _working.SortBy = v,
                hidden: new[] { SortColumn.Type }, shownAs: v => v == SortColumn.Type ? SortColumn.Name : v,
                picked: v => { if (ascending != null) ascending.Checked = NameRules.StartsAscending(v); });
            ascending = AddCheck(panel, "Sort ascending", _working.SortAscending, v => _working.SortAscending = v);

            AddText(panel, "Window title", _working.WindowTitle, v => _working.WindowTitle = v);
            AddInfo(panel, "What the window is called in its title bar, the taskbar and the tray. " +
                           "Applied as soon as you press OK. Left empty it goes back to \"" +
                           Settings.DefaultWindowTitle + "\".");

            AddEnum<SizeUnitStyle>(panel, "Size units", _working.SizeUnits, v => _working.SizeUnits = v);
            AddNumber(panel, "Font size", _working.FontSize, 7, 24, v => _working.FontSize = v);

            AddCheck(panel, "Verbose modification info (exact date and time)",
                _working.VerboseModifiedInfo, v => _working.VerboseModifiedInfo = v);
            AddInfo(panel, "With verbose off, the Modified column reads as \"today\", \"yesterday\", " +
                           "\"3 days ago\", \"2 weeks ago\", and anything past ten years as \"a long time ago\".");

            return panel;
        }

        private FlowLayoutPanel BuildBehaviourTab()
        {
            var panel = NewPage();

            AddCheck(panel, "Arrow keys wrap around at the ends of the list", _working.WrapArrowNavigation, v => _working.WrapArrowNavigation = v);

            AddNumber(panel, "Multi letter navigation threshold (milliseconds)",
                _working.TypeAheadMilliseconds, 100, 3000,
                v => _working.TypeAheadMilliseconds = v);
            AddInfo(panel,
                "Typing letters jumps to the first matching name. Letters typed within this threshold " +
                "build one word, \"s\", \"y\", \"s\" becomes \"sys\", and a longer gap starts again. " +
                "Raise it if letters typed as a word are being treated separately; lower it if a single " +
                "letter feels slow to act on its own.");
            AddCheck(panel, "Confirm before deleting", _working.ConfirmDelete, v => _working.ConfirmDelete = v);
            AddEnum<DeleteMode>(panel, "Delete sends files to", _working.Delete, v => _working.Delete = v);
            AddEnum<PasteConflictPolicy>(panel, "When a pasted name already exists", _working.PasteConflict, v => _working.PasteConflict = v);
            AddCheck(panel, "Remember last folder between sessions", _working.RememberLastFolder, v => _working.RememberLastFolder = v);
            AddCheck(panel, "Closing the window hides it to the tray", _working.CloseToTray, v => _working.CloseToTray = v);
            AddCheck(panel, "Select the first item when entering a folder",
                _working.SelectFirstItemOnNavigate, v => _working.SelectFirstItemOnNavigate = v);

            return panel;
        }

        private FlowLayoutPanel BuildFolderSizeTab()
        {
            var panel = NewPage();

            AddEnum<FolderSizeMode>(panel, "Calculate folder sizes", _working.FolderSizes, v => _working.FolderSizes = v);
            AddNumber(panel, "Give up after (seconds)", _working.FolderSizeTimeoutSeconds, 1, 600, v => _working.FolderSizeTimeoutSeconds = v);

            AddInfo(panel,
                "Sizes are measured on a background thread, so the list stays responsive, and a " +
                "measured folder is remembered until it changes. " +
                "On demand means press Ctrl+Shift+S on a folder to measure just that one.");

            return panel;
        }

        private FlowLayoutPanel BuildHotkeyTab()
        {
            var panel = NewPage();

            AddCheck(panel, "Enable the global hotkey", _working.GlobalHotkeyEnabled, v => _working.GlobalHotkeyEnabled = v);

            bool ctrl = (_working.HotkeyModifiers & HotkeyManager.MOD_CONTROL) != 0;
            bool alt = (_working.HotkeyModifiers & HotkeyManager.MOD_ALT) != 0;
            bool shift = (_working.HotkeyModifiers & HotkeyManager.MOD_SHIFT) != 0;
            bool win = (_working.HotkeyModifiers & HotkeyManager.MOD_WIN) != 0;

            // The check before OK reads the boxes themselves: copied into locals
            // by the applies, it saw the modifiers the page opened with, so a
            // new shortcut was refused and an unticked one saved unchecked.
            var ctrlBox = AddCheck(panel, "Control", ctrl, _ => { });
            var altBox = AddCheck(panel, "Alt", alt, _ => { });
            var shiftBox = AddCheck(panel, "Shift", shift, _ => { });
            var winBox = AddCheck(panel, "Windows key", win, _ => { });

            var keyBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120 };
            keyBox.AccessibleName = "Hotkey letter or key";

            // The list and the key each entry stands for, side by side, so the
            // answer is read back from the index rather than parsed out of text.
            var keys = new List<uint>();

            // No key at all is a choice of its own. Shown as E, an unset shortcut
            // either turned itself on at the next OK or, guarded, could never
            // be set to E on purpose.
            keyBox.Items.Add("(none)");
            keys.Add(0);
            for (char c = 'A'; c <= 'Z'; c++) { keyBox.Items.Add(c.ToString()); keys.Add((uint)(Keys)c); }
            for (int f = 1; f <= 12; f++) { keyBox.Items.Add("F" + f); keys.Add((uint)(Keys.F1 + f - 1)); }

            // A key the list does not offer, a digit, set in the file by hand,
            // is added rather than replaced. Falling back to the first entry
            // meant pressing OK on any page of this dialog changed the window's
            // shortcut to A without anybody touching it.
            int currentAt = keys.IndexOf(_working.HotkeyKey);
            if (currentAt < 0 && _working.HotkeyKey != 0)
            {
                keyBox.Items.Add(new Shortcut(0, _working.HotkeyKey).ToString());
                keys.Add(_working.HotkeyKey);
                currentAt = keys.Count - 1;
            }
            keyBox.SelectedIndex = currentAt >= 0 ? currentAt : 0;
            int openedAt = keyBox.SelectedIndex;

            AddLabelled(panel, "Key", keyBox);

            // Nothing on this page touched: the saved value stays exactly as
            // it is, stray bits and all. Rebuilt from the four boxes, a file
            // holding 0x4003 came back as 3 from OK on any page.
            bool Untouched() => ctrlBox.Checked == ctrl && altBox.Checked == alt &&
                                shiftBox.Checked == shift && winBox.Checked == win &&
                                keyBox.SelectedIndex == openedAt;

            uint ChosenMods()
            {
                uint m = 0;
                if (ctrlBox.Checked) m |= HotkeyManager.MOD_CONTROL;
                if (altBox.Checked) m |= HotkeyManager.MOD_ALT;
                if (shiftBox.Checked) m |= HotkeyManager.MOD_SHIFT;
                if (winBox.Checked) m |= HotkeyManager.MOD_WIN;
                return m;
            }

            uint ChosenKey() => keyBox.SelectedIndex >= 0 ? keys[keyBox.SelectedIndex] : 0;

            // The refusals are checked before OK closes, in a dialog. Said only
            // from the apply, they were optional speech, and the dialog then
            // closed saying "Preferences saved" with the new shortcut thrown away.
            _beforeOkChecks.Add(() =>
            {
                if (Untouched()) return System.Threading.Tasks.Task.FromResult(true);

                uint mods = ChosenMods();
                uint key = ChosenKey();

                // No key: nothing to check, and nothing is registered.
                if (key == 0) return System.Threading.Tasks.Task.FromResult(true);

                // Untouched: nothing to check and nothing to say about it.
                if (mods == _working.HotkeyModifiers && key == _working.HotkeyKey)
                    return System.Threading.Tasks.Task.FromResult(true);

                string? refusal = null;

                // This page builds a combination out of four tick boxes and a
                // list, so it can produce Ctrl+C as easily as Ctrl+Alt+E, and
                // this one is registered globally like the audio shortcuts are.
                // Taking Ctrl+C machine-wide would stop copying working
                // everywhere, so the old setting is kept and the reason said.
                var candidate = new Shortcut(mods, key);
                if (ReservedShortcuts.OwnerOf(candidate) is { } owner)
                    refusal = $"{candidate.Spoken} is already used by {owner}.";

                // With every modifier unticked this is a bare letter, and a bare
                // letter registered globally is that letter gone from every
                // program on the machine. Shift alone is the same: Shift+P is
                // every capital P.
                else if (!candidate.CanRegister)
                    refusal = $"{candidate.Spoken} needs Control, Alt or the Windows key with it.";

                // An audio shortcut already on these keys would lose them to the
                // window, silently, and the "not set" dialog would follow.
                else
                {
                    foreach (var action in AudioActions.All)
                    {
                        var audio = Shortcut.Parse(action.Get(_working));
                        if (audio.IsAssigned && audio.ToString() == candidate.ToString())
                        {
                            refusal = $"{candidate.Spoken} is already the shortcut for {action.Label}.";
                            break;
                        }
                    }
                }

                if (refusal == null) return System.Threading.Tasks.Task.FromResult(true);

                Warn(this, refusal + " Choose another key for the window shortcut.", "Hotkey");
                _showCategory?.Invoke("Hotkey");
                keyBox.Focus();
                return System.Threading.Tasks.Task.FromResult(false);
            });

            _applies.Add(() =>
            {
                if (Untouched()) return;

                uint mods = ChosenMods();
                uint key = ChosenKey();

                _working.HotkeyModifiers = mods;
                _working.HotkeyKey = key;
            });

            AddInfo(panel, "A hotkey already claimed by another application will fail to register; " +
                           "the tray icon still opens the window either way.");

            return panel;
        }

        /// <summary>
        /// Google Drive on a drive letter: whether to mount it, which letter to
        /// try, and how much downloaded audio to keep in memory. The summary that
        /// used to sit here described the audio player, which is the page below.
        /// </summary>
        private FlowLayoutPanel BuildGoogleDriveTab()
        {
            var panel = NewPage();

            // No switch: Drive is on whenever you are signed in. Connect and OK
            // (with an accepted client ID and secret) turn it on, Sign out turns
            // it off. The box is never shown; it carries that state to OK.
            var driveBox = new SpokenCheckBox { Checked = _working.GoogleDriveEnabled };
            _applies.Add(() => _working.GoogleDriveEnabled = driveBox.Checked);

            AddDriveLetter(panel);

            // Beside My Drive and Shared drives on the letter (Conner, 3.0.16).
            AddCheck(panel, "Show Google Drive's &Trash folder", _working.ShowDriveTrash,
                v => _working.ShowDriveTrash = v);

            AddGoogleAccountControls(panel, driveBox);

            AddNumber(panel, "Warn when a synced folder's drive has less free space than this, in gigabytes (0 never warns)",
                _working.LowDiskWarningGigabytes, 0, 100_000, v => _working.LowDiskWarningGigabytes = v);

            // This said the opposite until the scope changed under it: "nothing
            // this application does can change or delete anything in your Drive".
            // Copy, move and delete were added, the scope became full Drive
            // access, and the sentence stayed, telling somebody their files were
            // safe on a page whose Delete key now reaches the account.
            AddInfo(panel,
                "This can change your Drive. Google Drive is a real drive: anything any program saves, " +
                "renames, moves or deletes on it happens in your Drive too. Saved files go up a few " +
                "seconds after they are closed, deleting sends them to the Google Drive trash " +
                "(recoverable from drive.google.com), and reading and playing change nothing.");

            AddInfo(panel,
                "Folders fill in as they are opened, costing one listing each, about a second the " +
                "first time and nothing afterwards. When Google cannot be reached, the drive letter " +
                "goes away, and it comes back by itself when the connection does.");

            // WinFsp's licence asks for this wherever it is used.
            AddInfo(panel, "The drive is made with " + WinFspSetup.Credit);

            return panel;
        }

        /// <summary>
        /// Signing in and out, as two buttons rather than a paragraph about a
        /// JSON file.
        ///
        /// The page used to say "sign-in needs a client_secret.json from your
        /// own Google Cloud project" and name a folder, which is an accurate
        /// instruction and a hopeless one for anybody who was handed this
        /// application. So the file is a button now: Choose credentials file
        /// takes the JSON exactly as the Cloud console downloads it, checks it
        /// and copies it into place. Nothing is compiled in; the published
        /// build ships with no Google client of its own.
        ///
        /// Signing in is deliberately *not* done from here. It opens a browser
        /// and waits on consent, which is a thing to do from the main window
        /// with the drive being mounted around it, so the button closes
        /// Preferences and hands the job to the tray, which is what the tick box
        /// at the top of this page does too. Signing out is local and instant,
        /// so it happens here.
        /// </summary>
        private void AddGoogleAccountControls(FlowLayoutPanel panel, CheckBox driveBox)
        {
            bool signedIn = GoogleDrive.HasSavedSignIn;

            // The client ID and secret from a Desktop app OAuth client in the
            // person's own Google Cloud project. Nothing is compiled in. Checked
            // with Google when OK is pressed, and saved encrypted only if Google
            // accepts them.
            AddInfo(panel,
                "Google client ID and secret: from an OAuth client of type Desktop app in your own " +
                "Google Cloud project. They are checked with Google when you press OK.");
            var current = GoogleAuth.Credentials(GoogleDrive.CredentialsDirectory);
            var idBox = new TextBox { Text = current?.ClientId ?? "", Width = 360, AccessibleName = "Google client ID" };
            var secretBox = new TextBox
            {
                Text = current?.ClientSecret ?? "",
                Width = 360,
                UseSystemPasswordChar = true,
                AccessibleName = "Google client secret",
            };
            AddLabelled(panel, "Google client &ID", idBox);
            AddLabelled(panel, "Google client s&ecret", secretBox);

            AddInfo(panel, signedIn
                ? "Signed in to Google. The sign-in is remembered, so this will not be asked for again."
                : "Not signed in to Google yet. Connecting opens a browser once and remembers it "
                  + "afterwards.");

            var row = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0, 4, 0, 10),
                WrapContents = false,
            };

            var connect = new Button
            {
                AutoSize = true,
                Margin = new Padding(0, 0, 10, 0),
            };

            // The button says what pressing it will do, from the live drive's
            // state: Disconnect while it is working, Reconnect when Google wants
            // the sign-in again, Connect otherwise.
            //
            // N for Connect and Reconnect, never C or R: those are Cancel and
            // Reset, and a page's own access key wins over the dialog's. Alt+C
            // here pressed Connect, which saved everything, switched Drive on and
            // started a sign-in from the key that means Cancel.
            var state = AccountState?.Invoke() ?? DriveAccountState.NotConnected;
            void Show(DriveAccountState now)
            {
                state = now;
                (connect.Text, connect.AccessibleDescription) = now switch
                {
                    DriveAccountState.Connected =>
                        ("&Disconnect Google Drive", "Takes Google Drive off its drive letter. You stay signed in."),
                    DriveAccountState.NeedsSignIn =>
                        ("Reco&nnect Google Drive", "Google needs you to sign in again."),
                    DriveAccountState.NotConnectedYet =>
                        ("Reco&nnect Google Drive", "Google Drive is not connected right now. Press it to try again."),
                    _ => ("Co&nnect Google Drive", "Puts Google Drive on its drive letter."),
                };
            }
            Show(state);

            connect.Click += async (_, _) =>
            {
              // An async void handler: nothing may escape it, or the application ends.
              try
              {
                if (state == DriveAccountState.Connected)
                {
                    // Off its letter and switched off, signed in still, so
                    // connecting again later needs no browser. Preferences stays
                    // open; the drive says "Google Drive disconnected" itself.
                    // No to the question about unsent files changes nothing.
                    if (DisconnectDrive?.Invoke(this) == false) return;
                    driveBox.Checked = false;
                    _working.GoogleDriveEnabled = false;
                    Show(DriveAccountState.NotConnected);
                    return;
                }

                if (!await RunBeforeOk()) return;
                if (!RunCommits()) return;
                if (GoogleAuth.Credentials(GoogleDrive.CredentialsDirectory) == null)
                {
                    MessageBox.Show(this,
                        "Enter your Google client ID and client secret first.",
                        "Connect Google Drive", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    idBox.Focus();
                    return;
                }

                // Closing with OK means the caller saves and says "Preferences
                // saved", so this has to do what OK does before it leaves.
                // Without it every other change on every other page, the font
                // size, a column, a shortcut, was silently discarded by a button
                // that says it connects a drive.
                driveBox.Checked = true;
                foreach (var apply in _applies) apply();

                DialogResult = DialogResult.OK;
                Close();
              }
              catch (Exception ex)
              {
                if (!IsDisposed)
                    MessageBox.Show(this, "Google Drive could not be connected: " + ex.Message, "Google Drive",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
              }
            };

            var signOut = new Button
            {
                // G, not O: Alt+O is OK.
                Text = "Si&gn out of Google",
                AutoSize = true,
                Enabled = signedIn,
            };
            signOut.AccessibleDescription =
                "Forgets the saved sign-in on this computer. It does not delete anything in Drive, "
                + "and it does not withdraw the application's access at Google.";
            signOut.Click += (_, _) =>
            {
                // Asked, because it is not obvious from the button that the
                // drive goes away with the sign-in.
                if (!Confirm(this,
                        "Forget the saved Google sign-in on this computer?\r\n\r\n"
                        + "Nothing in your Drive is changed or deleted. The drive letter goes away "
                        + "until you connect again.",
                        "Sign out of Google"))
                    return;

                // Off now, saved and unmounted, as Disconnect does. Left to OK,
                // Cancel kept Drive on with no sign-in, so the next start opened
                // Google's sign-in page in the browser unasked. Unmounted first,
                // so the live drive cannot write a refreshed token back after
                // the file is deleted.
                // Switched off and saved now too, so Cancel or Escape cannot undo
                // it. No to "files are still on their way" leaves everything as it was.
                if (DisconnectDrive?.Invoke(this) == false) return;
                bool gone = GoogleDrive.ForgetSignIn();

                // The box, not the field: OK applies from the box, so setting
                // the field alone was undone by pressing OK, signing out and
                // then saving left Drive switched on, and the next mount opened
                // the browser for a new sign-in rather than leaving the drive
                // away as the message promises.
                driveBox.Checked = false;
                _working.GoogleDriveEnabled = false;
                signOut.Enabled = false;
                Show(DriveAccountState.NotConnected);

                Inform(this,
                    gone
                        ? "Signed out. Google Drive is off and its drive letter is gone. "
                          + "Connect again from here when you want it back."
                        : "There was no saved sign-in to remove.",
                    "Sign out of Google");
            };

            // Runs before OK (and Connect) close the dialog. Unchanged or empty
            // fields pass straight through; anything new is checked with Google
            // and the dialog stays open, on the field, if Google refuses it.
            string savedId = idBox.Text, savedSecret = secretBox.Text;

            // What Google has accepted and is waiting for OK to finish: saved by
            // the commit below, once every other check has passed too.
            string? acceptedId = null, acceptedSecret = null;
            _beforeOkChecks.Add(async () =>
            {
                acceptedId = acceptedSecret = null;
                var id = idBox.Text.Trim();
                var secret = secretBox.Text.Trim();
                if (id == savedId && secret == savedSecret) return true;
                if (id.Length == 0 && secret.Length == 0) return true;

                if (id.Length == 0 || secret.Length == 0)
                {
                    MessageBox.Show(this, "Enter both the Google client ID and the client secret.",
                        "Google Drive", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    _showCategory?.Invoke("Google Drive");
                    (id.Length == 0 ? idBox : secretBox).Focus();
                    return false;
                }

                // One check at a time: OK and Connect both come through here.
                if (_checkingGoogle) return false;
                _checkingGoogle = true;
                Say("Checking with Google");
                UseWaitCursor = true;
                string? problem;
                try { problem = await CheckClient(id, secret, System.Threading.CancellationToken.None); }
                finally
                {
                    _checkingGoogle = false;
                    UseWaitCursor = false;
                }
                if (IsDisposed) return false;

                if (problem != null)
                {
                    RefuseClient(problem);
                    return false;
                }

                // Accepted, and nothing done about it yet: a later check can
                // still refuse, and Cancel after that must find nothing changed.
                acceptedId = id;
                acceptedSecret = secret;
                return true;
            });

            _commits.Add(() =>
            {
                if (acceptedId == null || acceptedSecret == null) return true;
                var id = acceptedId;
                var secret = acceptedSecret;
                acceptedId = acceptedSecret = null;

                var problem = GoogleAuth.SaveClient(id, secret, GoogleDrive.CredentialsDirectory, out bool changed);
                if (problem != null)
                {
                    RefuseClient(problem);
                    return false;
                }

                // A saved sign-in was granted to the previous client, and Google
                // refuses it for this one.
                if (changed && GoogleDrive.HasSavedSignIn)
                {
                    GoogleDrive.ForgetSignIn();
                    signOut.Enabled = false;
                    Show(DriveAccountState.NotConnected);
                }

                savedId = id;
                savedSecret = secret;

                // Valid: switch Drive on, so closing Preferences signs in.
                driveBox.Checked = true;
                Say(GoogleAuth.LastCheckProblem is { } unreached
                    ? $"Saved. They could not be checked first ({unreached}). Signing in"
                    : "Google accepted them. Signing in");
                return true;
            });

            void RefuseClient(string problem)
            {
                MessageBox.Show(this, problem, "Google Drive", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                // On the page with the field, or Focus does nothing.
                _showCategory?.Invoke("Google Drive");
                idBox.Focus();
            }

            row.Controls.Add(connect);
            row.Controls.Add(signOut);
            panel.Controls.Add(row);

            AddInfo(panel,
                "To withdraw this application's access to your account entirely, rather than only on "
                + "this computer, use myaccount.google.com/permissions. Signing out here removes the "
                + "saved token from this machine and nothing else.");
        }

        /// <summary>Hides the Audio page's settings at build time when the player is off.</summary>
        private Action? _afterAudioPage;

        private FlowLayoutPanel BuildAudioTab()
        {
            var panel = NewPage();

            var enable = AddCheck(panel, "Enable the audio player", _working.AudioPlayerEnabled,
                v => _working.AudioPlayerEnabled = v);

            // Off, the rest of the page is not there (6.2.1, Conner: "it should
            // not show anymore settings until you check it"). Hidden controls
            // still apply what they held, so nothing is lost by unticking.
            // Queued so it runs once the whole page has been built.
            void ShowRest()
            {
                panel.SuspendLayout();
                foreach (Control c in panel.Controls)
                    if (c != enable) c.Visible = enable.Checked;
                panel.ResumeLayout();
            }
            enable.CheckedChanged += (_, _) => ShowRest();
            if (!enable.Checked) _afterAudioPage = ShowRest;

            AddCheck(panel, "Play audio files in Explorer Native instead of the associated application",
                _working.PlayAudioInApp, v => _working.PlayAudioInApp = v);
            AddInfo(panel,
                "With this on, Enter on an audio file plays it here and Shift+Enter still opens it in " +
                "whatever normally owns it. Anything Windows turns out not to be able to decode is " +
                "handed to that application automatically, so the extension list below can be generous.");

            AddButton(panel, "Choose &formats to play...", () =>
            {
                using var dialog = new FormatsForm(_working.AudioExtensions);
                if (dialog.ShowDialog(this) == DialogResult.OK) _working.AudioExtensions = dialog.Extensions;
            });

            AddCheck(panel, "Repeat the track when it ends", _working.AudioRepeatTrack,
                v => _working.AudioRepeatTrack = v);
            AddCheck(panel, "Resu&me playing where I left off when Explorer Native starts",
                _working.AudioResumeOnStart, v => _working.AudioResumeOnStart = v);

            AudioVolumeSection(panel);
            AudioSpeechSection(panel);

            AddButton(panel, "Configure keyboard &shortcuts...", OpenShortcuts);
            AddInfo(panel,
                $"{AudioActions.All.Count} actions, each with its own global shortcut. They open in their own window " +
                "rather than filling this page, and a combination already used by another action is " +
                "refused there rather than silently taking it over.");

            AddInfo(panel,
                "Enter always starts a track from the beginning. There is no resuming from where " +
                "you left off: a player that sometimes begins two minutes in, because of something " +
                "you did an hour ago, is one you cannot predict.");

            AddNumber(panel, "Jump back when resuming (seconds)", _working.AudioRewindOnResumeSeconds, 0, 30,
                v => _working.AudioRewindOnResumeSeconds = v);
            AddInfo(panel,
                "Unpausing rewinds this far first, so picking a track back up does not drop you into " +
                "the middle of a word. Zero carries straight on.");

            AddNumber(panel, "Skip by (seconds)", _working.AudioSeekSeconds, 1, 300,
                v => _working.AudioSeekSeconds = v);
            AddNumber(panel, "Long skip by (seconds)", _working.AudioLongSeekSeconds, 1, 3600,
                v => _working.AudioLongSeekSeconds = v);
            AddInfo(panel, "The long skip has its own pair of shortcuts, for moving through " +
                           "something an hour long without holding a key down.");

            AddReadAhead(panel);
            AddNumber(panel, "Give the memory back after paused (minutes)",
                _working.AudioReleaseAfterMinutes, 0, 1440, v => _working.AudioReleaseAfterMinutes = v);
            AddInfo(panel,
                "Music on a network drive is slow to start and slow to skip through, and it is the " +
                "round trips rather than the bytes. Reading ahead from the selected file makes " +
                "pressing Enter quicker; zero turns it off. A track on a network drive is also " +
                "downloaded into memory as it plays, which is what makes skipping instant, anything " +
                "already fetched costs nothing to jump into, and anything not yet reached is read " +
                "straight from the share. Only one track is held at a time and starting another " +
                "releases the last. Zero minutes keeps a paused track in memory for ever.");

            AudioLimiterSection(panel);

            AddInfo(panel, "Playing through: " + AudioReport.OutputText);

            // Only when it has something to say. "Media engine: not started" sat
            // here for a while after the media engine stopped existing, a label
            // naming a thing that is gone, reporting a state that means nothing,
            // directly above the line that actually answers the question.
            var problem = AudioReport.ProblemText;
            if (problem.Length > 0 && problem != "not started" && problem != "ready")
                AddInfo(panel, "Last problem starting a track: " + problem);

            _afterAudioPage?.Invoke();
            _afterAudioPage = null;
            return panel;
        }

        /// <summary>
        /// What the limiter and the equaliser are doing, and where to set them.
        ///
        /// **No controls.** Both of them live entirely on the Audio menu now,
        /// and this page only says so.
        ///
        /// The switch used to be here and the four things that shape it were on
        /// the menu, which meant one effect with two homes and a rule connecting
        /// them, the menu entry appeared only while the tick box was ticked, so
        /// finding the controls meant knowing that a preferences page you were
        /// not on governed whether a menu entry existed. Every one of those
        /// controls has to be judged by ear against music that is playing, and
        /// the switch is the one you most want to flick back and forth while
        /// listening, which makes it the *last* thing that should be behind
        /// Ctrl+P, a category list and an OK button.
        ///
        /// What is left here is the meter, which is a report rather than a
        /// control, and a sentence saying where the controls went.
        /// </summary>
        private void AudioLimiterSection(FlowLayoutPanel panel)
        {
            AddInfo(panel,
                "The limiter lifts whatever is quiet at that moment up towards full scale, so the " +
                "things living thirty or forty decibels under the music come up where they can be " +
                "heard, room tone, reverb tails, the breath before a line, the second guitar in " +
                "the far corner of the mix. Loud passages are left exactly where the volume put " +
                "them, clipping included: protecting the peaks would flatten the difference it " +
                "exists to open up.");

            AddInfo(panel,
                "Normally it does nothing at or below 100 percent volume. Above that the lift it is " +
                "allowed grows with the square of the volume, at 200 percent it is a leveller, and " +
                "at 800 it is a different recording. \"Same lift at any volume\" is what makes it " +
                "work below 100 as well, and that is the setting for listening into a recording " +
                "rather than for making one loud.");

            AddInfo(panel,
                "All of it is on the Audio menu, under \"Limiter…\", the switch, the attack, the " +
                "release, the ceiling and that last option. The twenty-band equaliser is beside it " +
                "under \"Equaliser…\". Neither is here, because every control in both of them " +
                "changes the sound as you arrow onto it, and none of them means anything except " +
                "against music that is actually playing.");

            // The meter, which existed from the first version of the renderer
            // and was never once asked a question. Peak and clipping were both
            // measured on every buffer, by a player whose whole reason for
            // owning the render loop was to be able to answer "is it clipping",
            // and there was nowhere at all that the answer came out.
            AddInfo(panel, "Right now: " + AudioReport.LevelText);
        }

        private void AudioVolumeSection(FlowLayoutPanel panel)
        {

            AddNumber(panel, "Volume (percent)", _working.AudioVolumePercent, 0, AudioPlayer.LoudestPercent,
                v => _working.AudioVolumePercent = v);

            AddNumber(panel, "Fade in (milliseconds)", _working.AudioFadeInMilliseconds, 0, 10000,
                v => _working.AudioFadeInMilliseconds = v);
            AddNumber(panel, "Fade out (milliseconds)", _working.AudioFadeOutMilliseconds, 0, 10000,
                v => _working.AudioFadeOutMilliseconds = v);
            AddInfo(panel,
                "Fading in applies when a track starts and when it resumes; fading out happens before " +
                "a pause actually takes effect. Zero for neither. Stop never fades, stop means stop.");

            AddInfo(panel,
                "This is the player's own volume and nothing else's. It does not touch the Windows " +
                "volume, and the level is remembered between sessions because there is no window to " +
                "set it in on the next run.");
        }

        private void AudioSpeechSection(FlowLayoutPanel panel)
        {

            AddInfo(panel,
                "What the player says out loud is chosen one message at a time in Speech, " +
                "Choose what is spoken, under Playing audio, Volume and Position in a track. " +
                "The status bar shows what happened either way.");

            AddCheck(panel, "Name tracks by their Title tag rather than the file name",
                _working.AudioAnnounceUsesTitleTag, v => _working.AudioAnnounceUsesTitleTag = v);
            AddInfo(panel,
                "Reads the tag in the background, so a file with no tags or one on a slow share costs " +
                "nothing, the file name is used until a title turns up, and stays if none does.");
        }

        /// <summary>
        /// Turns the web app's Tailscale Serve handler on or off right now, off the
        /// UI thread. Set by the tray; null in tests.
        /// </summary>
        internal static Func<bool, TailscaleWeb.EnableResult>? WebAppApply;

        /// <summary>The port the web app's server is listening on now. Set by the tray; null in tests.</summary>
        internal static Func<int>? CurrentWebPort;

        /// <summary>
        /// Preferences, Web app: Explorer Connect in a browser, over Tailscale only.
        ///
        /// It finds Tailscale for itself and says, in one sentence, what is missing
        /// and which button fixes it: Install Tailscale, Sign in to Tailscale,
        /// Enable HTTPS in Tailscale. The status is a read-only box, so it is a tab
        /// stop NVDA reads, and it is checked again every few seconds while
        /// Preferences is open. Turning the box on or off acts at once; Cancel puts
        /// it back. The port is checked when OK is pressed.
        /// </summary>
        private FlowLayoutPanel BuildAppleMusicTab()
        {
            var panel = NewPage();
            AddInfo(panel,
                "Browse and play your Apple Music library, search and radio inside Explorer Native. " +
                "It shows up under your drives; open it with the arrow keys and Enter like any folder, " +
                "and press Enter on a song to play it. You need an Apple Music subscription.");

            AddCheck(panel, "&Autoplay: when a playlist or album ends, keep playing songs like it",
                _working.AppleMusicAutoplay, v => _working.AppleMusicAutoplay = v);
            AddCheck(panel, "Resu&me the song I was playing when Explorer Native starts",
                _working.AppleMusicResumeOnStart, v => _working.AppleMusicResumeOnStart = v);
            AddInfo(panel,
                "To sign in, export your Apple Music cookies to a cookies.txt file while signed in at " +
                "music.apple.com (the same file gamdl uses), then load it below. Your sign-in is kept encrypted " +
                "on this PC. A settings export includes it, so keep exported files private.");

            var tokenBox = new TextBox
            {
                Text = _working.AppleMusicUserToken,
                Width = 420,
                UseSystemPasswordChar = true,
                AccessibleName = "Apple Music sign-in token",
            };
            AddLabelled(panel, "Sign-in &token", tokenBox);

            var status = new Label
            {
                AutoSize = true,
                Margin = new Padding(3, 8, 3, 4),
                Text = _working.AppleMusicUserToken.Length > 0 ? "A sign-in is saved. Check it to be sure it still works." : "Not signed in yet.",
            };
            status.AccessibleName = "Apple Music sign-in status";
            panel.Controls.Add(status);

            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 4, 0, 4) };
            panel.Controls.Add(row);

            var load = new Button { Text = "&Load from cookies.txt…", AutoSize = true, Margin = new Padding(3, 4, 8, 4) };
            load.AccessibleName = "Load from cookies.txt";
            load.Click += (_, _) =>
            {
                using var pick = new OpenFileDialog
                {
                    Title = "Choose your Apple Music cookies.txt",
                    Filter = "Cookies file (*.txt)|*.txt|All files (*.*)|*.*",
                    CheckFileExists = true,
                };
                if (pick.ShowDialog(this) != DialogResult.OK) return;
                string text;
                try { text = System.IO.File.ReadAllText(pick.FileName); }
                catch (Exception ex) { Say("That file could not be read. " + ex.Message); status.Text = "That file could not be read."; return; }
                var found = AppleMusic.TokenFromCookiesText(text);
                if (found == null)
                {
                    status.Text = "No Apple Music sign-in was found in that file. Export it while signed in at music.apple.com.";
                    Say(status.Text);
                    return;
                }
                tokenBox.Text = found;
                status.Text = "Sign-in loaded. Press Check to confirm it works, or just press OK.";
                Say(status.Text);
            };
            row.Controls.Add(load);

            var check = new Button { Text = "C&heck sign-in", AutoSize = true, Margin = new Padding(3, 4, 8, 4) };
            check.AccessibleName = "Check sign-in";
            check.Click += async (_, _) =>
            {
                try
                {
                    status.Text = "Checking with Apple Music…";
                    Say(status.Text);
                    check.Enabled = false;
                    using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
                    var said = await AppleMusic.CheckSignInAsync(tokenBox.Text.Trim(), cts.Token);
                    if (IsDisposed) return;
                    status.Text = said;
                    Say(said);
                }
                catch (AppleMusicException ex) { if (!IsDisposed) { status.Text = ex.Message; Say(ex.Message); } }
                catch (Exception ex) { if (!IsDisposed) { status.Text = "Could not check: " + ex.Message; Say(status.Text); } }
                finally { if (!IsDisposed) check.Enabled = true; }
            };
            row.Controls.Add(check);

            var forget = new Button { Text = "&Forget sign-in", AutoSize = true, Margin = new Padding(3, 4, 8, 4) };
            forget.AccessibleName = "Forget sign-in";
            forget.Click += (_, _) =>
            {
                tokenBox.Text = "";
                status.Text = "Sign-in cleared. Press OK to save.";
                Say(status.Text);
            };
            row.Controls.Add(forget);

            // Saved into the working settings at OK, like every other page.
            _applies.Add(() => _working.AppleMusicUserToken = tokenBox.Text.Trim());
            return panel;
        }

        /// <summary>
        /// AI image describer: a key for each of four providers, each checked with
        /// its company before it is taken, a model for each one set up, which one
        /// pictures go to, and when it opens. Saved at OK like every other page.
        /// </summary>
        private FlowLayoutPanel BuildAiTab()
        {
            var panel = NewPage();
            AddInfo(panel,
                "Press Enter on a picture and an AI describes it out loud. Then type questions about it, such as what a sign says " +
                "or what colour the car is. Press Set up an AI provider to choose Claude, Gemini, OpenAI or OpenRouter. You need an API key from that company, and you pay it for " +
                "what you use, usually around a cent a picture. The picture and your questions are sent to them. Keys are kept " +
                "encrypted on this PC. A settings export includes them, so keep exported files private.");

            var keys = AiDescriber.All.ToDictionary(p => p, p => _working.AiKeyFor(p).Trim());
            var models = AiDescriber.All.ToDictionary(p => p, p => _working.AiModelFor(p).Trim());
            var lists = new Dictionary<AiProvider, IReadOnlyList<AiModel>>();
            AiProvider? chosen = _working.AiActive();

            var wizard = new Button { Text = "Set &up an AI provider…", AutoSize = true, Margin = new Padding(3, 10, 3, 8) };
            wizard.AccessibleName = "Set up an AI provider";
            panel.Controls.Add(wizard);

            var which = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
            which.AccessibleName = "Which AI describes pictures";
            var whichChoices = new List<AiProvider?>();
            AddLabelled(panel, "&Which AI describes pictures", which);

            AddCheck(panel, "&Describe pictures when I press Enter on them (Shift+Enter still opens them)",
                _working.AiDescribeOnEnter, v => _working.AiDescribeOnEnter = v);
            AddCheck(panel, "Start with a &brief description instead of a full one",
                _working.AiBriefFirst, v => _working.AiBriefFirst = v);

            var statuses = new Dictionary<AiProvider, Label>();
            var removes = new Dictionary<AiProvider, Button>();
            var combos = new Dictionary<AiProvider, ComboBox>();
            var comboRows = new Dictionary<AiProvider, Control>();
            var shownModels = new Dictionary<AiProvider, List<string>>();

            void FillModels(AiProvider p)
            {
                var combo = combos[p];
                var ids = new List<string>();
                combo.BeginUpdate();
                try
                {
                    combo.Items.Clear();
                    if (lists.TryGetValue(p, out var list))
                    {
                        var recommended = AiDescriber.Recommended(p, list);
                        foreach (var m in list)
                        {
                            ids.Add(m.Id);
                            combo.Items.Add(AiDescriber.ModelLabel(p, m) + (m.Id == recommended ? " (recommended)" : ""));
                        }
                    }
                    if (models[p].Length > 0 && !ids.Contains(models[p]))
                    {
                        ids.Insert(0, models[p]);
                        combo.Items.Insert(0, lists.ContainsKey(p) ? models[p] + " (not offered any more)" : models[p]);
                    }
                    shownModels[p] = ids;
                    int at = ids.IndexOf(models[p]);
                    combo.SelectedIndex = ids.Count == 0 ? -1 : Math.Max(0, at);
                    if (at < 0 && ids.Count > 0) models[p] = ids[0];
                }
                finally { combo.EndUpdate(); }
            }

            void Refresh()
            {
                foreach (var p in AiDescriber.All)
                {
                    bool set = keys[p].Length > 0;
                    statuses[p].Text = AiDescriber.Name(p) + ": set up.";
                    statuses[p].Visible = set;
                    removes[p].Visible = set;
                    comboRows[p].Visible = set;
                    if (set) FillModels(p);
                }

                if (chosen is { } c && keys[c].Length == 0) chosen = null;
                chosen ??= AiDescriber.All.Cast<AiProvider?>().FirstOrDefault(p => keys[p!.Value].Length > 0);
                which.BeginUpdate();
                try
                {
                    which.Items.Clear();
                    whichChoices.Clear();
                    foreach (var p in AiDescriber.All)
                        if (keys[p].Length > 0) { whichChoices.Add(p); which.Items.Add(AiDescriber.Name(p)); }
                    if (whichChoices.Count == 0) { whichChoices.Add(null); which.Items.Add("None set up yet"); }
                    which.SelectedIndex = Math.Max(0, whichChoices.IndexOf(chosen));
                }
                finally { which.EndUpdate(); }
            }

            which.SelectedIndexChanged += (_, _) =>
            {
                if (which.SelectedIndex >= 0 && which.SelectedIndex < whichChoices.Count && whichChoices[which.SelectedIndex] is { } p)
                    chosen = p;
            };

            foreach (var provider in AiDescriber.All)
            {
                var p = provider;
                var status = new Label { AutoSize = true, Margin = new Padding(3, 14, 3, 2), UseMnemonic = false };
                status.AccessibleName = AiDescriber.Name(p) + " status";
                panel.Controls.Add(status);
                statuses[p] = status;

                var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 2) };
                var remove = new Button { Text = "Remove " + AiDescriber.Name(p) + " key", AutoSize = true, Margin = new Padding(3, 2, 8, 2), UseMnemonic = false };
                remove.AccessibleName = remove.Text;
                row.Controls.Add(remove);
                panel.Controls.Add(row);
                removes[p] = remove;

                var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 460 };
                combo.AccessibleName = AiDescriber.Name(p) + " model";
                var comboRow = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false, Margin = new Padding(3, 2, 3, 4) };
                comboRow.Controls.Add(new Label { Text = AiDescriber.Name(p) + " model:", AutoSize = true, Margin = new Padding(0, 6, 6, 0), UseMnemonic = false });
                comboRow.Controls.Add(combo);
                panel.Controls.Add(comboRow);
                combos[p] = combo;
                comboRows[p] = comboRow;

                combo.SelectedIndexChanged += (_, _) =>
                {
                    if (shownModels.TryGetValue(p, out var ids) && combo.SelectedIndex >= 0 && combo.SelectedIndex < ids.Count)
                        models[p] = ids[combo.SelectedIndex];
                };

                // The list of models is asked for again every time the list is
                // reached or opened, so it is always what the company offers now.
                // Never at page build: the page is built while nobody is looking,
                // and that would ask four companies every time Preferences opened.
                bool asking = false, stale = false;
                async void AskForModels()
                {
                    if (asking || keys[p].Length == 0) return;
                    asking = true;
                    try
                    {
                        var key = keys[p];
                        using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
                        var found = await AiSetupForm.Check(p, key, cts.Token);
                        try { await AiDescriber.PriceAsync(p, models[p], cts.Token); } catch (Exception ex) { Diag.Note(ex); }
                        if (IsDisposed || keys[p] != key) return;
                        bool same = lists.TryGetValue(p, out var had) && had.Select(m => m.Id).SequenceEqual(found.Select(m => m.Id));
                        lists[p] = found;
                        if (models[p].Length == 0) models[p] = AiDescriber.Recommended(p, found);
                        // Filled again only when the list changed, so NVDA is not
                        // made to read the box again for nothing.
                        if (same) { }
                        else if (combo.DroppedDown) stale = true;
                        else FillModels(p);
                    }
                    catch (AiException ex) { if (!IsDisposed) { status.Text = AiDescriber.Name(p) + ": " + ex.Message; Say(ex.Message); } }
                    catch (Exception ex) { Diag.Note(ex); }
                    finally { asking = false; }
                }
                combo.Enter += (_, _) => AskForModels();
                combo.DropDown += (_, _) => AskForModels();
                combo.DropDownClosed += (_, _) =>
                {
                    try { if (stale && !IsDisposed) { stale = false; FillModels(p); } }
                    catch (Exception ex) { Diag.Note(ex); }
                };

                remove.Click += (_, _) =>
                {
                    keys[p] = "";
                    models[p] = "";
                    lists.Remove(p);
                    Refresh();
                    Say(AiDescriber.Name(p) + " key removed. Press OK to save.");
                    wizard.Focus();
                };
            }

            wizard.Click += (_, _) =>
            {
                try
                {
                    using var dialog = new AiSetupForm(_working, null, keyFor: which => keys[which]);
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    var p = dialog.Provider;
                    keys[p] = dialog.Key;
                    lists[p] = dialog.Models;
                    models[p] = dialog.Model;
                    if (dialog.MakeActive || chosen == null) chosen = p;
                    Refresh();
                    Say(AiDescriber.Name(p) + " is set up. Press OK to save it, then press Enter on any picture.");
                    wizard.Focus();
                }
                catch (Exception ex) { Say("Something went wrong: " + AiDescriber.Short(ex.Message)); }
            };

            Refresh();

            // Only what changed is written: OK on an untouched page leaves the file as it was.
            var startKeys = new Dictionary<AiProvider, string>(keys);
            var startModels = new Dictionary<AiProvider, string>(models);
            var startChosen = chosen;
            _applies.Add(() =>
            {
                foreach (var p in AiDescriber.All)
                {
                    if (keys[p] != startKeys[p]) _working.SetAiKey(p, keys[p]);
                    var model = keys[p].Length > 0 ? models[p] : "";
                    if (model != startModels[p] || keys[p] != startKeys[p]) _working.SetAiModel(p, model);
                }
                if (chosen != startChosen) _working.AiProvider = chosen?.ToString() ?? "";
            });
            return panel;
        }

        private FlowLayoutPanel BuildWebAppTab()
        {
            var panel = NewPage();
            AddInfo(panel,
                "Use this PC's files and music from Safari or any browser on your phone, tablet or another " +
                "computer, with nothing to install but Tailscale. It only works over your Tailscale network: " +
                "nothing is reachable from the internet.");

            var status = new TextBox
            {
                ReadOnly = true, Multiline = true, BorderStyle = BorderStyle.None, BackColor = SystemColors.Control,
                Width = 540, Height = 64, Text = "Checking Tailscale…", AccessibleName = "Web app status",
                Margin = new Padding(3, 8, 3, 4),
            };
            panel.Controls.Add(status);

            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 4, 0, 4) };
            Button Make(string text)
            {
                var b = new Button { Text = text, AutoSize = true, Visible = false, Margin = new Padding(3, 4, 8, 4) };
                b.AccessibleName = text.Replace("&", "");
                row.Controls.Add(b);
                return b;
            }
            var install = Make("&Install Tailscale");
            var signIn = Make("&Sign in to Tailscale");
            var https = Make("Enable &HTTPS in Tailscale");
            panel.Controls.Add(row);

            bool original = _working.WebAppEnabled;
            var enable = new SpokenCheckBox
            {
                Text = "&Turn on the web app", Checked = _working.WebAppEnabled, AutoSize = true, Enabled = false,
                Margin = new Padding(3, 8, 3, 4),
            };
            enable.AccessibleName = "Turn on the web app";
            panel.Controls.Add(enable);
            _applies.Add(() => _working.WebAppEnabled = enable.Checked);

            // The link and Copy link are there whenever the link is known, on or
            // off, so the button is always found in the same place. Off, it says
            // why there is nothing to copy rather than being greyed out, which
            // would take it out of the tab order and out of NVDA's reach.
            var linkBox = new TextBox
            {
                ReadOnly = true, Width = 420, AccessibleName = "Web app link", Visible = false,
                Margin = new Padding(3, 4, 3, 2),
            };
            panel.Controls.Add(linkBox);
            var linkRow = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 2, 0, 4), Visible = false };
            // Y and B, not C and O: those are Cancel and OK, and from the category
            // list Alt+O opened the browser and Alt+C copied the link.
            var copy = new Button { Text = "Cop&y link", AutoSize = true, AccessibleName = "Copy link" };
            var open = new Button { Text = "Open in &browser", AutoSize = true, AccessibleName = "Open in browser" };
            linkRow.Controls.Add(copy);
            linkRow.Controls.Add(open);
            panel.Controls.Add(linkRow);

            AddInfo(panel,
                "On your phone: install Tailscale and sign in with the same account as this PC. Open the link in " +
                "Safari. Tap Share, then Add to Home Screen. That's all; it opens like an app. Anybody else on your " +
                "Tailscale network is asked for this PC's pairing code once: " + PairingCodeText() + ".");

            // The port. Any free one in range works; the default is 47810.
            int startPort = _working.WebAppPort;
            var portBox = new TextBox
            {
                Text = startPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Width = 90, MaxLength = 5, AccessibleName = "Port",
                AccessibleDescription = $"The port the web app uses on this PC, {ConnectServer.LowestPort} to " +
                                        $"{ConnectServer.HighestPort}. Normally {ConnectServer.Port}.",
            };
            portBox.KeyPress += (_, e) => { if (!char.IsControl(e.KeyChar) && !char.IsDigit(e.KeyChar)) e.Handled = true; };
            AddLabelled(panel, "&Port", portBox);
            AddInfo(panel, $"Normally {ConnectServer.Port}. Change it only if another program needs that port. " +
                           "It is checked when you press OK.");

            _beforeOkChecks.Add(() =>
            {
                var text = portBox.Text.Trim();

                // Untouched: nothing to check and nothing to write. A saved port
                // that is busy right now (the web app is on 47810 for this
                // session) is still the one asked for, and OK on another page
                // must neither refuse over it nor replace it.
                if (text == startPort.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    return System.Threading.Tasks.Task.FromResult(true);

                int current = CurrentWebPort?.Invoke() ?? startPort;
                string? refusal = !int.TryParse(text, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var port)
                    ? $"Enter a port number from {ConnectServer.LowestPort} to {ConnectServer.HighestPort}."
                    : ConnectServer.CheckPort(port, current);
                if (refusal == null)
                    return System.Threading.Tasks.Task.FromResult(true);
                MessageBox.Show(this, refusal + " Choose another port, or put back " + ConnectServer.Port + ".",
                    "Web app", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                _showCategory?.Invoke("Web app");
                portBox.Focus();
                portBox.SelectAll();
                return System.Threading.Tasks.Task.FromResult(false);
            });

            // The check only looks; the port is written here, once every check
            // and commit has passed. Written by the check, a later refusal left
            // it set, and putting the box back did not undo it.
            _applies.Add(() =>
            {
                var text = portBox.Text.Trim();
                if (text == startPort.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    _working.WebAppPort = startPort;
                else if (int.TryParse(text, System.Globalization.NumberStyles.None,
                             System.Globalization.CultureInfo.InvariantCulture, out var port))
                    _working.WebAppPort = port;
            });

            string? httpsUrl = null, problem = null, link = null;
            bool checking = false, applying = false, isOn = false;
            DateTime lastTry = DateTime.MinValue;

            // Back on the window's thread, unless the window has gone meanwhile.
            void OnUi(Action action)
            {
                if (IsDisposed || !IsHandleCreated) return;
                try { BeginInvoke(action); } catch (InvalidOperationException) { }
            }

            // One Tailscale change at a time, the closing Cancel's included, so they land in the order made.
            var applyGate = new object();
            bool? started = null; // what the last change asked Tailscale for

            void Apply(bool on)
            {
                // A change asked for while another is under way is not lost: the box is looked at
                // again when that one finishes, below.
                if (WebAppApply == null || applying) return;
                applying = true;
                started = on;
                lastTry = DateTime.UtcNow;
                status.Text = on ? "Turning the web app on…" : "Turning the web app off…";
                var apply = WebAppApply;
                System.Threading.Tasks.Task.Run(() => { lock (applyGate) return apply(on); }).ContinueWith(t => OnUi(() =>
                {
                    applying = false;
                    // Ticked and unticked again while Tailscale was busy: what the box says now wins.
                    if (enable.Checked != on)
                    {
                        Apply(enable.Checked);
                        return;
                    }
                    var r = t.IsCompletedSuccessfully
                        ? t.Result
                        : new TailscaleWeb.EnableResult(false,
                            "Tailscale did not answer: " + (t.Exception?.InnerException?.Message ?? "no reply") + ".", null);
                    httpsUrl = r.EnableHttpsUrl;
                    problem = r.Ok ? null : r.Problem;
                    if (on) Say(r.Ok ? "The web app is on" : (r.EnableHttpsUrl != null ? "HTTPS needs switching on in Tailscale" : "The web app could not be turned on"));
                    else Say("The web app is off");
                    Refresh();
                }));
            }

            void Show(TailscaleWeb.Status s, TailscaleWeb.ServeState serve)
            {
                install.Visible = s.State == TailscaleWeb.State.NotInstalled;
                signIn.Visible = s.State is TailscaleWeb.State.NotRunning or TailscaleWeb.State.NeedsLogin;
                enable.Enabled = s.State == TailscaleWeb.State.Running;

                string text;
                link = s.State == TailscaleWeb.State.Running ? TailscaleWeb.Link(s) : null;
                isOn = serve == TailscaleWeb.ServeState.Ours;
                switch (s.State)
                {
                    case TailscaleWeb.State.NotInstalled:
                        text = "Tailscale is not installed on this PC. Press Install Tailscale, then sign in when it opens.";
                        break;
                    case TailscaleWeb.State.NotRunning:
                        text = "Tailscale is installed but not running. Press Sign in to Tailscale.";
                        break;
                    case TailscaleWeb.State.NeedsLogin:
                        text = "Tailscale is installed but not signed in. Press Sign in to Tailscale.";
                        break;
                    default:
                        text = $"Tailscale is signed in as {s.Login ?? "you"}. This PC is {s.HostName ?? Environment.MachineName}.";
                        if (enable.Checked)
                        {
                            if (isOn) { text += " The web app is on."; problem = null; httpsUrl = null; }
                            else if (applying) text += " Turning the web app on…";
                            else if (problem != null) text += " " + problem;
                            else text += " The web app is not on yet.";

                            // Waiting for HTTPS to be switched on, or for Tailscale to come up: try again by itself.
                            if (!isOn && !applying && serve != TailscaleWeb.ServeState.TakenByOther &&
                                DateTime.UtcNow - lastTry > TimeSpan.FromSeconds(10))
                                Apply(true);
                        }
                        else if (isOn) text += " The web app is off, but its link is still served; it is turned off now.";
                        else text += " Turn on the web app to use it from your phone.";
                        break;
                }

                https.Visible = httpsUrl != null && enable.Checked && !isOn;
                linkBox.Visible = linkRow.Visible = link != null;
                if (link != null && linkBox.Text != link) linkBox.Text = link;
                copy.AccessibleDescription = isOn ? link : "Turn on the web app to get a link.";
                open.AccessibleDescription = isOn ? null : "Turn on the web app first.";
                if (status.Text != text) status.Text = text;
            }

            void Refresh()
            {
                if (checking || IsDisposed) return;
                checking = true;
                int port = CurrentWebPort?.Invoke() ?? startPort;
                System.Threading.Tasks.Task.Run(() =>
                {
                    var s = TailscaleWeb.Read();
                    var serve = s.State == TailscaleWeb.State.Running ? TailscaleWeb.ReadServe(port) : TailscaleWeb.ServeState.Off;
                    return (s, serve);
                }).ContinueWith(t =>
                {
                    if (IsDisposed || !IsHandleCreated) { checking = false; return; }
                    OnUi(() =>
                    {
                        checking = false;
                        if (t.IsCompletedSuccessfully) Show(t.Result.s, t.Result.serve);
                        else status.Text = "Tailscale could not be checked: " +
                                           (t.Exception?.InnerException?.Message ?? "no reply") + ".";
                    });
                });
            }

            install.Click += (_, _) => { TailscaleWeb.Install(); Say("Installing Tailscale"); };
            signIn.Click += (_, _) => { TailscaleWeb.SignIn(); Say("Opening the Tailscale sign-in"); };
            https.Click += (_, _) => { if (httpsUrl != null) TailscaleWeb.Open(httpsUrl); };
            copy.Click += (_, _) =>
            {
                if (!isOn || link == null)
                {
                    Say("Turn on the web app to get a link");
                    status.Text = "Turn on the web app to get a link.";
                    return;
                }
                try
                {
                    Clipboard.SetText(link);
                    Say("Link copied");
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "The link could not be copied: " + ex.Message, "Web app",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };
            open.Click += (_, _) =>
            {
                if (!isOn || link == null)
                {
                    Say("Turn on the web app first");
                    status.Text = "Turn on the web app first.";
                    return;
                }
                TailscaleWeb.Open(link);
            };
            enable.CheckedChanged += (_, _) => { problem = null; httpsUrl = null; Apply(enable.Checked); };

            // Only while Preferences is on screen: nothing runs tailscale.exe for a
            // dialog that was built and never shown, as the tests do.
            var timer = new System.Windows.Forms.Timer { Interval = 4000 };
            timer.Tick += (_, _) => { if (panel.Visible) Refresh(); };
            // The page is built when it is first shown, which is usually after the
            // window's Shown has already happened.
            if (IsHandleCreated && Visible) timer.Start();
            else Shown += (_, _) => { Refresh(); timer.Start(); };
            panel.VisibleChanged += (_, _) => { if (panel.Visible && IsHandleCreated) Refresh(); };
            FormClosed += (_, _) =>
            {
                timer.Dispose();
                // Cancel puts back what was there before the box was touched. OK keeps the box, but a change
                // still under way when the window closed may be for the opposite of it, and the window that
                // would have corrected it is gone (an unchanged setting is not reconciled by the tray either).
                bool cancelled = DialogResult != DialogResult.OK;
                bool want = cancelled ? original : enable.Checked;
                if (WebAppApply != null && ((cancelled && enable.Checked != original) || (started != null && started != want)))
                {
                    var apply = WebAppApply;
                    System.Threading.Tasks.Task.Run(() => { try { lock (applyGate) apply(want); } catch (Exception ex) { Diag.Note(ex); } });
                }
            };

            return panel;
        }

        /// <summary>The pairing code as it is read out, in two groups of four.</summary>
        private string PairingCodeText()
        {
            var code = _working.ConnectCode ?? "";
            return code.Length == 8 ? code[..4] + " " + code[4..] : "shown here once Explorer Native has made one";
        }

        /// <summary>One line on a server for its page: running where, or why not. Set by the tray.</summary>
        internal static Func<FileServers.Kind, string>? ServerStatus;

        /// <summary>Each server page's boxes as they stand, for the "two servers, one port" check.</summary>
        private readonly Dictionary<FileServers.Kind, Func<FileServers.Config>> _serverTyped = new();

        /// <summary>
        /// SMB server, FTP server, SFTP server (7.0.0): one page each, all the
        /// same shape. A folder or drive, a port, one user name and password.
        /// Nothing is checked or started until OK.
        /// </summary>
        private FlowLayoutPanel BuildServerTab(FileServers.Kind kind)
        {
            var panel = NewPage();
            string name = FileServers.NameOf(kind);
            string page = name + " server";
            var was = FileServers.Read(_working, kind);
            string pc = Environment.MachineName;

            AddInfo(panel, kind switch
            {
                FileServers.Kind.Smb =>
                    "Shares a folder or a whole drive from this PC the way Windows and Samba share files, so other " +
                    "computers, phones and media players can open it as a network drive. Your Google Drive letter can " +
                    "be shared too. Only the user name and password you set here get in.",
                FileServers.Kind.Ftp =>
                    "Shares a folder or a whole drive from this PC over FTP, which nearly every device and file " +
                    "program understands. Programs that ask for it get an encrypted connection (FTP over TLS); " +
                    "plain FTP sends the password unprotected, so keep that to your own network or Tailscale.",
                _ =>
                    "Shares a folder or a whole drive from this PC over SFTP, the file transfer that comes with SSH. " +
                    "Everything is encrypted, the password included. Only files are offered: nobody gets a command " +
                    "line on this PC.",
            });

            var status = new TextBox
            {
                ReadOnly = true, Multiline = true, BorderStyle = BorderStyle.None, BackColor = SystemColors.Control,
                Width = 540, Height = 48, AccessibleName = page + " status", Margin = new Padding(3, 8, 3, 4),
                Text = ServerStatus?.Invoke(kind) ?? $"The {name} server is off.",
            };
            panel.Controls.Add(status);

            var enable = new SpokenCheckBox
            {
                Text = $"&Turn on the {name} server", Checked = was.Enabled, AutoSize = true, Margin = new Padding(3, 8, 3, 4),
                AccessibleName = $"Turn on the {name} server",
            };
            panel.Controls.Add(enable);

            var folderBox = new TextBox { Text = was.Folder, Width = 360, AccessibleName = "Folder or drive to share" };
            var browse = new Button
            {
                Text = "&Browse for the folder or drive to share...", AutoSize = true,
                AccessibleName = "Browse for the folder or drive to share", Margin = new Padding(6, 0, 0, 0),
            };
            browse.Click += (_, _) =>
            {
                using var dialog = new FolderBrowserDialog
                {
                    Description = "Folder or drive to share",
                    UseDescriptionForTitle = true,
                    ShowNewFolderButton = false,
                };
                // Only a typed path that looks like one: asking Windows whether
                // it is there can wait on a drive that has stopped answering.
                if (System.IO.Path.IsPathFullyQualified(folderBox.Text.Trim())) dialog.SelectedPath = folderBox.Text.Trim();
                if (dialog.ShowDialog(this) == DialogResult.OK) folderBox.Text = dialog.SelectedPath;
                folderBox.Focus();
            };
            var folderRow = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false, Margin = new Padding(3, 4, 3, 4),
            };
            folderRow.Controls.Add(new Label { Text = "&Folder or drive to share:", AutoSize = true, Margin = new Padding(0, 6, 6, 0) });
            folderRow.Controls.Add(folderBox);
            folderRow.Controls.Add(browse);
            panel.Controls.Add(folderRow);

            int defaultPort = kind switch
            {
                FileServers.Kind.Smb => FileServers.DefaultSmbPort,
                FileServers.Kind.Ftp => FileServers.DefaultFtpPort,
                _ => FileServers.DefaultSftpPort,
            };
            string portWas = was.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var portBox = new TextBox
            {
                Text = portWas, Width = 90, MaxLength = 5, AccessibleName = "Port",
                AccessibleDescription = $"The port the {name} server listens on, 1 to 65535. Normally {defaultPort}.",
            };
            portBox.KeyPress += (_, e) => { if (!char.IsControl(e.KeyChar) && !char.IsDigit(e.KeyChar)) e.Handled = true; };
            AddLabelled(panel, "&Port", portBox);

            TextBox? shareBox = null;
            if (kind == FileServers.Kind.Smb)
            {
                shareBox = new TextBox { Text = was.Share, Width = 200, MaxLength = 80, AccessibleName = "Share name" };
                AddLabelled(panel, "Share &name", shareBox);
            }

            var userBox = new TextBox { Text = was.User, Width = 200, MaxLength = 64, AccessibleName = "User name" };
            AddLabelled(panel, "&User name", userBox);
            var passwordBox = new TextBox
            {
                Text = was.Password, Width = 200, MaxLength = 128, UseSystemPasswordChar = true, AccessibleName = "Password",
                AccessibleDescription = $"At least {FileServers.ShortestPassword} characters.",
            };
            AddLabelled(panel, "Pa&ssword", passwordBox);

            var readOnly = new SpokenCheckBox
            {
                Text = "Read onl&y: nothing can be changed or deleted through this server", Checked = was.ReadOnly, AutoSize = true,
                Margin = new Padding(3, 4, 3, 4), AccessibleName = "Read only: nothing can be changed or deleted through this server",
            };
            panel.Controls.Add(readOnly);

            SpokenCheckBox? encryptedOnly = null;
            if (kind == FileServers.Kind.Ftp)
            {
                encryptedOnly = new SpokenCheckBox
                {
                    Text = "&Encrypted connections only: refuse plain FTP, which sends the password unprotected",
                    Checked = was.EncryptedOnly, AutoSize = true, Margin = new Padding(3, 4, 3, 4),
                    AccessibleName = "Encrypted connections only: refuse plain FTP, which sends the password unprotected",
                };
                panel.Controls.Add(encryptedOnly);
            }

            AddInfo(panel, kind switch
            {
                FileServers.Kind.Smb =>
                    $"The port is {FileServers.DefaultSmbPort} unless you change it, not the usual 445, because Windows keeps 445 " +
                    "for its own file sharing. So the other device has to be told the port. " +
                    $"On Windows 11 (24H2 or later), in a command prompt: net use Z: \\\\{pc}\\{was.Share} /user:{Shown(was.User)} * /tcpport:{was.Port}. " +
                    $"On a Mac, in Finder choose Go, Connect to Server, and enter smb://{pc}:{was.Port}/{was.Share}. " +
                    "On Linux, iPhone or Android, put the port in the file program's port box. " +
                    "Older Windows cannot connect to an SMB server on another port: use FTP or SFTP from those.",
                FileServers.Kind.Ftp =>
                    $"Other devices connect to ftp://{pc}:{was.Port} with the user name and password above. " +
                    "The server only takes passive connections, which is what every current program uses. " +
                    "Ask for explicit FTP over TLS in the program if it offers it; the certificate is this PC's own, " +
                    "so the program will ask you to accept it the first time.",
                _ =>
                    $"Other devices connect with: sftp -P {was.Port} {Shown(was.User)}@{pc}, or sftp://{pc}:{was.Port} in a file program. " +
                    "The first time, the program shows this PC's key fingerprint and asks whether to trust it." +
                    (ServerFingerprint?.Invoke() is { Length: > 0 } print ? " The fingerprint is " + print + "." : ""),
            });

            AddInfo(panel,
                "Over Tailscale there is nothing more to do: while the server is on, your other devices on your " +
                "Tailscale network reach it at this PC's Tailscale name and the port above. Tailscale carries it, " +
                "so Windows Firewall is not in the way, and Tailscale opens nothing to the internet." +
                (kind == FileServers.Kind.Ftp
                    ? " Transfers use the eight ports after the FTP port, and those are carried too."
                    : ""));

            // One button, saying what it will do: Allow while Windows Firewall
            // has no rule for the servers, Remove once it has (7.0.1, Conner).
            // Never greyed out while it works: that drops the keyboard off it.
            bool allowed = false, asking = false;
            var firewall = new Button { AutoSize = true, Margin = new Padding(3, 10, 3, 4) };
            void NameFirewall()
            {
                firewall.Text = allowed ? "Remove from Windows Fire&wall..." : "Allow through Windows Fire&wall...";
                firewall.AccessibleName = allowed ? "Remove from Windows Firewall" : "Allow through Windows Firewall";
            }
            NameFirewall();
            // Asked on a worker (it runs a Windows program), and the button
            // renamed if the rule turns out to be there already.
            // Only once the page is looked at: three pages each running a
            // program as Preferences opens is not what opening it should cost.
            bool looked = false;
            panel.VisibleChanged += (_, _) =>
            {
                if (!panel.Visible || looked) return;
                looked = true;
                System.Threading.Tasks.Task.Run(() =>
                {
                    bool there;
                    try { there = FileServers.FirewallAllows(Environment.ProcessPath ?? ""); } catch { there = false; }
                    if (!there || IsDisposed) return;
                    try { BeginInvoke(() => { if (!asking) { allowed = true; NameFirewall(); } }); } catch { }
                });
            };
            firewall.Click += async (_, _) =>
            {
                if (asking) return;
                asking = true;
                bool removing = allowed;
                string? problem;
                try
                {
                    problem = await System.Threading.Tasks.Task.Run(
                        () => removing ? FileServers.RemoveFromFirewall() : FileServers.AllowThroughFirewall());
                }
                catch (Exception ex) { problem = ex.Message; }
                asking = false;
                if (IsDisposed) return;
                if (problem == null) { allowed = !removing; NameFirewall(); }
                MessageBox.Show(this,
                    problem != null ? "Windows Firewall was not changed. " + problem
                    : removing ? "Explorer Native's servers are no longer let through Windows Firewall. " +
                                 "Over Tailscale they are still reached."
                    : "Windows Firewall now lets other devices reach Explorer Native's servers, on every network this PC joins.",
                    page, MessageBoxButtons.OK, problem == null ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                firewall.Focus();
            };
            panel.Controls.Add(firewall);
            AddInfo(panel,
                "For devices that are not on your Tailscale network: the server listens on every network this PC joins, " +
                "and Windows Firewall blocks them until it is told to let them in. The button does that, once, and asks " +
                "for an administrator. It covers every network this PC joins, public ones too, and the internet itself " +
                "if this PC has an internet address of its own, so the password is what protects your files there. " +
                "Once it is allowed, the same button takes it away again.");

            static string Shown(string user) => user.Length == 0 ? "name" : user;

            FileServers.Config Typed()
            {
                int port = int.TryParse(portBox.Text.Trim(), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var p) ? p : -1;
                return new FileServers.Config(kind, enable.Checked, folderBox.Text.Trim(), port,
                    shareBox?.Text.Trim() ?? "", userBox.Text.Trim(), passwordBox.Text, readOnly.Checked, was.Key,
                    encryptedOnly?.Checked ?? false);
            }
            _serverTyped[kind] = Typed;

            _beforeOkChecks.Add(() =>
            {
                var typed = Typed();
                // Off, or exactly as it was saved: nothing to refuse. OK on
                // another page must not stop over a server nobody touched.
                if (!typed.Enabled || typed == was) return System.Threading.Tasks.Task.FromResult(true);

                var others = new List<FileServers.Config>();
                foreach (var other in FileServers.All)
                    others.Add(_serverTyped.TryGetValue(other, out var read) ? read() : FileServers.Read(_working, other));
                var refusal = FileServers.WhyNot(typed, others);
                if (refusal == null) return System.Threading.Tasks.Task.FromResult(true);

                MessageBox.Show(this, refusal, page, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                _showCategory?.Invoke(page);
                Control at = refusal.Contains("folder or drive", StringComparison.OrdinalIgnoreCase) ? folderBox
                    : refusal.Contains("port", StringComparison.OrdinalIgnoreCase) ? portBox
                    : refusal.Contains("password", StringComparison.OrdinalIgnoreCase) ? passwordBox
                    : refusal.Contains("user name", StringComparison.OrdinalIgnoreCase) ? userBox
                    : refusal.Contains("share", StringComparison.OrdinalIgnoreCase) && shareBox != null ? shareBox
                    : folderBox;
                at.Focus();
                return System.Threading.Tasks.Task.FromResult(false);
            });

            _applies.Add(() =>
            {
                var typed = Typed();
                int port = typed.Port > 0 ? typed.Port : was.Port;
                switch (kind)
                {
                    case FileServers.Kind.Smb:
                        _working.SmbServerEnabled = typed.Enabled;
                        _working.SmbServerFolder = typed.Folder;
                        _working.SmbServerPort = port;
                        _working.SmbServerShare = typed.Share;
                        _working.SmbServerUser = typed.User;
                        _working.SmbServerPassword = typed.Password;
                        _working.SmbServerReadOnly = typed.ReadOnly;
                        break;
                    case FileServers.Kind.Ftp:
                        _working.FtpServerEnabled = typed.Enabled;
                        _working.FtpServerFolder = typed.Folder;
                        _working.FtpServerPort = port;
                        _working.FtpServerUser = typed.User;
                        _working.FtpServerPassword = typed.Password;
                        _working.FtpServerReadOnly = typed.ReadOnly;
                        _working.FtpServerEncryptedOnly = typed.EncryptedOnly;
                        break;
                    default:
                        _working.SftpServerEnabled = typed.Enabled;
                        _working.SftpServerFolder = typed.Folder;
                        _working.SftpServerPort = port;
                        _working.SftpServerUser = typed.User;
                        _working.SftpServerPassword = typed.Password;
                        _working.SftpServerReadOnly = typed.ReadOnly;
                        break;
                }
            });

            // Off, the page is its first paragraph and the box that turns it
            // on, as on the Audio page (7.0.1, Conner: "if you uncheck the
            // server boxes just like audio, their settings go away"). What the
            // hidden boxes hold is kept, and applied as before.
            var intro = panel.Controls[0];
            void ShowRest()
            {
                panel.SuspendLayout();
                foreach (Control c in panel.Controls)
                    if (c != enable && c != intro) c.Visible = enable.Checked;
                panel.ResumeLayout();
            }
            enable.CheckedChanged += (_, _) => ShowRest();
            if (!enable.Checked) ShowRest();

            return panel;
        }

        /// <summary>The SFTP server's key fingerprint, when it has a key. Set by the tray.</summary>
        public static Func<string>? ServerFingerprint;

        private FlowLayoutPanel BuildIntegrationTab()
        {
            var panel = NewPage();

            AddCheck(panel, "Start with Windows", _working.StartWithWindows, v => _working.StartWithWindows = v);
            AddCheck(panel, "Start minimised to the tray", _working.StartMinimised, v => _working.StartMinimised = v);
            AddCheck(panel, "Update automatically (checks every 10 hours, never during a file operation)",
                _working.AutoUpdate, v => _working.AutoUpdate = v);

            AddCheck(panel, "Add \"Open in Explorer Native\" to the Windows menu for folders and drives",
                _working.RegisterContextMenu, v => _working.RegisterContextMenu = v);

            AddInfo(panel,
                "This writes only under your own user account, so it needs no administrator rights " +
                "and cannot affect other users. Unticking the box removes exactly what ticking it added.");

            // The takeover is the one setting in here that changes how the whole
            // desktop behaves, so it is confirmed at the moment it is ticked
            // rather than silently applied when the dialog is dismissed.
            var takeover = new SpokenCheckBox
            {
                Text = "Open every folder in Explorer Native instead of File Explorer",
                Checked = _working.SetAsDefaultFileExplorer,
                AutoSize = true,
                Margin = new Padding(3, 12, 3, 4),
            };
            takeover.AccessibleName = takeover.Text;
            takeover.CheckedChanged += (_, _) =>
            {
                if (!takeover.Checked) return;
                var answer = MessageBox.Show(this,
                    "Double-clicking a folder and opening a drive will open Explorer Native " +
                    "from now on.\n\n" +
                    "Windows+E is not affected, Windows handles that shortcut inside the shell " +
                    "itself, and taking it over breaks ordinary navigation elsewhere. Use this " +
                    "application's own hotkey instead (Preferences, Hotkey).\n\n" +
                    "A copy of the application is installed to\n" + AppInstall.Directory +
                    "\nand that is the copy Windows will open folders with, so rebuilding or moving " +
                    "the original does not break anything.\n\n" +
                    "The desktop, taskbar and Start menu still belong to Windows Explorer, those " +
                    "cannot be replaced safely and are left alone.\n\n" +
                    "Everything is written under your own user account only, and unticking this box " +
                    "puts it all back. Go ahead?",
                    "Open folders in Explorer Native",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning);

                if (answer != DialogResult.Yes) takeover.Checked = false;
            };
            panel.Controls.Add(takeover);
            _applies.Add(() => _working.SetAsDefaultFileExplorer = takeover.Checked);

            AddInfo(panel,
                "If the app is ever unreachable while it holds the folder association, run it once from " +
                "a command prompt with --unregister-default to hand folders back to File Explorer, or " +
                "--unregister-all to remove every registry entry this app has made.");
            AddInfo(panel,
                "This app is portable: the shell entries record wherever the executable currently is, " +
                "and are rewritten automatically if you move the folder and run it again.");

            return panel;
        }

        // ---------- Control helpers ----------

        private static FlowLayoutPanel NewPage() => new()
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            Padding = new Padding(12),
        };

        private CheckBox AddCheck(Control parent, string text, bool value, Action<bool> apply)
        {
            var box = new SpokenCheckBox { Text = text, Checked = value, AutoSize = true, Margin = new Padding(3, 4, 3, 4) };
            // Without the access-key marker: NVDA read "&Trash" as "and Trash".
            // A doubled one is a real ampersand and stays as one.
            box.AccessibleName = text.Replace("&&", "\u0001").Replace("&", "").Replace("\u0001", "&");
            parent.Controls.Add(box);
            _applies.Add(() => apply(box.Checked));
            return box;
        }

        /// <summary>
        /// A number, as a list of the numbers that are allowed.
        ///
        /// Not a spin box. A spin box is an edit field with arrows on it, so it
        /// can be typed into, and what gets typed is not always a number, is not
        /// always in range, and on the way to being either it passes through
        /// states like empty and "-" that the rest of the application then has to
        /// survive. A drop-down list cannot hold a value that was never offered.
        ///
        /// It also reads better: a screen reader announces a combo box with its
        /// value and its position in the list, where a spin box announces an edit
        /// field and leaves you to discover the bounds by hitting them.
        /// </summary>
        private void AddNumber(Control parent, string label, int value, int min, int max, Action<int> apply)
        {
            var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140 };
            combo.AccessibleName = label;

            // The saved value is always on the list, even outside the range, and
            // is written back only if another entry is picked: clamped on the
            // way in, OK on any page changed a number nobody had touched.
            var choices = SettingChoices.Between(min, max, value);
            if (!choices.Contains(value))
            {
                choices.Add(value);
                choices.Sort();
            }
            int chosen = choices.IndexOf(value);

            // Only the current value until the list is reached. Windows loads
            // every item of every list when the page appears, and the Audio page
            // alone has hundreds, which was most of the time it took to open. The
            // rest are added when the list gets the keyboard, before the screen
            // reader asks it anything, so it still reads "5 of 183".
            combo.Items.Add(choices[chosen].ToString());
            combo.SelectedIndex = 0;
            bool filled = false;

            void Fill()
            {
                if (filled) return;
                filled = true;
                combo.BeginUpdate();
                try
                {
                    var all = new object[choices.Count];
                    for (int i = 0; i < all.Length; i++) all[i] = choices[i].ToString();
                    combo.Items.Clear();
                    combo.Items.AddRange(all);
                    combo.SelectedIndex = chosen;
                }
                finally { combo.EndUpdate(); }
            }

            combo.Enter += (_, _) => Fill();
            combo.DropDown += (_, _) => Fill();
            combo.MouseDown += (_, _) => Fill();

            AddLabelled(parent, label, combo);
            _applies.Add(() =>
            {
                if (filled && combo.SelectedIndex >= 0 && combo.SelectedIndex != chosen)
                    apply(choices[combo.SelectedIndex]);
            });
        }

        // The ladder itself is SettingChoices.Between, in a file of its own. It
        // lived here as a private helper, which meant the one part of this
        // dialog that is pure arithmetic, and the part that decides whether any
        // of its controls are usable at all, was the part with no test on it,
        // because this file needs a message loop and is not compiled into the
        // suite. It was wrong for a long time; see that file for how.

        /// <summary>
        /// A button that opens something else. Its own row, so a screen reader
        /// reads it as a button and not as part of whatever precedes it.
        /// </summary>
        private static void AddButton(Control parent, string text, Action click)
        {
            var button = new Button { Text = text, AutoSize = true, Margin = new Padding(3, 10, 3, 4) };
            button.AccessibleName = text.Replace("&", "");
            button.Click += (_, _) => click();
            parent.Controls.Add(button);
        }

        private void AddText(Control parent, string label, string value, Action<string> apply)
        {
            var box = new TextBox { Text = value, Width = 200 };
            box.AccessibleName = label;
            AddLabelled(parent, label, box);
            // Written only when somebody typed in it. Comparing the text is not
            // enough: an edit box stops at a NUL, so a saved value holding one
            // reads back shorter and OK on any page cut it short.
            bool edited = false;
            box.TextChanged += (_, _) => edited = true;
            _applies.Add(() => { if (edited && box.Text != value) apply(box.Text); });
        }

        private void Say(string message)
        {
            if (!_working.SpeakEnabled) return;
            Speech.Speak(message, interrupt: true);
        }

        /// <summary>
        /// A choice from an enum, as a list.
        ///
        /// A saved value the list does not offer (a number from a hand-edited
        /// file, or a choice this build no longer makes) is shown as an entry of
        /// its own rather than as the first one, and nothing is written back
        /// unless another entry is picked. <paramref name="hidden"/> are values not
        /// offered any more; <paramref name="shownAs"/> says which offered entry
        /// a saved value is shown on.
        /// </summary>
        private void AddEnum<T>(Control parent, string label, T value, Action<T> apply,
            T[]? hidden = null, Func<T, T>? shownAs = null, Action<T>? picked = null) where T : struct, Enum
        {
            var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
            combo.AccessibleName = label;

            var values = new List<T>();
            foreach (var v in Enum.GetValues<T>())
            {
                if (hidden != null && Array.IndexOf(hidden, v) >= 0) continue;
                values.Add(v);
                combo.Items.Add(Humanise(v.ToString()));
            }

            int at = values.IndexOf(shownAs != null ? shownAs(value) : value);
            if (at < 0)
            {
                values.Add(value);
                combo.Items.Add((Enum.IsDefined(value) ? Humanise(value.ToString()) : value.ToString()) + " (custom)");
                at = values.Count - 1;
            }
            combo.SelectedIndex = at;
            int opened = at;

            AddLabelled(parent, label, combo);
            if (picked != null)
                combo.SelectedIndexChanged += (_, _) =>
                {
                    if (combo.SelectedIndex >= 0) picked(values[combo.SelectedIndex]);
                };
            _applies.Add(() =>
            {
                if (combo.SelectedIndex >= 0 && combo.SelectedIndex != opened) apply(values[combo.SelectedIndex]);
            });
        }

        /// <summary>
        /// The drive letter for Google Drive, as a list of the letters nothing
        /// else is using. The one already chosen stays in the list, since the
        /// mounted drive itself is what is using it.
        /// </summary>
        private void AddDriveLetter(Control parent)
        {
            var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 80 };
            combo.AccessibleName = "Google Drive letter";

            var current = (_working.GoogleDriveLetter ?? "").Trim().TrimEnd(':').ToUpperInvariant();
            var used = new HashSet<char>();
            try
            {
                foreach (var d in System.IO.DriveInfo.GetDrives())
                    if (d.Name.Length > 0) used.Add(char.ToUpperInvariant(d.Name[0]));
            }
            catch (Exception ex) { Diag.Note(ex); }

            var letters = new List<string>();
            for (char c = 'D'; c <= 'Z'; c++)
                if (!used.Contains(c) || current == c.ToString()) letters.Add(c.ToString());
            if (letters.Count == 0 && current.Length == 1) letters.Add(current);

            foreach (var l in letters) combo.Items.Add(l + ":");
            int at = letters.IndexOf(current);

            // Whatever the file says that is not a free letter (blank, C, or
            // something that is not a letter at all) is its own entry rather
            // than the first free letter: that change, from OK on any page, then
            // moved a mounted drive. "q" and "G:" show as Q and G, and are
            // written back only if another letter is picked.
            if (at < 0)
            {
                var saved = _working.GoogleDriveLetter ?? "";
                letters.Add(saved);
                combo.Items.Add((saved.Trim().Length == 0 ? "None" : saved.Trim()) + " (custom)");
                at = letters.Count - 1;
            }
            combo.SelectedIndex = at;
            int opened = at;

            AddLabelled(parent, "Google Drive letter", combo);
            _applies.Add(() =>
            {
                if (combo.SelectedIndex >= 0 && combo.SelectedIndex != opened)
                    _working.GoogleDriveLetter = letters[combo.SelectedIndex];
            });
        }

        /// <summary>Read-ahead sizes offered, in kilobytes, up to one gigabyte.</summary>
        internal static readonly int[] ReadAheadKilobytes =
            { 0, 1024, 2048, 4096, 8192, 16384, 32768, 65536, 131072, 262144, 524288, 1048576 };

        internal static string ReadAheadText(int kilobytes) =>
            kilobytes == 0 ? "Off"
            : kilobytes >= 1048576 ? (kilobytes / 1048576) + " gigabyte"
            : (kilobytes / 1024) + " megabytes";

        private void AddReadAhead(Control parent)
        {
            const string label = "Read ahead from the selected file";
            var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 };
            combo.AccessibleName = label;
            // The saved size is always on the list. Builds up to 1.0.2 took any
            // number, and snapping to the nearest offered size turned 512 into
            // Off and 1536 into 1 megabyte from OK on any page.
            int saved = _working.AudioPrefetchKilobytes;
            var sizes = new List<int>(ReadAheadKilobytes);
            if (!sizes.Contains(saved))
            {
                sizes.Add(saved);
                sizes.Sort();
            }
            foreach (var kb in sizes)
                combo.Items.Add(Array.IndexOf(ReadAheadKilobytes, kb) < 0 ? CustomReadAheadText(kb) + " (custom)"
                    : kb == 1024 ? "1 megabyte" : ReadAheadText(kb));

            int opened = sizes.IndexOf(saved);
            combo.SelectedIndex = opened;

            AddLabelled(parent, label, combo);
            _applies.Add(() =>
            {
                if (combo.SelectedIndex >= 0 && combo.SelectedIndex != opened)
                    _working.AudioPrefetchKilobytes = sizes[combo.SelectedIndex];
            });
        }

        /// <summary>"1.5 megabytes", "512 kilobytes": a size the list does not offer, as it is.</summary>
        internal static string CustomReadAheadText(int kilobytes) =>
            kilobytes < 1024
                ? kilobytes.ToString(System.Globalization.CultureInfo.InvariantCulture) + " kilobytes"
                : (kilobytes / 1024.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " megabytes";

        private static void AddLabelled(Control parent, string label, Control control)
        {
            var row = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight,
                AutoSize = true,
                WrapContents = false,
                Margin = new Padding(3, 4, 3, 4),
            };
            var lbl = new Label { Text = label + ":", AutoSize = true, Margin = new Padding(0, 6, 6, 0) };
            row.Controls.Add(lbl);
            row.Controls.Add(control);
            parent.Controls.Add(row);
        }

        private static Label AddInfo(Control parent, string text)
        {
            var label = new InfoLabel
            {
                Margin = new Padding(3, 12, 3, 4),
                ForeColor = SystemColors.GrayText,
            };
            label.Text = text;
            parent.Controls.Add(label);
            return label;
        }

        /// <summary>
        /// A wrapping paragraph of help text, measured once when its text or
        /// font changes. An AutoSize label with a MaximumSize is measured again
        /// on every layout pass, and a page with two dozen of them spent most of
        /// its time doing that each time it was shown.
        /// </summary>
        private sealed class InfoLabel : Label
        {
            private const int Width540 = 540;

            // These show data as well as help - a device name, a link, an
            // account - and an & in "Tom&Cat" would otherwise be an access key
            // that steals Alt+C and is read as "TomCat".
            public InfoLabel()
            {
                AutoSize = false;
                UseMnemonic = false;
            }

            protected override void OnTextChanged(EventArgs e)
            {
                base.OnTextChanged(e);
                Fit();
            }

            protected override void OnFontChanged(EventArgs e)
            {
                base.OnFontChanged(e);
                Fit();
            }

            private void Fit()
            {
                var measured = TextRenderer.MeasureText(Text ?? "", Font, new Size(Width540, int.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);
                Size = new Size(Width540, Math.Max(measured.Height, Font.Height));
            }
        }

        /// <summary>"AutoRename" -> "Auto rename", so the combo reads as words.</summary>
        private static string Humanise(string enumName)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < enumName.Length; i++)
            {
                if (i > 0 && char.IsUpper(enumName[i]) && !char.IsUpper(enumName[i - 1]))
                    sb.Append(' ').Append(char.ToLowerInvariant(enumName[i]));
                else sb.Append(enumName[i]);
            }
            return sb.ToString();
        }
    }
}






