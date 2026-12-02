using System;
using System.Collections.Generic;

namespace CoreAI.RuntimeUi
{
    /// <summary>The value grammar a longhand property accepts.</summary>
    public enum UssPropertyKind : byte
    {
        /// <summary>One identifier from <see cref="UssPropertySpec.Keywords"/>.</summary>
        Keyword,

        /// <summary>A length (px, %, or a bare number read as px) or <c>auto</c>.</summary>
        LengthOrAuto,

        /// <summary>A length or <c>none</c>.</summary>
        LengthOrNone,

        /// <summary>A length.</summary>
        Length,

        /// <summary>A pixel amount stored as a float (border widths): a number or px.</summary>
        Float,

        /// <summary>A unitless number.</summary>
        Number,

        /// <summary>A whole number (a px suffix is accepted).</summary>
        Integer,

        /// <summary>A colour.</summary>
        Color,

        /// <summary><c>resource("path")</c>, <c>url("path")</c> or <c>none</c>.</summary>
        Asset,

        /// <summary>An angle (deg, rad, grad, turn) or <c>none</c>.</summary>
        Angle,

        /// <summary>One or two lengths, or <c>none</c>.</summary>
        Translate,

        /// <summary>One or two numbers, or <c>none</c>.</summary>
        Scale,

        /// <summary>One or two lengths or position keywords.</summary>
        TransformOrigin,

        /// <summary>A comma-separated list of durations.</summary>
        TimeList,

        /// <summary>A comma-separated list of property names, <c>all</c> or <c>none</c>.</summary>
        PropertyList,

        /// <summary>A comma-separated list of easing names.</summary>
        EasingList,

        /// <summary><c>x y [blur] [color]</c> or <c>none</c>.</summary>
        TextShadow
    }

    /// <summary>How a shorthand splits onto its longhands.</summary>
    public enum UssShorthandKind : byte
    {
        /// <summary>1-4 values in top, right, bottom, left order.</summary>
        Box,

        /// <summary><c>flex: none | auto | grow [shrink] [basis]</c>.</summary>
        Flex,

        /// <summary><c>transition: [property duration timing delay], ...</c>.</summary>
        Transition,

        /// <summary><c>-unity-text-outline: width color</c>, either order.</summary>
        TextOutline
    }

    /// <summary>One supported longhand property.</summary>
    public sealed class UssPropertySpec
    {
        internal UssPropertySpec(UssPropertyId id, string name, UssPropertyKind kind, bool allowNegative,
            string[] keywords)
        {
            Id = id;
            Name = name;
            Kind = kind;
            AllowNegative = allowNegative;
            Keywords = keywords ?? Array.Empty<string>();
        }

        /// <summary>Property id.</summary>
        public UssPropertyId Id { get; }

        /// <summary>USS name, lower case.</summary>
        public string Name { get; }

        /// <summary>Value grammar.</summary>
        public UssPropertyKind Kind { get; }

        /// <summary>True when negative numbers are valid.</summary>
        public bool AllowNegative { get; }

        /// <summary>Allowed identifiers for <see cref="UssPropertyKind.Keyword"/>.</summary>
        public string[] Keywords { get; }
    }

    /// <summary>One supported shorthand property.</summary>
    public sealed class UssShorthandSpec
    {
        internal UssShorthandSpec(string name, UssShorthandKind kind, UssPropertyId[] longhands)
        {
            Name = name;
            Kind = kind;
            Longhands = longhands;
        }

        /// <summary>USS name, lower case.</summary>
        public string Name { get; }

        /// <summary>How the value splits.</summary>
        public UssShorthandKind Kind { get; }

        /// <summary>Longhands in the shorthand's component order.</summary>
        public UssPropertyId[] Longhands { get; }
    }

    /// <summary>
    /// The supported USS subset: every longhand and shorthand the interpreter applies, and the list of
    /// real USS properties it knows it does not apply (so a report can say "not supported" rather than
    /// "not a property").
    /// </summary>
    public static class UssPropertyCatalog
    {
        private static readonly string[] AlignKeywords = { "auto", "flex-start", "flex-end", "center", "stretch" };

        private static readonly string[] JustifyKeywords =
            { "flex-start", "flex-end", "center", "space-between", "space-around", "space-evenly" };

