using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace MultiTerminal.Services
{
    /// <summary>A block reference that was replaced: which block, and which version's text went in.</summary>
    public sealed record BriefBlockUse(string Name, int Version);

    /// <summary>What <see cref="BriefBlockExpander.Expand"/> produced.</summary>
    public sealed record BriefBlockExpansion(string Text, IReadOnlyList<BriefBlockUse> Used, IReadOnlyList<string> Missing)
    {
        public bool Success => Missing.Count == 0;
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
    /// <c>{{ block:x }}</c>, is left untouched and is not reported: the syntax is exact so that ordinary
    /// braces in a brief never change meaning.</para>
    /// </summary>
    public static class BriefBlockExpander
    {
        // Name shape matches BriefBlockStore.NamePattern; the version is 1-9 digits.
        private static readonly Regex Reference = new(
            @"\{\{block:(?<name>[a-z0-9][a-z0-9._-]{0,63})(?:@(?<version>[1-9][0-9]{0,8}))?\}\}",
            RegexOptions.CultureInvariant);

        /// <summary>True when <paramref name="text"/> contains at least one well-formed reference.</summary>
        public static bool HasReferences(string text) => !string.IsNullOrEmpty(text) && Reference.IsMatch(text);

        /// <summary>
        /// Expands every reference in <paramref name="text"/> using <paramref name="lookup"/>
        /// (name, version or null for latest) → block or null. Each distinct reference is looked up once.
        /// </summary>
        public static BriefBlockExpansion Expand(string text, Func<string, int?, BriefBlock> lookup)
        {
            ArgumentNullException.ThrowIfNull(lookup);
            var used = new List<BriefBlockUse>();
            var missing = new List<string>();
            if (string.IsNullOrEmpty(text))
                return new BriefBlockExpansion(text, used, missing);

            var resolved = new Dictionary<string, BriefBlock>(StringComparer.Ordinal);
            foreach (Match m in Reference.Matches(text))
            {
                if (resolved.ContainsKey(m.Value))
                    continue;

                string name = m.Groups["name"].Value;
                int? version = m.Groups["version"].Success
                    ? int.Parse(m.Groups["version"].Value, NumberStyles.None, CultureInfo.InvariantCulture)
                    : null;

                BriefBlock block = lookup(name, version);
                resolved[m.Value] = block;
                if (block == null)
                {
                    missing.Add(version.HasValue ? $"{name}@{version}" : name);
                }
                else if (!used.Exists(u => u.Name == block.Name && u.Version == block.Version))
                {
                    used.Add(new BriefBlockUse(block.Name, block.Version));
                }
            }

            if (missing.Count > 0)
                return new BriefBlockExpansion(text, used, missing);

            string expanded = Reference.Replace(text, m => resolved[m.Value].Content);
            return new BriefBlockExpansion(expanded, used, missing);
        }
    }
}
