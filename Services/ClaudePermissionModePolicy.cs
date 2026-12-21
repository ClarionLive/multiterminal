using System.Globalization;
using System.Text.RegularExpressions;

namespace MultiTerminal.Services
{
    /// <summary>How a Claude terminal MT starts handles permissions (ticket f5ba0186).</summary>
    public enum ClaudePermissionMode
    {
        /// <summary><c>--dangerously-skip-permissions</c>: no checks. What MT always used before this setting.</summary>
        Bypass,

        /// <summary>Claude Code's auto mode: a classifier model reviews each action and blocks risky ones.</summary>
        Auto,

        /// <summary>Claude Code asks before edits and commands.</summary>
        Manual,
    }

    /// <summary>The outcome of <see cref="ClaudePermissionModePolicy.Decide"/>.</summary>
    public sealed class ClaudePermissionModeDecision
    {
        public ClaudePermissionMode Mode { get; set; }

        /// <summary>Which level chose <see cref="Mode"/>: project, global, built-in, or unreadable.</summary>
        public string Source { get; set; }

        /// <summary>Set when a stored value could not be used, or Manual was not used for an unattended launch; logged.</summary>
        public string Note { get; set; }
    }

    /// <summary>
    /// The one decision of which permission mode a Claude launch uses (ticket f5ba0186, Owner 2026-12-18).
    /// Every pane launch goes through <c>MainForm.WithLaunchExtraArgs</c>, which asks here; headless agents and the
    /// Oracle ask here as launches nobody watches. Pure.
    /// <para>Order: the project's choice; else the global one (Settings > General); else Bypass, so an update
    /// changes nothing.</para>
    /// <para>Manual is only for a terminal a person opened. A helper, a helper resumed with its PM or a
    /// terminal started from the phone would stop at a prompt nobody is watching, so it gets Auto instead.</para>
    /// <para>A stored value this build does not know, or a project that could not be read, never ends in Bypass:
    /// somebody chose something, and guessing the mode with no checks would be the one harmful guess. It is
    /// Manual for a terminal a person opened and Auto for any other.</para>
    /// </summary>
    public static class ClaudePermissionModePolicy
    {
        public const string BypassValue = "bypass";
        public const string AutoValue = "auto";
        public const string ManualValue = "manual";

        public static string ToStorage(ClaudePermissionMode mode) => mode switch
        {
            ClaudePermissionMode.Auto => AutoValue,
            ClaudePermissionMode.Manual => ManualValue,
            _ => BypassValue,
        };

        /// <summary>The value Claude Code's <c>--permission-mode</c> takes for a mode.</summary>
        public static string ToCliValue(ClaudePermissionMode mode) => mode switch
        {
            ClaudePermissionMode.Auto => "auto",
            ClaudePermissionMode.Manual => "default",
            _ => "bypassPermissions",
        };

        /// <summary>What Settings and the project settings page call a mode.</summary>
        public static string Label(ClaudePermissionMode mode) => mode switch
        {
            ClaudePermissionMode.Auto => "Auto (risky actions are blocked)",
            ClaudePermissionMode.Manual => "Manual (Claude asks first)",
            _ => "Bypass (no checks)",
        };

        /// <summary>A stored value trimmed and lower-cased; null when blank ("use the next level").</summary>
        public static string Normalize(string stored) =>
            string.IsNullOrWhiteSpace(stored) ? null : stored.Trim().ToLowerInvariant();

        public static bool TryParse(string stored, out ClaudePermissionMode mode)
        {
            switch (Normalize(stored))
            {
                case BypassValue: mode = ClaudePermissionMode.Bypass; return true;
                case AutoValue: mode = ClaudePermissionMode.Auto; return true;
                case ManualValue: mode = ClaudePermissionMode.Manual; return true;
                default: mode = ClaudePermissionMode.Manual; return false;
            }
        }

        /// <param name="projectValue">The launching project's stored choice; blank means "use the global setting".</param>
        /// <param name="globalValue">The stored global choice; blank means it was never set.</param>
        /// <param name="attended">True when a person opened this terminal at the desk.</param>
        /// <param name="projectUnreadable">True when the project's row could not be read, so its choice is unknown.</param>
        public static ClaudePermissionModeDecision Decide(string projectValue, string globalValue, bool attended, bool projectUnreadable = false)
        {
            ClaudePermissionMode safe = attended ? ClaudePermissionMode.Manual : ClaudePermissionMode.Auto;

            if (projectUnreadable)
                return new ClaudePermissionModeDecision { Mode = safe, Source = "unreadable", Note = $"The project's permission mode could not be read; using {safe}." };

            foreach (var (stored, source) in new[] { (Normalize(projectValue), "project"), (Normalize(globalValue), "global") })
            {
                if (stored == null)
                    continue;
                if (!TryParse(stored, out var mode))
                    return new ClaudePermissionModeDecision { Mode = safe, Source = "unreadable", Note = $"The {source} permission mode is not one this MultiTerminal knows; using {safe}." };
                if (mode == ClaudePermissionMode.Manual && !attended)
                    return new ClaudePermissionModeDecision { Mode = ClaudePermissionMode.Auto, Source = source, Note = "Manual is only for terminals a person opens; using Auto." };
                return new ClaudePermissionModeDecision { Mode = mode, Source = source };
            }

            return new ClaudePermissionModeDecision { Mode = ClaudePermissionMode.Bypass, Source = "built-in" };
        }

        private static readonly Regex VersionedModel = new Regex(
            @"^claude-(?<family>opus|sonnet|haiku)-(?<major>\d{1,2})(?:[-.](?<minor>\d{1,2}))?(?![\d])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>
        /// Why Claude Code's auto mode cannot run on <paramref name="model"/>, or null when it can or MT cannot
        /// tell (no model named, an alias such as "opus", a name of another shape). Auto mode needs Opus 4.6,
        /// Sonnet 4.6 or Haiku 5.5, or later, or a Fable model (code.claude.com/docs/en/permission-modes, read
        /// 2026-12-18). Per the same page Claude Code then starts in Manual by itself, never in Bypass. An old
        /// Claude Code or an administrator can also rule auto mode out; this does not see those.
        /// </summary>
        public static string WhyAutoIsUnavailable(string model)
        {
            if (string.IsNullOrWhiteSpace(model))
                return null;
            string name = model.Trim();
            string needs = $"Claude's auto mode does not work with the model '{name}' (it needs Opus 4.6, Sonnet 4.6 or Haiku 5.5, or later).";
            if (Regex.IsMatch(name, @"^claude-[1-3](?:-|\z)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase))
                return needs;   // claude-3-5-sonnet-...: the number came before the family name then

            var m = VersionedModel.Match(name);
            if (!m.Success)
                return null;
            int major = int.Parse(m.Groups["major"].Value, CultureInfo.InvariantCulture);
            int minor = m.Groups["minor"].Success ? int.Parse(m.Groups["minor"].Value, CultureInfo.InvariantCulture) : 0;
            bool haiku = m.Groups["family"].Value.Equals("haiku", System.StringComparison.OrdinalIgnoreCase);
            var (needMajor, needMinor) = haiku ? (5, 5) : (4, 6);
            return major > needMajor || (major == needMajor && minor >= needMinor) ? null : needs;
        }
    }
}
