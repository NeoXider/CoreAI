using System;
using System.Collections.Generic;
using System.Globalization;

namespace CoreAI.RuntimeUi
{
    /// <summary>
    /// Parses USS value text into typed <see cref="UssValue"/>s for the supported properties. Text that
    /// still contains <c>var()</c> must be substituted first (<see cref="UssVarSubstitution"/>).
    /// </summary>
    public static class UssValueParser
    {
        private static readonly HashSet<string> Easings = new(comparer: StringComparer.Ordinal)
        {
            "ease", "ease-in", "ease-out", "ease-in-out", "linear", "ease-in-sine", "ease-out-sine",
            "ease-in-out-sine", "ease-in-cubic", "ease-out-cubic", "ease-in-out-cubic", "ease-in-circ",
            "ease-out-circ", "ease-in-out-circ", "ease-in-elastic", "ease-out-elastic", "ease-in-out-elastic",
            "ease-in-back", "ease-out-back", "ease-in-out-back", "ease-in-bounce", "ease-out-bounce",
            "ease-in-out-bounce"
        };

        /// <summary>True for an easing name USS accepts in <c>transition-timing-function</c>.</summary>
        public static bool IsEasing(string name)
        {
            return name != null && Easings.Contains(item: name);
        }

        /// <summary>Parses the value of one longhand.</summary>
        /// <param name="spec">The property.</param>
        /// <param name="text">Value text without <c>var()</c>.</param>
        /// <param name="value">The typed value.</param>
        /// <param name="error">Why the text was refused.</param>
        public static bool TryParseLonghand(UssPropertySpec spec, string text, out UssValue value, out string error)
        {
            value = default;
            error = null;
            if (spec == null)
            {
                error = "unknown property";
                return false;
            }

            string trimmed = (text ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                error = "the value is empty";
                return false;
            }

            if (string.Equals(a: trimmed, b: UssKeywords.Initial, comparisonType: StringComparison.OrdinalIgnoreCase))
            {
                value = UssValue.Initial;
                return true;
            }

            switch (spec.Kind)
            {
                case UssPropertyKind.Keyword:
                    return TryParseKeyword(spec: spec, text: trimmed, value: out value, error: out error);
                case UssPropertyKind.LengthOrAuto:
                    if (string.Equals(a: trimmed, b: UssKeywords.Auto,
                            comparisonType: StringComparison.OrdinalIgnoreCase))
                    {
                        value = UssValue.FromKeyword(keyword: UssKeywords.Auto);
                        return true;
                    }

                    return TryParseLength(token: trimmed, allowNegative: spec.AllowNegative, value: out value,
                        error: out error);
                case UssPropertyKind.LengthOrNone:
                    if (string.Equals(a: trimmed, b: UssKeywords.None,
                            comparisonType: StringComparison.OrdinalIgnoreCase))
                    {
                        value = UssValue.FromKeyword(keyword: UssKeywords.None);
                        return true;
                    }

                    return TryParseLength(token: trimmed, allowNegative: spec.AllowNegative, value: out value,
                        error: out error);
                case UssPropertyKind.Length:
                    return TryParseLength(token: trimmed, allowNegative: spec.AllowNegative, value: out value,
                        error: out error);
                case UssPropertyKind.Float:
                    return TryParsePixelFloat(text: trimmed, allowNegative: spec.AllowNegative, value: out value,
                        error: out error);
                case UssPropertyKind.Number:
                    return TryParseNumber(text: trimmed, allowNegative: spec.AllowNegative, value: out value,
                        error: out error);
                case UssPropertyKind.Integer:
                    if (!TryParsePixelFloat(text: trimmed, allowNegative: spec.AllowNegative, value: out UssValue raw,
                            error: out error)) return false;

                    value = UssValue.FromNumber(value: (float)Math.Round(a: raw.A));
                    return true;
                case UssPropertyKind.Color:
                    if (TryParseColor(text: trimmed, value: out value)) return true;

                    error = "'" + trimmed + "' is not a colour (use #rrggbb, rgb(), rgba() or a colour name)";
                    return false;
                case UssPropertyKind.Asset:
                    return TryParseAsset(text: trimmed, value: out value, error: out error);
                case UssPropertyKind.Angle:
                    if (string.Equals(a: trimmed, b: UssKeywords.None,
                            comparisonType: StringComparison.OrdinalIgnoreCase))
                    {
                        value = UssValue.FromKeyword(keyword: UssKeywords.None);
                        return true;
                    }

                    return TryParseAngle(text: trimmed, value: out value, error: out error);
                case UssPropertyKind.Translate:
                    return TryParseTranslate(text: trimmed, value: out value, error: out error);
                case UssPropertyKind.Scale:
                    return TryParseScale(text: trimmed, value: out value, error: out error);
                case UssPropertyKind.TransformOrigin:
                    return TryParseTransformOrigin(text: trimmed, value: out value, error: out error);
                case UssPropertyKind.TimeList:
                    return TryParseList(text: trimmed, kind: ListKind.Time, allowNegative: spec.AllowNegative,
                        value: out value, error: out error);
                case UssPropertyKind.PropertyList:
                    return TryParseList(text: trimmed, kind: ListKind.Property, allowNegative: false, value: out value,
                        error: out error);
                case UssPropertyKind.EasingList:
                    return TryParseList(text: trimmed, kind: ListKind.Easing, allowNegative: false, value: out value,
                        error: out error);
                case UssPropertyKind.TextShadow:
                    return TryParseTextShadow(text: trimmed, value: out value, error: out error);
                default:
                    error = "unsupported value kind";
                    return false;
            }
        }

