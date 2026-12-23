using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using MultiTerminal.Models;

namespace MultiTerminal.Services
{
    /// <summary>
    /// Persists user settings in AppData folder.
    /// </summary>
    public class SettingsService
    {
        private readonly string _settingsPath;
        private Dictionary<string, string> _settings;
        private bool _batchMode;
        private readonly object _sync = new object();

        // Shared process-wide instance. All callers MUST use this so writes go through a single
        // in-memory dict; otherwise per-instance dicts race and Save() will clobber settings.txt
        // with whichever dict was last mutated.
        public static SettingsService Default { get; } = new SettingsService();

        public SettingsService()
            : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MultiTerminal"))
        {
        }

        /// <summary>
        /// Test seam (InternalsVisibleTo -> MultiTerminal.Tests): builds a service over an isolated
        /// settings folder instead of %APPDATA%\MultiTerminal.
        /// </summary>
        /// <param name="settingsDirectory">Folder to hold settings.txt.</param>
        /// <remarks>
        /// Without this, any test that exercised persistence would read and overwrite the developer's
        /// REAL settings.txt — a test for "does zoom survive a restart" would silently change the zoom
        /// of the running app. Production code keeps using <see cref="Default"/>.
        /// </remarks>
        internal SettingsService(string settingsDirectory)
        {
            string folder = settingsDirectory;
            try
            {
                if (!Directory.Exists(folder))
                    Directory.CreateDirectory(folder);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MultiTerminal] Failed to create settings folder: {ex.Message}");
            }
            _settingsPath = Path.Combine(folder, "settings.txt");
            _settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Load();
        }

        public string Get(string key)
        {
            lock (_sync)
            {
                return _settings.TryGetValue(key ?? "", out var v) ? v : null;
            }
        }

        public void Set(string key, string value)
        {
            if (string.IsNullOrEmpty(key)) return;
            lock (_sync)
            {
                _settings[key] = value ?? "";
                if (!_batchMode) Save();
            }
        }

        public void Remove(string key)
        {
            lock (_sync)
            {
                if (_settings.Remove(key ?? ""))
                {
                    if (!_batchMode) Save();
                }
            }
        }

        /// <summary>
        /// Begins batch mode - saves are deferred until EndBatch is called.
        /// Use this when making multiple settings changes to avoid repeated disk writes.
        /// </summary>
        public void BeginBatch()
        {
            lock (_sync)
            {
                _batchMode = true;
            }
        }

        /// <summary>
        /// Ends batch mode and saves all pending changes.
        /// </summary>
        public void EndBatch()
        {
            lock (_sync)
            {
                _batchMode = false;
                Save();
            }
        }

        private const string LastDirectoryKey = "LastDirectory";
        private const string LastNewProjectQuietStartKey = "LastNewProjectQuietStart";
        private const string ClaudeProjectModelKey = "ClaudeProjectModel";
        private const string ClaudeHelperModelKey = "ClaudeHelperModel";
        private const string ClaudeSubagentModelKey = "ClaudeSubagentModel";
        private const string MaxHelpersAtOnceKey = "MaxHelpersAtOnce";
        private const string DefaultWorkingDirectoryKey = "DefaultWorkingDirectory";
        private const string RecentDirectoriesKey = "RecentDirectories";
        private const int MaxRecentDirectories = 10;

        // UI Font Size settings
        private const string ToolbarFontSizeKey = "ToolbarFontSize";
        private const string TabFontSizeKey = "TabFontSize";
        private const float DefaultUIFontSize = 9f;
        private const float MinUIFontSize = 8f;
        private const float MaxUIFontSize = 14f;

        // Terminal font size settings
        private const string TerminalFontSizeKey = "TerminalFontSize";
        private const string AttentionPanelOrderKey = "AttentionPanelOrder";
        private const string AttentionPanelAmbientKey = "AttentionPanelAmbient";
        private const string AttentionPanelAlarmKey = "AttentionPanelAlarm";
        private const float DefaultTerminalFontSize = 10f;
        private const float MinTerminalFontSize = 6f;
        private const float MaxTerminalFontSize = 32f;

        // Chat panel font size settings
        private const string ChatFontSizeKey = "ChatFontSize";
        private const float DefaultChatFontSize = 13f;

        // Tasks panel font size settings
        private const string TasksFontSizeKey = "TasksFontSize";
        private const float DefaultTasksFontSize = 13f;

        // Activity panel font size settings
        private const string ActivityFontSizeKey = "ActivityFontSize";
        private const float DefaultActivityFontSize = 13f;

        // WebView2 panel zoom settings
        private const string TasksPanelZoomKey = "TasksPanelZoom";
        private const string ChatPanelZoomKey = "ChatPanelZoom";
        private const string OfficePanelZoomKey = "OfficePanelZoom";
        private const string AttentionPanelZoomKey = "AttentionPanelZoom";
        private const double DefaultPanelZoom = 1.0;
        private const double MinPanelZoom = 0.25;
        private const double MaxPanelZoom = 5.0;

        // Terminal placement settings
        private const string MaxGridPanesKey = "MaxGridPanes";
        private const int DefaultMaxGridPanes = 4;

        // Agent panel layout settings
        private const string AgentPanelLayoutKey = "AgentPanelLayout";
        private const string DefaultAgentPanelLayout = "SplitRight";

        // Agent panel close mode settings
        // GH #89: the setting was saved but never read, and the dialog wrote its old default
        // (ManualClose) on every OK, so a stored "AgentPanelCloseMode" says nothing about what anyone
        // chose. Honouring it now would switch those installs to Keep open unasked; a new key starts
        // everyone on AutoClose, which is what MT has always done.
        private const string AgentPanelCloseModeKey = "AgentPanelOnComplete";
        private const string DefaultAgentPanelCloseMode = "AutoClose";

        // Status bar height setting
        private const string StatusBarHeightKey = "StatusBarHeight";
        private const int DefaultStatusBarHeight = 140;
        private const int MinStatusBarHeight = 60;
        private const int MaxStatusBarHeight = 400;

        // Global agent/HUD layout settings (shared across all terminals)
        private const string AgentPanelZoomKey = "AgentPanelZoom";
        private const string TaskHudZoomKey = "TaskHudZoom";
        private const string AgentPanelSplitRatioKey = "AgentPanelSplitRatio";
        private const string HudSplitRatioKey = "HudSplitRatio";

        // The Tasks pane's own board-HUD split (task f5744489). Deliberately NOT shared with
        // HudSplitRatioKey: the board is normally docked narrow-and-tall while the terminal HUD sits
        // wide-and-short at the bottom of a document, so one ratio driving both leaves both wrong.
        private const string TasksPanelHudSplitRatioKey = "TasksPanelHudSplitRatio";

        // Per-HUD-tab zoom (task 0d72698a). Keyed off the tab ids HudTabContainer already uses for
        // registration and ordering (__tasks__, __graph__, __git__, ...), so the persistence
        // vocabulary and the registration vocabulary cannot drift apart.
        private const string HudTabZoomKeyPrefix = "HudTabZoom:";

        // The HUD Notes rail (task 9a4a9d5e): one setting for every pane (Owner decision), not per pane.
        private const string HudNotesRailWidthKey = "HudNotesRailWidth";
        private const string HudNotesRailCollapsedKey = "HudNotesRailCollapsed";
        private const string HudNotesFoldedCategoriesKey = "HudNotesFoldedCategories";
        public const int HudNotesRailMinWidth = 140;
        public const int HudNotesRailMaxWidth = 420;
        public const int HudNotesRailDefaultWidth = 215;
        private const double DefaultAgentPanelZoom = 1.0;
        private const double DefaultTaskHudZoom = 1.0;
        private const double DefaultAgentPanelSplitRatio = 0.75;
        private const double DefaultHudSplitRatio = 0.60;
        private const double MinSplitRatio = 0.2;
        private const double MaxSplitRatio = 0.95;
        private const double MaxHudSplitRatio = 0.90; // Ensures HUD always gets at least 10% of container height

        // Claude commands settings
        private const string ClaudeCommandsKey = "ClaudeCommands";

        // Window bounds settings
        private const string WindowLeftKey = "WindowLeft";
        private const string WindowTopKey = "WindowTop";
        private const string WindowWidthKey = "WindowWidth";
        private const string WindowHeightKey = "WindowHeight";
        private const string WindowStateKey = "WindowState";

        // Lifecycle board window bounds settings
        private const string LifecycleBoardLeftKey = "LifecycleBoardLeft";
        private const string LifecycleBoardTopKey = "LifecycleBoardTop";
        private const string LifecycleBoardWidthKey = "LifecycleBoardWidth";
        private const string LifecycleBoardHeightKey = "LifecycleBoardHeight";
        private const string LifecycleBoardZoomKey = "LifecycleBoardZoom";

        // Pipeline topology settings — which provider handles each /pipeline role.
        // Values are stored lowercase: "claude", "codex", or "off". Unset/null falls back to the role default.
        private const string PipelineVerifierKey = "PipelineVerifier";
        private const string PipelineCodeReviewerKey = "PipelineCodeReviewer";
        private const string PipelineSecurityAuditorKey = "PipelineSecurityAuditor";
        private const string PipelineDebuggerKey = "PipelineDebugger";
        private const string PipelineCrossModelAdversaryKey = "PipelineCrossModelAdversary";

        public const string PipelineProviderClaude = "claude";
        public const string PipelineProviderCodex = "codex";
        public const string PipelineProviderOff = "off";

        // Per-task git worktree isolation. Stored as "on" or "off"; default "on".
        // Pushed into the process env var MULTITERMINAL_WORKTREE_MODE at app start
        // so WorktreeConfig (env-driven) sees it. The env var still overrides if set.
        private const string WorktreeModeKey = "WorktreeMode";
        private const string DefaultWorktreeMode = "on";

        public const string WorktreeModeOn = "on";
        public const string WorktreeModeOff = "off";

        /// <summary>
        /// The Notes rail's width (clamped), whether it is collapsed, and which category groups are folded
        /// (task 9a4a9d5e). A missing or unreadable value falls back to the default rather than failing.
        /// </summary>
        public (int Width, bool Collapsed, string[] Folded) GetHudNotesRail()
        {
            int width = int.TryParse(Get(HudNotesRailWidthKey), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int w) ? w : HudNotesRailDefaultWidth;
            bool collapsed = string.Equals(Get(HudNotesRailCollapsedKey), "true", StringComparison.OrdinalIgnoreCase);
            string[] folded = Array.Empty<string>();
            try
            {
                string json = Get(HudNotesFoldedCategoriesKey);
                if (!string.IsNullOrEmpty(json))
                    folded = System.Text.Json.JsonSerializer.Deserialize<string[]>(json) ?? Array.Empty<string>();
            }
            catch (System.Text.Json.JsonException)
            {
                // A hand-edited or truncated value: nothing folded is the safe reading.
            }
            return (ClampNotesRailWidth(width), collapsed, folded);
        }

