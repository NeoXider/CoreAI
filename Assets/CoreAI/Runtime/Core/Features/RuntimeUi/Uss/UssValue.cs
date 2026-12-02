using System;
using System.Globalization;
using System.Text;

namespace CoreAI.RuntimeUi
{
    /// <summary>What a <see cref="UssValue"/> holds.</summary>
    public enum UssValueType : byte
    {
        /// <summary>No value (an unset slot).</summary>
        None = 0,

        /// <summary>An identifier such as <c>auto</c>, <c>none</c>, <c>initial</c> or <c>flex-start</c>.</summary>
        Keyword,

        /// <summary>A length in pixels or percent (<see cref="UssValue.A"/>, <see cref="UssValue.UnitA"/>).</summary>
        Length,

        /// <summary>A unitless number (<see cref="UssValue.A"/>).</summary>
        Number,

        /// <summary>A colour, components 0..1 in <see cref="UssValue.A"/>..<see cref="UssValue.D"/> (r, g, b, a).</summary>
        Color,

        /// <summary>An angle in degrees (<see cref="UssValue.A"/>).</summary>
        Angle,

        /// <summary>A duration in seconds (<see cref="UssValue.A"/>).</summary>
        Time,

        /// <summary>An asset reference: path in <see cref="UssValue.Keyword"/>, <see cref="UssValue.A"/> is 1 for <c>resource()</c>.</summary>
        Asset,

        /// <summary>Two components (translate, scale, transform-origin) in A/B with units in UnitA/UnitB.</summary>
        Pair,

        /// <summary>A comma-separated list; the items are in <see cref="UssValue.Payload"/> as a <see cref="UssValue"/> array.</summary>
        List,

        /// <summary>A text shadow: offsets in A/B, blur in C, colour in <see cref="UssValue.Payload"/>.</summary>
        TextShadow
    }

    /// <summary>Unit of a numeric component.</summary>
    public enum UssUnit : byte
    {
        /// <summary>No unit (numbers, scale factors).</summary>
        None = 0,

        /// <summary>Pixels.</summary>
        Pixel,

        /// <summary>Percent of the reference size.</summary>
        Percent
    }

    /// <summary>Colour carried by a text-shadow value.</summary>
    public sealed class UssShadowColor
    {
        /// <summary>Creates the colour.</summary>
        public UssShadowColor(float r, float g, float b, float a)
        {
            R = r;
            G = g;
            B = b;
            A = a;
        }

        /// <summary>Red, 0..1.</summary>
        public float R { get; }

        /// <summary>Green, 0..1.</summary>
        public float G { get; }

        /// <summary>Blue, 0..1.</summary>
        public float B { get; }

        /// <summary>Alpha, 0..1.</summary>
        public float A { get; }
    }