        /// <summary>
        /// Splits a shorthand value onto its longhands. <paramref name="output"/> must have one slot per
        /// <see cref="UssShorthandSpec.Longhands"/> entry and receives values in the same order.
        /// </summary>
        public static bool TryExpandShorthand(UssShorthandSpec spec, string text, UssValue[] output, out string error)
        {
            error = null;
            if (spec == null || output == null || output.Length < spec.Longhands.Length)
            {
                error = "unknown shorthand";
                return false;
            }

            string trimmed = (text ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                error = "the value is empty";
                return false;
            }

            if (string.Equals(a: trimmed, b: UssKeywords.Initial, comparisonType: StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < spec.Longhands.Length; i++) output[i] = UssValue.Initial;

                return true;
            }

            switch (spec.Kind)
            {
                case UssShorthandKind.Box:
                    return ExpandBox(spec: spec, text: trimmed, output: output, error: out error);
                case UssShorthandKind.Flex:
                    return ExpandFlex(text: trimmed, output: output, error: out error);
                case UssShorthandKind.Transition:
                    return ExpandTransition(text: trimmed, output: output, error: out error);
                case UssShorthandKind.TextOutline:
                    return ExpandTextOutline(text: trimmed, output: output, error: out error);
                default:
                    error = "unsupported shorthand";
                    return false;
            }
        }

        /// <summary>Parses a colour: hex (3, 4, 6 or 8 digits), <c>rgb()</c>, <c>rgba()</c> or a colour name.</summary>
        public static bool TryParseColor(string text, out UssValue value)
        {
            value = default;
            if (string.IsNullOrEmpty(value: text)) return false;

            string trimmed = text.Trim();
            if (trimmed.Length > 1 && trimmed[index: 0] == '#')
                return TryParseHexColor(text: trimmed, value: out value);

            int open = trimmed.IndexOf(value: '(');
            if (open > 0 && trimmed[index: trimmed.Length - 1] == ')')
            {
                string function = trimmed.Substring(startIndex: 0, length: open).Trim().ToLowerInvariant();
                if (function != "rgb" && function != "rgba") return false;

                string inner = trimmed.Substring(startIndex: open + 1, length: trimmed.Length - open - 2);
                return TryParseRgbFunction(inner: inner, value: out value);
            }

            if (UssNamedColors.TryGet(name: trimmed, r: out float r, g: out float g, b: out float b, a: out float a))
            {
                value = UssValue.FromColor(r: r, g: g, b: b, a: a);
                return true;
            }

            return false;
        }

        /// <summary>Parses a length: a number with <c>px</c>, <c>%</c>, or no unit (pixels).</summary>
        public static bool TryParseLength(string token, bool allowNegative, out UssValue value, out string error)
        {
            value = default;
            if (!TrySplitNumber(token: token, number: out float number, unit: out string unit))
            {
                error = "'" + token + "' is not a length (use px or %)";
                return false;
            }

            if (!allowNegative && number < 0f)
            {
                error = "a negative length is not allowed here";
                return false;
            }

            if (unit.Length == 0 || unit == "px")
            {
                value = UssValue.FromLength(value: number, unit: UssUnit.Pixel);
                error = null;
                return true;
            }

            if (unit == "%")
            {
                value = UssValue.FromLength(value: number, unit: UssUnit.Percent);
                error = null;
                return true;
            }

            error = "the unit '" + unit + "' is not supported (USS lengths are px or %)";
            return false;
        }

