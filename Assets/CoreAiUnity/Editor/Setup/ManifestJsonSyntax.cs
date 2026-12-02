namespace CoreAI.Editor
{
    /// <summary>
    /// Strict JSON syntax check (RFC 8259) for edits of <c>Packages/manifest.json</c>, written without Newtonsoft:
    /// the setup assembly must compile in a project where Newtonsoft is missing, since that is one of the faults
    /// its menus repair. Only syntax is checked; the root must be an object, as in every package manifest.
    /// </summary>
    internal static class ManifestJsonSyntax
    {
        private const int MaxDepth = 256;

        /// <summary>True when <paramref name="text"/> is one JSON object and nothing else but whitespace.</summary>
        internal static bool IsObject(string text)
        {
            if (text == null) return false;

            int index = 0;
            SkipWhitespace(text: text, index: ref index);
            if (index >= text.Length || text[index: index] != '{' ||
                !TryValue(text: text, index: ref index, depth: 0)) return false;

            SkipWhitespace(text: text, index: ref index);
            return index == text.Length;
        }

        private static bool TryValue(string text, ref int index, int depth)
        {
            if (index >= text.Length || depth > MaxDepth) return false;

            switch (text[index: index])
            {
                case '{':
                    return TryObject(text: text, index: ref index, depth: depth + 1);
                case '[':
                    return TryArray(text: text, index: ref index, depth: depth + 1);
                case '"':
                    return TryString(text: text, index: ref index);
                case 't':
                    return TryLiteral(text: text, index: ref index, literal: "true");
                case 'f':
                    return TryLiteral(text: text, index: ref index, literal: "false");
                case 'n':
                    return TryLiteral(text: text, index: ref index, literal: "null");
                default:
                    return TryNumber(text: text, index: ref index);
            }
        }

        private static bool TryObject(string text, ref int index, int depth)
        {
            index++;
            SkipWhitespace(text: text, index: ref index);
            if (index < text.Length && text[index: index] == '}')
            {
                index++;
                return true;
            }

            while (true)
            {
                SkipWhitespace(text: text, index: ref index);
                if (index >= text.Length || text[index: index] != '"' || !TryString(text: text, index: ref index))
                    return false;

                SkipWhitespace(text: text, index: ref index);
                if (index >= text.Length || text[index: index] != ':') return false;

                index++;
                SkipWhitespace(text: text, index: ref index);
                if (!TryValue(text: text, index: ref index, depth: depth)) return false;

                SkipWhitespace(text: text, index: ref index);
                if (index >= text.Length) return false;

                char separator = text[index: index++];
                if (separator == '}') return true;

                if (separator != ',') return false;
            }
        }

        private static bool TryArray(string text, ref int index, int depth)
        {
            index++;
            SkipWhitespace(text: text, index: ref index);
            if (index < text.Length && text[index: index] == ']')
            {
                index++;
                return true;
            }

            while (true)
            {
                SkipWhitespace(text: text, index: ref index);
                if (!TryValue(text: text, index: ref index, depth: depth)) return false;

                SkipWhitespace(text: text, index: ref index);
                if (index >= text.Length) return false;

                char separator = text[index: index++];
                if (separator == ']') return true;

                if (separator != ',') return false;
            }
        }

        private static bool TryString(string text, ref int index)
        {
            index++;
            while (index < text.Length)
            {
                char c = text[index: index++];
                if (c == '"') return true;

                if (c < ' ') return false;

                if (c != '\\') continue;

                if (index >= text.Length) return false;

                char escape = text[index: index++];
                if (escape == 'u')
                    for (int digit = 0; digit < 4; digit++)
                    {
                        if (index >= text.Length || !IsHexDigit(c: text[index: index])) return false;

                        index++;
                    }
                else if ("\"\\/bfnrt".IndexOf(value: escape) < 0) return false;
            }

            return false;
        }

        private static bool TryNumber(string text, ref int index)
        {
            if (index < text.Length && text[index: index] == '-') index++;

            if (index >= text.Length) return false;

            if (text[index: index] == '0')
                index++;
            else if (text[index: index] >= '1' && text[index: index] <= '9')
                SkipDigits(text: text, index: ref index);
            else
                return false;

            if (index < text.Length && text[index: index] == '.')
            {
                index++;
                if (!StartsWithDigit(text: text, index: index)) return false;

                SkipDigits(text: text, index: ref index);
            }

            if (index < text.Length && (text[index: index] == 'e' || text[index: index] == 'E'))
            {
                index++;
                if (index < text.Length && (text[index: index] == '+' || text[index: index] == '-')) index++;

                if (!StartsWithDigit(text: text, index: index)) return false;

                SkipDigits(text: text, index: ref index);
            }

            return true;
        }

        private static bool TryLiteral(string text, ref int index, string literal)
        {
            if (index + literal.Length > text.Length ||
                string.CompareOrdinal(strA: text, indexA: index, strB: literal, indexB: 0, length: literal.Length) != 0)
                return false;

            index += literal.Length;
            return true;
        }

        private static void SkipWhitespace(string text, ref int index)
        {
            while (index < text.Length &&
                   (text[index: index] == ' ' || text[index: index] == '\t' || text[index: index] == '\n' ||
                    text[index: index] == '\r'))
                index++;
        }

        private static void SkipDigits(string text, ref int index)
        {
            while (StartsWithDigit(text: text, index: index)) index++;
        }

        private static bool StartsWithDigit(string text, int index)
        {
            return index < text.Length && text[index: index] >= '0' && text[index: index] <= '9';
        }

        private static bool IsHexDigit(char c)
        {
            return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
        }
    }
}
