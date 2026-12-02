using System;
using System.Collections.Generic;
using System.Text;

namespace CoreAI.Ai.Npc
{
    /// <summary>Text rules of the NPC block: name matching in chat lines and cleaning a model reply into a spoken line.</summary>
    public static class NpcText
    {
        /// <summary>
        /// Index of the first whole-word, case-insensitive mention of <paramref name="name"/> in
        /// <paramref name="text"/>, or -1. A mention is whole when the characters around it are not letters or
        /// digits, so "Bob" matches "bob, hi" and "@Bob" but not "Bobby".
        /// </summary>
        public static int IndexOfName(string text, string name)
        {
            if (string.IsNullOrEmpty(value: text) || string.IsNullOrWhiteSpace(value: name)) return -1;

            string needle = name.Trim();
            int start = 0;
            while (start <= text.Length - needle.Length)
            {
                int found = text.IndexOf(value: needle, startIndex: start,
                    comparisonType: StringComparison.OrdinalIgnoreCase);
                if (found < 0) return -1;

                int end = found + needle.Length;
                bool startsWord = found == 0 || !char.IsLetterOrDigit(c: text[index: found - 1]);
                bool endsWord = end >= text.Length || !char.IsLetterOrDigit(c: text[index: end]);
                if (startsWord && endsWord) return found;

                start = found + 1;
            }

            return -1;
        }

        /// <summary>The earliest whole-word mention of any of <paramref name="names"/>, or -1.</summary>
        public static int IndexOfAnyName(string text, IReadOnlyList<string> names)
        {
            int best = -1;
            if (names == null) return best;

            foreach (string name in names)
            {
                int index = IndexOfName(text: text, name: name);
                if (index >= 0 && (best < 0 || index < best)) best = index;
            }

            return best;
        }

        /// <summary>Marker appended when <see cref="Clamp"/> discards text.</summary>
        public const string CutMarker = "…";

        /// <summary>
        /// Cuts <paramref name="text"/> to <paramref name="maxCharacters"/> (0 or less keeps it), never splitting a
        /// surrogate pair, and marks the discarded tail with <see cref="CutMarker"/>. A cap too small to hold the
        /// marker and one character returns the marker alone, so a cut is never silent and never exceeds the cap.
        /// </summary>
        public static string Clamp(string text, int maxCharacters)
        {
            string value = text ?? "";
            if (maxCharacters <= 0 || value.Length <= maxCharacters) return value;
            if (maxCharacters <= CutMarker.Length) return CutMarker;

            int cut = maxCharacters - CutMarker.Length;
            if (cut > 0 && char.IsHighSurrogate(c: value[index: cut - 1])) cut--;

            return value.Substring(startIndex: 0, length: cut) + CutMarker;
        }

        /// <summary>Cuts without a marker, for callers that add their own ellipsis; 0 or less keeps nothing.</summary>
        private static string ClampPrefix(string text, int maxCharacters)
        {
            string value = text ?? "";
            if (maxCharacters <= 0) return "";
            if (value.Length <= maxCharacters) return value;

            int cut = maxCharacters;
            if (cut > 0 && char.IsHighSurrogate(c: value[index: cut - 1])) cut--;

            return value.Substring(startIndex: 0, length: cut);
        }

        /// <summary>
        /// Turns a raw model reply into one spoken line: drops a leading "<paramref name="npcName"/>:" the model
        /// sometimes echoes, outer quotes and stage directions in asterisks, folds line breaks and runs of spaces,
        /// and cuts at <paramref name="maxCharacters"/> on a word boundary with an ellipsis.
        /// </summary>
        public static string CleanReply(string raw, string npcName, int maxCharacters)
        {
            string text = (raw ?? "").Trim();
            text = StripSpeakerPrefix(text: text, npcName: npcName);
            text = StripStageDirections(text: text);
            text = CollapseWhitespace(text: text).Trim();
            text = StripOuterQuotes(text: text).Trim();
            if (maxCharacters > 0 && text.Length > maxCharacters)
            {
                int cut = text.LastIndexOf(value: ' ', startIndex: Math.Max(val1: 0, val2: maxCharacters - 1));
                if (cut < maxCharacters / 2) cut = maxCharacters - 1;

                text = ClampPrefix(text: text, maxCharacters: cut).TrimEnd() + CutMarker;
            }

            return text;
        }

        private static string StripSpeakerPrefix(string text, string npcName)
        {
            string name = (npcName ?? "").Trim();
            if (name.Length == 0 || text.Length <= name.Length) return text;

            if (text.StartsWith(value: name, comparisonType: StringComparison.OrdinalIgnoreCase))
            {
                int index = name.Length;
                while (index < text.Length && text[index: index] == ' ') index++;

                if (index < text.Length && text[index: index] == ':')
                    return text.Substring(startIndex: index + 1).TrimStart();
            }

            return text;
        }

        private static string StripStageDirections(string text)
        {
            if (text.IndexOf(value: '*') < 0) return text;

            StringBuilder sb = new(capacity: text.Length);
            int index = 0;
            while (index < text.Length)
            {
                char c = text[index: index];
                if (c == '*')
                {
                    int close = text.IndexOf(value: '*', startIndex: index + 1);
                    if (close > index)
                    {
                        index = close + 1;
                        continue;
                    }
                }

                sb.Append(value: c);
                index++;
            }

            string stripped = sb.ToString();
            return stripped.Trim().Length == 0 ? text.Replace(oldValue: "*", newValue: "") : stripped;
        }

        private static string CollapseWhitespace(string text)
        {
            StringBuilder sb = new(capacity: text.Length);
            bool lastWasSpace = false;
            foreach (char c in text)
            {
                if (char.IsWhiteSpace(c: c))
                {
                    if (!lastWasSpace) sb.Append(value: ' ');

                    lastWasSpace = true;
                    continue;
                }

                sb.Append(value: c);
                lastWasSpace = false;
            }

            return sb.ToString();
        }

        private static string StripOuterQuotes(string text)
        {
            if (text.Length >= 2)
            {
                char first = text[index: 0];
                char last = text[index: text.Length - 1];
                if ((first == '"' && last == '"') || (first == '“' && last == '”') ||
                    (first == '\'' && last == '\''))
                    return text.Substring(startIndex: 1, length: text.Length - 2);
            }

            return text;
        }
    }
}