        /// <summary>Splits text into whitespace-separated components, keeping parentheses and quotes intact.</summary>
        public static void SplitComponents(string text, List<string> output)
        {
            output.Clear();
            if (string.IsNullOrEmpty(value: text)) return;

            int depth = 0;
            char quote = '\0';
            int start = -1;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[index: i];
                if (quote != '\0')
                {
                    if (c == quote) quote = '\0';

                    continue;
                }

                if (c == '"' || c == '\'')
                {
                    quote = c;
                    if (start < 0) start = i;

                    continue;
                }

                if (c == '(')
                    depth++;
                else if (c == ')') depth = depth > 0 ? depth - 1 : 0;

                bool separator = depth == 0 && char.IsWhiteSpace(c: c);
                if (separator)
                {
                    if (start >= 0)
                    {
                        output.Add(item: text.Substring(startIndex: start, length: i - start));
                        start = -1;
                    }
                }
                else if (start < 0)
                {
                    start = i;
                }
            }

            if (start >= 0) output.Add(item: text.Substring(startIndex: start));
        }

        /// <summary>Splits text on top-level commas, trimming each item.</summary>
        public static void SplitList(string text, List<string> output)
        {
            output.Clear();
            if (text == null) return;

            int depth = 0;
            char quote = '\0';
            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[index: i];
                if (quote != '\0')
                {
                    if (c == quote) quote = '\0';

                    continue;
                }

                if (c == '"' || c == '\'')
                {
                    quote = c;
                }
                else if (c == '(')
                {
                    depth++;
                }
                else if (c == ')')
                {
                    depth = depth > 0 ? depth - 1 : 0;
                }
                else if (c == ',' && depth == 0)
                {
                    output.Add(item: text.Substring(startIndex: start, length: i - start).Trim());
                    start = i + 1;
                }
            }