        private static readonly UssPropertySpec[] ById = new UssPropertySpec[(int)UssPropertyId.Count];
        private static readonly Dictionary<string, UssPropertySpec> Longhands = new(comparer: StringComparer.Ordinal);
        private static readonly Dictionary<string, UssShorthandSpec> Shorthands = new(comparer: StringComparer.Ordinal);

        private static readonly HashSet<string> KnownUnsupported = new(comparer: StringComparer.Ordinal)
        {
            "cursor", "-unity-font", "-unity-font-definition", "background-position", "background-position-x",
            "background-position-y", "background-repeat", "background-size", "aspect-ratio", "filter",
            "backdrop-filter", "-unity-overflow-clip-box", "-unity-slice-type", "-unity-text-generator",
            "-unity-text-auto-size", "-unity-editor-text-rendering-mode", "-unity-material",
            "-unity-text-overflow-position", "animation", "animation-name", "animation-duration",
            "animation-play-state", "-unity-animation-clip", "all", "border", "border-left", "border-top",
            "border-right", "border-bottom", "font", "font-family", "font-weight", "font-style", "text-align",
            "line-height", "z-index", "box-shadow", "transform", "gap", "row-gap", "column-gap"
        };

        static UssPropertyCatalog()
        {
            Add(id: UssPropertyId.Display, name: "display", kind: UssPropertyKind.Keyword, allowNegative: false, "flex",
                "none");
            Add(id: UssPropertyId.Position, name: "position", kind: UssPropertyKind.Keyword, allowNegative: false,
                "relative", "absolute");
            Add(id: UssPropertyId.FlexDirection, name: "flex-direction", kind: UssPropertyKind.Keyword,
                allowNegative: false,
                "row", "row-reverse", "column", "column-reverse");
            Add(id: UssPropertyId.FlexWrap, name: "flex-wrap", kind: UssPropertyKind.Keyword, allowNegative: false,
                "nowrap", "wrap", "wrap-reverse");
            Add(id: UssPropertyId.FlexGrow, name: "flex-grow", kind: UssPropertyKind.Number, allowNegative: false);
            Add(id: UssPropertyId.FlexShrink, name: "flex-shrink", kind: UssPropertyKind.Number, allowNegative: false);
            Add(id: UssPropertyId.FlexBasis, name: "flex-basis", kind: UssPropertyKind.LengthOrAuto,
                allowNegative: false);
            Add(id: UssPropertyId.AlignItems, name: "align-items", kind: UssPropertyKind.Keyword, allowNegative: false,
                keywords: AlignKeywords);
            Add(id: UssPropertyId.AlignSelf, name: "align-self", kind: UssPropertyKind.Keyword, allowNegative: false,
                keywords: AlignKeywords);
            Add(id: UssPropertyId.AlignContent, name: "align-content", kind: UssPropertyKind.Keyword,
                allowNegative: false, keywords: AlignKeywords);
            Add(id: UssPropertyId.JustifyContent, name: "justify-content", kind: UssPropertyKind.Keyword,
                allowNegative: false, keywords: JustifyKeywords);
            Add(id: UssPropertyId.Left, name: "left", kind: UssPropertyKind.LengthOrAuto, allowNegative: true);
            Add(id: UssPropertyId.Top, name: "top", kind: UssPropertyKind.LengthOrAuto, allowNegative: true);
            Add(id: UssPropertyId.Right, name: "right", kind: UssPropertyKind.LengthOrAuto, allowNegative: true);
            Add(id: UssPropertyId.Bottom, name: "bottom", kind: UssPropertyKind.LengthOrAuto, allowNegative: true);
            Add(id: UssPropertyId.Width, name: "width", kind: UssPropertyKind.LengthOrAuto, allowNegative: false);
            Add(id: UssPropertyId.Height, name: "height", kind: UssPropertyKind.LengthOrAuto, allowNegative: false);
            Add(id: UssPropertyId.MinWidth, name: "min-width", kind: UssPropertyKind.LengthOrAuto,
                allowNegative: false);
            Add(id: UssPropertyId.MinHeight, name: "min-height", kind: UssPropertyKind.LengthOrAuto,
                allowNegative: false);
            Add(id: UssPropertyId.MaxWidth, name: "max-width", kind: UssPropertyKind.LengthOrNone,
                allowNegative: false);
            Add(id: UssPropertyId.MaxHeight, name: "max-height", kind: UssPropertyKind.LengthOrNone,
                allowNegative: false);
            Add(id: UssPropertyId.Overflow, name: "overflow", kind: UssPropertyKind.Keyword, allowNegative: false,
                "visible", "hidden");
            Add(id: UssPropertyId.MarginLeft, name: "margin-left", kind: UssPropertyKind.LengthOrAuto,
                allowNegative: true);
            Add(id: UssPropertyId.MarginTop, name: "margin-top", kind: UssPropertyKind.LengthOrAuto,
                allowNegative: true);
            Add(id: UssPropertyId.MarginRight, name: "margin-right", kind: UssPropertyKind.LengthOrAuto,
                allowNegative: true);
            Add(id: UssPropertyId.MarginBottom, name: "margin-bottom", kind: UssPropertyKind.LengthOrAuto,
                allowNegative: true);
            Add(id: UssPropertyId.PaddingLeft, name: "padding-left", kind: UssPropertyKind.Length,
                allowNegative: false);
            Add(id: UssPropertyId.PaddingTop, name: "padding-top", kind: UssPropertyKind.Length, allowNegative: false);
            Add(id: UssPropertyId.PaddingRight, name: "padding-right", kind: UssPropertyKind.Length,
                allowNegative: false);
            Add(id: UssPropertyId.PaddingBottom, name: "padding-bottom", kind: UssPropertyKind.Length,
                allowNegative: false);
            Add(id: UssPropertyId.BorderLeftWidth, name: "border-left-width", kind: UssPropertyKind.Float,
                allowNegative: false);
            Add(id: UssPropertyId.BorderTopWidth, name: "border-top-width", kind: UssPropertyKind.Float,
                allowNegative: false);
            Add(id: UssPropertyId.BorderRightWidth, name: "border-right-width", kind: UssPropertyKind.Float,
                allowNegative: false);
            Add(id: UssPropertyId.BorderBottomWidth, name: "border-bottom-width", kind: UssPropertyKind.Float,
                allowNegative: false);
            Add(id: UssPropertyId.BorderLeftColor, name: "border-left-color", kind: UssPropertyKind.Color,
                allowNegative: false);
            Add(id: UssPropertyId.BorderTopColor, name: "border-top-color", kind: UssPropertyKind.Color,
                allowNegative: false);
            Add(id: UssPropertyId.BorderRightColor, name: "border-right-color", kind: UssPropertyKind.Color,
                allowNegative: false);
            Add(id: UssPropertyId.BorderBottomColor, name: "border-bottom-color", kind: UssPropertyKind.Color,
                allowNegative: false);
            Add(id: UssPropertyId.BorderTopLeftRadius, name: "border-top-left-radius", kind: UssPropertyKind.Length,
                allowNegative: false);
            Add(id: UssPropertyId.BorderTopRightRadius, name: "border-top-right-radius", kind: UssPropertyKind.Length,
                allowNegative: false);
            Add(id: UssPropertyId.BorderBottomRightRadius, name: "border-bottom-right-radius",
                kind: UssPropertyKind.Length, allowNegative: false);
            Add(id: UssPropertyId.BorderBottomLeftRadius, name: "border-bottom-left-radius",
                kind: UssPropertyKind.Length, allowNegative: false);
            Add(id: UssPropertyId.Color, name: "color", kind: UssPropertyKind.Color, allowNegative: false);
            Add(id: UssPropertyId.FontSize, name: "font-size", kind: UssPropertyKind.Length, allowNegative: false);
            Add(id: UssPropertyId.UnityFontStyle, name: "-unity-font-style", kind: UssPropertyKind.Keyword,
                allowNegative: false,
                "normal", "bold", "italic", "bold-and-italic");
            Add(id: UssPropertyId.UnityTextAlign, name: "-unity-text-align", kind: UssPropertyKind.Keyword,
                allowNegative: false,
                "upper-left", "upper-center", "upper-right", "middle-left", "middle-center", "middle-right",
                "lower-left", "lower-center", "lower-right");
            Add(id: UssPropertyId.WhiteSpace, name: "white-space", kind: UssPropertyKind.Keyword, allowNegative: false,
                "normal", "nowrap", "pre", "pre-wrap");
            Add(id: UssPropertyId.TextOverflow, name: "text-overflow", kind: UssPropertyKind.Keyword,
                allowNegative: false, "clip", "ellipsis");
            Add(id: UssPropertyId.LetterSpacing, name: "letter-spacing", kind: UssPropertyKind.Length,
                allowNegative: true);
            Add(id: UssPropertyId.WordSpacing, name: "word-spacing", kind: UssPropertyKind.Length, allowNegative: true);
            Add(id: UssPropertyId.UnityParagraphSpacing, name: "-unity-paragraph-spacing", kind: UssPropertyKind.Length,
                allowNegative: true);
            Add(id: UssPropertyId.UnityTextOutlineWidth, name: "-unity-text-outline-width", kind: UssPropertyKind.Float,
                allowNegative: false);
            Add(id: UssPropertyId.UnityTextOutlineColor, name: "-unity-text-outline-color", kind: UssPropertyKind.Color,
                allowNegative: false);
            Add(id: UssPropertyId.TextShadow, name: "text-shadow", kind: UssPropertyKind.TextShadow,
                allowNegative: true);
            Add(id: UssPropertyId.BackgroundColor, name: "background-color", kind: UssPropertyKind.Color,
                allowNegative: false);
            Add(id: UssPropertyId.BackgroundImage, name: "background-image", kind: UssPropertyKind.Asset,
                allowNegative: false);
            Add(id: UssPropertyId.UnityBackgroundImageTintColor, name: "-unity-background-image-tint-color",
                kind: UssPropertyKind.Color, allowNegative: false);
            Add(id: UssPropertyId.UnityBackgroundScaleMode, name: "-unity-background-scale-mode",
                kind: UssPropertyKind.Keyword,
                allowNegative: false, "stretch-to-fill", "scale-and-crop", "scale-to-fit");
            Add(id: UssPropertyId.UnitySliceLeft, name: "-unity-slice-left", kind: UssPropertyKind.Integer,
                allowNegative: false);
            Add(id: UssPropertyId.UnitySliceTop, name: "-unity-slice-top", kind: UssPropertyKind.Integer,
                allowNegative: false);
            Add(id: UssPropertyId.UnitySliceRight, name: "-unity-slice-right", kind: UssPropertyKind.Integer,
                allowNegative: false);
            Add(id: UssPropertyId.UnitySliceBottom, name: "-unity-slice-bottom", kind: UssPropertyKind.Integer,
                allowNegative: false);
            Add(id: UssPropertyId.UnitySliceScale, name: "-unity-slice-scale", kind: UssPropertyKind.Float,
                allowNegative: false);
            Add(id: UssPropertyId.Opacity, name: "opacity", kind: UssPropertyKind.Number, allowNegative: false);
            Add(id: UssPropertyId.Visibility, name: "visibility", kind: UssPropertyKind.Keyword, allowNegative: false,
                "visible", "hidden");
            Add(id: UssPropertyId.Translate, name: "translate", kind: UssPropertyKind.Translate, allowNegative: true);
            Add(id: UssPropertyId.Scale, name: "scale", kind: UssPropertyKind.Scale, allowNegative: true);
            Add(id: UssPropertyId.Rotate, name: "rotate", kind: UssPropertyKind.Angle, allowNegative: true);
            Add(id: UssPropertyId.TransformOrigin, name: "transform-origin", kind: UssPropertyKind.TransformOrigin,
                allowNegative: true);
            Add(id: UssPropertyId.TransitionProperty, name: "transition-property", kind: UssPropertyKind.PropertyList,
                allowNegative: false);
            Add(id: UssPropertyId.TransitionDuration, name: "transition-duration", kind: UssPropertyKind.TimeList,
                allowNegative: false);
            Add(id: UssPropertyId.TransitionTimingFunction, name: "transition-timing-function",
                kind: UssPropertyKind.EasingList,
                allowNegative: false);
            Add(id: UssPropertyId.TransitionDelay, name: "transition-delay", kind: UssPropertyKind.TimeList,
                allowNegative: true);

            AddShorthand(name: "margin", kind: UssShorthandKind.Box, UssPropertyId.MarginTop, UssPropertyId.MarginRight,
                UssPropertyId.MarginBottom, UssPropertyId.MarginLeft);
            AddShorthand(name: "padding", kind: UssShorthandKind.Box, UssPropertyId.PaddingTop,
                UssPropertyId.PaddingRight,
                UssPropertyId.PaddingBottom, UssPropertyId.PaddingLeft);
            AddShorthand(name: "border-width", kind: UssShorthandKind.Box, UssPropertyId.BorderTopWidth,
                UssPropertyId.BorderRightWidth, UssPropertyId.BorderBottomWidth, UssPropertyId.BorderLeftWidth);
            AddShorthand(name: "border-color", kind: UssShorthandKind.Box, UssPropertyId.BorderTopColor,
                UssPropertyId.BorderRightColor, UssPropertyId.BorderBottomColor, UssPropertyId.BorderLeftColor);
            AddShorthand(name: "border-radius", kind: UssShorthandKind.Box, UssPropertyId.BorderTopLeftRadius,
                UssPropertyId.BorderTopRightRadius, UssPropertyId.BorderBottomRightRadius,
                UssPropertyId.BorderBottomLeftRadius);
            AddShorthand(name: "flex", kind: UssShorthandKind.Flex, UssPropertyId.FlexGrow, UssPropertyId.FlexShrink,
                UssPropertyId.FlexBasis);
            AddShorthand(name: "transition", kind: UssShorthandKind.Transition, UssPropertyId.TransitionProperty,
                UssPropertyId.TransitionDuration, UssPropertyId.TransitionTimingFunction,
                UssPropertyId.TransitionDelay);
            AddShorthand(name: "-unity-text-outline", kind: UssShorthandKind.TextOutline,
                UssPropertyId.UnityTextOutlineWidth,
                UssPropertyId.UnityTextOutlineColor);
        }

