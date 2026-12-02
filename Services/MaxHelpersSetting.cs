using System.Globalization;

namespace MultiTerminal.Services
{
    /// <summary>
    /// "Max helpers at once" (ticket 6294c8d9): how many helper terminals one project may run at the same
    /// time. A global value in Settings (<see cref="SettingsService.GetMaxHelpersAtOnce"/>) and an optional
    /// per-project override (<c>projects.max_helpers</c>, NULL = use the global). Pure: the one place the
    /// range, the default and the "blank means use global" rule live, so the Settings window, the project
    /// settings form, the New Project window and the spawn check cannot disagree.
    /// </summary>
    public static class MaxHelpersSetting
    {
        public const int Min = 1;
        public const int Max = 32;
        public const int Default = 4;

        /// <summary>True when <paramref name="value"/> is in the accepted range.</summary>
        public static bool IsValid(int value) => value >= Min && value <= Max;

        /// <summary>
        /// Reads a typed or stored value: a whole number in range, else null (blank, text, out of range).
        /// </summary>
        public static int? Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;
            return int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && IsValid(value)
                ? value
                : null;
        }

        /// <summary>The global value from its stored text: missing, unreadable or out of range reads as <see cref="Default"/>.</summary>
        public static int ReadGlobal(string stored) => Parse(stored) ?? Default;

        /// <summary>
        /// A project's override as stored in <c>projects.max_helpers</c>: the number as text, or null for
        /// blank ("use the global setting"). Invalid text (not a number, or outside 1..32) is NOT dropped:
        /// it is returned trimmed, so the save sees a change and <see cref="ValidateProjectValue"/> then
        /// refuses it with the reason. Returning null instead would silently clear the override. Invalid
        /// text is never written.
        /// </summary>
        public static string NormalizeProjectValue(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;
            int? value = Parse(text);
            return value.HasValue ? value.Value.ToString(CultureInfo.InvariantCulture) : text.Trim();
        }

        /// <summary>Null when the project field's text may be saved (blank or 1..32), else the reason.</summary>
        public static string ValidateProjectValue(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || Parse(text).HasValue)
                return null;
            return RangeMessage + " Leave it blank to use the global setting.";
        }

        /// <summary>
        /// The one wording for an out-of-range value, shown by the Settings window, the New Project window and
        /// (with the blank hint) the project settings form.
        /// </summary>
        public static readonly string RangeMessage =
            $"Max helpers at once must be a whole number from {Min} to {Max}.";

        /// <summary>
        /// What the New Project window stores for the project: null (follow the global setting) when the
        /// chosen value equals the global one or is out of range, else the chosen value. A project created
        /// with the prefilled value therefore keeps following the global setting if it changes later.
        /// </summary>
        public static int? ForNewProject(int chosen, int global) =>
            !IsValid(chosen) || chosen == global ? null : chosen;

        /// <summary>The limit a project runs under: its own valid override, else the global value.</summary>
        public static int Effective(int? projectValue, int global) =>
            projectValue.HasValue && IsValid(projectValue.Value) ? projectValue.Value : (IsValid(global) ? global : Default);
    }
}