        /// <summary>Saves the Notes rail state (task 9a4a9d5e). The width is clamped.</summary>
        public void SetHudNotesRail(int width, bool collapsed, IEnumerable<string> folded)
        {
            lock (_sync)
            {
                bool wasBatch = _batchMode;
                _batchMode = true;
                Set(HudNotesRailWidthKey, ClampNotesRailWidth(width).ToString(System.Globalization.CultureInfo.InvariantCulture));
                Set(HudNotesRailCollapsedKey, collapsed ? "true" : "false");
                Set(HudNotesFoldedCategoriesKey, System.Text.Json.JsonSerializer.Serialize(folded ?? Array.Empty<string>()));
                _batchMode = wasBatch;
                if (!_batchMode) Save();
            }
        }

        internal static int ClampNotesRailWidth(int width) => Math.Clamp(width, HudNotesRailMinWidth, HudNotesRailMaxWidth);

        /// <summary>
        /// Returns "on" or "off". Default is "on" — the gate has graduated from spike.
        /// </summary>
        public string GetWorktreeMode()
        {
            string raw = Get(WorktreeModeKey);
            if (string.IsNullOrWhiteSpace(raw)) return DefaultWorktreeMode;
            return string.Equals(raw.Trim(), WorktreeModeOn, StringComparison.OrdinalIgnoreCase)
                ? WorktreeModeOn
                : WorktreeModeOff;
        }

        /// <summary>
        /// Sets worktree mode. Accepts "on" or "off"; anything else stores "off".
        /// Takes effect on next app start (WorktreeConfig resolves once).
        /// </summary>
        public void SetWorktreeMode(string mode)
        {
            string normalized = string.Equals(mode?.Trim(), WorktreeModeOn, StringComparison.OrdinalIgnoreCase)
                ? WorktreeModeOn
                : WorktreeModeOff;
            Set(WorktreeModeKey, normalized);
        }

        // ── Exit confirmation (GitHub #19) ─────────────────────────────────────────
        private const string ConfirmExitKey = "ConfirmExit";

        /// <summary>Whether closing the main window asks "Are you sure you want to exit". On unless turned off.</summary>
        public bool GetConfirmExit() => ParseConfirmExit(Get(ConfirmExitKey));

        public void SetConfirmExit(bool confirm) => Set(ConfirmExitKey, confirm ? "true" : "false");

        /// <summary>
        /// Only a stored "false" (any case, trimmed) turns the question off; blank or anything else keeps it,
        /// so a damaged value can never make MT quit on one click.
        /// </summary>
        internal static bool ParseConfirmExit(string raw) =>
            !string.Equals(raw?.Trim(), "false", StringComparison.OrdinalIgnoreCase);

        // ── Close the tab when its session exits (ticket ec017bcb) ─────────────────
        private const string CloseTabOnExitKey = "CloseTabOnExit";

        /// <summary>
        /// Whether a terminal's tab closes when its own session ends (typing exit, for example) instead of going
        /// back to Home. Off unless turned on. Read at each exit, so it also applies to terminals already open.
        /// </summary>
        public bool GetCloseTabOnExit() => ParseCloseTabOnExit(Get(CloseTabOnExitKey));

        public void SetCloseTabOnExit(bool on) => Set(CloseTabOnExitKey, on ? "true" : "false");

        /// <summary>Only a stored "true" (any case, trimmed) turns it on; blank or anything else is off.</summary>
        internal static bool ParseCloseTabOnExit(string raw) =>
            string.Equals(raw?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

        // ── Spoken replies (ticket 733eeaf4) ───────────────────────────────────────
        private const string SpeechVoiceKey = "SpeechVoice";
        private const string SpeechSpeedKey = "SpeechSpeed";

        /// <summary>The voice that speaks replies; one MT does not ship reads as the default.</summary>
        public string GetSpeechVoice() => Speech.SpeechVoices.Normalize(Get(SpeechVoiceKey));

        public void SetSpeechVoice(string id) => Set(SpeechVoiceKey, Speech.SpeechVoices.Normalize(id));

        /// <summary>How fast replies are spoken: 1 is normal, kept between 0.5 and 2.</summary>
        public float GetSpeechSpeed() =>
            float.TryParse(Get(SpeechSpeedKey), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float speed) && float.IsFinite(speed)
                ? Math.Clamp(speed, 0.5f, 2f)
                : 1f;

        // ── Agents say their name first (ticket 41e0cb05) ─────────────────────────
        private const string SpeechSayNameKey = "SpeechSayName";

        /// <summary>Whether a spoken reply starts with "Alice here.". On unless turned off.</summary>
        public bool GetSpeechSayName() => !string.Equals(Get(SpeechSayNameKey)?.Trim(), "false", StringComparison.OrdinalIgnoreCase);

        public void SetSpeechSayName(bool on) => Set(SpeechSayNameKey, on ? "true" : "false");

        // ── A voice per agent (ticket 9c87624e) ───────────────────────────────────
        private const string SpeechAgentVoicesKey = "SpeechAgentVoices";

        /// <summary>The voice this agent's replies use: its own when one was chosen, else <see cref="GetSpeechVoice"/>.</summary>
        public string GetSpeechVoiceFor(string agent) =>
            !string.IsNullOrWhiteSpace(agent) && GetSpeechAgentVoices().TryGetValue(agent.Trim(), out var voice) ? voice : GetSpeechVoice();

        /// <summary>This agent's own voice, or null when it uses the Settings voice.</summary>
        public string GetOwnSpeechVoice(string agent) =>
            !string.IsNullOrWhiteSpace(agent) && GetSpeechAgentVoices().TryGetValue(agent.Trim(), out var voice) ? voice : null;

        /// <summary>Gives the agent its own voice; null, or a voice MT does not ship, puts it back on the Settings voice.</summary>
        public void SetSpeechVoiceFor(string agent, string voice)
        {
            if (string.IsNullOrWhiteSpace(agent)) return;
            var voices = GetSpeechAgentVoices();
            if (voice != null && Speech.SpeechVoices.IsShipped(voice)) voices[agent.Trim()] = voice;
            else voices.Remove(agent.Trim());
            Set(SpeechAgentVoicesKey, System.Text.Json.JsonSerializer.Serialize(voices));
        }

        /// <summary>Agent name to voice, names compared without case. Entries naming a voice MT does not ship are left out.</summary>
        public Dictionary<string, string> GetSpeechAgentVoices()
        {
            var voices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string json = Get(SpeechAgentVoicesKey);
                if (string.IsNullOrWhiteSpace(json)) return voices;
                foreach (var pair in System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>())
                {
                    if (!string.IsNullOrWhiteSpace(pair.Key) && Speech.SpeechVoices.IsShipped(pair.Value)) voices[pair.Key.Trim()] = pair.Value;
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // A damaged value means no agent has a voice of its own.
            }

            return voices;
        }

        public void SetSpeechSpeed(float speed) => Set(SpeechSpeedKey, speed.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture));

        // ── Remote Control for every Claude terminal (ticket d096464f) ─────────────
        private const string RemoteControlAllTerminalsKey = "RemoteControlAllTerminals";

        /// <summary>
        /// Whether MT launches every Claude Code terminal with <c>--remote-control</c>, so each is reachable,
        /// under its terminal name, from claude.ai/code and the Claude app. Off unless turned on. Read at each
        /// launch: panes already running keep what they started with.
        /// </summary>
        public bool GetRemoteControlAllTerminals() => ParseRemoteControlAllTerminals(Get(RemoteControlAllTerminalsKey));

        public void SetRemoteControlAllTerminals(bool on) => Set(RemoteControlAllTerminalsKey, on ? "true" : "false");

        /// <summary>Only a stored "true" (any case, trimmed) turns it on; blank or anything else is off.</summary>
        internal static bool ParseRemoteControlAllTerminals(string raw) =>
            string.Equals(raw?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

        // ── Subagent side panel (ticket df722d0d) ─────────────────────────────────
        private const string ShowSubagentPanelKey = "ShowSubagentSidePanel";

        /// <summary>
        /// Whether a Claude terminal's subagents and agent-team members get a card in the panel beside it.
        /// Off unless turned on (Owner, 2026-12-17): Claude Code's terminal now shows subagents working, so the
        /// cards repeat it. Existing installs are off too; whoever wants the cards turns them on. Read when a
        /// subagent is found: cards already open stay. Agents started with spawn_agent always get their panel,
        /// since they have no terminal of their own.
        /// </summary>
        public bool GetShowSubagentPanel() => ParseShowSubagentPanel(Get(ShowSubagentPanelKey));

        public void SetShowSubagentPanel(bool on) => Set(ShowSubagentPanelKey, on ? "true" : "false");

        /// <summary>Only a stored "true" (any case, trimmed) turns it on; blank or anything else is off.</summary>
        internal static bool ParseShowSubagentPanel(string raw) =>
            string.Equals(raw?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

        // ── Start screen (Home) preferences (ticket e20e2ce0 item 8) ──────────────
        private const string StartScreenHomeViewKey = "StartScreenHomeView";
        private const string StartScreenSortKey = "StartScreenSort";

        public const string StartScreenHomeViewList = "list";
        public const string StartScreenHomeViewCards = "cards";

        /// <summary>The Browse All sort when nothing (or nothing valid) is stored: pinned first, then by name.</summary>
        public const string DefaultStartScreenSort = "pin:asc,name:asc";

        /// <summary>The Browse All columns a stored sort may name (the page's sortable headers).</summary>
        internal static readonly HashSet<string> StartScreenSortColumns = new HashSet<string>(StringComparer.Ordinal)
        {
            "pin", "name", "type", "version", "status", "lead", "created", "opened",
        };

        /// <summary>At most this many sort keys are kept (primary plus Shift-click additions).</summary>
        internal const int MaxStartScreenSortKeys = 3;

        /// <summary>Which view the start screen opens on: "list" (Browse All, the default) or "cards".</summary>
        public string GetStartScreenHomeView() => NormalizeStartScreenHomeView(Get(StartScreenHomeViewKey));

        public void SetStartScreenHomeView(string view) => Set(StartScreenHomeViewKey, NormalizeStartScreenHomeView(view));

        /// <summary>"cards" only when asked for exactly (any case); everything else, blank included, is "list".</summary>
        internal static string NormalizeStartScreenHomeView(string raw) =>
            string.Equals(raw?.Trim(), StartScreenHomeViewCards, StringComparison.OrdinalIgnoreCase)
                ? StartScreenHomeViewCards
                : StartScreenHomeViewList;

        /// <summary>The remembered Browse All sort, as "column:dir" keys joined by commas, primary first.</summary>
        public string GetStartScreenSort() => NormalizeStartScreenSort(Get(StartScreenSortKey));

        public void SetStartScreenSort(string spec) => Set(StartScreenSortKey, NormalizeStartScreenSort(spec));

        /// <summary>
        /// Cleans a sort spec sent by the page: keeps known columns only, the first occurrence of each,
        /// direction "asc" or "desc" (anything else is "asc"), at most <see cref="MaxStartScreenSortKeys"/>
        /// keys. A spec with nothing valid left is <see cref="DefaultStartScreenSort"/>.
        /// </summary>
        internal static string NormalizeStartScreenSort(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return DefaultStartScreenSort;
            var keys = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var part in raw.Split(','))
            {
                var pieces = part.Split(':');
                string column = pieces[0].Trim().ToLowerInvariant();
                if (!StartScreenSortColumns.Contains(column) || !seen.Add(column)) continue;
                string dir = pieces.Length > 1 && string.Equals(pieces[1].Trim(), "desc", StringComparison.OrdinalIgnoreCase) ? "desc" : "asc";
                keys.Add(column + ":" + dir);
                if (keys.Count == MaxStartScreenSortKeys) break;
            }
            return keys.Count == 0 ? DefaultStartScreenSort : string.Join(",", keys);
        }

        // Claude Code config profiles (ticket c8ee0eec, GitHub #21). One line of JSON:
        // [{"name":"Work","configDir":"C:\\Users\\me\\.claude-work"}, ...]. The implicit Default profile
        // is never stored (ClaudeProfileResolver supplies it).
        private const string ClaudeProfilesKey = "ClaudeProfiles";

        private static readonly System.Text.Json.JsonSerializerOptions ClaudeProfilesJsonOptions = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = false, // settings.txt is one key=value per line
        };