        /// <summary>Every supported longhand, indexed by <see cref="UssPropertyId"/>.</summary>
        public static IReadOnlyList<UssPropertySpec> AllLonghands => ById;

        /// <summary>Every supported shorthand name.</summary>
        public static IEnumerable<string> ShorthandNames => Shorthands.Keys;

        /// <summary>The spec of a longhand id.</summary>
        public static UssPropertySpec Get(UssPropertyId id)
        {
            int index = (int)id;
            return index >= 0 && index < ById.Length ? ById[index] : null;
        }

        /// <summary>Looks up a longhand by its lower-case USS name.</summary>
        public static bool TryGetLonghand(string name, out UssPropertySpec spec)
        {
            if (name == null)
            {
                spec = null;
                return false;
            }

            return Longhands.TryGetValue(key: name, value: out spec);
        }

        /// <summary>Looks up a shorthand by its lower-case USS name.</summary>
        public static bool TryGetShorthand(string name, out UssShorthandSpec spec)
        {
            if (name == null)
            {
                spec = null;
                return false;
            }

            return Shorthands.TryGetValue(key: name, value: out spec);
        }

        /// <summary>True for a name the interpreter applies (longhand or shorthand).</summary>
        public static bool IsSupported(string name)
        {
            return name != null && (Longhands.ContainsKey(key: name) || Shorthands.ContainsKey(key: name));
        }

        /// <summary>True for a real USS (or common CSS) property the interpreter knowingly does not apply.</summary>
        public static bool IsKnownUnsupported(string name)
        {
            return name != null && KnownUnsupported.Contains(item: name);
        }

        /// <summary>True for a custom property name (<c>--token</c>).</summary>
        public static bool IsCustomProperty(string name)
        {
            return name != null && name.Length > 2 && name[index: 0] == '-' && name[index: 1] == '-';
        }

        private static void Add(UssPropertyId id, string name, UssPropertyKind kind, bool allowNegative,
            params string[] keywords)
        {
            UssPropertySpec spec = new(id: id, name: name, kind: kind, allowNegative: allowNegative,
                keywords: keywords);
            ById[(int)id] = spec;
            Longhands[key: name] = spec;
        }

        private static void AddShorthand(string name, UssShorthandKind kind, params UssPropertyId[] longhands)
        {
            Shorthands[key: name] = new UssShorthandSpec(name: name, kind: kind, longhands: longhands);
        }
    }
}