            output.Add(item: text.Substring(startIndex: start).Trim());
        }

        private enum ListKind
        {
            Time,
            Property,
            Easing
        }

        private static bool TryParseKeyword(UssPropertySpec spec, string text, out UssValue value, out string error)
        {
            string lower = text.ToLowerInvariant();
            string[] keywords = spec.Keywords;
            for (int i = 0; i < keywords.Length; i++)
                if (keywords[i] == lower)
                {
                    value = UssValue.FromKeyword(keyword: keywords[i]);
                    error = null;
                    return true;
                }

            value = default;
            error = "'" + text + "' is not one of: " + string.Join(separator: ", ", value: keywords);
            return false;
        }

        private static bool TryParsePixelFloat(string text, bool allowNegative, out UssValue value, out string error)
        {
            value = default;
            if (!TrySplitNumber(token: text, number: out float number, unit: out string unit) ||
                (unit.Length != 0 && unit != "px"))
            {
                error = "'" + text + "' is not a pixel amount";
                return false;
            }

            if (!allowNegative && number < 0f)
            {
                error = "a negative value is not allowed here";
                return false;
            }

            value = UssValue.FromNumber(value: number);
            error = null;
            return true;
        }

        private static bool TryParseNumber(string text, bool allowNegative, out UssValue value, out string error)
        {
            value = default;
            if (!TrySplitNumber(token: text, number: out float number, unit: out string unit) || unit.Length != 0)
            {
                error = "'" + text + "' is not a number";
                return false;
            }

            if (!allowNegative && number < 0f)
            {
                error = "a negative number is not allowed here";
                return false;
            }

            value = UssValue.FromNumber(value: number);
            error = null;
            return true;
        }

        private static bool TryParseAngle(string text, out UssValue value, out string error)
        {
            value = default;
            if (!TrySplitNumber(token: text, number: out float number, unit: out string unit))
            {
                error = "'" + text + "' is not an angle";
                return false;
            }

            float degrees;
            switch (unit)
            {
                case "":
                case "deg":
                    degrees = number;
                    break;
                case "rad":
                    degrees = number * (float)(180.0 / Math.PI);
                    break;
                case "grad":
                    degrees = number * 0.9f;
                    break;
                case "turn":
                    degrees = number * 360f;
                    break;
                default:
                    error = "the angle unit '" + unit + "' is not supported (deg, rad, grad, turn)";
                    return false;
            }

            value = UssValue.FromAngle(degrees: degrees);
            error = null;
            return true;
        }

        private static bool TryParseTime(string text, bool allowNegative, out UssValue value, out string error)
        {
            value = default;
            if (!TrySplitNumber(token: text, number: out float number, unit: out string unit))
            {
                error = "'" + text + "' is not a duration";
                return false;
            }

            float seconds;
            switch (unit)
            {
                case "":
                case "s":
                    seconds = number;
                    break;
                case "ms":
                    seconds = number / 1000f;
                    break;
                default:
                    error = "the time unit '" + unit + "' is not supported (s or ms)";
                    return false;
            }

            if (!allowNegative && seconds < 0f)
            {
                error = "a negative duration is not allowed";
                return false;
            }

            value = UssValue.FromTime(seconds: seconds);
            error = null;
            return true;
        }

        private static bool TryParseAsset(string text, out UssValue value, out string error)
        {
            value = default;
            if (string.Equals(a: text, b: UssKeywords.None, comparisonType: StringComparison.OrdinalIgnoreCase))
            {
                value = UssValue.FromKeyword(keyword: UssKeywords.None);
                error = null;
                return true;
            }

            int open = text.IndexOf(value: '(');
            if (open <= 0 || text[index: text.Length - 1] != ')')
            {
                error = "'" + text + "' is not resource(\"path\"), url(\"path\") or none";
                return false;
            }

            string function = text.Substring(startIndex: 0, length: open).Trim().ToLowerInvariant();
            bool isResource;
            if (function == "resource")
            {
                isResource = true;
            }
            else if (function == "url")
            {
                isResource = false;
            }
            else
            {
                error = "'" + function + "()' is not an asset function (resource or url)";
                return false;
            }

            string path = Unquote(text: text.Substring(startIndex: open + 1, length: text.Length - open - 2).Trim());
            if (path.Length == 0)
            {
                error = "the asset path is empty";
                return false;
            }

            value = UssValue.FromAsset(path: path, isResource: isResource);
            error = null;
            return true;
        }

        private static bool TryParseTranslate(string text, out UssValue value, out string error)
        {
            value = default;
            if (string.Equals(a: text, b: UssKeywords.None, comparisonType: StringComparison.OrdinalIgnoreCase))
            {
                value = UssValue.FromKeyword(keyword: UssKeywords.None);
                error = null;
                return true;
            }

            List<string> parts = new();
            SplitComponents(text: text, output: parts);
            if (parts.Count < 1 || parts.Count > 3)
            {
                error = "translate takes one or two lengths";
                return false;
            }

            if (!TryParseLength(token: parts[index: 0], allowNegative: true, value: out UssValue x,
                    error: out error)) return false;

            UssValue y = UssValue.FromLength(value: 0f, unit: UssUnit.Pixel);
            if (parts.Count > 1 &&
                !TryParseLength(token: parts[index: 1], allowNegative: true, value: out y, error: out error))
                return false;

            value = UssValue.FromPair(a: x.A, unitA: x.UnitA, b: y.A, unitB: y.UnitA);
            error = null;
            return true;
        }

        private static bool TryParseScale(string text, out UssValue value, out string error)
        {
            value = default;
            if (string.Equals(a: text, b: UssKeywords.None, comparisonType: StringComparison.OrdinalIgnoreCase))
            {
                value = UssValue.FromKeyword(keyword: UssKeywords.None);
                error = null;
                return true;
            }

            List<string> parts = new();
            SplitComponents(text: text, output: parts);
            if (parts.Count < 1 || parts.Count > 3)
            {
                error = "scale takes one or two numbers";
                return false;
            }

            if (!TryParseNumber(text: parts[index: 0], allowNegative: true, value: out UssValue x, error: out error))
                return false;

            UssValue y = x;
            if (parts.Count > 1 &&
                !TryParseNumber(text: parts[index: 1], allowNegative: true, value: out y, error: out error))
                return false;

            value = UssValue.FromPair(a: x.A, unitA: UssUnit.None, b: y.A, unitB: UssUnit.None);
            error = null;
            return true;
        }

        private static bool TryParseTransformOrigin(string text, out UssValue value, out string error)
        {
            value = default;
            List<string> parts = new();
            SplitComponents(text: text, output: parts);
            if (parts.Count < 1 || parts.Count > 3)
            {
                error = "transform-origin takes one or two lengths or keywords";
                return false;
            }

            if (parts.Count >= 2 && IsVerticalKeyword(token: parts[index: 0]) &&
                !IsVerticalKeyword(token: parts[index: 1]))
            {
                string swap = parts[index: 0];
                parts[index: 0] = parts[index: 1];
                parts[index: 1] = swap;
            }

            UssValue x = UssValue.FromLength(value: 50f, unit: UssUnit.Percent);
            UssValue y = UssValue.FromLength(value: 50f, unit: UssUnit.Percent);
            if (parts.Count == 1 && IsVerticalKeyword(token: parts[index: 0]))
            {
                if (!TryParseOriginComponent(token: parts[index: 0], horizontal: false, value: out y, error: out error))
                    return false;
            }
            else
            {
                if (!TryParseOriginComponent(token: parts[index: 0], horizontal: true, value: out x, error: out error))
                    return false;

                if (parts.Count > 1 && !TryParseOriginComponent(token: parts[index: 1], horizontal: false, value: out y,
                        error: out error)) return false;
            }

            value = UssValue.FromPair(a: x.A, unitA: x.UnitA, b: y.A, unitB: y.UnitA);
            error = null;
            return true;
        }

        private static bool IsVerticalKeyword(string token)
        {
            string lower = token.ToLowerInvariant();
            return lower == "top" || lower == "bottom";
        }

        private static bool TryParseOriginComponent(string token, bool horizontal, out UssValue value,
            out string error)
        {
            string lower = token.ToLowerInvariant();
            switch (lower)
            {
                case "center":
                    value = UssValue.FromLength(value: 50f, unit: UssUnit.Percent);
                    error = null;
                    return true;
                case "left" when horizontal:
                case "top" when !horizontal:
                    value = UssValue.FromLength(value: 0f, unit: UssUnit.Percent);
                    error = null;
                    return true;
                case "right" when horizontal:
                case "bottom" when !horizontal:
                    value = UssValue.FromLength(value: 100f, unit: UssUnit.Percent);
                    error = null;
                    return true;
            }

            return TryParseLength(token: token, allowNegative: true, value: out value, error: out error);
        }

        private static bool TryParseList(string text, ListKind kind, bool allowNegative, out UssValue value,
            out string error)
        {
            value = default;
            List<string> items = new();
            SplitList(text: text, output: items);
            UssValue[] values = new UssValue[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                string item = items[index: i];
                if (item.Length == 0)
                {
                    error = "an empty list item";
                    return false;
                }

                switch (kind)
                {
                    case ListKind.Time:
                        if (!TryParseTime(text: item, allowNegative: allowNegative, value: out values[i],
                                error: out error)) return false;

                        break;
                    case ListKind.Easing:
                    {
                        string lower = item.ToLowerInvariant();
                        if (!IsEasing(name: lower))
                        {
                            error = "'" + item + "' is not an easing function";
                            return false;
                        }

                        values[i] = UssValue.FromKeyword(keyword: lower);
                        break;
                    }
                    default:
                    {
                        string lower = item.ToLowerInvariant();
                        if (lower != UssKeywords.All && lower != UssKeywords.None && lower != UssKeywords.Initial
                            && !UssPropertyCatalog.IsSupported(name: lower))
                        {
                            error = "'" + item + "' is not a property the interpreter can transition";
                            return false;
                        }

                        values[i] = UssValue.FromKeyword(keyword: lower);
                        break;
                    }
                }
            }

            value = UssValue.FromList(items: values);
            error = null;
            return true;
        }

        private static bool TryParseTextShadow(string text, out UssValue value, out string error)
        {
            value = default;
            if (string.Equals(a: text, b: UssKeywords.None, comparisonType: StringComparison.OrdinalIgnoreCase))
            {
                value = UssValue.FromKeyword(keyword: UssKeywords.None);
                error = null;
                return true;
            }

            List<string> parts = new();
            SplitComponents(text: text, output: parts);
            float[] lengths = new float[3];
            int lengthCount = 0;
            UssShadowColor color = null;
            for (int i = 0; i < parts.Count; i++)
            {
                if (TrySplitNumber(token: parts[index: i], number: out float number, unit: out string unit) &&
                    (unit.Length == 0 || unit == "px"))
                {
                    if (lengthCount >= 3)
                    {
                        error = "text-shadow takes at most three lengths";
                        return false;
                    }

                    lengths[lengthCount++] = number;
                    continue;
                }

                if (color == null && TryParseColor(text: parts[index: i], value: out UssValue parsedColor))
                {
                    color = new UssShadowColor(r: parsedColor.A, g: parsedColor.B, b: parsedColor.C, a: parsedColor.D);
                    continue;
                }

                error = "'" + parts[index: i] + "' is not a pixel length or a colour";
                return false;
            }

            if (lengthCount < 2)
            {
                error = "text-shadow needs an x and a y offset";
                return false;
            }

            if (lengths[2] < 0f)
            {
                error = "the blur radius cannot be negative";
                return false;
            }

            value = UssValue.FromTextShadow(offsetX: lengths[0], offsetY: lengths[1], blur: lengths[2], color: color);
            error = null;
            return true;
        }

        private static bool ExpandBox(UssShorthandSpec spec, string text, UssValue[] output, out string error)
        {
            List<string> parts = new();
            SplitComponents(text: text, output: parts);
            if (parts.Count < 1 || parts.Count > 4)
            {
                error = spec.Name + " takes one to four values";
                return false;
            }

            UssValue[] parsed = new UssValue[parts.Count];
            for (int i = 0; i < parts.Count; i++)
            {
                UssPropertySpec longhand = UssPropertyCatalog.Get(id: spec.Longhands[i]);
                if (!TryParseLonghand(spec: longhand, text: parts[index: i], value: out parsed[i], error: out error))
                    return false;
            }

            switch (parsed.Length)
            {
                case 1:
                    output[0] = output[1] = output[2] = output[3] = parsed[0];
                    break;
                case 2:
                    output[0] = output[2] = parsed[0];
                    output[1] = output[3] = parsed[1];
                    break;
                case 3:
                    output[0] = parsed[0];
                    output[1] = output[3] = parsed[1];
                    output[2] = parsed[2];
                    break;
                default:
                    output[0] = parsed[0];
                    output[1] = parsed[1];
                    output[2] = parsed[2];
                    output[3] = parsed[3];
                    break;
            }

            error = null;
            return true;
        }

        private static bool ExpandFlex(string text, UssValue[] output, out string error)
        {
            List<string> parts = new();
            SplitComponents(text: text, output: parts);
            if (parts.Count == 1)
            {
                string lower = parts[index: 0].ToLowerInvariant();
                if (lower == UssKeywords.None)
                {
                    output[0] = UssValue.FromNumber(value: 0f);
                    output[1] = UssValue.FromNumber(value: 0f);
                    output[2] = UssValue.FromKeyword(keyword: UssKeywords.Auto);
                    error = null;
                    return true;
                }

                if (lower == UssKeywords.Auto)
                {
                    output[0] = UssValue.FromNumber(value: 1f);
                    output[1] = UssValue.FromNumber(value: 1f);
                    output[2] = UssValue.FromKeyword(keyword: UssKeywords.Auto);
                    error = null;
                    return true;
                }
            }

            if (parts.Count < 1 || parts.Count > 3)
            {
                error = "flex takes none, auto or grow [shrink] [basis]";
                return false;
            }

            // WHY these defaults: UI Toolkit's flex shorthand starts from grow 0, shrink 1, basis 0% when any
            // component is written, so `flex: 1` is 1 1 0% exactly as the editor importer reads it.
            UssValue grow = UssValue.FromNumber(value: 0f);
            UssValue shrink = UssValue.FromNumber(value: 1f);
            UssValue basis = UssValue.FromLength(value: 0f, unit: UssUnit.Percent);
            bool growFound = false;
            bool shrinkFound = false;
            bool basisFound = false;
            for (int i = 0; i < parts.Count; i++)
            {
                string part = parts[index: i];
                bool isBareNumber = TrySplitNumber(token: part, number: out float number, unit: out string unit) &&
                                    unit.Length == 0;
                if (isBareNumber && !(growFound && shrinkFound))
                {
                    if (number < 0f)
                    {
                        error = "flex-grow and flex-shrink cannot be negative";
                        return false;
                    }

                    if (!growFound)
                    {
                        grow = UssValue.FromNumber(value: number);
                        growFound = true;
                    }
                    else
                    {
                        shrink = UssValue.FromNumber(value: number);
                        shrinkFound = true;
                    }

                    continue;
                }

                if (basisFound)
                {
                    error = "flex has more than one basis";
                    return false;
                }

                basisFound = true;
                if (string.Equals(a: part, b: UssKeywords.Auto, comparisonType: StringComparison.OrdinalIgnoreCase))
                    basis = UssValue.FromKeyword(keyword: UssKeywords.Auto);
                else if (!TryParseLength(token: part, allowNegative: false, value: out basis, error: out error))
                    return false;

                if (growFound && i != parts.Count - 1)
                {
                    error = "the flex basis must come last after grow and shrink";
                    return false;
                }
            }

            output[0] = grow;
            output[1] = shrink;
            output[2] = basis;
            error = null;
            return true;
        }

        private static bool ExpandTransition(string text, UssValue[] output, out string error)
        {
            List<string> items = new();
            SplitList(text: text, output: items);
            UssValue[] properties = new UssValue[items.Count];
            UssValue[] durations = new UssValue[items.Count];
            UssValue[] easings = new UssValue[items.Count];
            UssValue[] delays = new UssValue[items.Count];
            List<string> parts = new();
            for (int i = 0; i < items.Count; i++)
            {
                SplitComponents(text: items[index: i], output: parts);
                if (parts.Count == 0)
                {
                    error = "an empty transition";
                    return false;
                }

                properties[i] = UssValue.FromKeyword(keyword: UssKeywords.All);
                durations[i] = UssValue.FromTime(seconds: 0f);
                easings[i] = UssValue.FromKeyword(keyword: "ease");
                delays[i] = UssValue.FromTime(seconds: 0f);
                bool propertyFound = false;
                bool easingFound = false;
                int timesFound = 0;
                for (int p = 0; p < parts.Count; p++)
                {
                    string part = parts[index: p];
                    string lower = part.ToLowerInvariant();
                    if (TryParseTime(text: part, allowNegative: timesFound > 0, value: out UssValue time, error: out _)
                        && (part.EndsWith(value: "s", comparisonType: StringComparison.OrdinalIgnoreCase) ||
                            IsZero(token: part)))
                    {
                        if (timesFound >= 2)
                        {
                            error = "a transition has at most a duration and a delay";
                            return false;
                        }

                        if (timesFound == 0)
                            durations[i] = time;
                        else
                            delays[i] = time;

                        timesFound++;
                        continue;
                    }

                    if (!easingFound && IsEasing(name: lower))
                    {
                        easings[i] = UssValue.FromKeyword(keyword: lower);
                        easingFound = true;
                        continue;
                    }

                    if (!propertyFound && (lower == UssKeywords.All || lower == UssKeywords.None
                                                                    || UssPropertyCatalog.IsSupported(name: lower)))
                    {
                        properties[i] = UssValue.FromKeyword(keyword: lower);
                        propertyFound = true;
                        continue;
                    }

                    error = "'" + part + "' is not a transition property, duration or easing";
                    return false;
                }
            }

            output[0] = UssValue.FromList(items: properties);
            output[1] = UssValue.FromList(items: durations);
            output[2] = UssValue.FromList(items: easings);
            output[3] = UssValue.FromList(items: delays);
            error = null;
            return true;
        }

        private static bool ExpandTextOutline(string text, UssValue[] output, out string error)
        {
            List<string> parts = new();
            SplitComponents(text: text, output: parts);
            if (parts.Count < 1 || parts.Count > 2)
            {
                error = "-unity-text-outline takes a width and a colour";
                return false;
            }

            UssValue width = UssValue.FromNumber(value: 0f);
            UssValue color = UssValue.FromColor(r: 0f, g: 0f, b: 0f, a: 1f);
            bool widthFound = false;
            bool colorFound = false;
            for (int i = 0; i < parts.Count; i++)
            {
                if (!widthFound && TryParsePixelFloat(text: parts[index: i], allowNegative: false,
                        value: out UssValue parsedWidth, error: out _))
                {
                    width = parsedWidth;
                    widthFound = true;
                    continue;
                }

                if (!colorFound && TryParseColor(text: parts[index: i], value: out UssValue parsedColor))
                {
                    color = parsedColor;
                    colorFound = true;
                    continue;
                }

                error = "'" + parts[index: i] + "' is not an outline width or colour";
                return false;
            }

            output[0] = width;
            output[1] = color;
            error = null;
            return true;
        }

        private static bool IsZero(string token)
        {
            return TrySplitNumber(token: token, number: out float number, unit: out string unit) && unit.Length == 0 &&
                   number == 0f;
        }

        private static bool TryParseHexColor(string text, out UssValue value)
        {
            value = default;
            int length = text.Length - 1;
            if (length != 3 && length != 4 && length != 6 && length != 8) return false;

            int[] digits = new int[length];
            for (int i = 0; i < length; i++)
            {
                int digit = HexDigit(c: text[index: i + 1]);
                if (digit < 0) return false;

                digits[i] = digit;
            }

            float r;
            float g;
            float b;
            float a = 1f;
            if (length <= 4)
            {
                r = digits[0] * 17 / 255f;
                g = digits[1] * 17 / 255f;
                b = digits[2] * 17 / 255f;
                if (length == 4) a = digits[3] * 17 / 255f;
            }
            else
            {
                r = (digits[0] * 16 + digits[1]) / 255f;
                g = (digits[2] * 16 + digits[3]) / 255f;
                b = (digits[4] * 16 + digits[5]) / 255f;
                if (length == 8) a = (digits[6] * 16 + digits[7]) / 255f;
            }

            value = UssValue.FromColor(r: r, g: g, b: b, a: a);
            return true;
        }

        private static bool TryParseRgbFunction(string inner, out UssValue value)
        {
            value = default;
            string normalized = inner.Replace(oldChar: '/', newChar: ',');
            List<string> parts = new();
            if (normalized.IndexOf(value: ',') >= 0)
                SplitList(text: normalized, output: parts);
            else
                SplitComponents(text: normalized, output: parts);

            if (parts.Count != 3 && parts.Count != 4) return false;

            float[] channels = new float[4];
            channels[3] = 1f;
            for (int i = 0; i < parts.Count; i++)
            {
                if (!TrySplitNumber(token: parts[index: i].Trim(), number: out float number, unit: out string unit))
                    return false;

                if (unit == "%")
                    channels[i] = number / 100f;
                else if (unit.Length == 0)
                    channels[i] = i < 3 ? number / 255f : number;
                else
                    return false;
            }

            value = UssValue.FromColor(r: channels[0], g: channels[1], b: channels[2], a: channels[3]);
            return true;
        }

        private static int HexDigit(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';

            if (c >= 'a' && c <= 'f') return c - 'a' + 10;

            if (c >= 'A' && c <= 'F') return c - 'A' + 10;

            return -1;
        }

        /// <summary>Splits <c>12.5px</c> into 12.5 and <c>px</c>; the unit is lower-cased.</summary>
        internal static bool TrySplitNumber(string token, out float number, out string unit)
        {
            number = 0f;
            unit = string.Empty;
            if (string.IsNullOrEmpty(value: token)) return false;

            int i = 0;
            if (token[index: 0] == '+' || token[index: 0] == '-') i++;

            int digitsStart = i;
            bool sawDigit = false;
            while (i < token.Length && char.IsDigit(c: token[index: i]))
            {
                i++;
                sawDigit = true;
            }

            if (i < token.Length && token[index: i] == '.')
            {
                i++;
                while (i < token.Length && char.IsDigit(c: token[index: i]))
                {
                    i++;
                    sawDigit = true;
                }
            }

            if (!sawDigit || digitsStart > token.Length) return false;

            if (i + 1 < token.Length && (token[index: i] == 'e' || token[index: i] == 'E')
                                     && (char.IsDigit(c: token[index: i + 1])
                                         || ((token[index: i + 1] == '-' || token[index: i + 1] == '+') &&
                                             i + 2 < token.Length
                                             && char.IsDigit(c: token[index: i + 2]))))
            {
                i += 2;
                while (i < token.Length && char.IsDigit(c: token[index: i])) i++;
            }

            if (!double.TryParse(s: token.Substring(startIndex: 0, length: i), style: NumberStyles.Float,
                    provider: CultureInfo.InvariantCulture,
                    result: out double parsed) || double.IsNaN(d: parsed) || double.IsInfinity(d: parsed))
                return false;

            number = (float)parsed;
            unit = token.Substring(startIndex: i).ToLowerInvariant();
            return true;
        }

        private static string Unquote(string text)
        {
            if (text.Length >= 2 && (text[index: 0] == '"' || text[index: 0] == '\'') &&
                text[index: text.Length - 1] == text[index: 0])
                return text.Substring(startIndex: 1, length: text.Length - 2);

            return text;
        }
    }
}
