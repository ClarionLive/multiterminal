using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace MultiTerminal.Services
{
    /// <summary>
    /// A block reference that was replaced: which block, which version's text went in, who wrote that version,
    /// and whether the job PINNED it (<c>{{block:name@N}}</c>). A pinned use is a deliberate choice of that
    /// version, so a later save does not make it stale.
    /// </summary>
    public sealed record BriefBlockUse(string Name, int Version, bool Pinned = false, string CreatedBy = null);

    /// <summary>What <see cref="BriefBlockExpander.Expand"/> produced.</summary>
    /// <summary>
    /// What <see cref="BriefBlockExpander.Expand"/> produced. <see cref="ExpandedLength"/> is the size the text has
    /// (or, when <see cref="OverLimit"/>, WOULD have had: it was not built). <see cref="NearMisses"/> are
    /// reference-like strings that are not well-formed and were left as they are.
    /// </summary>
    public sealed record BriefBlockExpansion(
        string Text,
        IReadOnlyList<BriefBlockUse> Used,
        IReadOnlyList<string> Missing,
        long ExpandedLength,
        bool OverLimit,
        IReadOnlyList<string> NearMisses)
    {
        public bool Success => Missing.Count == 0 && !OverLimit;
    }

    /// <summary>
    /// Replaces <c>{{block:name}}</c> (latest version) and <c>{{block:name@N}}</c> (version N) in a spawn
    /// job with the saved blocks' text (task 744d5641).
    ///
    /// <para><b>One pass.</b> Text that came FROM a block is not scanned again, so a block that mentions
    /// <c>{{block:x}}</c> passes it through literally. That rules out cycles and makes the output size
    /// computable from the references alone.</para>
    ///
    /// <para><b>All or nothing.</b> Every reference that does not resolve is reported, and a caller must
    /// refuse the job rather than send a helper a brief with a hole in it.</para>
    ///
    /// <para>Anything that is not a well-formed reference, such as <c>{{block:Bad Name}}</c> or
    /// <c>{{ block:x }}</c>, is left untouched, so ordinary braces in a brief never change meaning; a
    /// reference-LIKE string is still reported in <see cref="BriefBlockExpansion.NearMisses"/>, so a typo is
    /// not mistaken for "no blocks used".</para>
    /// </summary>
    public static class BriefBlockExpander
    {
        // The name is BriefBlockStore's own rule, shared rather than copied; the version is 1-9 digits.
        private static readonly Regex Reference = new(
            @"\{\{block:(?<name>" + BriefBlockStore.NameBody + @")(?:@(?<version>[1-9][0-9]{0,8}))?\}\}",
            RegexOptions.CultureInvariant);

        /// <summary>
        /// Anything that looks like a block reference, well-formed or not. Used only to REPORT near misses
        /// ({{block:Standing-Rules}}, {{ block:x }}), which are otherwise passed through silently.
        /// </summary>
        private static readonly Regex LooseReference = new(@"\{\{\s*block\s*:[^{}]{0,80}\}\}", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>True when <paramref name="text"/> contains at least one well-formed reference.</summary>
        public static bool HasReferences(string text) => !string.IsNullOrEmpty(text) && Reference.IsMatch(text);

        /// <summary>
        /// Expands every reference in <paramref name="text"/> using <paramref name="lookup"/>
        /// (name, version or null for latest) → block or null. Each distinct reference is looked up once.
        /// <paramref name="maxChars"/> (0 = no bound) is checked BEFORE the text is built: the resolved lengths
        /// are summed first, so a short job repeating a large block many times cannot allocate megabytes on its
        /// way to a refusal (pipeline Run 1, security).
        /// </summary>
        public static BriefBlockExpansion Expand(string text, Func<string, int?, BriefBlock> lookup, int maxChars = 0)
        {
            ArgumentNullException.ThrowIfNull(lookup);
            var used = new List<BriefBlockUse>();
            var missing = new List<string>();
            var nearMisses = new List<string>();
            if (string.IsNullOrEmpty(text))
                return new BriefBlockExpansion(text, used, missing, 0, false, nearMisses);

            foreach (Match loose in LooseReference.Matches(text))
            {
                if (!Reference.IsMatch(loose.Value) && !nearMisses.Contains(loose.Value))
                    nearMisses.Add(loose.Value);
            }

            var resolved = new Dictionary<string, BriefBlock>(StringComparer.Ordinal);
            long length = text.Length;
            foreach (Match m in Reference.Matches(text))
            {
                bool pinned = m.Groups["version"].Success;
                if (!resolved.TryGetValue(m.Value, out BriefBlock block))
                {
                    string name = m.Groups["name"].Value;
                    int? version = pinned
                        ? int.Parse(m.Groups["version"].Value, NumberStyles.None, CultureInfo.InvariantCulture)
                        : null;

                    block = lookup(name, version);
                    resolved[m.Value] = block;
                    if (block == null)
                        missing.Add(version.HasValue ? $"{name}@{version}" : name);
                }

                if (block == null)
                    continue;

                length += block.Content.Length - m.Length;

                // One entry per (name, version). It counts as pinned only if EVERY use of it was pinned: a
                // single {{block:name}} use means the job asked for "latest", so a later save makes it stale.
                int at = used.FindIndex(u => u.Name == block.Name && u.Version == block.Version);
                if (at < 0)
                    used.Add(new BriefBlockUse(block.Name, block.Version, pinned, block.CreatedBy));
                else if (used[at].Pinned && !pinned)
                    used[at] = used[at] with { Pinned = false };
            }

            bool overLimit = maxChars > 0 && length > maxChars;
            if (missing.Count > 0 || overLimit)
                return new BriefBlockExpansion(text, used, missing, length, overLimit, nearMisses);

            string expanded = Reference.Replace(text, m => resolved[m.Value].Content);
            return new BriefBlockExpansion(expanded, used, missing, length, false, nearMisses);
        }
    }
}
