using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace MultiTerminal.Services.Speech
{
    /// <summary>
    /// Turns an agent's written reply into the few sentences worth saying aloud (ticket 733eeaf4): the opening, the first
    /// later sentence that reports a problem, and the last question. Code blocks, tables, headings and emoji are never
    /// spoken; a path, link, commit or piece of code inside a sentence is named in plain words ("a file").
    /// </summary>
    public static class SpokenReplyText
    {
        /// <summary>The opening sentences stop being added once they reach this many characters.</summary>
        internal const int OpeningChars = 260;

        /// <summary>The longest single sentence spoken; a longer one is cut at a word.</summary>
        internal const int SentenceChars = 300;

        /// <summary>Only this much of a reply is looked at.</summary>
        internal const int MaxInputChars = 12_000;

        private const string KeptMarks = ".,;:!?'\"()[]%$&+/-";

        private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

        private static readonly Regex HtmlComment = Make(@"<!--.*?-->", RegexOptions.Singleline);
        private static readonly Regex Image = Make(@"!\[[^\]\n]*\]\([^)\n]*\)");
        private static readonly Regex Link = Make(@"\[([^\]\n]+)\]\([^)\n]*\)");
        private static readonly Regex InlineCode = Make(@"`+([^`\n]+)`+");
        private static readonly Regex Url = Make(@"\b(?:https?|file)://\S+", RegexOptions.IgnoreCase);
        private static readonly Regex WindowsPath = Make(@"(?<!\w)(?:[A-Za-z]:|\\)\\[^\s""'<>|]*");
        private static readonly Regex SlashPath = Make(@"(?<![\w/])[\w.~-]*(?:/[\w.~-]+){2,}/?");
        private static readonly Regex Hash = Make(@"\b(?=[0-9a-f]*[0-9])(?=[0-9a-f]*[a-f])[0-9a-f]{7,64}\b", RegexOptions.IgnoreCase);
        private static readonly Regex HtmlTag = Make(@"</?[A-Za-z][^<>\n]*>");
        private static readonly Regex ListMark = Make(@"^\s*(?:[-*+]|\d{1,3}[.)])\s+");
        private static readonly Regex EmptyBrackets = Make(@"[(\[]\s*[)\]]");
        private static readonly Regex Spaces = Make(@"\s+");
        private static readonly Regex SpaceBeforeMark = Make(@"\s+([.,;:!?])");
        private static readonly Regex Problem = Make(@"\b(?:fail(?:s|ed|ing|ures?)?|errors?|broken|blocked|warnings?|problems?|unable|(?:can|could|did|does|is|was|will|won)(?:not|n't|'t| not))\b", RegexOptions.IgnoreCase);
        private static readonly Regex FileName = Make(@"^[\w.~-]+\.[A-Za-z]\w{0,7}$|[\\/]");
        private static readonly Regex SentenceEnd = Make(@"(?<=[.!?][""')\]]*)\s+(?=[""'(\[]*[A-Z0-9])");

        /// <summary>The sentences to say, in order; empty when there is nothing worth saying.</summary>
        public static IReadOnlyList<string> Sentences(string reply)
        {
            if (string.IsNullOrWhiteSpace(reply)) return Array.Empty<string>();
            if (reply.Length > MaxInputChars)
            {
                // Keep both ends: the point is at the start and the question is at the end.
                int half = MaxInputChars / 2;
                reply = string.Concat(reply.AsSpan(0, half), "\n\n", reply.AsSpan(reply.Length - half));
            }

            try
            {
                return Choose(Prose(reply));
            }
            catch (RegexMatchTimeoutException)
            {
                return Array.Empty<string>();
            }
        }

        /// <summary>
        /// The sentences with "<paramref name="agent"/> here." in front (ticket 41e0cb05), so the Owner knows who is
        /// talking without looking. Only a name that reads as words is said; nothing is added when there is none or
        /// nothing to say.
        /// </summary>
        public static IReadOnlyList<string> WithName(IReadOnlyList<string> sentences, string agent)
        {
            string name = agent?.Trim();
            if (sentences == null || sentences.Count == 0 || string.IsNullOrEmpty(name) || name.Length > 40
                || !name.Any(char.IsLetter) || !name.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' or '\''))
                return sentences;
            return new[] { name.Replace('_', ' ').Replace('-', ' ') + " here." }.Concat(sentences).ToList();
        }

        private static Regex Make(string pattern, RegexOptions options = RegexOptions.None) =>
            new Regex(pattern, options | RegexOptions.CultureInvariant, RegexTimeout);

        private static List<string> Choose(List<string> all)
        {
            var chosen = new List<string>();
            int length = 0;
            foreach (string sentence in all)
            {
                if (chosen.Count > 0 && length + sentence.Length > OpeningChars) break;
                chosen.Add(sentence);
                length += sentence.Length;
            }

            var rest = all.Skip(chosen.Count).ToList();
            string question = rest.LastOrDefault(s => s.EndsWith('?'));
            string problem = rest.Find(s => !s.EndsWith('?') && Problem.IsMatch(s));
            if (problem != null) chosen.Add(problem); // "Done." must not hide "3 tests still fail."
            if (question != null) chosen.Add(question);
            return chosen;
        }

        private static List<string> Prose(string reply)
        {
            var sentences = new List<string>();
            string fence = null;
            var paragraph = new StringBuilder();

            void Flush()
            {
                if (paragraph.Length == 0) return;
                AddSentences(paragraph.ToString(), sentences);
                paragraph.Clear();
            }

            foreach (string raw in HtmlComment.Replace(reply, " ").Split('\n'))
            {
                string line = raw.Trim();
                string mark = line.StartsWith("```", StringComparison.Ordinal) ? "```"
                    : line.StartsWith("~~~", StringComparison.Ordinal) ? "~~~" : null;
                if (fence != null)
                {
                    if (mark == fence) fence = null;
                    continue;
                }

                if (mark != null)
                {
                    Flush();
                    fence = mark;
                    continue;
                }

                // Blank lines, headings, table rows and rules end a paragraph and are not spoken.
                if (line.Length == 0 || line[0] == '#' || line[0] == '|' || line.All(c => c is '-' or '*' or '_' or '='))
                {
                    Flush();
                    continue;
                }

                while (line.StartsWith('>')) line = line.Substring(1).TrimStart();
                if (ListMark.IsMatch(line))
                {
                    Flush();
                    line = ListMark.Replace(line, string.Empty);
                }

                paragraph.Append(line).Append(' ');
            }

            Flush();
            return sentences;
        }

        private static void AddSentences(string paragraph, List<string> into)
        {
            foreach (string part in SentenceEnd.Split(Speakable(paragraph)))
            {
                string s = part.Trim().TrimStart('-', ',', ';', ':', '.', ' ');

                // "Here is what changed:" introduces something that is not going to be spoken.
                if (s.EndsWith(':') || s.Count(char.IsLetter) < 2) continue;
                if (s.Length > SentenceChars)
                {
                    int cut = s.LastIndexOf(' ', SentenceChars);
                    s = s.Substring(0, cut > 0 ? cut : SentenceChars).TrimEnd(',', ';', ':', ' ');
                }

                if (!s.TrimEnd('"', '\'', ')', ']').EndsWith('.') && !s.EndsWith('!') && !s.EndsWith('?')) s += ".";
                into.Add(s);
            }
        }

        private static string Speakable(string text)
        {
            text = Image.Replace(text, " ");
            text = Link.Replace(text, "$1");
            text = InlineCode.Replace(text, m => InWords(m.Groups[1].Value));
            text = Url.Replace(text, "a link");
            text = WindowsPath.Replace(text, "a file");
            text = SlashPath.Replace(text, "a file");
            text = Hash.Replace(text, "a commit");
            text = HtmlTag.Replace(text, " ");
            text = text.Replace("**", string.Empty, StringComparison.Ordinal).Replace("__", string.Empty, StringComparison.Ordinal);

            var kept = new StringBuilder(text.Length);
            foreach (Rune rune in text.EnumerateRunes())
            {
                switch (rune.Value)
                {
                    case '\u2018' or '\u2019':
                        kept.Append('\'');
                        break;
                    case '\u2013' or '\u2014':
                        kept.Append(", ");
                        break;
                    case '\u2026':
                        kept.Append('.');
                        break;
                    default:
                        bool keep = Rune.IsLetterOrDigit(rune) || (rune.IsAscii && KeptMarks.Contains((char)rune.Value));
                        kept.Append(keep ? rune.ToString() : " ");
                        break;
                }
            }

            text = EmptyBrackets.Replace(kept.ToString(), " ");
            text = Spaces.Replace(text, " ");
            return SpaceBeforeMark.Replace(text, "$1").Trim();
        }

        /// <summary>Inline code is said only when it reads as a word or two ("deployed", "git push"), never symbols or NamesLikeThis.</summary>
        private static string InWords(string code)
        {
            if (code.Length <= 30 && code.All(c => char.IsLetter(c) || c is ' ' or '-') && !code.Skip(1).Any(char.IsUpper)) return code;
            if (Hash.IsMatch(code) && !code.Contains(' ')) return "a commit";
            return !code.Contains(' ') && FileName.IsMatch(code) ? "a file" : "some code";
        }
    }
}