    /// <summary>
    /// A parsed, typed USS value, engine-free. Values from a style sheet are parsed once and reused; the
    /// typed factory methods let C# callers (and a Roblox GUI layer) set single style properties without
    /// building or parsing text.
    /// </summary>
    public readonly struct UssValue : IEquatable<UssValue>
    {
        private UssValue(
            UssValueType type,
            float a,
            float b,
            float c,
            float d,
            UssUnit unitA,
            UssUnit unitB,
            string keyword,
            object payload)
        {
            Type = type;
            A = a;
            B = b;
            C = c;
            D = d;
            UnitA = unitA;
            UnitB = unitB;
            Keyword = keyword;
            Payload = payload;
        }

        /// <summary>The CSS-wide <c>initial</c> keyword: reset the property to its default.</summary>
        public static UssValue Initial => FromKeyword(keyword: UssKeywords.Initial);

        /// <summary>What this value holds.</summary>
        public UssValueType Type { get; }

        /// <summary>First numeric component.</summary>
        public float A { get; }

        /// <summary>Second numeric component.</summary>
        public float B { get; }

        /// <summary>Third numeric component.</summary>
        public float C { get; }

        /// <summary>Fourth numeric component.</summary>
        public float D { get; }

        /// <summary>Unit of <see cref="A"/>.</summary>
        public UssUnit UnitA { get; }

        /// <summary>Unit of <see cref="B"/>.</summary>
        public UssUnit UnitB { get; }

        /// <summary>Keyword text, or the asset path of an <see cref="UssValueType.Asset"/>.</summary>
        public string Keyword { get; }

        /// <summary>List items or text-shadow colour.</summary>
        public object Payload { get; }

        /// <summary>True when the value holds anything.</summary>
        public bool HasValue => Type != UssValueType.None;

        /// <summary>A keyword value.</summary>
        public static UssValue FromKeyword(string keyword)
        {
            return new UssValue(type: UssValueType.Keyword, a: 0f, b: 0f, c: 0f, d: 0f, unitA: UssUnit.None,
                unitB: UssUnit.None,
                keyword: keyword ?? string.Empty, payload: null);
        }

        /// <summary>A length; <paramref name="unit"/> is <see cref="UssUnit.Pixel"/> or <see cref="UssUnit.Percent"/>.</summary>
        public static UssValue FromLength(float value, UssUnit unit = UssUnit.Pixel)
        {
            return new UssValue(type: UssValueType.Length, a: value, b: 0f, c: 0f, d: 0f,
                unitA: unit == UssUnit.Percent ? UssUnit.Percent : UssUnit.Pixel, unitB: UssUnit.None, keyword: null,
                payload: null);
        }

        /// <summary>A unitless number.</summary>
        public static UssValue FromNumber(float value)
        {
            return new UssValue(type: UssValueType.Number, a: value, b: 0f, c: 0f, d: 0f, unitA: UssUnit.None,
                unitB: UssUnit.None, keyword: null, payload: null);
        }

        /// <summary>A colour with components 0..1.</summary>
        public static UssValue FromColor(float r, float g, float b, float a = 1f)
        {
            return new UssValue(type: UssValueType.Color, a: Clamp01(value: r), b: Clamp01(value: g),
                c: Clamp01(value: b), d: Clamp01(value: a),
                unitA: UssUnit.None, unitB: UssUnit.None, keyword: null, payload: null);
        }

        /// <summary>An angle in degrees.</summary>
        public static UssValue FromAngle(float degrees)
        {
            return new UssValue(type: UssValueType.Angle, a: degrees, b: 0f, c: 0f, d: 0f, unitA: UssUnit.None,
                unitB: UssUnit.None, keyword: null, payload: null);
        }

        /// <summary>A duration in seconds.</summary>
        public static UssValue FromTime(float seconds)
        {
            return new UssValue(type: UssValueType.Time, a: seconds, b: 0f, c: 0f, d: 0f, unitA: UssUnit.None,
                unitB: UssUnit.None, keyword: null, payload: null);
        }

        /// <summary>An asset reference; <paramref name="isResource"/> selects <c>resource()</c> over <c>url()</c>.</summary>
        public static UssValue FromAsset(string path, bool isResource)
        {
            return new UssValue(type: UssValueType.Asset, a: isResource ? 1f : 0f, b: 0f, c: 0f, d: 0f,
                unitA: UssUnit.None, unitB: UssUnit.None,
                keyword: path ?? string.Empty, payload: null);
        }

        /// <summary>A two-component value (translate, scale, transform-origin).</summary>
        public static UssValue FromPair(float a, UssUnit unitA, float b, UssUnit unitB)
        {
            return new UssValue(type: UssValueType.Pair, a: a, b: b, c: 0f, d: 0f, unitA: unitA, unitB: unitB,
                keyword: null, payload: null);
        }

        /// <summary>A comma-separated list value; the array is kept, not copied.</summary>
        public static UssValue FromList(UssValue[] items)
        {
            return new UssValue(type: UssValueType.List, a: items?.Length ?? 0, b: 0f, c: 0f, d: 0f,
                unitA: UssUnit.None, unitB: UssUnit.None, keyword: null,
                payload: items ?? Array.Empty<UssValue>());
        }

        /// <summary>A text shadow; offsets and blur in pixels.</summary>
        public static UssValue FromTextShadow(float offsetX, float offsetY, float blur, UssShadowColor color)
        {
            return new UssValue(type: UssValueType.TextShadow, a: offsetX, b: offsetY, c: blur, d: 0f,
                unitA: UssUnit.Pixel, unitB: UssUnit.Pixel,
                keyword: null, payload: color);
        }

        /// <summary>True when this is the given keyword (ordinal, case-insensitive).</summary>
        public bool IsKeyword(string keyword)
        {
            return Type == UssValueType.Keyword && string.Equals(a: Keyword, b: keyword,
                comparisonType: StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The list items, or an empty array when this is not a list.</summary>
        public UssValue[] ListItems => Payload as UssValue[] ?? Array.Empty<UssValue>();

        /// <inheritdoc />
        public bool Equals(UssValue other)
        {
            if (Type != other.Type || UnitA != other.UnitA || UnitB != other.UnitB
                || !A.Equals(obj: other.A) || !B.Equals(obj: other.B) || !C.Equals(obj: other.C) ||
                !D.Equals(obj: other.D)
                || !string.Equals(a: Keyword, b: other.Keyword, comparisonType: StringComparison.Ordinal))
                return false;

            if (Type == UssValueType.List)
            {
                UssValue[] mine = ListItems;
                UssValue[] theirs = other.ListItems;
                if (mine.Length != theirs.Length) return false;

                for (int i = 0; i < mine.Length; i++)
                    if (!mine[i].Equals(other: theirs[i]))
                        return false;

                return true;
            }

            if (Type == UssValueType.TextShadow)
            {
                UssShadowColor mine = Payload as UssShadowColor;
                UssShadowColor theirs = other.Payload as UssShadowColor;
                if (mine == null || theirs == null) return mine == theirs;

                return mine.R.Equals(obj: theirs.R) && mine.G.Equals(obj: theirs.G) && mine.B.Equals(obj: theirs.B)
                       && mine.A.Equals(obj: theirs.A);
            }

            return true;
        }

        /// <inheritdoc />
        public override bool Equals(object obj)
        {
            return obj is UssValue other && Equals(other: other);
        }

        /// <inheritdoc />
        public override int GetHashCode()
        {
            unchecked
            {
                int hash = (int)Type;
                hash = (hash * 397) ^ A.GetHashCode();
                hash = (hash * 397) ^ B.GetHashCode();
                hash = (hash * 397) ^ (Keyword != null ? Keyword.GetHashCode() : 0);
                return hash;
            }
        }

        /// <summary>Formats the value back as USS text (for reports and API reads).</summary>
        public string ToUssText()
        {
            switch (Type)
            {
                case UssValueType.Keyword:
                    return Keyword;
                case UssValueType.Length:
                    return Format(value: A) + (UnitA == UssUnit.Percent ? "%" : "px");
                case UssValueType.Number:
                    return Format(value: A);
                case UssValueType.Color:
                    return "rgba(" + Format(value: Round255(component: A)) + ", " +
                           Format(value: Round255(component: B)) + ", " + Format(value: Round255(component: C)) +
                           ", " + Format(value: D) + ")";
                case UssValueType.Angle:
                    return Format(value: A) + "deg";
                case UssValueType.Time:
                    return Format(value: A) + "s";
                case UssValueType.Asset:
                    return (A > 0.5f ? "resource(\"" : "url(\"") + Keyword + "\")";
                case UssValueType.Pair:
                    return FormatComponent(value: A, unit: UnitA) + " " + FormatComponent(value: B, unit: UnitB);
                case UssValueType.List:
                {
                    StringBuilder builder = new();
                    UssValue[] items = ListItems;
                    for (int i = 0; i < items.Length; i++)
                    {
                        if (i > 0) builder.Append(value: ", ");

                        builder.Append(value: items[i].ToUssText());
                    }

                    return builder.ToString();
                }
                case UssValueType.TextShadow:
                {
                    string text = Format(value: A) + "px " + Format(value: B) + "px " + Format(value: C) + "px";
                    if (Payload is UssShadowColor color)
                        text += " " + FromColor(r: color.R, g: color.G, b: color.B, a: color.A).ToUssText();

                    return text;
                }
                default:
                    return string.Empty;
            }
        }

        /// <inheritdoc />
        public override string ToString()
        {
            return ToUssText();
        }

        private static string FormatComponent(float value, UssUnit unit)
        {
            return unit switch
            {
                UssUnit.Pixel => Format(value: value) + "px",
                UssUnit.Percent => Format(value: value) + "%",
                _ => Format(value: value)
            };
        }

        private static string Format(float value)
        {
            return value.ToString(format: "0.####", provider: CultureInfo.InvariantCulture);
        }

        private static float Round255(float component)
        {
            return (float)Math.Round(a: component * 255f);
        }

        private static float Clamp01(float value)
        {
            if (value < 0f) return 0f;

            return value > 1f ? 1f : value;
        }
    }
}