        /// <summary>
        /// The stored Claude Code config profiles (never includes Default), in stored order. Entries that
        /// break the structural rules (blank or reserved name, later duplicate name, non-absolute folder)
        /// are skipped; unreadable JSON reads as no profiles. Does not check that folders exist.
        /// </summary>
        public List<ClaudeProfile> GetClaudeProfiles() => ParseClaudeProfiles(Get(ClaudeProfilesKey));

        /// <summary>
        /// Replaces the stored profile list. Run <see cref="ClaudeProfileResolver.Validate(IReadOnlyList{ClaudeProfile})"/>
        /// first to show the user what is wrong; this method only refuses entries that could never be read
        /// back (blank or reserved name, duplicate name, non-absolute folder). Null or empty clears the list.
        /// </summary>
        /// <exception cref="ArgumentException">An entry breaks a structural rule; nothing is written.</exception>
        public void SetClaudeProfiles(IEnumerable<ClaudeProfile> profiles)
        {
            string json = SerializeClaudeProfiles(profiles);
            if (json == null)
                Remove(ClaudeProfilesKey);
            else
                Set(ClaudeProfilesKey, json);
        }

        /// <summary>Pure: settings value → profiles. See <see cref="GetClaudeProfiles"/>.</summary>
        internal static List<ClaudeProfile> ParseClaudeProfiles(string json)
        {
            var result = new List<ClaudeProfile>();
            if (string.IsNullOrWhiteSpace(json))
                return result;

            List<ClaudeProfile> parsed;
            try
            {
                parsed = System.Text.Json.JsonSerializer.Deserialize<List<ClaudeProfile>>(json, ClaudeProfilesJsonOptions);
            }
            catch (System.Text.Json.JsonException ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MultiTerminal] Unreadable {ClaudeProfilesKey} setting: {ex.Message}");
                return result;
            }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in parsed ?? new List<ClaudeProfile>())
            {
                if (!ClaudeProfileResolver.IsStorable(p) || !names.Add(p.Name.Trim()))
                    continue;
                result.Add(new ClaudeProfile(p.Name.Trim(), p.ConfigDir.Trim()));
            }

            return result;
        }

        /// <summary>Pure: profiles → settings value (null for an empty list). See <see cref="SetClaudeProfiles"/>.</summary>
        internal static string SerializeClaudeProfiles(IEnumerable<ClaudeProfile> profiles)
        {
            var list = new List<ClaudeProfile>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in profiles ?? Array.Empty<ClaudeProfile>())
            {
                if (!ClaudeProfileResolver.IsStorable(p))
                    throw new ArgumentException($"Claude profile '{p?.Name}' needs a name other than '{ClaudeProfile.DefaultName}' and an absolute folder.", nameof(profiles));
                if (!names.Add(p.Name.Trim()))
                    throw new ArgumentException($"More than one Claude profile is named '{p.Name.Trim()}'.", nameof(profiles));
                // The canonical folder, which is what Validate judged. IsStorable guarantees it is not null.
                list.Add(new ClaudeProfile(p.Name.Trim(), ClaudeProfileResolver.Canonicalize(p.ConfigDir)));
            }

            return list.Count == 0 ? null : System.Text.Json.JsonSerializer.Serialize(list, ClaudeProfilesJsonOptions);
        }

        // Codex CLI settings (Phase 1 Codex integration).
        private const string CodexBinaryPathKey = "CodexBinaryPath";
        private const string CodexModelKey = "CodexModel";
        private const string CodexEffortKey = "CodexEffort";
        private const string CodexDefaultAgentNameKey = "CodexDefaultAgentName";

        public const string CodexEffortHigh = "high";
        public const string CodexEffortMedium = "medium";
        public const string CodexEffortLow = "low";

        /// <summary>
        /// Absolute path to the codex binary. Null/empty means "resolve via PATH".
        /// </summary>
        public string GetCodexBinaryPath() => Get(CodexBinaryPathKey);
        public void SetCodexBinaryPath(string path) => Set(CodexBinaryPathKey, path);

        /// <summary>
        /// Free-form model string passed to Codex (e.g. "gpt-5", "gpt-5-turbo"). Null/empty
        /// means Codex uses its own default.
        /// </summary>
        /// <remarks>
        /// NOT YET CONSUMED — Phase 1 only persists this value. Phase 2 writes it into
        /// the managed block of <c>~/.codex/config.toml</c> via <c>CodexConfigService</c>.
        /// Wiring this getter into <c>BuildCodexCommand</c> directly (e.g. passing
        /// <c>--model</c>) would bypass the managed-block contract documented in
        /// <c>docs/codex-integration.md "Known limitations"</c>.
        /// </remarks>
        public string GetCodexModel() => Get(CodexModelKey);
        public void SetCodexModel(string model) => Set(CodexModelKey, model);

        /// <summary>
        /// Codex reasoning effort — "high", "medium", or "low". Null/empty means Codex default.
        /// </summary>
        /// <remarks>
        /// NOT YET CONSUMED — see <see cref="GetCodexModel"/> for the same Phase 2 wiring note.
        /// </remarks>
        public string GetCodexEffort() => Get(CodexEffortKey);
        public void SetCodexEffort(string effort) => Set(CodexEffortKey, effort);

        /// <summary>
        /// Default agent name used when launching a Codex terminal without an explicit
        /// identity (e.g. from a project card launch with no team lead). Null/empty (or
        /// "Unassigned") falls back to the Claude Code behavior: the project name, made unique
        /// (task 6a8d029f, <see cref="ProjectLaunchIdentity"/>).
        /// </summary>
        public string GetCodexDefaultAgentName() => Get(CodexDefaultAgentNameKey);
        public void SetCodexDefaultAgentName(string name) => Set(CodexDefaultAgentNameKey, name);

        /// <summary>
        /// Gets the toolbar font size (8-14pt range).
        /// </summary>
        public float GetToolbarFontSize()
        {
            string value = Get(ToolbarFontSizeKey);
            if (!string.IsNullOrEmpty(value) && float.TryParse(value, out float size))
            {
                return Math.Max(MinUIFontSize, Math.Min(MaxUIFontSize, size));
            }
            return DefaultUIFontSize;
        }

        /// <summary>
        /// Sets the toolbar font size.
        /// </summary>
        public void SetToolbarFontSize(float size)
        {
            size = Math.Max(MinUIFontSize, Math.Min(MaxUIFontSize, size));
            Set(ToolbarFontSizeKey, size.ToString("F1"));
        }

        /// <summary>
        /// Gets the tab control font size (8-14pt range).
        /// </summary>
        public float GetTabFontSize()
        {
            string value = Get(TabFontSizeKey);
            if (!string.IsNullOrEmpty(value) && float.TryParse(value, out float size))
            {
                return Math.Max(MinUIFontSize, Math.Min(MaxUIFontSize, size));
            }
            return DefaultUIFontSize;
        }

        /// <summary>
        /// Sets the tab control font size.
        /// </summary>
        public void SetTabFontSize(float size)
        {
            size = Math.Max(MinUIFontSize, Math.Min(MaxUIFontSize, size));
            Set(TabFontSizeKey, size.ToString("F1"));
        }

        /// <summary>
        /// Gets the terminal font size (6-32pt range).
        /// </summary>
        public float GetTerminalFontSize()
        {
            string value = Get(TerminalFontSizeKey);
            if (!string.IsNullOrEmpty(value) && float.TryParse(value, out float size))
            {
                return Math.Max(MinTerminalFontSize, Math.Min(MaxTerminalFontSize, size));
            }
            return DefaultTerminalFontSize;
        }

        /// <summary>
        /// Sets the terminal font size.
        /// </summary>
        public void SetTerminalFontSize(float size)
        {
            size = Math.Max(MinTerminalFontSize, Math.Min(MaxTerminalFontSize, size));
            Set(TerminalFontSizeKey, size.ToString("F1"));
        }

        /// <summary>
        /// Gets how the attention panel orders its cards: <c>"attention"</c> or <c>"fixed"</c>
        /// (task 2289bb8a item 8).
        /// </summary>
        /// <remarks>
        /// Defaults to <c>"attention"</c> — urgent cards first — which is what most people want
        /// most of the time. <c>"fixed"</c> exists because attention-first reorders the list at
        /// exactly the moment several agents block at once, which is also the moment the owner is
        /// clicking fastest. Making it a preference settles that as a choice rather than an
        /// argument; the panel additionally defers a reshuffle while the pointer is over the list.
        /// <para>An unrecognised stored value normalises to the default rather than being trusted.</para>
        /// </remarks>
        public string GetAttentionPanelOrder()
        {
            return NormalizeAttentionOrder(Get(AttentionPanelOrderKey));
        }

        /// <summary>
        /// Sets the attention panel card ordering. Anything other than <c>"fixed"</c> is stored as
        /// <c>"attention"</c>, so a malformed value from the view cannot poison the setting.
        /// </summary>
        public void SetAttentionPanelOrder(string order)
        {
            Set(AttentionPanelOrderKey, NormalizeAttentionOrder(order));
        }

        /// <summary>
        /// Card ordering modes the attention panel understands.
        /// </summary>
        /// <remarks>
        /// <c>project</c> (task 42052f0c) groups the calm cards by project. It does NOT outrank a
        /// blocking agent in any mode — the panel ranks blocking first and then applies the mode to
        /// what is left, so the one thing the rail exists to surface can never be filed away under
        /// a heading.
        /// <para>
        /// <c>team</c> (task d71bb221) lists each PM with its helpers underneath. Same rule: a team
        /// with anyone blocked moves to the top as a whole.
        /// </para>
        /// </remarks>
        private static readonly string[] AttentionOrders = { "attention", "fixed", "project", "team" };

        /// <summary>
        /// Ambient treatments — the "is it working?" channel, running on every card at once.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <c>off</c> is not an oversight, it is load-bearing. A user who finds all motion irritating
        /// and is given no way to stop it closes the whole pane — and then the ALARM cannot reach
        /// them either. Offering <c>off</c> is what keeps the alarm channel reachable.
        /// </para>
        /// <para>
        /// The default is <c>stream</c> (Owner's choice), the quietest of the motion treatments.
        /// That pairing is deliberate: the ambient channel stays near-silent so the alarm has
        /// contrast left to spend. A change that makes the ambient treatment more eye-catching is
        /// spending the alarm's budget, whatever it does to this list.
        /// </para>
        /// </remarks>
        private static readonly string[] AttentionAmbients = { "stream", "vitals", "walker", "rail", "breath", "off" };

        /// <summary>Alarm treatments — the rare "does it need me?" channel.</summary>
        private static readonly string[] AttentionAlarms = { "redalert", "beacon", "klaxon", "hand" };

        /// <summary>
        /// Normalises a stored value against an allowlist, falling back to the first entry.
        /// </summary>
        /// <remarks>
        /// The panel is driven by these strings, so an unrecognised one would select a treatment
        /// that does not exist and render a card with no ambient layer and no error to explain it.
        /// settings.txt is a plaintext file a user can edit, and a value can also survive a rename
        /// across versions, so "trust what is stored" is not available. Same discipline as
        /// <see cref="GetAttentionPanelOrder"/> has always applied.
        /// </remarks>
        private static string NormalizeFrom(string[] allowed, string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                foreach (var candidate in allowed)
                {
                    if (string.Equals(candidate, value.Trim(), StringComparison.OrdinalIgnoreCase)) return candidate;
                }
            }

            return allowed[0];
        }

        private static string NormalizeAttentionOrder(string order) => NormalizeFrom(AttentionOrders, order);

        /// <summary>Gets the attention panel's ambient (activity) treatment. Defaults to "stream".</summary>
        public string GetAttentionPanelAmbient() => NormalizeFrom(AttentionAmbients, Get(AttentionPanelAmbientKey));

        /// <summary>Sets the attention panel's ambient treatment. Unknown values store the default.</summary>
        public void SetAttentionPanelAmbient(string ambient)
            => Set(AttentionPanelAmbientKey, NormalizeFrom(AttentionAmbients, ambient));

        /// <summary>Gets the attention panel's alarm treatment. Defaults to "redalert".</summary>
        public string GetAttentionPanelAlarm() => NormalizeFrom(AttentionAlarms, Get(AttentionPanelAlarmKey));

        /// <summary>Sets the attention panel's alarm treatment. Unknown values store the default.</summary>
        public void SetAttentionPanelAlarm(string alarm)
            => Set(AttentionPanelAlarmKey, NormalizeFrom(AttentionAlarms, alarm));

        /// <summary>
        /// Gets the chat panel font size (8-14pt range).
        /// </summary>
        public float GetChatFontSize()
        {
            string value = Get(ChatFontSizeKey);
            if (!string.IsNullOrEmpty(value) && float.TryParse(value, out float size))
            {
                return Math.Max(MinUIFontSize, Math.Min(MaxUIFontSize, size));
            }
            return DefaultChatFontSize;
        }

        /// <summary>
        /// Sets the chat panel font size.
        /// </summary>
        public void SetChatFontSize(float size)
        {
            size = Math.Max(MinUIFontSize, Math.Min(MaxUIFontSize, size));
            Set(ChatFontSizeKey, size.ToString("F1"));
        }

        /// <summary>
        /// Gets the tasks panel font size (8-14pt range).
        /// </summary>
        public float GetTasksFontSize()
        {
            string value = Get(TasksFontSizeKey);
            if (!string.IsNullOrEmpty(value) && float.TryParse(value, out float size))
            {
                return Math.Max(MinUIFontSize, Math.Min(MaxUIFontSize, size));
            }
            return DefaultTasksFontSize;
        }

        /// <summary>
        /// Sets the tasks panel font size.
        /// </summary>
        public void SetTasksFontSize(float size)
        {
            size = Math.Max(MinUIFontSize, Math.Min(MaxUIFontSize, size));
            Set(TasksFontSizeKey, size.ToString("F1"));
        }

        /// <summary>
        /// Gets the activity panel font size (8-14pt range).
        /// </summary>
        public float GetActivityFontSize()
        {
            string value = Get(ActivityFontSizeKey);
            if (!string.IsNullOrEmpty(value) && float.TryParse(value, out float size))
            {
                return Math.Max(MinUIFontSize, Math.Min(MaxUIFontSize, size));
            }
            return DefaultActivityFontSize;
        }

        /// <summary>
        /// Sets the activity panel font size.
        /// </summary>
        public void SetActivityFontSize(float size)
        {
            size = Math.Max(MinUIFontSize, Math.Min(MaxUIFontSize, size));
            Set(ActivityFontSizeKey, size.ToString("F1"));
        }

        /// <summary>
        /// Gets the tasks panel WebView2 zoom level (0.25-5.0 range).
        /// </summary>
        public double GetTasksPanelZoom()
        {
            string value = Get(TasksPanelZoomKey);
            if (!string.IsNullOrEmpty(value) && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double zoom))
            {
                return Math.Max(MinPanelZoom, Math.Min(MaxPanelZoom, zoom));
            }
            return DefaultPanelZoom;
        }

        /// <summary>
        /// Sets the tasks panel WebView2 zoom level.
        /// </summary>
        public void SetTasksPanelZoom(double zoom)
        {
            zoom = Math.Max(MinPanelZoom, Math.Min(MaxPanelZoom, zoom));
            Set(TasksPanelZoomKey, zoom.ToString("F2", CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Gets the chat panel WebView2 zoom level (0.25-5.0 range).
        /// </summary>
        public double GetChatPanelZoom()
        {
            string value = Get(ChatPanelZoomKey);
            if (!string.IsNullOrEmpty(value) && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double zoom))
            {
                return Math.Max(MinPanelZoom, Math.Min(MaxPanelZoom, zoom));
            }
            return DefaultPanelZoom;
        }

        /// <summary>
        /// Sets the chat panel WebView2 zoom level.
        /// </summary>
        public void SetChatPanelZoom(double zoom)
        {
            zoom = Math.Max(MinPanelZoom, Math.Min(MaxPanelZoom, zoom));
            Set(ChatPanelZoomKey, zoom.ToString("F2", CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Gets the office panel WebView2 zoom level (0.25-5.0 range).
        /// </summary>
        public double GetOfficePanelZoom()
        {
            string value = Get(OfficePanelZoomKey);
            if (!string.IsNullOrEmpty(value) && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double zoom))
            {
                return Math.Max(MinPanelZoom, Math.Min(MaxPanelZoom, zoom));
            }
            return DefaultPanelZoom;
        }

        /// <summary>
        /// Sets the office panel WebView2 zoom level.
        /// </summary>
        public void SetOfficePanelZoom(double zoom)
        {
            zoom = Math.Max(MinPanelZoom, Math.Min(MaxPanelZoom, zoom));
            Set(OfficePanelZoomKey, zoom.ToString("F2", CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Gets the Attention panel WebView2 zoom level (0.25-5.0 range), task d71bb221. Same
        /// storage, clamp and default as the chat panel's.
        /// </summary>
        public double GetAttentionPanelZoom()
        {
            string value = Get(AttentionPanelZoomKey);
            if (!string.IsNullOrEmpty(value) && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double zoom))
            {
                return Math.Max(MinPanelZoom, Math.Min(MaxPanelZoom, zoom));
            }
            return DefaultPanelZoom;
        }

        /// <summary>
        /// Sets the Attention panel WebView2 zoom level.
        /// </summary>
        public void SetAttentionPanelZoom(double zoom)
        {
            zoom = Math.Max(MinPanelZoom, Math.Min(MaxPanelZoom, zoom));
            Set(AttentionPanelZoomKey, zoom.ToString("F2", CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Gets the maximum number of grid panes (1-9).
        /// </summary>
        public int GetMaxGridPanes()
        {
            string value = Get(MaxGridPanesKey);
            if (int.TryParse(value, out int result))
                return Math.Max(1, Math.Min(9, result));
            return DefaultMaxGridPanes;
        }

        /// <summary>
        /// Sets the maximum number of grid panes (1-9).
        /// </summary>
        public void SetMaxGridPanes(int value)
        {
            Set(MaxGridPanesKey, Math.Max(1, Math.Min(9, value)).ToString());
        }

        /// <summary>
        /// Gets the agent panel layout mode.
        /// Valid values: "SplitRight", "SplitBelow", "TabbedRight", "DoNotShow"
        /// </summary>
        public string GetAgentPanelLayout()
        {
            string value = Get(AgentPanelLayoutKey);
            if (value == "SplitBelow" || value == "TabbedRight" || value == "DoNotShow")
                return value;
            return DefaultAgentPanelLayout;
        }

        /// <summary>
        /// Sets the agent panel layout mode.
        /// </summary>
        public void SetAgentPanelLayout(string mode)
        {
            Set(AgentPanelLayoutKey, mode ?? DefaultAgentPanelLayout);
        }

        /// <summary>
        /// Gets the agent panel close mode.
        /// Valid values: "AutoClose", "ManualClose"
        /// </summary>
        public string GetAgentPanelCloseMode()
        {
            string value = Get(AgentPanelCloseModeKey);
            if (value == "AutoClose" || value == "ManualClose")
                return value;
            return DefaultAgentPanelCloseMode;
        }

        /// <summary>
        /// Sets the agent panel close mode.
        /// </summary>
        public void SetAgentPanelCloseMode(string mode)
        {
            Set(AgentPanelCloseModeKey, mode == "AutoClose" ? "AutoClose" : "ManualClose");
        }

        /// <summary>
        /// Gets the global agent panel WebView2 zoom level (shared across all terminals).
        /// </summary>
        public double GetAgentPanelZoom()
        {
            string value = Get(AgentPanelZoomKey);
            if (!string.IsNullOrEmpty(value)
                && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double zoom)
                && IsFiniteZoom(zoom))
            {
                return Math.Max(MinPanelZoom, Math.Min(MaxPanelZoom, zoom));
            }
            return DefaultAgentPanelZoom;
        }

        /// <summary>
        /// Sets the global agent panel WebView2 zoom level.
        /// </summary>
        public void SetAgentPanelZoom(double zoom)
        {
            zoom = Math.Max(MinPanelZoom, Math.Min(MaxPanelZoom, zoom));
            Set(AgentPanelZoomKey, zoom.ToString("F2", CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Gets the legacy global HUD zoom level.
        /// </summary>
        /// <remarks>
        /// DO NOT RETIRE THIS KEY. Since task 0d72698a each HUD tab stores its own zoom, and this value
        /// is the fallback <see cref="GetHudTabZoom"/> returns for any tab never zoomed individually.
        /// Removing it would silently reset every such tab to 1.0 on the next launch — reproducing the
        /// exact bug 0d72698a fixed, on every existing install, as the cleanup's own rollout.
        /// </remarks>
        public double GetTaskHudZoom()
        {
            string value = Get(TaskHudZoomKey);
            if (!string.IsNullOrEmpty(value)
                && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double zoom)
                && IsFiniteZoom(zoom))
            {
                return Math.Max(MinPanelZoom, Math.Min(MaxPanelZoom, zoom));
            }
            return DefaultTaskHudZoom;
        }

        /// <summary>
        /// Sets the legacy global HUD zoom level.
        /// </summary>
        /// <remarks>
        /// NO PRODUCTION CALLER BY DESIGN. Since task 0d72698a the global key is read-only in the app
        /// — writes go through <see cref="SetHudTabZoom"/> under a per-tab key. This setter is retained
        /// as the seam tests use to simulate a pre-0d72698a install; deleting it as "dead code" breaks
        /// the upgrade-path test that proves existing users keep their zoom.
        /// </remarks>
        public void SetTaskHudZoom(double zoom)
        {
            zoom = Math.Max(MinPanelZoom, Math.Min(MaxPanelZoom, zoom));
            Set(TaskHudZoomKey, zoom.ToString("F2", CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Gets the zoom level for a single HUD sub-tab, keyed by the container's tab id.
        /// </summary>
        /// <param name="tabId">The tab id used to register the tab (e.g. <c>__graph__</c>).</param>
        /// <returns>The tab's own zoom, or the pre-per-tab global value when it has never been zoomed individually.</returns>
        /// <remarks>
        /// <para>A tab with no key of its own falls back to <see cref="GetTaskHudZoom"/> rather than to
        /// 1.0, and that fallback IS the upgrade path. Before task 0d72698a a single global
        /// <c>TaskHudZoom</c> was applied to every tab, so reading through to it makes the first launch
        /// after the upgrade look exactly like the last launch before it.</para>
        /// <para>Seeding instead by writing a key per tab was rejected: it needs a "has the migration
        /// run" flag and performs writes from a read path, and read-through reaches the same visible
        /// result with neither. The cost is that <c>TaskHudZoom</c> stays load-bearing as the default
        /// for never-individually-zoomed tabs, which is a fair description of what it now means.</para>
        /// </remarks>
        public double GetHudTabZoom(string tabId)
        {
            string key = BuildHudTabZoomKey(tabId);
            if (key != null)
            {
                string value = Get(key);
                if (!string.IsNullOrEmpty(value)
                    && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double zoom)
                    && IsFiniteZoom(zoom))
                {
                    return Math.Max(MinPanelZoom, Math.Min(MaxPanelZoom, zoom));
                }
            }

            return GetTaskHudZoom();
        }

        /// <summary>
        /// Sets the zoom level for a single HUD sub-tab. Unstorable tab ids are ignored.
        /// </summary>
        /// <param name="tabId">The tab id used to register the tab (e.g. <c>__graph__</c>).</param>
        /// <param name="zoom">The zoom factor; clamped to the panel zoom range.</param>
        public void SetHudTabZoom(string tabId, double zoom)
        {
            string key = BuildHudTabZoomKey(tabId);
            if (key == null || !IsFiniteZoom(zoom)) return;
            zoom = Math.Max(MinPanelZoom, Math.Min(MaxPanelZoom, zoom));
            Set(key, zoom.ToString("F2", CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// True when a zoom value can be meaningfully clamped and applied.
        /// </summary>
        /// <remarks>
        /// <c>double.TryParse</c> accepts "NaN" and "Infinity", and <c>Math.Max</c>/<c>Math.Min</c>
        /// PROPAGATE NaN rather than clamping it — so a hand-edited settings file could slip NaN
        /// straight through the [Min,Max] guard and into WebView2.ZoomFactor. NaN also defeats every
        /// downstream equality check (<c>Math.Abs(NaN - x) &lt; eps</c> is never true), which would
        /// latch the container's echo guard permanently open. Reject rather than clamp.
        /// </remarks>
        private static bool IsFiniteZoom(double zoom) =>
            !double.IsNaN(zoom) && !double.IsInfinity(zoom);

        /// <summary>
        /// Builds the settings key for a tab id, or returns null when the id cannot be stored safely.
        /// </summary>
        /// <remarks>
        /// The settings file is line-oriented <c>key=value</c>, split on the FIRST '=' (see Load), so an
        /// id carrying '=' or a line break would round-trip as a different key — or truncate a
        /// neighbouring setting — on the next Save. Refusing such an id loses one tab's zoom; accepting
        /// it can corrupt the whole file, so this fails closed.
        /// </remarks>
        private static string BuildHudTabZoomKey(string tabId)
        {
            if (string.IsNullOrWhiteSpace(tabId)) return null;
            tabId = tabId.Trim();
            if (tabId.IndexOf('=') >= 0 || tabId.IndexOf('\n') >= 0 || tabId.IndexOf('\r') >= 0)
            {
                return null;
            }

            return HudTabZoomKeyPrefix + tabId;
        }

        /// <summary>
        /// Gets the global agent panel split ratio (terminal+HUD width vs agent panel width).
        /// Default 0.75 means terminal gets 75% of the width.
        /// </summary>
        public double GetAgentPanelSplitRatio()
        {
            string value = Get(AgentPanelSplitRatioKey);
            if (!string.IsNullOrEmpty(value) && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double ratio))
            {
                return Math.Max(MinSplitRatio, Math.Min(MaxSplitRatio, ratio));
            }
            return DefaultAgentPanelSplitRatio;
        }

        /// <summary>
        /// Sets the global agent panel split ratio.
        /// </summary>
        public void SetAgentPanelSplitRatio(double ratio)
        {
            ratio = Math.Max(MinSplitRatio, Math.Min(MaxSplitRatio, ratio));
            Set(AgentPanelSplitRatioKey, ratio.ToString("F3", CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Gets the global HUD split ratio (terminal height vs HUD height).
        /// Default 0.75 means terminal gets 75% of the height.
        /// </summary>
        public double GetHudSplitRatio()
        {
            string value = Get(HudSplitRatioKey);
            if (!string.IsNullOrEmpty(value) && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double ratio))
            {
                return Math.Max(MinSplitRatio, Math.Min(MaxHudSplitRatio, ratio));
            }
            return DefaultHudSplitRatio;
        }

        /// <summary>
        /// Sets the global HUD split ratio.
        /// </summary>
        public void SetHudSplitRatio(double ratio)
        {
            ratio = Math.Max(MinSplitRatio, Math.Min(MaxHudSplitRatio, ratio));
            Set(HudSplitRatioKey, ratio.ToString("F3", CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Gets the Tasks pane's board-HUD split ratio (board height vs HUD height).
        /// Default 0.60 means the kanban board gets 60% of the pane's height.
        /// </summary>
        /// <remarks>
        /// Shares the clamp range with <see cref="GetHudSplitRatio"/> but NOT the key — see the
        /// comment on <c>TasksPanelHudSplitRatioKey</c>. Reads that fail to parse fall back to the
        /// default rather than to the terminal HUD's saved value: borrowing that number would make a
        /// corrupted line silently adopt a ratio tuned for a differently-shaped container.
        /// </remarks>
        public double GetTasksPanelHudSplitRatio()
        {
            string value = Get(TasksPanelHudSplitRatioKey);
            if (!string.IsNullOrEmpty(value)
                && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double ratio)
                && double.IsFinite(ratio))
            {
                return Math.Max(MinSplitRatio, Math.Min(MaxHudSplitRatio, ratio));
            }

            return DefaultHudSplitRatio;
        }

        /// <summary>
        /// Sets the Tasks pane's board-HUD split ratio. Non-finite values are dropped, not stored.
        /// </summary>
        public void SetTasksPanelHudSplitRatio(double ratio)
        {
            if (!double.IsFinite(ratio)) return;
            ratio = Math.Max(MinSplitRatio, Math.Min(MaxHudSplitRatio, ratio));
            Set(TasksPanelHudSplitRatioKey, ratio.ToString("F3", CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Gets the saved status bar height in pixels.
        /// </summary>
        public int GetStatusBarHeight()
        {
            string value = Get(StatusBarHeightKey);
            if (!string.IsNullOrEmpty(value) && int.TryParse(value, out int height))
            {
                return Math.Max(MinStatusBarHeight, Math.Min(MaxStatusBarHeight, height));
            }
            return DefaultStatusBarHeight;
        }

        /// <summary>
        /// Sets the status bar height in pixels.
        /// </summary>
        public void SetStatusBarHeight(int height)
        {
            height = Math.Max(MinStatusBarHeight, Math.Min(MaxStatusBarHeight, height));
            Set(StatusBarHeightKey, height.ToString());
        }

        /// <summary>
        /// Gets the list of configured Claude commands.
        /// </summary>
        public List<ClaudeCommand> GetClaudeCommands()
        {
            var result = new List<ClaudeCommand>();
            string data = Get(ClaudeCommandsKey);

            if (string.IsNullOrEmpty(data))
            {
                // Return default commands if none configured
                result.Add(new ClaudeCommand("claude", true));
                result.Add(new ClaudeCommand("claude -c", false));
                result.Add(new ClaudeCommand("claude --dangerously-skip-permissions", false));
                return result;
            }

            try
            {
                foreach (string entry in data.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] parts = entry.Split('|');
                    if (parts.Length >= 2)
                    {
                        result.Add(new ClaudeCommand(parts[0], parts[1] == "1"));
                    }
                }
            }
            catch
            {
                // Return defaults on parse error
                result.Add(new ClaudeCommand("claude", true));
            }

            return result;
        }

        /// <summary>
        /// Sets the list of configured Claude commands.
        /// </summary>
        public void SetClaudeCommands(List<ClaudeCommand> commands)
        {
            if (commands == null || commands.Count == 0)
            {
                Remove(ClaudeCommandsKey);
                return;
            }

            var entries = new List<string>();
            foreach (var cmd in commands)
            {
                entries.Add($"{cmd.Command}|{(cmd.IsDefault ? "1" : "0")}");
            }
            Set(ClaudeCommandsKey, string.Join(";", entries));
        }

        /// <summary>
        /// Gets the default Claude command, or null if none set.
        /// </summary>
        public ClaudeCommand GetDefaultClaudeCommand()
        {
            var commands = GetClaudeCommands();
            return commands.Find(c => c.IsDefault);
        }

        /// <summary>
        /// Gets the saved window bounds, or null if not saved.
        /// </summary>
        public Rectangle? GetWindowBounds()
        {
            string left = Get(WindowLeftKey);
            string top = Get(WindowTopKey);
            string width = Get(WindowWidthKey);
            string height = Get(WindowHeightKey);

            if (int.TryParse(left, out int l) && int.TryParse(top, out int t) &&
                int.TryParse(width, out int w) && int.TryParse(height, out int h))
            {
                return new Rectangle(l, t, w, h);
            }
            return null;
        }

        /// <summary>
        /// Saves the window bounds.
        /// </summary>
        public void SetWindowBounds(Rectangle bounds)
        {
            Set(WindowLeftKey, bounds.Left.ToString());
            Set(WindowTopKey, bounds.Top.ToString());
            Set(WindowWidthKey, bounds.Width.ToString());
            Set(WindowHeightKey, bounds.Height.ToString());
        }

        /// <summary>
        /// Gets the saved window state.
        /// </summary>
        public FormWindowState GetWindowState()
        {
            string state = Get(WindowStateKey);
            if (state == "Maximized") return FormWindowState.Maximized;
            if (state == "Minimized") return FormWindowState.Normal; // Don't restore minimized
            return FormWindowState.Normal;
        }

        /// <summary>
        /// Saves the window state.
        /// </summary>
        public void SetWindowState(FormWindowState state)
        {
            Set(WindowStateKey, state.ToString());
        }

        /// <summary>
        /// Gets the saved lifecycle board window bounds, or null if not saved.
        /// </summary>
        public Rectangle? GetLifecycleBoardBounds()
        {
            string left = Get(LifecycleBoardLeftKey);
            string top = Get(LifecycleBoardTopKey);
            string width = Get(LifecycleBoardWidthKey);
            string height = Get(LifecycleBoardHeightKey);

            if (int.TryParse(left, out int l) && int.TryParse(top, out int t) &&
                int.TryParse(width, out int w) && int.TryParse(height, out int h))
            {
                return new Rectangle(l, t, w, h);
            }
            return null;
        }

        /// <summary>
        /// Saves the lifecycle board window bounds.
        /// </summary>
        public void SetLifecycleBoardBounds(Rectangle bounds)
        {
            BeginBatch();
            Set(LifecycleBoardLeftKey, bounds.Left.ToString());
            Set(LifecycleBoardTopKey, bounds.Top.ToString());
            Set(LifecycleBoardWidthKey, bounds.Width.ToString());
            Set(LifecycleBoardHeightKey, bounds.Height.ToString());
            EndBatch();
        }

        public double GetLifecycleBoardZoom()
        {
            string value = Get(LifecycleBoardZoomKey);
            if (!string.IsNullOrEmpty(value) && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double zoom))
            {
                return Math.Max(MinPanelZoom, Math.Min(MaxPanelZoom, zoom));
            }
            return DefaultPanelZoom;
        }

        public void SetLifecycleBoardZoom(double zoom)
        {
            zoom = Math.Max(MinPanelZoom, Math.Min(MaxPanelZoom, zoom));
            Set(LifecycleBoardZoomKey, zoom.ToString("F2", CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Gets the path to the dock panel layout file.
        /// </summary>
        public string GetLayoutFilePath()
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MultiTerminal");
            return Path.Combine(folder, "layout.xml");
        }

        // Session persistence settings
        private const string SessionTerminalsKey = "SessionTerminals";
        private const string SessionLayoutKey = "SessionLayout";

        /// <summary>
        /// Gets the saved terminal sessions from the last run.
        /// </summary>
        /// <remarks>
        /// Stored as versioned JSON since task d71bb221 (pipeline Run 1); the legacy
        /// "dir|size|title[|paneKey|helper|spawnerPaneKey];..." form is still read. Both formats, the
        /// rule for when a legacy column can be trusted, and the pane-key checks are documented on
        /// <see cref="SessionTerminalsFormat"/>.
        /// </remarks>
        public List<TerminalSessionInfo> GetSessionTerminals()
        {
            string data = Get(SessionTerminalsKey);
            if (string.IsNullOrEmpty(data))
                return null;

            List<TerminalSessionInfo> result;
            try
            {
                result = SessionTerminalsFormat.Read(data);
            }
            catch
            {
                return null;
            }

            if (result == null)
            {
                System.Diagnostics.Trace.WriteLine("[SettingsService.GetSessionTerminals] Unrecognised SessionTerminals value; restoring no panes.");
                return null;
            }

            // Enforce MT's one-name-one-terminal invariant on READ: a corrupted store that
            // accumulated two same-named terminals (the duplicate-identity-restore bug, task
            // d14048ef) self-heals here, so a stale dup can't be re-materialized into a second
            // TerminalDocument / statusline renderer on restore. Empty/null titles are left
            // untouched — distinct unnamed terminals are legitimately distinct.
            result = DedupByCustomTitle(result, "GetSessionTerminals");

            // Every restored pane key is a well-formed GUID no other restored pane holds, and no link
            // points at an ambiguous one (pipeline Run 1). After the dedup, so a dropped duplicate
            // terminal's key does not count.
            SessionTerminalsFormat.NormalizePaneKeys(result);

            return result.Count > 0 ? result : null;
        }

        /// <summary>
        /// Drops later terminals that share a non-empty <see cref="TerminalSessionInfo.CustomTitle"/>
        /// (case-insensitive) with an earlier one — keeping the FIRST occurrence — so the persisted
        /// session list holds at most one terminal per agent name. Terminals with an empty/null
        /// CustomTitle are never collapsed (they are legitimately distinct unnamed terminals).
        /// Part of the durable fix for the duplicate-identity-restore status-bar bug (task d14048ef).
        /// </summary>
        private static List<TerminalSessionInfo> DedupByCustomTitle(List<TerminalSessionInfo> terminals, string context)
        {
            if (terminals == null || terminals.Count < 2)
                return terminals;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var deduped = new List<TerminalSessionInfo>(terminals.Count);
            foreach (var t in terminals)
            {
                string title = t?.CustomTitle;
                if (!string.IsNullOrEmpty(title) && !seen.Add(title))
                {
                    System.Diagnostics.Trace.WriteLine(
                        $"[SettingsService.{context}] Dropped duplicate terminal for agent '{title}' (one-name-one-terminal invariant)");
                    continue;
                }
                deduped.Add(t);
            }
            return deduped;
        }

        /// <summary>
        /// Saves the terminal sessions for the next run, as one line of versioned JSON (task
        /// d71bb221, pipeline Run 1): every field — directory, title, pane key, helper link — is
        /// escaped, so no value can reach another field. See <see cref="SessionTerminalsFormat"/>.
        /// </summary>
        public void SetSessionTerminals(List<TerminalSessionInfo> terminals)
        {
            if (terminals == null || terminals.Count == 0)
            {
                Remove(SessionTerminalsKey);
                return;
            }

            // Enforce the one-name-one-terminal invariant on WRITE too: even if two live
            // same-named TerminalDocuments somehow exist at save time, the store never grows a
            // duplicate that a later restore could re-materialize (task d14048ef).
            terminals = DedupByCustomTitle(terminals, "SetSessionTerminals");

            Set(SessionTerminalsKey, SessionTerminalsFormat.Write(terminals));
        }

        /// <summary>
        /// Gets the saved session layout preset name.
        /// </summary>
        public string GetSessionLayout()
        {
            return Get(SessionLayoutKey);
        }

        /// <summary>
        /// Saves the session layout preset name.
        /// </summary>
        public void SetSessionLayout(string layoutPreset)
        {
            if (string.IsNullOrEmpty(layoutPreset))
                Remove(SessionLayoutKey);
            else
                Set(SessionLayoutKey, layoutPreset);
        }

        /// <summary>
        /// Gets the default working directory for "Just Claude" sessions.
        /// Falls back to user profile directory if not set or path doesn't exist.
        /// </summary>
        public string GetDefaultWorkingDirectory()
        {
            string path = Get(DefaultWorkingDirectoryKey);
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                return path;
            return null;
        }

        /// <summary>
        /// Sets the default working directory for "Just Claude" sessions.
        /// </summary>
        public void SetDefaultWorkingDirectory(string path)
        {
            Set(DefaultWorkingDirectoryKey, path ?? "");
        }

        /// <summary>
        /// The three Claude model settings (ticket b0d2f090): Project model, Helper model, Subagent model.
        /// A key never stored reads as null, which <see cref="ClaudeModelLaunchPolicy"/> turns into its
        /// built-in default (opus, sonnet, sonnet), so a fresh install and an existing machine agree. The
        /// value "default" means Claude Code's own default (no flag). This is the only reader of the keys;
        /// launch sites ask the policy, not these.
        /// </summary>
        public ClaudeModelSettingsValues GetClaudeModelSettings() => new ClaudeModelSettingsValues
        {
            GlobalProjectModel = ClaudeModelLaunchPolicy.Normalize(Get(ClaudeProjectModelKey)),
            GlobalHelperModel = ClaudeModelLaunchPolicy.Normalize(Get(ClaudeHelperModelKey)),
            GlobalSubagentModel = ClaudeModelLaunchPolicy.Normalize(Get(ClaudeSubagentModelKey)),
        };

        /// <summary>
        /// Stores the three model settings. A blank value removes the key (back to the built-in default).
        /// The caller validates names first (<see cref="ClaudeModelLaunchPolicy.IsValidModelName"/>); a
        /// stored invalid name is still harmless, because the launch policy re-checks it.
        /// </summary>
        public void SetClaudeModelSettings(string projectModel, string helperModel, string subagentModel)
        {
            SetOrRemoveModel(ClaudeProjectModelKey, projectModel);
            SetOrRemoveModel(ClaudeHelperModelKey, helperModel);
            SetOrRemoveModel(ClaudeSubagentModelKey, subagentModel);
        }

        private const string ClaudePermissionModeKey = "ClaudePermissionMode";

        /// <summary>
        /// The stored global permission mode for the Claude terminals MT starts (ticket f5ba0186), or null when it
        /// was never set, which means Bypass. Returned as stored, so the launch can tell "never set" from a value
        /// this build does not know (<see cref="ClaudePermissionModePolicy.Decide"/>).
        /// </summary>
        public string GetClaudePermissionMode() => ClaudePermissionModePolicy.Normalize(Get(ClaudePermissionModeKey));

        public void SetClaudePermissionMode(ClaudePermissionMode mode) =>
            Set(ClaudePermissionModeKey, ClaudePermissionModePolicy.ToStorage(mode));

        private void SetOrRemoveModel(string key, string value)
        {
            string name = ClaudeModelLaunchPolicy.Normalize(value);
            if (name == null) Remove(key); else Set(key, name);
        }

        /// <summary>
        /// Max helpers at once (ticket 6294c8d9): how many helper terminals one project may run at the
        /// same time, unless the project overrides it. Missing, unreadable or outside
        /// <see cref="MaxHelpersSetting.Min"/>..<see cref="MaxHelpersSetting.Max"/> reads as
        /// <see cref="MaxHelpersSetting.Default"/> (4).
        /// </summary>
        public int GetMaxHelpersAtOnce() => MaxHelpersSetting.ReadGlobal(Get(MaxHelpersAtOnceKey));

        /// <summary>
        /// Stores Max helpers at once. A value outside 1..32 removes the key, so it reads as the default
        /// rather than as a number nobody chose; the Settings window refuses such a value before calling.
        /// </summary>
        public void SetMaxHelpersAtOnce(int value)
        {
            if (MaxHelpersSetting.IsValid(value))
                Set(MaxHelpersAtOnceKey, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            else
                Remove(MaxHelpersAtOnceKey);
        }

        /// <summary>
        /// The Quiet start value chosen for the last project created in the New Project dialog,
        /// which pre-fills the next one (Owner decision, GitHub #34 / task e0fa9d90). False until
        /// a project has been created with it, so the dialog starts at today's behaviour.
        /// </summary>
        public bool GetLastNewProjectQuietStart() =>
            string.Equals(Get(LastNewProjectQuietStartKey), "true", StringComparison.OrdinalIgnoreCase);

        /// <summary>Records the Quiet start value of the project the dialog just created.</summary>
        public void SetLastNewProjectQuietStart(bool quietStart) =>
            Set(LastNewProjectQuietStartKey, quietStart ? "true" : "false");

        /// <summary>
        /// Gets the last working directory.
        /// </summary>
        public string GetLastDirectory()
        {
            string path = Get(LastDirectoryKey);
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                return path;
            return null;
        }

        /// <summary>
        /// Sets the last working directory.
        /// </summary>
        public void SetLastDirectory(string path)
        {
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
            {
                Set(LastDirectoryKey, path);
                AddRecentDirectory(path);
            }
        }

        /// <summary>
        /// Gets the list of recent directories.
        /// </summary>
        public List<string> GetRecentDirectories()
        {
            var result = new List<string>();
            string stored = Get(RecentDirectoriesKey);
            if (string.IsNullOrEmpty(stored))
                return result;

            foreach (string path in stored.Split('|'))
            {
                if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                {
                    result.Add(path);
                    if (result.Count >= MaxRecentDirectories)
                        break;
                }
            }
            return result;
        }

        /// <summary>
        /// Adds a directory to the recent list (deduplicates and limits to max).
        /// </summary>
        public void AddRecentDirectory(string path)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
                return;

            var recent = GetRecentDirectories();

            // Remove if already exists (will be re-added at front)
            recent.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));

            // Add to front
            recent.Insert(0, path);

            // Limit to max
            if (recent.Count > MaxRecentDirectories)
                recent.RemoveRange(MaxRecentDirectories, recent.Count - MaxRecentDirectories);

            // Save
            Set(RecentDirectoriesKey, string.Join("|", recent));
        }

        /// <summary>
        /// Gets the provider assigned to the verifier pipeline role. Defaults to "claude".
        /// </summary>
        public string GetPipelineVerifier() =>
            NormalizePipelineProvider(Get(PipelineVerifierKey)) ?? PipelineProviderClaude;

        /// <summary>
        /// Sets the provider assigned to the verifier pipeline role.
        /// </summary>
        public void SetPipelineVerifier(string provider) =>
            Set(PipelineVerifierKey, NormalizePipelineProvider(provider) ?? PipelineProviderClaude);

        /// <summary>
        /// Gets the provider assigned to the code-reviewer pipeline role. Defaults to "claude".
        /// </summary>
        public string GetPipelineCodeReviewer() =>
            NormalizePipelineProvider(Get(PipelineCodeReviewerKey)) ?? PipelineProviderClaude;

        /// <summary>
        /// Sets the provider assigned to the code-reviewer pipeline role.
        /// </summary>
        public void SetPipelineCodeReviewer(string provider) =>
            Set(PipelineCodeReviewerKey, NormalizePipelineProvider(provider) ?? PipelineProviderClaude);

        /// <summary>
        /// Gets the provider assigned to the security-auditor pipeline role. Defaults to "claude".
        /// </summary>
        public string GetPipelineSecurityAuditor() =>
            NormalizePipelineProvider(Get(PipelineSecurityAuditorKey)) ?? PipelineProviderClaude;

        /// <summary>
        /// Sets the provider assigned to the security-auditor pipeline role.
        /// </summary>
        public void SetPipelineSecurityAuditor(string provider) =>
            Set(PipelineSecurityAuditorKey, NormalizePipelineProvider(provider) ?? PipelineProviderClaude);

        /// <summary>
        /// Gets the provider assigned to the debugger pipeline role. Defaults to "claude".
        /// </summary>
        public string GetPipelineDebugger() =>
            NormalizePipelineProvider(Get(PipelineDebuggerKey)) ?? PipelineProviderClaude;

        /// <summary>
        /// Sets the provider assigned to the debugger pipeline role.
        /// </summary>
        public void SetPipelineDebugger(string provider) =>
            Set(PipelineDebuggerKey, NormalizePipelineProvider(provider) ?? PipelineProviderClaude);

        /// <summary>
        /// Gets the provider assigned to the cross-model adversary pipeline role. Defaults to "off".
        /// </summary>
        public string GetPipelineCrossModelAdversary() =>
            NormalizePipelineProvider(Get(PipelineCrossModelAdversaryKey)) ?? PipelineProviderOff;

        /// <summary>
        /// Sets the provider assigned to the cross-model adversary pipeline role.
        /// </summary>
        public void SetPipelineCrossModelAdversary(string provider) =>
            Set(PipelineCrossModelAdversaryKey, NormalizePipelineProvider(provider) ?? PipelineProviderOff);

        private static string NormalizePipelineProvider(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            switch (value.Trim().ToLowerInvariant())
            {
                case PipelineProviderClaude: return PipelineProviderClaude;
                case PipelineProviderCodex: return PipelineProviderCodex;
                case PipelineProviderOff: return PipelineProviderOff;
                default: return null;
            }
        }

        // ----------------------------------------------------------------------------
        // Multi-Connect (self-service phone connectivity) — task 642c14e3.
        //
        // Per-install gateway/Tailscale/phone-auth/relay config stored settings-first; a
        // config resolver (MultiConnectConfig) falls back to appsettings(.Local).json when a
        // key is unset. CRITICAL: cleared fields must DELETE their line, never store "" — an
        // empty value would shadow a real appsettings fallback (Devils-Advocate HIGH). All
        // setters below route through SetOrRemove so clearing a field removes the key.
        //
        // The three secrets (phone password, relay ApiKey, push NotificationSecret) are
        // DPAPI-protected at rest (ProtectedData, CurrentUser) and stored as base64 of the
        // protected blob. settings.txt Load() splits on the FIRST '=', and the key prefixes
        // here contain no '=', so a base64 value's trailing '=' padding is preserved intact.
        // ----------------------------------------------------------------------------
        private const string MultiConnectGatewayPortKey = "MultiConnect.GatewayPort";
        private const string MultiConnectTailscaleEnabledKey = "MultiConnect.TailscaleEnabled";
        private const string MultiConnectTailscaleHostnameKey = "MultiConnect.TailscaleHostname";
        private const string MultiConnectTailscaleServePortKey = "MultiConnect.TailscaleServePort";
        private const string MultiConnectPhoneAuthUsernameKey = "MultiConnect.PhoneAuthUsername";
        private const string MultiConnectPhoneAuthPasswordKey = "MultiConnect.PhoneAuthPassword"; // DPAPI
        private const string MultiConnectNotificationSecretKey = "MultiConnect.NotificationSecret"; // DPAPI
        private const string MultiConnectVapidSubjectKey = "MultiConnect.VapidSubject";
        private const string MultiConnectRelayBaseUrlKey = "MultiConnect.RelayBaseUrl";
        private const string MultiConnectRelayApiKeyKey = "MultiConnect.RelayApiKey"; // DPAPI

        public const int DefaultMultiConnectGatewayPort = 5100;
        public const int DefaultMultiConnectTailscaleServePort = 443;

        /// <summary>
        /// Stores <paramref name="value"/> under <paramref name="key"/>, or REMOVES the key
        /// when the value is null-or-whitespace. This is the anti-shadow guard: a blank field
        /// must delete its settings line so the config resolver falls through to appsettings,
        /// never persist "" which would override a real fallback value.
        /// </summary>
        private void SetOrRemove(string key, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                Remove(key);
            else
                Set(key, value);
        }

        // --- Validated TCP port accessors (1-65535; null when unset → resolver falls back) ---

        /// <summary>Returns the configured gateway port, or null when unset/invalid (resolver falls back).</summary>
        public int? GetMultiConnectGatewayPort() => GetPort(MultiConnectGatewayPortKey);

        /// <summary>Sets (clamped 1-65535) or, when null, clears the gateway port.</summary>
        public void SetMultiConnectGatewayPort(int? port) => SetPort(MultiConnectGatewayPortKey, port);

        /// <summary>Returns the configured Tailscale serve port, or null when unset/invalid.</summary>
        public int? GetMultiConnectTailscaleServePort() => GetPort(MultiConnectTailscaleServePortKey);

        /// <summary>Sets (clamped 1-65535) or, when null, clears the Tailscale serve port.</summary>
        public void SetMultiConnectTailscaleServePort(int? port) => SetPort(MultiConnectTailscaleServePortKey, port);

        /// <summary>Reads a stored TCP port, returning null when unset or out of the 1-65535 range.</summary>
        private int? GetPort(string key)
        {
            string raw = Get(key);
            if (!string.IsNullOrWhiteSpace(raw) &&
                int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) &&
                port >= 1 && port <= 65535)
            {
                return port;
            }
            return null;
        }

        /// <summary>Stores a TCP port (clamped 1-65535) or removes the key when null.</summary>
        private void SetPort(string key, int? port)
        {
            if (port == null)
            {
                Remove(key);
                return;
            }
            int clamped = Math.Max(1, Math.Min(65535, port.Value));
            Set(key, clamped.ToString(CultureInfo.InvariantCulture));
        }

        // --- Tailscale enabled (true/false; null when unset) ---

        /// <summary>Returns whether Tailscale integration is enabled, or null when unset.</summary>
        public bool? GetMultiConnectTailscaleEnabled()
        {
            string raw = Get(MultiConnectTailscaleEnabledKey);
            if (string.IsNullOrWhiteSpace(raw)) return null;
            if (bool.TryParse(raw.Trim(), out bool b)) return b;
            string t = raw.Trim();
            return string.Equals(t, "1", StringComparison.Ordinal) ||
                   string.Equals(t, "on", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(t, "yes", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Sets or, when null, clears the Tailscale-enabled flag.</summary>
        public void SetMultiConnectTailscaleEnabled(bool? enabled)
        {
            if (enabled == null)
                Remove(MultiConnectTailscaleEnabledKey);
            else
                Set(MultiConnectTailscaleEnabledKey, enabled.Value ? "true" : "false");
        }

        // --- Plaintext string fields (null when unset; setters clear on blank) ---

        public string GetMultiConnectTailscaleHostname() => Get(MultiConnectTailscaleHostnameKey);
        public void SetMultiConnectTailscaleHostname(string value) => SetOrRemove(MultiConnectTailscaleHostnameKey, value);

        public string GetMultiConnectPhoneAuthUsername() => Get(MultiConnectPhoneAuthUsernameKey);
        public void SetMultiConnectPhoneAuthUsername(string value) => SetOrRemove(MultiConnectPhoneAuthUsernameKey, value);

        public string GetMultiConnectVapidSubject() => Get(MultiConnectVapidSubjectKey);
        public void SetMultiConnectVapidSubject(string value) => SetOrRemove(MultiConnectVapidSubjectKey, value);

        public string GetMultiConnectRelayBaseUrl() => Get(MultiConnectRelayBaseUrlKey);
        public void SetMultiConnectRelayBaseUrl(string value) => SetOrRemove(MultiConnectRelayBaseUrlKey, value);

        // --- DPAPI-protected secrets (decrypted on read; null when unset/undecryptable) ---

        public string GetMultiConnectPhoneAuthPassword() => GetProtected(MultiConnectPhoneAuthPasswordKey);
        public void SetMultiConnectPhoneAuthPassword(string value) => SetProtected(MultiConnectPhoneAuthPasswordKey, value);

        public string GetMultiConnectNotificationSecret() => GetProtected(MultiConnectNotificationSecretKey);
        public void SetMultiConnectNotificationSecret(string value) => SetProtected(MultiConnectNotificationSecretKey, value);

        public string GetMultiConnectRelayApiKey() => GetProtected(MultiConnectRelayApiKeyKey);
        public void SetMultiConnectRelayApiKey(string value) => SetProtected(MultiConnectRelayApiKeyKey, value);

        /// <summary>True when the phone-auth password secret has a stored value (without decrypting it).</summary>
        public bool HasMultiConnectPhoneAuthPassword() => !string.IsNullOrWhiteSpace(Get(MultiConnectPhoneAuthPasswordKey));

        /// <summary>True when the push notification secret has a stored value (without decrypting it).</summary>
        public bool HasMultiConnectNotificationSecret() => !string.IsNullOrWhiteSpace(Get(MultiConnectNotificationSecretKey));

        /// <summary>True when the relay ApiKey secret has a stored value (without decrypting it).</summary>
        public bool HasMultiConnectRelayApiKey() => !string.IsNullOrWhiteSpace(Get(MultiConnectRelayApiKeyKey));

        /// <summary>
        /// Reads a DPAPI-protected secret: base64-decode → ProtectedData.Unprotect (CurrentUser)
        /// → UTF-8. Returns null when unset or the blob can't be decrypted (corrupt, or written by
        /// a different Windows user), so a bad blob degrades to "unset" rather than throwing.
        /// </summary>
        internal string GetProtected(string key)
        {
            string stored = Get(key);
            if (string.IsNullOrWhiteSpace(stored)) return null;
            try
            {
                byte[] blob = Convert.FromBase64String(stored.Trim());
                byte[] clear = ProtectedData.Unprotect(blob, null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(clear);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MultiTerminal] Failed to unprotect secret '{key}': {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Stores a secret DPAPI-protected (CurrentUser scope) as base64, or removes the key when
        /// the value is null-or-whitespace. The plaintext never touches settings.txt.
        /// </summary>
        internal void SetProtected(string key, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                Remove(key);
                return;
            }
            try
            {
                byte[] clear = Encoding.UTF8.GetBytes(value);
                byte[] blob = ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser);
                Set(key, Convert.ToBase64String(blob));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MultiTerminal] Failed to protect secret '{key}': {ex.Message}");
            }
        }

        // ----------------------------------------------------------------------------
        // GitHub App identity (task b42b1883) — agents comment as a bot, not as the Owner.
        //
        // ⚠️ THE PRIVATE KEY GETS EXACTLY ONE COPY, AND IT LIVES HERE.
        // Never per-project, never in SQLite, never in a repo. `.claude/project.json` is
        // COMMITTED, so a key placed there would be published; MT's SQLite is readable by any
        // agent that can run a shell command. Either would rebuild the credential-exposure
        // problem this ticket exists to remove, with more moving parts. The routing values
        // (app id, slug, installation id) are deliberately NOT secret and NOT protected — they
        // say WHICH installation to authenticate as, never how to authenticate.
        //
        // What an agent is meant to hold is a ~1h installation token minted FROM this key by
        // TokenService, fetched per operation. The key itself never leaves this process.
        //
        // Honest limit, stated so nobody oversells it later: the PEM is long-lived and it IS on
        // disk. DPAPI (CurrentUser) means another Windows user on this machine cannot read it and
        // a copied settings.txt is inert elsewhere — it does NOT stop code running as this user.
        // The real gain is that the key is not directly usable against the API, tokens are narrow
        // and expire, and rotation is cheap.
        // ----------------------------------------------------------------------------
        private const string GitHubAppIdKey = "GitHub.App.Id";
        private const string GitHubAppSlugKey = "GitHub.App.Slug";
        private const string GitHubAppClientIdKey = "GitHub.App.ClientId";
        private const string GitHubAppDefaultInstallationIdKey = "GitHub.App.DefaultInstallationId";
        private const string GitHubAppPrivateKeyPemKey = "GitHub.App.PrivateKeyPem";      // DPAPI
        private const string GitHubAppClientSecretKey = "GitHub.App.ClientSecret";        // DPAPI
        private const string GitHubAppWebhookSecretKey = "GitHub.App.WebhookSecret";      // DPAPI

        // --- Non-secret routing: which App / which installation, never how to authenticate ---

        /// <summary>Numeric GitHub App id, or null when no App is registered.</summary>
        public string GetGitHubAppId() => Get(GitHubAppIdKey);

        /// <summary>Sets, or (null/blank) clears, the GitHub App id.</summary>
        public void SetGitHubAppId(string value) => SetOrRemove(GitHubAppIdKey, value);

        /// <summary>
        /// The App's slug (e.g. <c>clarionlive-agent</c>). Comments render as <c>{slug}[bot]</c>, so
        /// this is what the acceptance check compares against — worth storing rather than re-deriving.
        /// </summary>
        public string GetGitHubAppSlug() => Get(GitHubAppSlugKey);

        /// <summary>Sets, or (null/blank) clears, the App slug.</summary>
        public void SetGitHubAppSlug(string value) => SetOrRemove(GitHubAppSlugKey, value);

        /// <summary>OAuth client id from the manifest conversion. Semi-public; not protected.</summary>
        public string GetGitHubAppClientId() => Get(GitHubAppClientIdKey);

        /// <summary>Sets, or (null/blank) clears, the OAuth client id.</summary>
        public void SetGitHubAppClientId(string value) => SetOrRemove(GitHubAppClientIdKey, value);

        /// <summary>
        /// Fallback installation id used when a project declares no routing of its own. Both repos in
        /// play are under one account, so one installation covers them; per-project routing exists for
        /// the case where that stops being true, not because it is needed today.
        /// </summary>
        public string GetGitHubAppDefaultInstallationId() => Get(GitHubAppDefaultInstallationIdKey);

        /// <summary>Sets, or (null/blank) clears, the fallback installation id.</summary>
        public void SetGitHubAppDefaultInstallationId(string value) => SetOrRemove(GitHubAppDefaultInstallationIdKey, value);

        // --- DPAPI-protected App secrets (decrypted on read; null when unset/undecryptable) ---

        /// <summary>
        /// The App's RSA private key, PEM-encoded. Multi-line plaintext is fine: SetProtected stores the
        /// base64 of the DPAPI blob, which is a single line, and Load() splits on the FIRST '=' so the
        /// base64 padding survives intact.
        /// <para>⚠️ Callers must never log this, return it over REST, or place it in a process
        /// environment. It exists to sign a short-lived JWT inside MT and for nothing else.</para>
        /// </summary>
        public string GetGitHubAppPrivateKeyPem() => GetProtected(GitHubAppPrivateKeyPemKey);

        /// <summary>Stores the App private key DPAPI-protected, or (null/blank) removes it.</summary>
        public void SetGitHubAppPrivateKeyPem(string value) => SetProtected(GitHubAppPrivateKeyPemKey, value);

        /// <summary>OAuth client secret from the manifest conversion.</summary>
        public string GetGitHubAppClientSecret() => GetProtected(GitHubAppClientSecretKey);

        /// <summary>Stores the OAuth client secret DPAPI-protected, or (null/blank) removes it.</summary>
        public void SetGitHubAppClientSecret(string value) => SetProtected(GitHubAppClientSecretKey, value);

        /// <summary>
        /// Webhook secret returned by the manifest conversion. The manifest requests no webhook, so this
        /// is unused today — stored rather than discarded because it cannot be retrieved again later,
        /// and regenerating it means a new App.
        /// </summary>
        public string GetGitHubAppWebhookSecret() => GetProtected(GitHubAppWebhookSecretKey);

        /// <summary>Stores the webhook secret DPAPI-protected, or (null/blank) removes it.</summary>
        public void SetGitHubAppWebhookSecret(string value) => SetProtected(GitHubAppWebhookSecretKey, value);

        /// <summary>
        /// True when an App private key is stored, WITHOUT decrypting it. Use this for "is the bot
        /// configured?" checks so a status read never handles the key material.
        /// </summary>
        public bool HasGitHubAppPrivateKey() => !string.IsNullOrWhiteSpace(Get(GitHubAppPrivateKeyPemKey));

        /// <summary>
        /// True when the App is registered AND routable — an id and a key, which is the minimum needed
        /// to mint a token. Does not decrypt anything.
        /// </summary>
        public bool IsGitHubAppConfigured() =>
            !string.IsNullOrWhiteSpace(Get(GitHubAppIdKey)) && HasGitHubAppPrivateKey();

        /// <summary>
        /// Removes every stored GitHub App value, secret and routing alike.
        /// <para>This is the local half of revocation and exists because the ticket's acceptance is
        /// "revoking the installation stops agent access immediately, with no leftover credential that
        /// still works". Revoking on GitHub's side is what actually withdraws access; this makes sure MT
        /// is not left holding a key it will keep trying to sign with, and that a re-registration starts
        /// from nothing rather than inheriting half a previous App's identity.</para>
        /// </summary>
        public void ClearGitHubApp()
        {
            Remove(GitHubAppIdKey);
            Remove(GitHubAppSlugKey);
            Remove(GitHubAppClientIdKey);
            Remove(GitHubAppDefaultInstallationIdKey);
            Remove(GitHubAppPrivateKeyPemKey);
            Remove(GitHubAppClientSecretKey);
            Remove(GitHubAppWebhookSecretKey);
        }

        private void Load()
        {
            _settings.Clear();
            if (!File.Exists(_settingsPath)) return;
            try
            {
                foreach (var line in File.ReadAllLines(_settingsPath))
                {
                    if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq > 0)
                    {
                        string key = line.Substring(0, eq).Trim();
                        string value = line.Substring(eq + 1).Trim();
                        _settings[key] = value;
                    }
                }
            }
            catch { }
        }

        private void Save()
        {
            try
            {
                // Ensure folder exists (defensive - may have been deleted)
                string folder = Path.GetDirectoryName(_settingsPath);
                if (!Directory.Exists(folder))
                    Directory.CreateDirectory(folder);

                var sb = new StringBuilder();
                sb.AppendLine("# MultiTerminal Settings");
                sb.AppendLine($"# Updated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                sb.AppendLine();
                foreach (var kv in _settings)
                    sb.AppendLine($"{kv.Key}={kv.Value}");
                File.WriteAllText(_settingsPath, sb.ToString());
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MultiTerminal] Failed to save settings: {ex.Message}");
            }
        }
    }
}
