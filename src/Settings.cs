using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ExplorerNative
{
    public enum SortColumn { Name, Size, Type, Modified }
    /// <summary>
    /// Stored as a number. "Never" was 0 and behaved exactly like OnDemand,
    /// nothing anywhere asked for it, so it is gone and the numbers kept.
    /// </summary>
    public enum FolderSizeMode { OnDemand = 1, Automatic = 2 }
    /// <summary>
    /// What a paste does about something that is already at the destination.
    ///
    /// <c>FillGaps</c> is appended rather than inserted, and that matters: these
    /// are stored in the settings file as numbers, so putting a new value in the
    /// middle would silently change what everybody's saved setting means.
    /// </summary>
    public enum PasteConflictPolicy
    {
        AutoRename,
        Overwrite,
        Skip,
        Ask,

        /// <summary>
        /// Copy only what is not there yet, go *into* folders that already
        /// exist and fill in the files that are missing.
        ///
        /// The difference from <see cref="Skip"/> is depth, and it is the whole
        /// point. Skip works on the names being pasted: a folder that is already
        /// there is skipped whole, so a thousand-file folder that copied six
        /// hundred files and stopped is skipped entirely on the next attempt and
        /// the four hundred never arrive. This merges into it and asks the
        /// question about every file underneath instead.
        /// </summary>
        FillGaps,
    }
    public enum DeleteMode { RecycleBin, Permanent }

    public class Settings
    {
        /// <summary>
        /// Bumped whenever a default changes in a way an existing settings file
        /// must be brought along with, rather than being left on the old value
        /// forever because it was written down once.
        /// </summary>
        public const int CurrentSettingsVersion = 14;

        /// <summary>
        /// What the window is called when nothing else has been chosen. Lives
        /// here rather than on Program so the settings can be built and tested
        /// without dragging in the entry point.
        /// </summary>
        public const string DefaultWindowTitle = "Explorer Native";

        /// <summary>
        /// Version of the file this was loaded from. Files written before this
        /// existed have no such property and so arrive as 0, which is exactly the
        /// signal the migration needs.
        /// </summary>
        public int SettingsVersion { get; set; }

        // ---------- Speech ----------
        public bool SpeakEnabled { get; set; } = true;

        // SpeakOperations, SpeakErrors, SpeakProgress, SpeakOnOpen and
        // SpeakTabSwitch were here, and so were the player's AudioAnnounce
        // switches. Each was a tick box that sat in front of messages already in
        // "Choose what is spoken", so a message spoke only when both agreed and
        // the list said "Speak" for things that never did. The list is the one
        // place now; an older file's choices are carried into it by
        // CarryRetiredSpeechSwitches.

        // There is no SpeakPositionInList. It existed, defaulted to false, was
        // offered nowhere in the dialog and read nowhere in the app, a switch
        // that did nothing whichever way it was set. Position is NVDA's to
        // announce ("3 of 47", at the end of the row) and saying it again only
        // ever produced an echo, so the setting is gone rather than left lying
        // in the file implying otherwise.

        public bool InterruptSpeech { get; set; } = true;

        // ---------- Display ----------
        public bool ShowHiddenFiles { get; set; } = false;
        public bool ShowSystemFiles { get; set; } = false;
        public bool ShowExtensions { get; set; } = true;
        public bool FoldersFirst { get; set; } = true;

        /// <summary>
        /// Two tabs, switched with Tab and Ctrl+Tab. Off is one tab: those keys
        /// do not switch, and nothing says "Tab 1".
        /// </summary>
        public bool TwoTabs { get; set; } = true;
        public SortColumn SortBy { get; set; } = SortColumn.Name;
        public bool SortAscending { get; set; } = true;

        /// <summary>
        /// Folders sorted their own way, from File, Sort this folder by: the
        /// folder's path to "Modified descending". A folder not here uses the
        /// order above. Replaced whole on every change, never edited in place,
        /// because the sort reads it on a worker.
        /// </summary>
        public Dictionary<string, string> FolderSorts { get; set; } = new();

        /// <summary>
        /// Favourite folders, in Ctrl+Shift+1 to 9 order (5.3.0). Replaced whole
        /// on every change, never edited in place. See <see cref="Favourites"/>.
        /// </summary>
        public List<string> FavouriteFolders { get; set; } = new();
        public SizeUnitStyle SizeUnits { get; set; } = SizeUnitStyle.FullWords;

        // There is no SizeDecimals or DateFormat setting. One decimal place and
        // the short date-and-time format are simply the right answers, and both
        // cost a row in a dialog that is walked one control at a time by keyboard.
        // See SizeFormatter.DefaultDecimals and TimeFormatter.DefaultFormat.
        /// <summary>On: exact date and time. Off: "today", "3 days ago", "a long time ago".</summary>
        public bool VerboseModifiedInfo { get; set; } = true;

        public int FontSize { get; set; } = 9;

        /// <summary>
        /// What the window is called, in its title bar, in the taskbar, and in
        /// the tray tooltip. Applied the moment it is changed.
        /// </summary>
        public string WindowTitle { get; set; } = DefaultWindowTitle;

        /// <summary>
        /// What to call this application when speaking to whoever is using it.
        ///
        /// One place, because there were six and only two of them obeyed the
        /// setting. The window and the tray tooltip were renamed; every tray
        /// balloon, the "ready" announcement, the restore and the quit still said
        /// "Explorer Native", so somebody who had renamed the window was told
        /// about it by an application with a different name, which is the sort of
        /// thing that reads as a second program having something to say.
        ///
        /// [JsonIgnore] because it is derived, not stored. Without it the
        /// serialiser writes it into settings.json as a seventh copy of the same
        /// string, and the round-trip test then has a property it can set and
        /// never read back.
        /// </summary>
        [JsonIgnore]
        public string DisplayTitle =>
            string.IsNullOrWhiteSpace(WindowTitle) ? DefaultWindowTitle : WindowTitle.Trim();

        /// <summary>
        /// At most <paramref name="max"/> UTF-16 units of <paramref name="text"/>,
        /// cut between whole characters. A plain cut at 63 could land inside an
        /// emoji (two units) or between a letter and its accent, leaving half a
        /// character at the end of the tray tooltip for NVDA to read as junk.
        /// </summary>
        public static string CutAtCharacter(string text, int max)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= max) return text ?? "";
            int end = 0;
            var e = System.Globalization.StringInfo.GetTextElementEnumerator(text);
            while (e.MoveNext())
            {
                int next = e.ElementIndex + ((string)e.Current).Length;
                if (next > max) break;
                end = next;
            }
            return text[..end];
        }

        // ---------- Behaviour ----------
        public bool WrapArrowNavigation { get; set; } = false;

        /// <summary>
        /// How long typed letters keep building one search word before the next
        /// keystroke starts a new one. See <see cref="TypeAheadBuffer"/>.
        /// </summary>
        public int TypeAheadMilliseconds { get; set; } = TypeAheadBuffer.DefaultTimeoutMilliseconds;
        public bool ConfirmDelete { get; set; } = true;
        public DeleteMode Delete { get; set; } = DeleteMode.RecycleBin;
        public PasteConflictPolicy PasteConflict { get; set; } = PasteConflictPolicy.AutoRename;
        public bool RememberLastFolder { get; set; } = true;

        // RestoreWindowPosition was here, and it was always true, a window that
        // comes back where you left it is not a preference, it is what a window
        // does. The size and position are still saved and still restored; there
        // is simply no switch for it, and one fewer control between the top of
        // the Behaviour page and the ones that decide something.

        public bool CloseToTray { get; set; } = true;
        public bool SelectFirstItemOnNavigate { get; set; } = true;

        // ---------- Folder sizes ----------
        public FolderSizeMode FolderSizes { get; set; } = FolderSizeMode.OnDemand;
        public int FolderSizeTimeoutSeconds { get; set; } = 30;

        // FolderSizeMaxDepth was here. Sixty-four levels is deeper than Windows
        // will let a path go in the first place, so the only values that changed
        // anything were the ones that made the answer wrong, a folder measured
        // to depth 3 reports a size that is not its size, with nothing in the
        // number to say so. The timeout above is the honest ceiling: it bounds
        // the work without lying about the result. See
        // FolderSizeCalculator.MaxDepth.

        // Folder sizes are always cached. The cache is keyed on the folder's own
        // last-write time, so it invalidates itself the moment the folder changes
        // there was never a case where turning it off was the right answer, only
        // a switch that made re-measuring an unchanged tree the user's problem.

        // ---------- Performance ----------

        // There is no thread-count setting either. The right number depends on
        // the machine, not on anyone's preference, so it is worked out from the
        // processor count, see FileOperations.RecommendedThreads.

        public int CopyBufferKilobytes { get; set; } = 1024;

        // ---------- Archives ----------
        //
        // Two settings and neither is in Preferences, because neither is a
        // preference in the sense that page is for: they are the last answers
        // given to the Compress dialog, remembered so the second archive does
        // not have to be told the same two things as the first. Somebody who
        // works in .tar.gz should not choose it every time, and somebody who
        // chose Smallest once for a backup should not have it silently applied
        // to a thirty gigabyte folder next week without seeing it, which is
        // why they are shown, filled in, in the dialog that uses them.
        //
        // There is no thread count here for the same reason there is none for
        // copying: the right number is a property of the machine. See
        // ArchiveEngine.RecommendedThreads.
        //
        // The format is stored as its id rather than as an enum so that a file
        // written by a version that knew about one more format still loads. It
        // is not clamped on the way in either, see the note on
        // GoogleDriveLetter below about the round-trip guarantee, and
        // MainForm falls back to zip for anything it does not recognise.
        public string ArchiveFormatId { get; set; } = "zip";
        public ArchiveLevel ArchiveCompression { get; set; } = ArchiveLevel.Balanced;

        // The last answers given to the Convert audio dialog, on the same terms
        // as the two above: not preferences, just remembered, and shown filled
        // in. Stored as the choice's id (AudioFormats), never clamped: an id
        // this build does not know is left alone and the dialog starts at the
        // default instead.
        public string AudioConvertFormat { get; set; } = AudioFormats.DefaultId;
        public bool AudioConvertSubfolders { get; set; }
        // UseBackgroundEnumeration was here. A folder is always listed on a
        // worker now, and shown as it arrives; listing on the UI thread was a
        // way of freezing the window, not a preference.

        // ---------- Hotkey ----------
        public bool GlobalHotkeyEnabled { get; set; } = true;
        // No global shortcuts on a new install, at Conner's request: none of
        // them is registered until somebody sets it up in Preferences. A file
        // that already has them keeps them.
        public uint HotkeyModifiers { get; set; }
        public uint HotkeyKey { get; set; }

        // ---------- Audio ----------

        /// <summary>
        /// The built-in player. It has no window, it is the global shortcuts
        /// below and what they say, and nothing else.
        /// </summary>
        public bool AudioPlayerEnabled { get; set; } = true;

        /// <summary>
        /// Enter on an audio file plays it here rather than handing it to
        /// whichever application owns the extension. Shift+Enter always opens it
        /// in that application, whatever this says.
        /// </summary>
        public bool PlayAudioInApp { get; set; } = true;

        public string AudioExtensions { get; set; } = AudioFiles.DefaultExtensions;

        // ---- Volume ----

        /// <summary>Persisted, because there is no window to set it in on the next run.</summary>
        public int AudioVolumePercent { get; set; } = 70;

        /// <summary>Milliseconds to come up from silence when a track starts or resumes. 0 for none.</summary>
        public int AudioFadeInMilliseconds { get; set; }

        /// <summary>Milliseconds to go down to silence before a pause takes effect. 0 for none.</summary>
        public int AudioFadeOutMilliseconds { get; set; }

        // ---- Seeking and speed ----

        public int AudioSeekSeconds { get; set; } = 10;

        /// <summary>The bigger jump, on its own pair of shortcuts.</summary>
        public int AudioLongSeekSeconds { get; set; } = 60;

        public int AudioPlaybackRatePercent { get; set; } = 100;

        // AudioSpeedStepPercent was here. The speed keys do not move by a
        // percentage any more and never really did: they step along
        // AudioPlayer.SpeedLadder, which is close together where a few percent
        // is audible and wide apart past double, where nobody is choosing
        // between 210 and 220. A step size set in percent could only ever put
        // the speed somewhere between two rungs of that ladder.

        // AudioLowLatencyStart was here. It set MF_MEDIA_ENGINE_REAL_TIME_MODE,
        // which went with the media engine, the buffering it shortened is now
        // the ring buffer in WasapiPlayback, and that is sized here rather than
        // asked of Windows. A value left in an old settings file is ignored on
        // load and dropped on the next save.

        // AudioDirectOutput was here. It chose between rendering the audio
        // ourselves and letting the media engine do it, and it stopped meaning
        // anything the moment the engine was removed: there is one path now, and
        // a tick box that cannot change what happens is worse than no tick box,
        // because somebody will turn it off to test a theory and conclude the
        // wrong thing when nothing changes.

        // AudioBypassSystemEffects was here, and it is now simply always asked
        // for. It is AUDCLNT_STREAMOPTIONS_RAW: shared mode still, so the device
        // is not taken away from anything else, and it only removes Windows'
        // enhancements from this stream's path. It is a request rather than a
        // demand, a device is free to refuse it, and playback carries on either
        // way, which is exactly why there was nothing for a tick box to decide.
        // WasapiRenderer.RawMode still reports what was actually granted.

        /// <summary>
        /// The limiter.
        ///
        /// Not a peak limiter, it does not stop anything clipping, and it is not
        /// meant to. What it does is lift whatever is quiet at that moment up
        /// towards the ceiling, so the room tone, the reverb tail, the breath
        /// before the line, all the things that live thirty or forty decibels
        /// under the music, come up where they can be heard. Loud passages are
        /// left exactly where the volume put them, which above 100 percent means
        /// they clip, and that is the sound of it.
        ///
        /// It gets more extreme the higher the volume goes, because the lift it
        /// is allowed grows with the gain, see WasapiRenderer.Limiter. At 100
        /// percent it is a gentle leveller; at 800 it is a different recording.
        /// </summary>
        public bool AudioLimiter { get; set; }

        /// <summary>
        /// What the limiter aims for, as a percentage of full scale.
        ///
        /// Not 100: a leveller that puts everything at exactly full scale leaves
        /// nothing for the transient that arrives after the envelope was
        /// measured, and the result is a continuous crunch rather than an open
        /// sound. Lower is safer and quieter; higher is louder and dirtier.
        /// </summary>
        public int AudioLimiterCeilingPercent { get; set; } = 90;

        /// <summary>
        /// How fast the limiter reacts, in microseconds, a five-hundredth of a
        /// second by default.
        ///
        /// Microseconds rather than milliseconds because the interesting part of
        /// the range is under one: a tenth of a millisecond and a whole one are
        /// audibly different settings, and a number in whole milliseconds could
        /// not tell them apart.
        /// </summary>
        public int AudioLimiterAttackMicroseconds { get; set; } = 500;

        /// <summary>How slowly it lets go again, in milliseconds.</summary>
        public int AudioLimiterReleaseMilliseconds { get; set; } = 250;

        /// <summary>
        /// Lift the quiet parts by the same amount at any volume.
        ///
        /// The limiter's lift normally grows with the square of the gain, which
        /// is what makes turning the volume up open the background further. That
        /// has one consequence nobody expects until they meet it: at or below
        /// 100 percent there is no gain to square, so the effect is at its
        /// mildest exactly where somebody sits down to find out what it does.
        ///
        /// On, the whole lift is available at any volume, including a very
        /// quiet one. This is the setting for listening *into* a recording
        /// rather than for making one loud.
        /// </summary>
        public bool AudioLimiterWholeRange { get; set; }

        /// <summary>Opens the limiter's three controls, to be set while listening.</summary>
        public string AudioLimiterDialogShortcut { get; set; } = "";

        /// <summary>
        /// Whether the twenty-band equaliser is in the audio path.
        ///
        /// Off is a genuine bypass rather than a flat curve, so this is worth
        /// keeping separate from the band settings: it is what makes a curve
        /// comparable against no curve at all, which is the only way to tell
        /// whether one is an improvement.
        /// </summary>
        public bool AudioEqualiser { get; set; }

        /// <summary>
        /// Each band's setting in decibels, lowest frequency first. Twenty of
        /// them; see <see cref="Equaliser.Frequencies"/> for which is which.
        /// </summary>
        public int[] AudioEqualiserBands { get; set; } = new int[Equaliser.BandCount];

        /// <summary>Opens the equaliser, to be set while listening.</summary>
        public string AudioEqualiserDialogShortcut { get; set; } = "";

        /// <summary>
        /// Whether the player plays only the ambience of a recording: the room,
        /// the reverb and the space, with the voices and instruments taken out.
        /// See <see cref="Ambience"/>.
        /// </summary>
        public bool AudioAmbience { get; set; }

        /// <summary>
        /// How much of the voice the model takes out, 0 to 100 (7.3.0). A new
        /// name, not 7.2.0's AudioAmbienceStrengthPercent: that one meant
        /// something else and its saved 50 would leave half the voice in.
        /// </summary>
        public int AudioAmbienceRemovalPercent { get; set; } = 100;

        /// <summary>Make-up gain on the ambience, in decibels.</summary>
        public int AudioAmbienceLevelDecibels { get; set; } = 6;

        /// <summary>The original mixed back in, in decibels; -100 is none.</summary>
        public int AudioAmbienceOriginalDecibels { get; set; } = Ambience.OffDecibels;

        /// <summary>Opens the ambience controls, to be set while listening.</summary>
        public string AudioAmbienceDialogShortcut { get; set; } = "";

        /// <summary>
        /// How far the pitch is shifted, in semitones. Twelve is an octave.
        /// Zero is the recording's own pitch, which is a true bypass.
        /// </summary>
        public int AudioPitchSemitones { get; set; }

        /// <summary>
        /// Whether shifting the pitch drags the tempo with it, the way a tape
        /// machine does. Off, the two are independent.
        /// </summary>
        public bool AudioPitchMovesTempo { get; set; }

        /// <summary>Opens the pitch control, to be set while listening.</summary>
        public string AudioPitchDialogShortcut { get; set; } = "";

        /// <summary>
        /// Whether silence reduction is in the audio path.
        ///
        /// Off is a genuine bypass rather than a threshold nothing crosses, so
        /// it is worth keeping separate from the five numbers below it, the
        /// switch is what makes a setting comparable against no effect at all.
        /// </summary>
        public bool AudioSilenceReduction { get; set; }

        /// <summary>What counts as silence, in decibels below full scale.</summary>
        public int AudioSilenceThresholdDecibels { get; set; } = -48;

        /// <summary>How long a gap has to last before it is shortened.</summary>
        public int AudioSilenceMinimumMilliseconds { get; set; } = 400;

        /// <summary>How much of that gap is left behind.</summary>
        public int AudioSilenceLeaveMilliseconds { get; set; } = 150;

        /// <summary>How long the music takes to fade away into the gap.</summary>
        public int AudioSilenceFadeOutMilliseconds { get; set; } = 20;

        /// <summary>And how long it takes to come back out of it.</summary>
        public int AudioSilenceFadeInMilliseconds { get; set; } = 20;

        /// <summary>Opens silence reduction, to be set while listening.</summary>
        public string AudioSilenceDialogShortcut { get; set; } = "";

        // ---- Holding a key down ----

        // The three numbers that used to sit here, the wait before repeating,
        // the rate, and whether a hold accelerates, are now HoldRepeat.Delay,
        // HoldRepeat.Interval and an unconditional yes. They were measured into
        // place rather than chosen, and every one of them had exactly one right
        // answer:
        //
        // The wait is 200ms because a finger is on a key for about a tenth of a
        // second and Windows' own fastest keyboard setting is 250. Below a
        // tenth there is no such thing as a press, one tap of play played,
        // paused, played and paused again, and 400, which this shipped with,
        // reads as the key ignoring you before it gives in.
        //
        // The rate is 20ms because ten is the floor Windows will schedule a
        // timer at, and every action the player has costs a fraction of a
        // millisecond, so nothing above fifty a second was ever the limit.
        //
        // And acceleration is not optional, because without it the rate is
        // beside the point: one percent of volume fifty times a second still
        // takes two seconds to cross the dial. A tap is always exactly one step
        // whatever this does, so there was never anything to protect.

        /// <summary>Play the same track again when it ends instead of stopping.</summary>
        public bool AudioRepeatTrack { get; set; }

        /// <summary>
        /// Jump back this far when resuming from a pause, so picking a track up
        /// again does not drop you into the middle of a word. 0 for none.
        /// </summary>
        public int AudioRewindOnResumeSeconds { get; set; }

        // There is no "carry on where I left off", deliberately. Pressing Enter on
        // a track means play that track, from the start; a player that sometimes
        // begins two minutes in because of something you did an hour ago is one
        // you cannot predict. The rewind above is different, that is resuming
        // from a pause you just made, in the track you are already listening to.

        // ---- Reading ahead ----

        /// <summary>
        /// How much of the file under the cursor to read in the background, so
        /// that pressing Enter does not have to wait for it. 0 turns it off.
        ///
        /// Two megabytes because that is what the measurements said: on a NAS,
        /// half a megabyte made no difference and two took a cold start from
        /// about 1.3 seconds down to about 0.6.
        /// </summary>
        public int AudioPrefetchKilobytes { get; set; } = 2048;

        // Three switches went from here, and the things they switched are all
        // still on:
        //
        // Downloading the track into memory while it plays is what makes a skip
        // on the NAS cost a millisecond instead of half a second. Turning it off
        // was never a preference, it was a way of making skipping slow again.
        //
        // The memory ceiling is a gigabyte, see AudioPlayer.CacheBytes, and it
        // exists for the pathological track rather than the ordinary one, which
        // is tens of megabytes. Nothing accumulates: one track at a time, and
        // starting another releases the last.
        //
        // And reading ahead only from network drives is not a taste either. On a
        // local disk it buys nothing worth the reading and competes with
        // everything else that wants the disk, which is measurable in the wrong
        // direction.

        /// <summary>
        /// How long a track may sit paused before its memory is handed back.
        /// Nothing is unloaded, playing it again reads from the share and starts
        /// downloading afresh. 0 keeps it for ever.
        /// </summary>
        public int AudioReleaseAfterMinutes { get; set; } = 10;

        /// <summary>
        /// Whether Google Drive is put on a drive letter at startup.
        ///
        /// Off by default, and it must stay that way: this application is the
        /// shell handler for every folder on the machine, so it starts afresh
        /// constantly, and signing in to Google on the way in would be a network
        /// round trip nobody asked for.
        /// </summary>
        public bool GoogleDriveEnabled { get; set; }

        /// <summary>The letter to try first. The next free one is used if it is taken.</summary>
        public string GoogleDriveLetter { get; set; } = "G";

        /// <summary>
        /// Folders kept in step with Google Drive by the monitor (File, Google
        /// Drive sync configurator). Empty by default.
        /// </summary>
        public List<DriveSyncPair> DriveSyncPairs { get; set; } = new();

        /// <summary>
        /// A synced folder's drive with less free space than this is said once
        /// (Conner, 3.0.16: Resilio could fill C: while Google's daily limit held
        /// the uploads). Gigabytes; 0 never warns.
        /// </summary>
        public int LowDiskWarningGigabytes { get; set; } = 50;

        /// <summary>
        /// The pairing code a tailnet user other than this PC's owner enters once in the web app. Made on first
        /// run; Preferences, Web app shows it. There is nothing to choose.
        /// </summary>
        public string ConnectCode { get; set; } = "";

        /// <summary>
        /// The media-user-token from music.apple.com (what gamdl reads from
        /// cookies.txt), set in Preferences, Apple Music. A secret; this PC only.
        /// </summary>
        public string AppleMusicUserToken { get; set; } = "";

        /// <summary>
        /// When an Apple Music playlist or album ends, songs like the last one
        /// play on (4.1.4). Off: it stops with "End of the list".
        /// </summary>
        public bool AppleMusicAutoplay { get; set; } = true;

        /// <summary>
        /// The Apple Music song playing when Explorer Native closed comes back
        /// where it was at the next start (Conner, 5.6.0). Off by default.
        /// </summary>
        public bool AppleMusicResumeOnStart { get; set; }

        /// <summary>
        /// The Apple Music song playing at quit, for <see cref="AppleMusicResumeOnStart"/>:
        /// catalogue id, title, artist, album, length in ms and the second it had
        /// reached, separated by tabs. Empty when nothing was playing.
        /// </summary>
        public string AppleMusicResumeSong { get; set; } = "";

        /// <summary>Apple Music's shuffle and repeat ("off", "all", "one"), kept between runs like Apple's own (4.1.6).</summary>
        public bool AppleMusicShuffle { get; set; }
        public string AppleMusicRepeat { get; set; } = "off";

        /// <summary>
        /// The AI image describer (5.2.0, Preferences, AI image describer): an API
        /// key and a chosen model for each provider. Secrets, kept like the rest of
        /// this file (DPAPI); an export carries them, as it does every sign-in.
        /// Anything is accepted here and read at use: a blank key is "not set up".
        /// </summary>
        public string AiClaudeKey { get; set; } = "";
        public string AiClaudeModel { get; set; } = "";
        public string AiGeminiKey { get; set; } = "";
        public string AiGeminiModel { get; set; } = "";
        public string AiOpenAiKey { get; set; } = "";
        public string AiOpenAiModel { get; set; } = "";
        public string AiOpenRouterKey { get; set; } = "";
        public string AiOpenRouterModel { get; set; } = "";

        /// <summary>Which provider describes pictures: Claude, Gemini, OpenAI or OpenRouter; blank is none.</summary>
        public string AiProvider { get; set; } = "";

        /// <summary>Enter on a picture opens the describer (when a provider is set up). Shift+Enter still opens its own app.</summary>
        public bool AiDescribeOnEnter { get; set; } = true;

        /// <summary>The first description is two or three sentences rather than a full one.</summary>
        public bool AiBriefFirst { get; set; }

        /// <summary>The key saved for a provider.</summary>
        internal string AiKeyFor(ExplorerNative.AiProvider provider) => provider switch
        {
            ExplorerNative.AiProvider.Claude => AiClaudeKey,
            ExplorerNative.AiProvider.Gemini => AiGeminiKey,
            ExplorerNative.AiProvider.OpenAI => AiOpenAiKey,
            ExplorerNative.AiProvider.OpenRouter => AiOpenRouterKey,
            _ => "",
        } ?? "";

        internal string AiModelFor(ExplorerNative.AiProvider provider) => provider switch
        {
            ExplorerNative.AiProvider.Claude => AiClaudeModel,
            ExplorerNative.AiProvider.Gemini => AiGeminiModel,
            ExplorerNative.AiProvider.OpenAI => AiOpenAiModel,
            ExplorerNative.AiProvider.OpenRouter => AiOpenRouterModel,
            _ => "",
        } ?? "";

        internal void SetAiKey(ExplorerNative.AiProvider provider, string key)
        {
            switch (provider)
            {
                case ExplorerNative.AiProvider.Claude: AiClaudeKey = key; break;
                case ExplorerNative.AiProvider.Gemini: AiGeminiKey = key; break;
                case ExplorerNative.AiProvider.OpenAI: AiOpenAiKey = key; break;
                case ExplorerNative.AiProvider.OpenRouter: AiOpenRouterKey = key; break;
            }
        }

        internal void SetAiModel(ExplorerNative.AiProvider provider, string model)
        {
            switch (provider)
            {
                case ExplorerNative.AiProvider.Claude: AiClaudeModel = model; break;
                case ExplorerNative.AiProvider.Gemini: AiGeminiModel = model; break;
                case ExplorerNative.AiProvider.OpenAI: AiOpenAiModel = model; break;
                case ExplorerNative.AiProvider.OpenRouter: AiOpenRouterModel = model; break;
            }
        }

        /// <summary>
        /// The provider pictures go to: the chosen one when its key is there,
        /// else the first one set up, else null.
        /// </summary>
        internal ExplorerNative.AiProvider? AiActive()
        {
            if (Enum.TryParse<ExplorerNative.AiProvider>(AiProvider ?? "", ignoreCase: true, out var chosen) &&
                Enum.IsDefined(chosen) && AiKeyFor(chosen).Trim().Length > 0)
                return chosen;
            foreach (var p in ExplorerNative.AiDescriber.All)
                if (AiKeyFor(p).Trim().Length > 0) return p;
            return null;
        }

        /// <summary>
        /// The Explorer Connect web app on https://&lt;this pc&gt;.&lt;tailnet&gt;.ts.net/, through
        /// Tailscale Serve (Preferences, Web app). Off by default.
        /// </summary>
        public bool WebAppEnabled { get; set; }

        /// <summary>
        /// The port the web app's server listens on, on this PC only (Tailscale Serve
        /// points at it). Preferences, Web app. 47810 unless another program needs it.
        /// </summary>
        public int WebAppPort { get; set; } = ConnectServer.Port;

        // ---------- File servers (7.0.0; Preferences: SMB server, FTP server, SFTP server) ----------
        // One folder or drive each, to one user name and password. All off by
        // default, and none starts without a folder, a name and a password.

        /// <summary>Share a folder over SMB, the way Windows and Samba share files.</summary>
        public bool SmbServerEnabled { get; set; }
        /// <summary>The folder or drive shared; the Google Drive letter is fine.</summary>
        public string SmbServerFolder { get; set; } = "";
        /// <summary>Not 445: Windows' own file sharing holds that on every PC.</summary>
        public int SmbServerPort { get; set; } = FileServers.DefaultSmbPort;
        /// <summary>The share's name: \\this-pc\name.</summary>
        public string SmbServerShare { get; set; } = "files";
        public string SmbServerUser { get; set; } = "";
        public string SmbServerPassword { get; set; } = "";
        public bool SmbServerReadOnly { get; set; }

        public bool FtpServerEnabled { get; set; }
        public string FtpServerFolder { get; set; } = "";
        public int FtpServerPort { get; set; } = FileServers.DefaultFtpPort;
        public string FtpServerUser { get; set; } = "";
        public string FtpServerPassword { get; set; } = "";
        public bool FtpServerReadOnly { get; set; }
        /// <summary>Nobody signs in, and no file moves, outside TLS. Off by default: plenty of devices only speak plain FTP.</summary>
        public bool FtpServerEncryptedOnly { get; set; }

        public bool SftpServerEnabled { get; set; }
        public string SftpServerFolder { get; set; } = "";
        public int SftpServerPort { get; set; } = FileServers.DefaultSftpPort;
        public string SftpServerUser { get; set; } = "";
        public string SftpServerPassword { get; set; } = "";
        public bool SftpServerReadOnly { get; set; }

        /// <summary>
        /// This PC's own keys for the encrypted servers, made the first time
        /// one starts and kept, so the programs that connect see the same
        /// server every time: SFTP's host key (PKCS#8) and FTP's certificate
        /// for TLS (PFX), both as Base64.
        /// </summary>
        public string SftpServerHostKey { get; set; } = "";
        public string FtpServerCertificate { get; set; } = "";

        // ---------- What is spoken ----------

        /// <summary>
        /// Only the messages whose spoken-or-not differs from the default, as
        /// "id=1" or "id=0" separated by semicolons.
        ///
        /// A hundred and fifty entries written out in full would be a settings
        /// file nobody could read, and a migration every time one was added. An
        /// id that no longer exists is dropped on load, so a removed message
        /// leaves nothing behind.
        ///
        /// Renamed from NotificationOverrides, and deliberately: the numbers in
        /// it used to be a three-bit set of channels and are now one bit. Under
        /// the old name a saved 1 meant "status bar, silent" and would be read
        /// here as "speak", which is the one migration that cannot be got right
        /// by guessing. A new name means an old file's value is simply not
        /// found, and every message goes back to its default, which for the
        /// vast majority is the value it had anyway.
        /// </summary>
        public string SpeechOverrides { get; set; } = "";

        /// <summary>
        /// The messages that also show a Windows notification, by id, separated
        /// by ";" (Preferences, Notifications). Empty by default: every one is off
        /// until it is turned on. See WindowsToasts.
        /// </summary>
        public string WindowsNotifications { get; set; } = "";

        // ---- What it says ----
        //
        // Whether the player speaks is decided per message in "Choose what is
        // spoken" (the Playing audio, Volume and Position categories). See
        // CarryRetiredSpeechSwitches for the switches that used to be here.

        /// <summary>
        /// Name the track by its Title tag rather than its file name. Read on a
        /// worker, so a file with no tags or a slow share costs nothing.
        /// </summary>
        public bool AudioAnnounceUsesTitleTag { get; set; }

        // ---- State ----

        /// <summary>
        /// The last track played. Not to resume it, nothing resumes, but to
        /// warm Media Foundation at startup, which is a per-process cost paid
        /// against whichever file happens to be handy.
        /// </summary>
        public string AudioLastPath { get; set; } = "";

        /// <summary>
        /// The file playing when Explorer Native closed carries on from the same
        /// place at the next start (Conner, 5.6.0). Off by default.
        /// </summary>
        public bool AudioResumeOnStart { get; set; }

        /// <summary>The file playing at quit and the second it had reached, for <see cref="AudioResumeOnStart"/>. Empty when nothing was.</summary>
        public string AudioResumePath { get; set; } = "";
        public int AudioResumeSeconds { get; set; }

        /// <summary>The last quit was an update or a restart, so what was playing comes back even with the resume settings off.</summary>
        public bool ResumeAfterRestart { get; set; }

        /// <summary>
        /// When that quit was (UTC ticks; 0 from 5.6, which wrote none). The
        /// app can also be closed that way and not started again for days, and
        /// a song starting by itself then is nobody's wish: good for ten minutes.
        /// </summary>
        public long ResumeAfterRestartAt { get; set; }

        internal static readonly TimeSpan ResumeAfterRestartFor = TimeSpan.FromMinutes(10);

        /// <summary>Whether the last quit's "come back playing" still stands at <paramref name="nowUtc"/>.</summary>
        internal bool ResumeAfterRestartStands(DateTime nowUtc)
        {
            if (!ResumeAfterRestart) return false;
            if (ResumeAfterRestartAt <= 0 || ResumeAfterRestartAt > DateTime.MaxValue.Ticks) return ResumeAfterRestartAt == 0;
            var age = nowUtc - new DateTime(ResumeAfterRestartAt, DateTimeKind.Utc);
            return age > TimeSpan.FromMinutes(-1) && age < ResumeAfterRestartFor;
        }

        // Shortcuts are stored as text, "Ctrl+Alt+P", so settings.json stays
        // something a person can read and edit. See Shortcut.Parse; anything it
        // does not understand is simply not registered.
        //
        // Ctrl+Alt is the pattern because the window's own hotkey is Ctrl+Alt+E,
        // so the whole application is reachable with one hand shape.
        //
        // Letters, not arrows. Ctrl+Alt with the four arrow keys is NVDA's table
        // navigation, and NVDA's keyboard hook sits above RegisterHotKey, so
        // those registrations succeed, report no conflict, and then never fire.
        // Up, Down, Back and Forward are what the letters stand for.
        public string AudioPlayPauseShortcut { get; set; } = "";
        public string AudioStopShortcut { get; set; } = "";
        public string AudioVolumeUpShortcut { get; set; } = "";
        public string AudioVolumeDownShortcut { get; set; } = "";
        public string AudioMuteShortcut { get; set; } = "";
        public string AudioSeekBackwardShortcut { get; set; } = "";
        public string AudioSeekForwardShortcut { get; set; } = "";
        public string AudioWhatIsPlayingShortcut { get; set; } = "";

        // One number each, on the digits: how far in, how far to go, how long.
        public string AudioSayElapsedShortcut { get; set; } = "";
        public string AudioSayRemainingShortcut { get; set; } = "";
        public string AudioSayTotalShortcut { get; set; } = "";

        /// <summary>Opens the speed list. The speed keys above are the quick way.</summary>
        public string AudioSpeedDialogShortcut { get; set; } = "";

        /// <summary>Opens the output device list.</summary>
        public string AudioDeviceDialogShortcut { get; set; } = "";

        /// <summary>
        /// Which device to play through, as the endpoint id Windows gives it.
        ///
        /// Empty means follow the system default, which is the right default and
        /// not the same as naming whichever device is default today: plugging in
        /// headphones should move the music, and it only does if this is empty.
        /// An id belonging to something that is no longer plugged in falls back
        /// to the default rather than refusing to play.
        /// </summary>
        public string AudioOutputDeviceId { get; set; } = "";

        // The second rank, on the same letters with Shift added, so the long
        // skip sits under the finger already doing the short one.
        public string AudioSeekBackwardLongShortcut { get; set; } = "";
        public string AudioSeekForwardLongShortcut { get; set; } = "";
        public string AudioSpeedUpShortcut { get; set; } = "";
        public string AudioSpeedDownShortcut { get; set; } = "";
        public string AudioRestartTrackShortcut { get; set; } = "";
        // No key by default: chosen in Preferences, Shortcuts (Conner, 4.1.2).
        public string AudioNextTrackShortcut { get; set; } = "";
        public string AudioPreviousTrackShortcut { get; set; } = "";
        public string AudioRepeatShortcut { get; set; } = "";
        // Apple Music's shuffle and Up next (4.1.6): no key until one is chosen.
        public string AudioShuffleShortcut { get; set; } = "";
        public string AudioUpNextShortcut { get; set; } = "";
        // Apple Music lyrics (5.1.0): no key until one is chosen.
        public string AudioLyricsShortcut { get; set; } = "";

        /// <summary>
        /// Audio actions whose shortcut works only while one of this application's
        /// windows is in front, as action names separated by semicolons:
        /// "PlayPause;VolumeUp". Empty means every shortcut is global, which is
        /// what they all were before the choice existed.
        /// </summary>
        public string AudioLocalShortcuts { get; set; } = "";

        /// <summary>
        /// Google Drive's trash, as a Trash folder on the letter beside My Drive
        /// and Shared drives, where things can be restored or deleted for good.
        /// Off: no Trash folder at all.
        /// </summary>
        public bool ShowDriveTrash { get; set; } = true;

        // ---------- Startup ----------
        public bool StartWithWindows { get; set; } = true;
        public bool StartMinimised { get; set; } = false;

        // ---------- Updates ----------
        /// <summary>
        /// Checks GitHub every 10 hours and installs a newer release by itself
        /// (Conner, 7.4.0: on by default). Never while a file operation runs: it
        /// waits until they are done.
        /// </summary>
        public bool AutoUpdate { get; set; } = true;

        /// <summary>When the automatic update last asked GitHub, in UTC ticks.</summary>
        public long AutoUpdateCheckedAt { get; set; }

        // ---------- Shell integration ----------
        /// <summary>"Open in Explorer Native" on folders and drives.</summary>
        public bool RegisterContextMenu { get; set; } = false;

        /// <summary>
        /// When the command line last gave folders to this application, in UTC
        /// ticks. A running copy that queued a release while this file could not
        /// be read lets a later takeover stand; the file's own date cannot tell
        /// that apart from any other write.
        /// </summary>
        public long FoldersTakenAt { get; set; }

        /// <summary>
        /// Take over opening folders from File Explorer: double-clicking a folder,
        /// opening a drive, and Win+E all come here instead.
        ///
        /// Off by default, and deliberately so, it changes how the whole desktop
        /// behaves, which is not something an app should assume on first run.
        /// </summary>
        public bool SetAsDefaultFileExplorer { get; set; } = false;
        /// <summary>
        /// Where the exe was when we last wrote the registry. The app is meant to
        /// be portable, so if it has since been moved the stale paths are rewritten
        /// on next launch rather than pointing at a file that is no longer there.
        /// </summary>
        public string RegisteredExePath { get; set; } = "";

        // ---------- State (persisted, not user-editable in the dialog) ----------
        public string StartPath { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        public string LastFolder { get; set; } = "";
        public string LastFolderTab2 { get; set; } = "";
        /// <summary>Which tab was in front, and what was focused in each, restored on restart.</summary>
        public int ActiveTab { get; set; }
        public string FocusedPathTab1 { get; set; } = "";
        public string FocusedPathTab2 { get; set; } = "";
        public int WindowX { get; set; } = -1;
        public int WindowY { get; set; } = -1;
        public int WindowWidth { get; set; } = 900;
        public int WindowHeight { get; set; } = 600;

        /// <summary>
        /// Folder passed on the command line (the shell verb supplies one).
        /// Deliberately not persisted: a one-off launch target must never
        /// rewrite the user's saved preferences.
        /// </summary>
        [JsonIgnore]
        public string? InitialFolderOverride { get; set; }

        /// <summary>
        /// Overrides where settings are read and written.
        ///
        /// Exists for the self-test, which exercises loading, clamping and
        /// migration against real files. Without it those tests ran against the
        /// user's own settings.json, backing it up and restoring it afterwards,
        /// which is fine right up until the application is running at the same
        /// time and writes its own copy over the top. That is not a risk worth
        /// taking with somebody's configuration to test a code path.
        /// </summary>
        [JsonIgnore]
        public static string? OverrideAppDataDir { get; set; }

        [JsonIgnore]
        public static string AppDataDir =>
            OverrideAppDataDir ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ExplorerNative");

        [JsonIgnore]
        private static string SettingsPath => Path.Combine(AppDataDir, "settings.json");


        /// <summary>
        /// What a newer build wrote that this one has no property for.
        ///
        /// Kept only when the file came from a newer build, and written back out
        /// with everything else: going back a version and forward again used to
        /// cost every setting the newer build had added, because the older one
        /// saved the file without them. From an older or the same build the
        /// unknowns are settings that were removed, and those are dropped, the
        /// next save writing the file without them is how a removal is finished.
        /// </summary>
        [JsonExtensionData]
        public System.Collections.Generic.Dictionary<string, JsonElement>? UnknownSettings { get; set; }

        /// <summary>
        /// Set when the file on disk could not be read at all, so the first save
        /// keeps a copy before writing over it. See <see cref="Load"/>.
        /// </summary>
        [JsonIgnore]
        private bool _unreadableOnDisk;

        /// <summary>
        /// The file was there and could not be opened, held by another program
        /// so these are the defaults standing in for settings nobody has seen.
        /// Nothing is reconciled against them, and they are not saved over it.
        /// </summary>
        [JsonIgnore]
        public bool UnreadableOnDisk => _unreadableOnDisk;

        /// <summary>
        /// What the serialiser knows about this class, worked out when the
        /// project is built rather than by reflection when the file is read.
        ///
        /// Reflection gave the same answer and cost 33 to 36 milliseconds on
        /// every start, measured: building the metadata for a hundred and twenty
        /// properties was the largest single piece of work between the process
        /// starting and the window appearing. Anything the generated context does
        /// not list still falls back to reflection, so nothing can fail to read
        /// for want of an entry here.
        /// </summary>
        private static readonly System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver Metadata =
            System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.Combine(
                SettingsJson.Default,
                new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver());

        /// <summary>
        /// The serialiser's own defaults, for the copies and comparisons that never
        /// reach the file.
        /// </summary>
        internal static readonly JsonSerializerOptions PlainFormat = new()
        {
            TypeInfoResolver = Metadata,
        };

        /// <summary>
        /// How the file is written.
        ///
        /// The relaxed encoder is what keeps it readable. The default one escapes
        /// every character that could mean something in a web page, so
        /// "Ctrl+Alt+P" was written to the file as Ctrl+Alt+P, and a
        /// window title or path with an accent came out escaped too. The name says
        /// "unsafe" because it is unsafe to drop into HTML or a script; this is a
        /// settings file on disk, read only by the deserialiser above.
        /// </summary>
        internal static readonly JsonSerializerOptions JsonFormat = new()
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            TypeInfoResolver = Metadata,
        };

        /// <summary>
        /// How the file is read: forgiving of what a person editing it by hand
        /// leaves behind. A trailing comma or a comment is not a reason to lose
        /// every preference in the file.
        /// </summary>
        internal static readonly JsonSerializerOptions ReadFormat = new()
        {
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            TypeInfoResolver = Metadata,
        };

        private static readonly JsonDocumentOptions ReadDocument = new()
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        };

        /// <summary>
        /// The settings on disk, or the defaults, and never the defaults for a
        /// file that is merely damaged.
        ///
        /// It used to be all or nothing: one value of the wrong type, one stray
        /// comma, and the whole file was thrown away for defaults, which the next
        /// save then wrote over the original. So a value that will not read is
        /// dropped on its own and the rest kept; a file that will not parse at all
        /// is copied aside before anything can overwrite it; and a file that could
        /// not be *opened*, another process swapping it in at that instant, is
        /// tried again rather than read as missing.
        /// </summary>
        public static Settings Load() => Load(out _);

        /// <param name="failed">
        /// A file was there and nothing usable came out of it, so what came back
        /// is the defaults standing in for it.
        /// </param>
        public static Settings Load(out bool failed) => Load(out failed, out _);

        /// <param name="undecryptable">
        /// The file was there and would not decrypt. Not <paramref name="failed"/>,
        /// because the next save is allowed to replace it; but what came back is
        /// still defaults standing in for a file nobody could read.
        /// </param>
        private static Settings Load(out bool failed, out bool undecryptable)
        {
            failed = false;
            undecryptable = false;
            string? json = null;
            bool present = false;
            bool wasPlain = false;

            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (!File.Exists(SettingsPath)) break;
                    present = true;

                    // Shared for delete as well, so a save in another process can
                    // still swap its file in while this one is reading.
                    using var stream = new FileStream(SettingsPath, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    using var buffer = new MemoryStream();
                    stream.CopyTo(buffer);
                    // Encrypted for this Windows account; see ProtectedFile.
                    var bytes = buffer.ToArray();
                    json = ProtectedFile.Decode(bytes);
                    wasPlain = !ProtectedFile.IsProtected(bytes);
                    break;
                }
                catch (FileNotFoundException) { present = false; break; }
                // Encrypted for another Windows account, or the blob is damaged.
                // Retrying cannot help, so it is damage, not a locked file: a
                // copy is kept and the next save is allowed to replace it.
                // Treated as locked, it was never saved over again.
                catch (System.Security.Cryptography.CryptographicException)
                {
                    KeepCopy("undecryptable");
                    present = false;
                    undecryptable = true;
                    break;
                }
                catch (IOException) { System.Threading.Thread.Sleep(20 * (attempt + 1)); }
                catch (UnauthorizedAccessException) { System.Threading.Thread.Sleep(20 * (attempt + 1)); }
            }

            if (json == null)
            {
                var fresh = new Settings();
                // There, and unreadable after every attempt: keep it safe from the
                // first save rather than overwrite something we never saw.
                fresh._unreadableOnDisk = present;
                failed = present;
                return fresh;
            }

            RememberDisk(json);

            Settings? loaded;
            try
            {
                loaded = JsonSerializer.Deserialize<Settings>(json, ReadFormat);

                // Left in the clear by an older build, the one an update
                // replaced saves on its way out. Encrypted now, same content.
                if (wasPlain && loaded != null)
                {
                    var temp = $"{SettingsPath}.{Environment.ProcessId}.enc.tmp";
                    try
                    {
                        ProtectedFile.WriteAllText(temp, json, durable: true);
                        File.Move(temp, SettingsPath, overwrite: true);
                    }
                    catch (Exception ex) { Diag.Note(ex); }
                    // Gone after a successful move; after a failed one (the file
                    // held at that moment) it stayed in AppData for good.
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                }
            }
            catch (Exception)
            {
                loaded = Salvage(json);
                if (loaded != null) KeepCopy("damaged");
            }

            if (loaded == null)
            {
                KeepCopy("unreadable");
                failed = true;
                return new Settings();
            }

            try { return loaded.Validated(); }
            catch
            {
                // Nothing in Validated is expected to throw; if something does, the
                // file is still kept rather than silently replaced.
                KeepCopy("unreadable");
                failed = true;
                return new Settings();
            }
        }

        /// <summary>
        /// Reads a file whose whole-file read failed, one property at a time,
        /// leaving out any that will not read. Null when it is not a JSON object
        /// at all.
        /// </summary>
        private static Settings? Salvage(string json)
        {
            try
            {
                using var document = JsonDocument.Parse(json, ReadDocument);
                if (document.RootElement.ValueKind != JsonValueKind.Object) return null;

                var kept = new System.Collections.Generic.List<JsonProperty>();
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    try
                    {
                        var one = "{" + JsonSerializer.Serialize(property.Name) + ":" +
                                  property.Value.GetRawText() + "}";
                        JsonSerializer.Deserialize<Settings>(one, ReadFormat);
                        kept.Add(property);
                    }
                    catch
                    {
                        // This value is the problem; the rest are not.
                    }
                }

                var buffer = new System.Text.StringBuilder("{");
                for (int i = 0; i < kept.Count; i++)
                {
                    if (i > 0) buffer.Append(',');
                    buffer.Append(JsonSerializer.Serialize(kept[i].Name)).Append(':')
                          .Append(kept[i].Value.GetRawText());
                }
                buffer.Append('}');

                return JsonSerializer.Deserialize<Settings>(buffer.ToString(), ReadFormat);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Copies the settings file aside, once per kind of problem, so a person
        /// can see what they had. A copy, not a move: the original stays where it
        /// is until a save that has something better to put there.
        /// </summary>
        private static void KeepCopy(string why)
        {
            try
            {
                var copy = $"{SettingsPath}.{why}-{DateTime.Now:yyyyMMdd-HHmmss}";
                if (!File.Exists(copy)) File.Copy(SettingsPath, copy);
            }
            catch (Exception ex)
            {
                // Nothing more can be done from here, and starting matters more.
                Diag.Note(ex);
            }
        }

        /// <summary>
        /// Brings a settings file written by an older build up to date.
        ///
        /// Only defaults that were *wrong* are forced, and each one is forced
        /// once. Anything the user has deliberately set since is left alone,
        /// because the version stamp records that the correction already
        /// happened.
        /// </summary>
        /// <summary>
        /// Brings an older file up to this version without changing anything in
        /// it. An update never reverts, changes or alters a setting the file
        /// already has; see the rule inside.
        /// </summary>
        private void Migrate()
        {
            if (SettingsVersion >= CurrentSettingsVersion)
            {
                // From this build, the unknowns are removed settings; from a newer
                // one they are its settings, and are kept for it.
                if (SettingsVersion == CurrentSettingsVersion) UnknownSettings = null;
                return;
            }

            // An older file: anything unrecognised is a setting since removed.
            // The retired speech switches are read out of it first, so what the
            // person heard is what they keep hearing.
            CarryRetiredSpeechSwitches(UnknownSettings);
            UnknownSettings = null;

            // THE RULE (2026-10-05, at Conner's request): an update never
            // changes a setting the file already has. It may only bring in a
            // setting that is new, at its default, which happens by itself: a
            // property the file does not mention keeps the default it was
            // constructed with. So nothing here forces, resets, rewrites or
            // appends to a value. The steps that used to (moving old shortcut
            // defaults, switching announcements off, adding formats to the
            // list) are gone for that reason, not because they were wrong once.
            //
            // Validated may still repair a value that is really broken:
            // missing, blank, out of any range a version ever allowed, or not a
            // valid choice. A range is never narrowed in a way that changes a
            // value an earlier version accepted.

            SettingsVersion = CurrentSettingsVersion;
        }

        /// <summary>
        /// The tick boxes that used to sit in front of "Choose what is spoken",
        /// and the messages each one silenced while it was unticked.
        ///
        /// A message spoke only when its box and its own choice in the list both
        /// said so. Unticked boxes become "off" on the messages they silenced; a
        /// ticked box changed nothing, so it carries nothing. The one exception
        /// is SpeakOnOpen, which gated a message that had no entry in the list.
        /// </summary>
        private static readonly (string Name, string[] Ids)[] RetiredSpeechSwitches =
        {
            ("SpeakTabSwitch", new[] { "nav.tab" }),
            ("SpeakErrors", new[] { "error.generic" }),
            ("SpeakProgress", new[] { "transfer.progress" }),
            ("AudioAnnounceStart", new[] { "audio.play" }),
            ("AudioAnnounceTrackEnd", new[] { "audio.ended" }),
            ("AudioAnnounceTransport", new[]
            {
                "audio.pause", "audio.resume", "audio.stop", "volume.muted", "volume.unmuted",
                "audio.speed.up", "audio.speed.down", "audio.speed.normal", "audio.speed.limit",
                "audio.repeat.on", "audio.repeat.off",
            }),
            ("AudioAnnounceVolume", new[]
            {
                "volume.up", "volume.down", "volume.max", "volume.min", "volume.gain", "volume.unmuted.auto",
            }),
            ("AudioAnnounceSeek", new[]
            {
                "seek.forward", "seek.back", "seek.forward.long", "seek.back.long",
                "seek.start", "seek.end", "seek.wrapped", "audio.restart",
            }),
        };

        /// <summary>
        /// The categories whose messages "Announce operations" silenced. Not
        /// Drive's: the sync and upload messages went through the tray, which
        /// never looked at that box.
        /// </summary>
        private static readonly string[] OperationCategories =
        {
            Notifications.FileOperations, Notifications.Navigation, Notifications.Clipboard,
            Notifications.Searching,
        };

        /// <summary>A failure stays spoken whatever an old box said (see What is spoken in CLAUDE.md).</summary>
        private static bool IsFailure(string id) =>
            id.Contains("fail", StringComparison.Ordinal) || id.Contains("denied", StringComparison.Ordinal) ||
            id.Contains("refused", StringComparison.Ordinal) || id.Contains("error", StringComparison.Ordinal);

        private void CarryRetiredSpeechSwitches(Dictionary<string, JsonElement>? old)
        {
            if (old == null || old.Count == 0) return;

            var overrides = Notifications.ParseOverrides(SpeechOverrides);
            bool changed = false;

            bool Is(string name, JsonValueKind kind) =>
                old.TryGetValue(name, out var value) && value.ValueKind == kind;

            void Silence(string id)
            {
                if (Notifications.ById(id) is not { } info) return;
                var now = overrides.TryGetValue(id, out var chosen) ? chosen : info.Default;
                if (now != NotificationChannel.Speech) return;
                overrides[id] = NotificationChannel.None;
                changed = true;
            }

            foreach (var (name, ids) in RetiredSpeechSwitches)
                if (Is(name, JsonValueKind.False))
                    foreach (var id in ids) Silence(id);

            // Progress was never one of the operations, whatever its category.
            bool operationsOff = Is("SpeakOperations", JsonValueKind.False);
            if (operationsOff)
                foreach (var info in Notifications.All)
                    if (info.Id != "transfer.progress" && !IsFailure(info.Id) &&
                        Array.IndexOf(OperationCategories, info.Category) >= 0)
                        Silence(info.Id);

            // Opening was an operation too: with operations off it never spoke.
            if (Is("SpeakOnOpen", JsonValueKind.True) && !operationsOff)
            {
                overrides["file.opening"] = NotificationChannel.Speech;
                changed = true;
            }

            // Keeping the ids this build has no message for, as Preferences does:
            // a newer build's choices survive the trip through this one.
            if (changed) SpeechOverrides = Notifications.FormatOverridesKeeping(overrides, SpeechOverrides);
        }

        /// <summary>
        /// Every string the file could have made null, put back to empty.
        ///
        /// These properties are declared as <c>string</c>, not <c>string?</c>, so
        /// every line of code that reads one is written against a value that is
        /// never null, and `"AudioPlayPauseShortcut": null` in settings.json
        /// makes it null anyway, because that is what the file says and the
        /// deserialiser has no opinion about nullable annotations.
        ///
        /// Most consumers turn out to survive it by luck rather than by design.
        /// One does not: <see cref="Migrate"/> calls <c>AudioExtensions.TrimEnd</c>,
        /// which throws, and <see cref="Load"/> catches everything and returns a
        /// default Settings, so a single null in the file silently threw away
        /// every preference in it, and the next save wrote the defaults back over
        /// the original. Nothing was reported, because from the outside it is just
        /// an application that came up with its settings reset.
        ///
        /// So this runs *before* Migrate, and it is by reflection rather than as a
        /// list of names for the same reason the round-trip test is: a string
        /// setting added next year is covered without anybody remembering. The
        /// nullability annotation is the rule, a property really declared
        /// <c>string?</c> is meant to be null and is left alone.
        /// </summary>
        private static readonly System.Reflection.PropertyInfo[] NonNullableStrings =
            FindNonNullableStrings();

        private static System.Reflection.PropertyInfo[] FindNonNullableStrings()
        {
            var context = new System.Reflection.NullabilityInfoContext();
            var found = new System.Collections.Generic.List<System.Reflection.PropertyInfo>();

            foreach (var property in typeof(Settings).GetProperties(
                         System.Reflection.BindingFlags.Public |
                         System.Reflection.BindingFlags.Instance))
            {
                if (property.PropertyType != typeof(string)) continue;
                if (!property.CanRead || !property.CanWrite) continue;

                try
                {
                    if (context.Create(property).WriteState !=
                        System.Reflection.NullabilityState.Nullable)
                        found.Add(property);
                }
                catch
                {
                    // No annotation to read is not a reason to skip the property;
                    // an unexpected null is the thing being defended against.
                    found.Add(property);
                }
            }

            return found.ToArray();
        }

        private void NoNullStrings()
        {
            foreach (var property in NonNullableStrings)
                if (property.GetValue(this) == null) property.SetValue(this, "");
        }

        /// <summary>Clamps anything that could wedge the UI if hand-edited to nonsense.</summary>
        internal Settings Validated()
        {
            // Before Migrate, which reads several of these and would throw on a
            // null, taking the whole settings file with it. See NoNullStrings.
            NoNullStrings();
            DriveSyncPairs ??= new();
            DriveSyncPairs.RemoveAll(p => p == null);
            FolderSorts ??= new();
            FavouriteFolders = Favourites.Clean(FavouriteFolders);

            Migrate();

            FontSize = Math.Clamp(FontSize, 7, 24);
            if (WebAppPort < ConnectServer.LowestPort || WebAppPort > ConnectServer.HighestPort) WebAppPort = ConnectServer.Port;
            if (!FileServers.IsPort(SmbServerPort)) SmbServerPort = FileServers.DefaultSmbPort;
            if (!FileServers.IsPort(FtpServerPort)) FtpServerPort = FileServers.DefaultFtpPort;
            if (!FileServers.IsPort(SftpServerPort)) SftpServerPort = FileServers.DefaultSftpPort;

            // A date in the future would outrank every release for good.
            FoldersTakenAt = Math.Clamp(FoldersTakenAt, 0, DateTime.UtcNow.Ticks);
            // A date in the future would hold automatic updates back for good.
            AutoUpdateCheckedAt = Math.Clamp(AutoUpdateCheckedAt, 0, DateTime.UtcNow.Ticks);
            if (!Enum.IsDefined(FolderSizes)) FolderSizes = FolderSizeMode.OnDemand;

            // Used as a list index by the Compress dialog, which threw on a
            // number from a hand-edited file before its guard was reached.
            if (!Enum.IsDefined(ArchiveCompression)) ArchiveCompression = ArchiveLevel.Balanced;
            CopyBufferKilobytes = Math.Clamp(CopyBufferKilobytes, 4, 16384);
            FolderSizeTimeoutSeconds = Math.Clamp(FolderSizeTimeoutSeconds, 1, 600);
            LowDiskWarningGigabytes = Math.Clamp(LowDiskWarningGigabytes, 0, 100_000);
            // Below about a tenth of a second no two keystrokes would ever join up;
            // above a few seconds a forgotten letter is still waiting to ambush the
            // next one.
            TypeAheadMilliseconds = Math.Clamp(TypeAheadMilliseconds, 100, 3000);
            WindowWidth = Math.Clamp(WindowWidth, 400, 10000);
            WindowHeight = Math.Clamp(WindowHeight, 300, 10000);
            ActiveTab = Math.Clamp(ActiveTab, 0, 1);

            AudioVolumePercent = Math.Clamp(AudioVolumePercent, 0, AudioPlayer.LoudestPercent);

            // GoogleDriveLetter is deliberately left alone, like the shortcuts.
            // Validating strings here breaks the round-trip guarantee the whole
            // settings file rests on, a value written must come back, and
            // GoogleDrive.PreferredLetter already falls back to G for anything it
            // cannot use. Rubbish costs a different letter, not a failure.
            AudioSeekSeconds = Math.Clamp(AudioSeekSeconds, 1, 300);
            AudioLongSeekSeconds = Math.Clamp(AudioLongSeekSeconds, 1, 3600);

            // Below a quarter speed nothing is intelligible and Media Foundation
            // stops resampling; above four times it is chipmunks.
            AudioPlaybackRatePercent = Math.Clamp(AudioPlaybackRatePercent, 25, 400);

            // The limiter's three shapes. Each bound is the point past which the
            // setting stops describing the thing it is named after: a ceiling of
            // nothing is silence, an attack under fifty microseconds follows the
            // waveform rather than its outline, and a release of five seconds is
            // not a release, it is a fader somebody left alone.
            AudioLimiterCeilingPercent = Math.Clamp(AudioLimiterCeilingPercent, 10, 100);
            AudioLimiterAttackMicroseconds = Math.Clamp(AudioLimiterAttackMicroseconds, 50, 100_000);
            AudioLimiterReleaseMilliseconds = Math.Clamp(AudioLimiterReleaseMilliseconds, 5, 5000);

            // The equaliser, out of a file people are invited to edit. A missing
            // or short list is filled in flat rather than rejected, half a curve
            // is still a curve, and a longer one is cut, because a twenty-first
            // band would be a setting for a slider that does not exist.
            var bands = new int[Equaliser.BandCount];
            for (int b = 0; b < bands.Length; b++)
                bands[b] = AudioEqualiserBands != null && b < AudioEqualiserBands.Length
                    ? Math.Clamp(AudioEqualiserBands[b],
                        -Equaliser.MaximumDecibels, Equaliser.MaximumDecibels)
                    : 0;
            AudioEqualiserBands = bands;

            // The ambience isolator, through the same bounds the engine keeps.
            AmbienceSettings.From(this).WriteTo(this);

            // Silence reduction. Each bound is the point past which the
            // number stops describing the thing it is named after, a threshold
            // above minus three is the whole recording, and a gap shorter than
            // twenty milliseconds is not a gap, it is a waveform crossing zero.
            // The far ends are deliberately absurd rather than safe; see
            // SilenceReduction, which is where the range is argued.
            AudioSilenceThresholdDecibels = Math.Clamp(AudioSilenceThresholdDecibels,
                SilenceReduction.LowestThresholdDecibels,
                SilenceReduction.HighestThresholdDecibels);
            AudioSilenceMinimumMilliseconds = Math.Clamp(AudioSilenceMinimumMilliseconds,
                SilenceReduction.ShortestMinimumMilliseconds,
                SilenceReduction.LongestMinimumMilliseconds);
            AudioSilenceLeaveMilliseconds = Math.Clamp(AudioSilenceLeaveMilliseconds,
                0, SilenceReduction.LongestLeaveMilliseconds);
            AudioSilenceFadeOutMilliseconds = Math.Clamp(AudioSilenceFadeOutMilliseconds,
                0, SilenceReduction.LongestFadeMilliseconds);
            AudioSilenceFadeInMilliseconds = Math.Clamp(AudioSilenceFadeInMilliseconds,
                0, SilenceReduction.LongestFadeMilliseconds);

            // Two octaves each way, which is what the resampler will do without
            // turning the recording into a sound effect.
            AudioPitchSemitones = Math.Clamp(AudioPitchSemitones,
                AudioPlayer.LowestSemitones, AudioPlayer.HighestSemitones);

            // Ten seconds of fade is already absurd; it is the point at which a
            // hand-edited value stops being a fade and starts being a fault.
            AudioFadeInMilliseconds = Math.Clamp(AudioFadeInMilliseconds, 0, 10000);
            AudioFadeOutMilliseconds = Math.Clamp(AudioFadeOutMilliseconds, 0, 10000);
            AudioRewindOnResumeSeconds = Math.Clamp(AudioRewindOnResumeSeconds, 0, 30);
            // A place in a file: thirty days in is past any recording.
            AudioResumeSeconds = Math.Clamp(AudioResumeSeconds, 0, 30 * 24 * 3600);

            // Zero is "do not read ahead"; the ceiling is one gigabyte,
            // past which this stops being a read-ahead and starts being a copy.
            AudioPrefetchKilobytes = Math.Clamp(AudioPrefetchKilobytes, 0, 1048576);

            AudioReleaseAfterMinutes = Math.Clamp(AudioReleaseAfterMinutes, 0, 1440);

            // An empty list would mean the player never takes anything, which is
            // what the "enable" tick box is for; emptying the box means "the ones
            // you shipped with".
            if (string.IsNullOrWhiteSpace(AudioExtensions)) AudioExtensions = AudioFiles.DefaultExtensions;

            // The shortcut strings are deliberately not touched. They are parsed
            // where they are used, and an unparseable one costs a shortcut rather
            // than being rewritten into something the user did not ask for.

            // A blank title leaves a window with no name, which is a window a
            // screen reader cannot announce and Alt+Tab cannot label.
            WindowTitle = WindowTitle?.Trim() ?? "";
            if (WindowTitle.Length > 120) WindowTitle = CutAtCharacter(WindowTitle, 120).TrimEnd();
            if (WindowTitle.Length == 0) WindowTitle = DefaultWindowTitle;

            return this;
        }

        /// <summary>
        /// Writes the file, and says whether it managed to.
        ///
        /// It returned void and swallowed the exception, which meant the window
        /// announced "Preferences saved" whether or not anything had been
        /// written, an announcement that could simply be false, which is worse
        /// than none at all. Callers that really do not care still ignore the
        /// result; the one that tells somebody it worked now checks.
        /// </summary>
        public bool Save()
        {
            try
            {
                Directory.CreateDirectory(AppDataDir);

                // Stamped on the way out, so a file this build wrote is never
                // migrated again on the next load. Never *lowered*: a file a newer
                // build wrote, saved by this one, would otherwise run that build's
                // migrations a second time when it came back, undoing whatever
                // somebody had set since.
                SettingsVersion = Math.Max(SettingsVersion, CurrentSettingsVersion);

                var json = JsonSerializer.Serialize(this, JsonFormat);

                // A file that could not be opened is somebody's settings, not
                // damage: written over, a folder launch while a backup tool held
                // the file replaced every preference with the defaults. Left
                // alone while it is still there; the running copy reads it again
                // once it can.
                if (_unreadableOnDisk)
                {
                    if (File.Exists(SettingsPath)) return false;
                    _unreadableOnDisk = false;
                }

                // Written beside the target and swapped in, so a crash or a
                // power cut mid-write cannot leave a half-file that silently
                // resets every preference on next launch.
                // Named per process. One shared ".tmp" is two processes writing
                // the same file: --register-default runs outside the
                // single-instance lock, so its save can interleave with the
                // running copy's save-on-exit, and the first Move publishes the
                // other's half-written buffer. Load catches the broken JSON and
                // hands back defaults, which is every preference silently reset.
                var temp = $"{SettingsPath}.{Environment.ProcessId}.tmp";
                try
                {
                    // On the disk before the swap: a rename can reach the disk ahead of the
                    // bytes, and a power cut between them leaves an empty settings file.
                    ProtectedFile.WriteAllText(temp, json, durable: true);

                    // The swap is refused while another process has the file open
                    // without delete sharing, a reader in the moment of reading,
                    // so it is tried a few times before being called a failure.
                    for (int attempt = 0; ; attempt++)
                    {
                        try
                        {
                            if (!ReplaceWhileRead(temp, SettingsPath))
                                File.Move(temp, SettingsPath, overwrite: true);
                            RememberDisk(json);
                            return true;
                        }
                        catch (Exception ex) when (attempt < 5 &&
                                                   ex is IOException or UnauthorizedAccessException)
                        {
                            System.Threading.Thread.Sleep(25 * (attempt + 1));
                        }
                    }
                }
                finally
                {
                    // Gone after a successful move; after a failed one it is a
                    // stray file in AppData for ever.
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                }
            }
            catch
            {
                // Losing a settings write is not worth crashing over, but it is
                // worth saying so, the caller announces success otherwise.
                return false;
            }
        }

        /// <summary>
        /// Makes a pairing code if there is none, and says whether it did.
        ///
        /// Never while the file could not be read: these are defaults standing in
        /// for it, so the code is the file's and nobody has seen it yet. A code
        /// made then was carried over the real one when the file opened (11112222
        /// on disk and 99998888 made at startup gave 99998888), and every browser
        /// paired with the old code was asked for a new one. With no code at all
        /// the web app simply asks everybody but the owner, until the file opens.
        /// </summary>
        public bool EnsureConnectCode()
        {
            if (_unreadableOnDisk || !string.IsNullOrEmpty(ConnectCode)) return false;
            ConnectCode = ConnectServer.NewCode();
            return true;
        }

        // ---------- Export and import (Preferences, File menu) ----------

        /// <summary>The first property of an export, so an import can tell one from any other JSON file.</summary>
        internal const string ExportMarker = "ExplorerNativeSettingsExport";

        /// <summary>
        /// In an export, but never taken from one: the running window keeps its
        /// own. Where the program is installed and when it last took over folders
        /// are this install's record, and the window's place, the folders open in
        /// each tab, what was focused there and the last track are what is on
        /// screen right now, saved again from the screen on exit. Everything
        /// else, every option, comes in: the start folder, the sound device, the
        /// Apple Music sign-in and the web app's pairing code included (Conner,
        /// 4.2.3: "export every option, everything").
        /// </summary>
        internal static readonly string[] ThisPcOnly =
        {
            nameof(RegisteredExePath), nameof(FoldersTakenAt), nameof(AutoUpdateCheckedAt),
            nameof(WindowX), nameof(WindowY), nameof(WindowWidth), nameof(WindowHeight),
            nameof(LastFolder), nameof(LastFolderTab2), nameof(ActiveTab),
            nameof(FocusedPathTab1), nameof(FocusedPathTab2), nameof(AudioLastPath),
            nameof(AudioResumePath), nameof(AudioResumeSeconds), nameof(AppleMusicResumeSong), nameof(ResumeAfterRestart), nameof(ResumeAfterRestartAt),
            // Each PC is its own server, with its own keys.
            nameof(SftpServerHostKey), nameof(FtpServerCertificate),
        };

        /// <summary>
        /// The Google client ID and secret typed into Preferences, which live in
        /// their own encrypted file (client_secret.json), carried in an export
        /// under this name. Without them a person moving to another PC had to
        /// find and type both again before Google Drive would sign in.
        /// </summary>
        internal const string ExportGoogleClient = "GoogleClient";

        /// <summary>
        /// These settings as an export: plain, readable JSON (not encrypted, so it
        /// opens on another PC or Windows account), starting with
        /// <see cref="ExportMarker"/>. Every setting is in it, and the Google
        /// client when there is one. It holds the pairing code and sign-ins, so
        /// it is a file to keep private.
        /// </summary>
        internal string ToExportJson((string ClientId, string ClientSecret)? googleClient = null)
        {
            var copy = Clone();
            copy.SettingsVersion = Math.Max(copy.SettingsVersion, CurrentSettingsVersion);
            var node = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(copy, JsonFormat))!.AsObject();
            var export = new System.Text.Json.Nodes.JsonObject { [ExportMarker] = 1 };
            foreach (var (key, value) in node.ToList())
            {
                node.Remove(key);
                export[key] = value;
            }
            if (googleClient is { } client && !string.IsNullOrWhiteSpace(client.ClientId) &&
                !string.IsNullOrWhiteSpace(client.ClientSecret))
            {
                export[ExportGoogleClient] = new System.Text.Json.Nodes.JsonObject
                {
                    ["ClientId"] = client.ClientId,
                    ["ClientSecret"] = client.ClientSecret,
                };
            }
            return export.ToJsonString(JsonFormat);
        }

        /// <summary>The Google client an export carries, or null when it has none.</summary>
        internal static (string ClientId, string ClientSecret)? GoogleClientInExport(string json)
        {
            try
            {
                if (System.Text.Json.Nodes.JsonNode.Parse(json, documentOptions: ReadDocument) is not System.Text.Json.Nodes.JsonObject node ||
                    node[ExportGoogleClient] is not System.Text.Json.Nodes.JsonObject client) return null;
                var id = client["ClientId"]?.GetValue<string>()?.Trim() ?? "";
                var secret = client["ClientSecret"]?.GetValue<string>()?.Trim() ?? "";
                return id.Length > 0 && secret.Length > 0 ? (id, secret) : null;
            }
            catch { return null; }
        }

        /// <summary>What an import says when the file is not Explorer Native settings.</summary>
        internal const string NotSettingsSentence = "That file is not Explorer Native settings, so nothing was changed.";

        /// <summary>
        /// An export read back, through the same salvage and repair settings.json
        /// gets: a value that will not read is dropped on its own, a broken one is
        /// repaired, and a newer build's settings are kept for it. Also takes a
        /// settings.json itself. Null, with the reason in
        /// <paramref name="refusal"/>, for anything that is not Explorer Native
        /// settings. <see cref="ThisPcOnly"/> is never taken from the file.
        /// </summary>
        internal static Settings? FromExportJson(string json, out string? refusal)
        {
            refusal = NotSettingsSentence;
            System.Text.Json.Nodes.JsonObject? node;
            try { node = System.Text.Json.Nodes.JsonNode.Parse(json, documentOptions: ReadDocument) as System.Text.Json.Nodes.JsonObject; }
            catch { node = null; }
            if (node == null || !(node.ContainsKey(ExportMarker) || node.ContainsKey(nameof(SettingsVersion)))) return null;

            node.Remove(ExportMarker);
            node.Remove(ExportGoogleClient);
            foreach (var name in ThisPcOnly) node.Remove(name);
            var text = node.ToJsonString();

            Settings? loaded;
            try { loaded = JsonSerializer.Deserialize<Settings>(text, ReadFormat); }
            catch { loaded = Salvage(text); }
            if (loaded == null) return null;
            try { loaded = loaded.Validated(); }
            catch { return null; }
            refusal = null;
            return loaded;
        }

        /// <summary>
        /// The bytes of an export file as text: plain JSON, or a settings.json
        /// still encrypted for this Windows account. Throws when it cannot be read.
        /// </summary>
        internal static string ExportFileText(byte[] bytes) => ProtectedFile.Decode(bytes);

        /// <summary>
        /// <paramref name="imported"/> made ready to replace <paramref name="live"/>:
        /// with this PC's own values (<see cref="ThisPcOnly"/>) carried over, and
        /// every synced folder whose PC folder <paramref name="folderExists"/> says
        /// is not on this PC paused, so nothing syncs into a folder that is not
        /// there. Returns how many were paused.
        /// </summary>
        internal static int PrepareImport(Settings live, Settings imported, Func<string, bool> folderExists)
        {
            foreach (var name in ThisPcOnly)
            {
                var property = typeof(Settings).GetProperty(name)!;
                property.SetValue(imported, property.GetValue(live));
            }
            imported.SettingsVersion = Math.Max(imported.SettingsVersion, live.SettingsVersion);

            int paused = 0;
            foreach (var pair in imported.DriveSyncPairs)
            {
                if (pair.Paused) continue;
                bool there;
                try { there = !string.IsNullOrWhiteSpace(pair.LocalFolder) && folderExists(pair.LocalFolder); }
                catch { there = false; }
                if (there) continue;
                pair.Paused = true;
                paused++;
            }
            return paused;
        }

        public Settings Clone()
        {
            var copy = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(this, PlainFormat), PlainFormat)!;

            // Not in the file, so not in the copy unless carried: Preferences
            // saves a copy, and without this a settings file that could not be
            // read at startup was overwritten with no copy kept.
            copy._unreadableOnDisk = _unreadableOnDisk;
            return copy;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(
            Microsoft.Win32.SafeHandles.SafeFileHandle file, int infoClass, IntPtr info, int size);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
            string name, int access, FileShare share, IntPtr security, int disposition, int flags, IntPtr template);

        private const int FileRenameInfoEx = 22;
        private const int FILE_RENAME_FLAG_REPLACE_IF_EXISTS = 0x1;
        private const int FILE_RENAME_FLAG_POSIX_SEMANTICS = 0x2;

        /// <summary>
        /// Renames <paramref name="from"/> over <paramref name="to"/> even while
        /// something is reading <paramref name="to"/>, and says whether it did.
        ///
        /// An ordinary replace is refused while the target is open, however that
        /// reader shared it, so a save failed whenever another copy of the
        /// application happened to be loading the file at that instant. The POSIX
        /// rename (Windows 10 1809 and later, on NTFS) replaces the name and lets
        /// the reader finish on the file it opened, which is what Load's
        /// share-for-delete is there to allow. Anything else falls back to the
        /// ordinary move.
        /// </summary>
        private static bool ReplaceWhileRead(string from, string to)
        {
            try
            {
                var target = Path.GetFullPath(to);
                // DELETE access is what a rename needs, and FileStream never asks for it.
                using var handle = CreateFileW(Path.GetFullPath(from), 0x00010000 /* DELETE */ | 0x00100000 /* SYNCHRONIZE */,
                    FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);
                if (handle.IsInvalid) return false;

                // FILE_RENAME_INFO_EX: Flags, RootDirectory, FileNameLength, FileName.
                int nameBytes = target.Length * 2;
                int size = 20 + nameBytes + 2;
                var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(size);
                try
                {
                    unsafe
                    {
                        new Span<byte>((void*)buffer, size).Clear();
                    }
                    System.Runtime.InteropServices.Marshal.WriteInt32(buffer, 0,
                        FILE_RENAME_FLAG_REPLACE_IF_EXISTS | FILE_RENAME_FLAG_POSIX_SEMANTICS);
                    System.Runtime.InteropServices.Marshal.WriteIntPtr(buffer, 8, IntPtr.Zero);
                    System.Runtime.InteropServices.Marshal.WriteInt32(buffer, 16, nameBytes);
                    System.Runtime.InteropServices.Marshal.Copy(target.ToCharArray(), 0, buffer + 20, target.Length);
                    return SetFileInformationByHandle(handle, FileRenameInfoEx, buffer, size);
                }
                finally
                {
                    System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);
                }
            }
            catch
            {
                return false;
            }
        }

        private static readonly object DiskLock = new();
        private static string? _diskPath;
        private static string? _diskJson;

        /// <summary>What this process last read from or wrote to the file.</summary>
        private static void RememberDisk(string json)
        {
            lock (DiskLock)
            {
                _diskPath = SettingsPath;
                _diskJson = json;
            }
        }

        /// <summary>
        /// The file as somebody else has just changed it, laid over what this
        /// process is running with.
        ///
        /// Taking the file wholesale threw away everything this session had not
        /// written yet, the volume, the speed, repeat, the window's place, the
        /// sort order, all of which are saved on the way out, so turning folder
        /// handling on from the command line put the volume back to wherever it
        /// was when the application started. Only what differs between the file
        /// as this process last saw it and the file now is taken.
        /// </summary>
        public static Settings ReloadOnto(Settings live)
        {
            Settings? before = null;
            lock (DiskLock)
            {
                if (_diskJson != null && string.Equals(_diskPath, SettingsPath, StringComparison.OrdinalIgnoreCase))
                {
                    try { before = JsonSerializer.Deserialize<Settings>(_diskJson, ReadFormat)?.Validated(); }
                    catch
                    {
                        // A file that was damaged when it was read, and salvaged:
                        // read the same way again. Left null, the reload took the
                        // file wholesale and lost everything changed this session.
                        try { before = Salvage(_diskJson)?.Validated(); }
                        catch { before = null; }
                    }
                }
            }

            // A file that would not read is not a file full of defaults. Merged
            // as one, every setting that differed from its default was put back
            // to it, the folder takeover included, which the next reconcile then
            // handed back to File Explorer.
            // Nor is a file that would not decrypt: Load hands back defaults for
            // it, and merged against what this process last read, every setting
            // went back to its default in the running copy, which then saved
            // them on the way out.
            var fresh = Load(out bool failed, out bool undecryptable);
            if (failed || undecryptable) return live;

            // Never read here: the live values are defaults standing in for a
            // file that could not be opened, with this session's changes on
            // them. The file, with those changes laid over it, taken wholesale,
            // every change made meanwhile was lost. Whatever else has read the
            // file since: that reading is not what these values were based on,
            // and merging against it handed the unreadable copy back.
            if (live.UnreadableOnDisk)
                return WithChanges(fresh, new Settings(), live);

            return before == null ? fresh : WithChanges(live, before, fresh);
        }

        /// <summary>
        /// <paramref name="live"/>, with every setting that differs between
        /// <paramref name="before"/> and <paramref name="after"/> taken from
        /// <paramref name="after"/>.
        ///
        /// This is what OK in Preferences means. The dialog edits a copy taken
        /// when it opened, and handing that copy back wholesale put back every
        /// setting that had changed in the meantime without it, a volume key
        /// pressed while the dialog was up, a speed change, repeat, so pressing
        /// OK on a page nobody had touched moved the volume.
        /// </summary>
        public static Settings WithChanges(Settings live, Settings before, Settings after)
        {
            var merged = live.Clone();

            foreach (var property in typeof(Settings).GetProperties(
                         System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                if (!property.CanRead || !property.CanWrite) continue;
                if (property.GetIndexParameters().Length > 0) continue;
                if (Attribute.IsDefined(property, typeof(JsonIgnoreAttribute))) continue;

                var was = property.GetValue(before);
                var now = property.GetValue(after);
                if (SameValue(was, now)) continue;

                property.SetValue(merged, CopyOf(now));
            }

            // The version is the file's business, not a setting anybody changed.
            merged.SettingsVersion = Math.Max(live.SettingsVersion, after.SettingsVersion);
            return merged;
        }

        /// <summary>
        /// A value of its own for the merged copy. Taken by reference, the
        /// merged settings and <c>after</c> shared one list of sync pairs and one
        /// folder-sort table, so editing either (a pair paused in place, say)
        /// changed the other behind its back.
        /// </summary>
        private static object? CopyOf(object? value) => value switch
        {
            int[] numbers => (int[])numbers.Clone(),
            List<DriveSyncPair> pairs => pairs.Select(p => p?.Copy()!).ToList(),
            Dictionary<string, string> sorts => new Dictionary<string, string>(sorts, sorts.Comparer),
            List<string> strings => new List<string>(strings),
            Dictionary<string, JsonElement> unknown => unknown.ToDictionary(p => p.Key, p => p.Value.Clone(), unknown.Comparer),
            _ => value,
        };

        private static bool SameValue(object? a, object? b)
        {
            if (a is int[] x && b is int[] y) return x.AsSpan().SequenceEqual(y);
            if (a is List<DriveSyncPair> || b is List<DriveSyncPair>)
                return JsonSerializer.Serialize(a, PlainFormat) == JsonSerializer.Serialize(b, PlainFormat);
            if (a is List<string> la && b is List<string> lb) return la.SequenceEqual(lb, StringComparer.Ordinal);
            if (a is Dictionary<string, string> sa && b is Dictionary<string, string> sb)
            {
                if (sa.Count != sb.Count) return false;
                foreach (var pair in sa)
                    if (!sb.TryGetValue(pair.Key, out var other) || pair.Value != other) return false;
                return true;
            }
            if (a is System.Collections.Generic.Dictionary<string, JsonElement> da &&
                b is System.Collections.Generic.Dictionary<string, JsonElement> db)
            {
                if (da.Count != db.Count) return false;
                foreach (var pair in da)
                    if (!db.TryGetValue(pair.Key, out var other) ||
                        pair.Value.GetRawText() != other.GetRawText()) return false;
                return true;
            }
            return Equals(a, b);
        }
    }

    /// <summary>
    /// The settings file's shape, generated at build time. See
    /// <see cref="Settings"/>'s Metadata for why.
    /// </summary>
    [JsonSerializable(typeof(Settings))]
    [JsonSerializable(typeof(List<DriveSyncPair>))]
    internal sealed partial class SettingsJson : JsonSerializerContext
    {
    }
}




