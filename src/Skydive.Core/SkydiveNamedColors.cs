using System.Globalization;

namespace Skydive.Core;

/// <summary>
/// Single source of truth for named and hex colors shared across the Wire DSL parser, overlay renderer,
/// and HUD answer styling (aligned 1:1 with macOS PR #93 <c>SkydiveNamedColors</c>).
/// Supports all 148 standard W3C CSS3/CSS4 named colors (including <c>rebeccapurple</c>), calibrated Skydive
/// high-contrast theme swatches, historical English &amp; Chinese aliases, <c>clear</c>/<c>transparent</c>,
/// case-insensitive hyphen/underscore normalization (<c>light-blue</c> / <c>light_blue</c> -&gt; <c>lightblue</c>),
/// <c>grey</c> -&gt; <c>gray</c> canonicalization, and ASCII <c>#RGB</c>/<c>#RRGGBB</c>/<c>#RRGGBBAA</c> hex.
/// </summary>
public static class SkydiveNamedColors
{
    public readonly record struct Components(
        string Canonical,
        byte Red,
        byte Green,
        byte Blue,
        byte Alpha = 255)
    {
        public double RedNormalized => Red / 255.0;
        public double GreenNormalized => Green / 255.0;
        public double BlueNormalized => Blue / 255.0;
        public double AlphaNormalized => Alpha / 255.0;
    }

    public const int CssNamedColorCount = 148;

    private static readonly Dictionary<string, Components> CssByName = new(StringComparer.Ordinal)
    {
        ["aliceblue"] = new("aliceblue", 240, 248, 255),
        ["antiquewhite"] = new("antiquewhite", 250, 235, 215),
        ["aqua"] = new("aqua", 0, 255, 255),
        ["aquamarine"] = new("aquamarine", 127, 255, 212),
        ["azure"] = new("azure", 240, 255, 255),
        ["beige"] = new("beige", 245, 245, 220),
        ["bisque"] = new("bisque", 255, 228, 196),
        ["black"] = new("black", 0, 0, 0),
        ["blanchedalmond"] = new("blanchedalmond", 255, 235, 205),
        ["blue"] = new("blue", 0, 0, 255),
        ["blueviolet"] = new("blueviolet", 138, 43, 226),
        ["brown"] = new("brown", 165, 42, 42),
        ["burlywood"] = new("burlywood", 222, 184, 135),
        ["cadetblue"] = new("cadetblue", 95, 158, 160),
        ["chartreuse"] = new("chartreuse", 127, 255, 0),
        ["chocolate"] = new("chocolate", 210, 105, 30),
        ["coral"] = new("coral", 255, 127, 80),
        ["cornflowerblue"] = new("cornflowerblue", 100, 149, 237),
        ["cornsilk"] = new("cornsilk", 255, 248, 220),
        ["crimson"] = new("crimson", 220, 20, 60),
        ["cyan"] = new("cyan", 0, 255, 255),
        ["darkblue"] = new("darkblue", 0, 0, 139),
        ["darkcyan"] = new("darkcyan", 0, 139, 139),
        ["darkgoldenrod"] = new("darkgoldenrod", 184, 134, 11),
        ["darkgray"] = new("darkgray", 169, 169, 169),
        ["darkgreen"] = new("darkgreen", 0, 100, 0),
        ["darkgrey"] = new("darkgrey", 169, 169, 169),
        ["darkkhaki"] = new("darkkhaki", 189, 183, 107),
        ["darkmagenta"] = new("darkmagenta", 139, 0, 139),
        ["darkolivegreen"] = new("darkolivegreen", 85, 107, 47),
        ["darkorange"] = new("darkorange", 255, 140, 0),
        ["darkorchid"] = new("darkorchid", 153, 50, 204),
        ["darkred"] = new("darkred", 139, 0, 0),
        ["darksalmon"] = new("darksalmon", 233, 150, 122),
        ["darkseagreen"] = new("darkseagreen", 143, 188, 143),
        ["darkslateblue"] = new("darkslateblue", 72, 61, 139),
        ["darkslategray"] = new("darkslategray", 47, 79, 79),
        ["darkslategrey"] = new("darkslategrey", 47, 79, 79),
        ["darkturquoise"] = new("darkturquoise", 0, 206, 209),
        ["darkviolet"] = new("darkviolet", 148, 0, 211),
        ["deeppink"] = new("deeppink", 255, 20, 147),
        ["deepskyblue"] = new("deepskyblue", 0, 191, 255),
        ["dimgray"] = new("dimgray", 105, 105, 105),
        ["dimgrey"] = new("dimgrey", 105, 105, 105),
        ["dodgerblue"] = new("dodgerblue", 30, 144, 255),
        ["firebrick"] = new("firebrick", 178, 34, 34),
        ["floralwhite"] = new("floralwhite", 255, 250, 240),
        ["forestgreen"] = new("forestgreen", 34, 139, 34),
        ["fuchsia"] = new("fuchsia", 255, 0, 255),
        ["gainsboro"] = new("gainsboro", 220, 220, 220),
        ["ghostwhite"] = new("ghostwhite", 248, 248, 255),
        ["gold"] = new("gold", 255, 215, 0),
        ["goldenrod"] = new("goldenrod", 218, 165, 32),
        ["gray"] = new("gray", 128, 128, 128),
        ["green"] = new("green", 0, 128, 0),
        ["greenyellow"] = new("greenyellow", 173, 255, 47),
        ["grey"] = new("grey", 128, 128, 128),
        ["honeydew"] = new("honeydew", 240, 255, 240),
        ["hotpink"] = new("hotpink", 255, 105, 180),
        ["indianred"] = new("indianred", 205, 92, 92),
        ["indigo"] = new("indigo", 75, 0, 130),
        ["ivory"] = new("ivory", 255, 255, 240),
        ["khaki"] = new("khaki", 240, 230, 140),
        ["lavender"] = new("lavender", 230, 230, 250),
        ["lavenderblush"] = new("lavenderblush", 255, 240, 245),
        ["lawngreen"] = new("lawngreen", 124, 252, 0),
        ["lemonchiffon"] = new("lemonchiffon", 255, 250, 205),
        ["lightblue"] = new("lightblue", 173, 216, 230),
        ["lightcoral"] = new("lightcoral", 240, 128, 128),
        ["lightcyan"] = new("lightcyan", 224, 255, 255),
        ["lightgoldenrodyellow"] = new("lightgoldenrodyellow", 250, 250, 210),
        ["lightgray"] = new("lightgray", 211, 211, 211),
        ["lightgreen"] = new("lightgreen", 144, 238, 144),
        ["lightgrey"] = new("lightgrey", 211, 211, 211),
        ["lightpink"] = new("lightpink", 255, 182, 193),
        ["lightsalmon"] = new("lightsalmon", 255, 160, 122),
        ["lightseagreen"] = new("lightseagreen", 32, 178, 170),
        ["lightskyblue"] = new("lightskyblue", 135, 206, 250),
        ["lightslategray"] = new("lightslategray", 119, 136, 153),
        ["lightslategrey"] = new("lightslategrey", 119, 136, 153),
        ["lightsteelblue"] = new("lightsteelblue", 176, 196, 222),
        ["lightyellow"] = new("lightyellow", 255, 255, 224),
        ["lime"] = new("lime", 0, 255, 0),
        ["limegreen"] = new("limegreen", 50, 205, 50),
        ["linen"] = new("linen", 250, 240, 230),
        ["magenta"] = new("magenta", 255, 0, 255),
        ["maroon"] = new("maroon", 128, 0, 0),
        ["mediumaquamarine"] = new("mediumaquamarine", 102, 205, 170),
        ["mediumblue"] = new("mediumblue", 0, 0, 205),
        ["mediumorchid"] = new("mediumorchid", 186, 85, 211),
        ["mediumpurple"] = new("mediumpurple", 147, 112, 219),
        ["mediumseagreen"] = new("mediumseagreen", 60, 179, 113),
        ["mediumslateblue"] = new("mediumslateblue", 123, 104, 238),
        ["mediumspringgreen"] = new("mediumspringgreen", 0, 250, 154),
        ["mediumturquoise"] = new("mediumturquoise", 72, 209, 204),
        ["mediumvioletred"] = new("mediumvioletred", 199, 21, 133),
        ["midnightblue"] = new("midnightblue", 25, 25, 112),
        ["mintcream"] = new("mintcream", 245, 255, 250),
        ["mistyrose"] = new("mistyrose", 255, 228, 225),
        ["moccasin"] = new("moccasin", 255, 228, 181),
        ["navajowhite"] = new("navajowhite", 255, 222, 173),
        ["navy"] = new("navy", 0, 0, 128),
        ["oldlace"] = new("oldlace", 253, 245, 230),
        ["olive"] = new("olive", 128, 128, 0),
        ["olivedrab"] = new("olivedrab", 107, 142, 35),
        ["orange"] = new("orange", 255, 165, 0),
        ["orangered"] = new("orangered", 255, 69, 0),
        ["orchid"] = new("orchid", 218, 112, 214),
        ["palegoldenrod"] = new("palegoldenrod", 238, 232, 170),
        ["palegreen"] = new("palegreen", 152, 251, 152),
        ["paleturquoise"] = new("paleturquoise", 175, 238, 238),
        ["palevioletred"] = new("palevioletred", 219, 112, 147),
        ["papayawhip"] = new("papayawhip", 255, 239, 213),
        ["peachpuff"] = new("peachpuff", 255, 218, 185),
        ["peru"] = new("peru", 205, 133, 63),
        ["pink"] = new("pink", 255, 192, 203),
        ["plum"] = new("plum", 221, 160, 221),
        ["powderblue"] = new("powderblue", 176, 224, 230),
        ["purple"] = new("purple", 128, 0, 128),
        ["rebeccapurple"] = new("rebeccapurple", 102, 51, 153),
        ["red"] = new("red", 255, 0, 0),
        ["rosybrown"] = new("rosybrown", 188, 143, 143),
        ["royalblue"] = new("royalblue", 65, 105, 225),
        ["saddlebrown"] = new("saddlebrown", 139, 69, 19),
        ["salmon"] = new("salmon", 250, 128, 114),
        ["sandybrown"] = new("sandybrown", 244, 164, 96),
        ["seagreen"] = new("seagreen", 46, 139, 87),
        ["seashell"] = new("seashell", 255, 245, 238),
        ["sienna"] = new("sienna", 160, 82, 45),
        ["silver"] = new("silver", 192, 192, 192),
        ["skyblue"] = new("skyblue", 135, 206, 235),
        ["slateblue"] = new("slateblue", 106, 90, 205),
        ["slategray"] = new("slategray", 112, 128, 144),
        ["slategrey"] = new("slategrey", 112, 128, 144),
        ["snow"] = new("snow", 255, 250, 250),
        ["springgreen"] = new("springgreen", 0, 255, 127),
        ["steelblue"] = new("steelblue", 70, 130, 180),
        ["tan"] = new("tan", 210, 180, 140),
        ["teal"] = new("teal", 0, 128, 128),
        ["thistle"] = new("thistle", 216, 191, 216),
        ["tomato"] = new("tomato", 255, 99, 71),
        ["turquoise"] = new("turquoise", 64, 224, 208),
        ["violet"] = new("violet", 238, 130, 238),
        ["wheat"] = new("wheat", 245, 222, 179),
        ["white"] = new("white", 255, 255, 255),
        ["whitesmoke"] = new("whitesmoke", 245, 245, 245),
        ["yellow"] = new("yellow", 255, 255, 0),
        ["yellowgreen"] = new("yellowgreen", 154, 205, 50)
    };

    private static readonly Dictionary<string, Components> ThemeAliases = BuildThemeAliases();

    /// <summary>
    /// High-frequency natural color aliases omitted by W3C CSS3 (kept outside <see cref="CssNamedColorNames"/>
    /// so the 148-keyword CSS table contract remains exact; <see cref="ThemeAliases"/> takes priority).
    /// </summary>
    private static readonly Dictionary<string, Components> NaturalAliases = new(StringComparer.Ordinal)
    {
        ["peach"] = new("peachpuff", 255, 218, 185),
        ["apricot"] = new("apricot", 251, 206, 177),
        ["cream"] = new("cream", 255, 253, 208),
        ["mint"] = new("mint", 152, 255, 152),
        ["lilac"] = new("lilac", 200, 162, 200),
        ["charcoal"] = new("charcoal", 54, 69, 79),
        ["burgundy"] = new("burgundy", 128, 0, 32),
        ["mustard"] = new("mustard", 255, 219, 88),
        ["ochre"] = new("ochre", 204, 119, 34),
        ["sage"] = new("sage", 188, 184, 138),
        ["rust"] = new("rust", 183, 65, 14),
        ["terracotta"] = new("terracotta", 226, 114, 91),
        ["blush"] = new("blush", 222, 93, 131),
        ["sky"] = new("skyblue", 135, 206, 235),
        ["slate"] = new("slategray", 112, 128, 144),
        ["sand"] = new("sand", 194, 178, 128)
    };

    public static IReadOnlyCollection<string> CssNamedColorNames => CssByName.Keys;

    public static IReadOnlySet<string> AcceptedNames { get; } = BuildAcceptedNames();

    private static Dictionary<string, Components> BuildThemeAliases()
    {
        var map = new Dictionary<string, Components>(StringComparer.Ordinal);
        void Bind(Components swatch, params string[] keys)
        {
            foreach (string key in keys)
                map[key] = swatch;
        }

        // Preserve calibrated high-contrast Skydive core theme swatches + historical English/Chinese aliases.
        Bind(new("red", 0xEF, 0x44, 0x44), "red", "crimson", "scarlet", "红", "红色");
        Bind(new("blue", 0x3B, 0x82, 0xF6), "blue", "cobalt", "蓝", "蓝色");
        Bind(new("sky", 0x38, 0xBD, 0xF8), "sky");
        Bind(new("cyan", 0x06, 0xB6, 0xD4), "cyan", "aqua", "青", "青色", "天蓝");
        Bind(new("teal", 0x14, 0xB8, 0xA6), "teal", "mint");
        Bind(new("green", 0x22, 0xC5, 0x5E), "green", "emerald", "绿", "绿色");
        Bind(new("lime", 0x84, 0xCC, 0x16), "lime");
        Bind(new("yellow", 0xFA, 0xCC, 0x15), "yellow", "gold", "黄", "黄色");
        Bind(new("amber", 0xF5, 0x9E, 0x0B), "amber");
        Bind(new("orange", 0xF9, 0x73, 0x16), "orange", "橙", "橙色", "橘", "橘色");
        Bind(new("peachpuff", 255, 218, 185), "peach");
        Bind(new("purple", 0xA8, 0x55, 0xF7), "purple", "紫", "紫色");
        Bind(new("violet", 0x8B, 0x5C, 0xF6), "violet");
        Bind(new("indigo", 0x63, 0x66, 0xF1), "indigo");
        Bind(new("pink", 0xEC, 0x48, 0x99), "pink", "rose", "粉", "粉色", "粉红");
        Bind(new("magenta", 0xEC, 0x48, 0x99), "magenta", "fuchsia", "洋红", "品红");
        Bind(new("white", 0xFF, 0xFF, 0xFF), "white", "白", "白色");
        Bind(new("black", 0x0F, 0x17, 0x2A), "black", "黑", "黑色");
        Bind(new("gray", 0x94, 0xA3, 0xB8), "gray", "grey", "灰", "灰色");
        Bind(new("slategray", 112, 128, 144), "slate");
        Bind(new("clear", 0, 0, 0, 0), "clear", "transparent", "none");
        return map;
    }

    private static HashSet<string> BuildAcceptedNames()
    {
        var set = new HashSet<string>(CssByName.Keys, StringComparer.Ordinal);
        set.UnionWith(NaturalAliases.Keys);
        set.UnionWith(ThemeAliases.Keys);
        return set;
    }

    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        return raw.Trim()
            .ToLowerInvariant()
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal);
    }

    public static bool IsValid(string? raw, bool allowTransparent = true) =>
        Resolve(raw, allowTransparent) is not null;

    /// <summary>
    /// Parses strictly ASCII <c>#RGB</c>, <c>#RRGGBB</c>, or CSS <c>#RRGGBBAA</c> hex strings.
    /// </summary>
    public static Components? ParseHex(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        string lower = raw.Trim().ToLowerInvariant();
        if (lower.Length < 4 || lower[0] != '#')
            return null;

        ReadOnlySpan<char> digits = lower.AsSpan(1);
        for (int i = 0; i < digits.Length; i++)
        {
            char c = digits[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                return null;
        }

        if (digits.Length == 3)
        {
            byte r = (byte)(HexNibble(digits[0]) * 17);
            byte g = (byte)(HexNibble(digits[1]) * 17);
            byte b = (byte)(HexNibble(digits[2]) * 17);
            return new Components(lower, r, g, b, 255);
        }

        if (digits.Length == 6 &&
            byte.TryParse(digits.Slice(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r6) &&
            byte.TryParse(digits.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g6) &&
            byte.TryParse(digits.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b6))
        {
            return new Components(lower, r6, g6, b6, 255);
        }

        if (digits.Length == 8 &&
            byte.TryParse(digits.Slice(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r8) &&
            byte.TryParse(digits.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g8) &&
            byte.TryParse(digits.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b8) &&
            byte.TryParse(digits.Slice(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte a8))
        {
            return new Components(lower, r8, g8, b8, a8);
        }

        return null;
    }

    /// <summary>
    /// Resolves any supported color token (<c>#RGB</c>/<c>#RRGGBB</c>/<c>#RRGGBBAA</c>, all 148 CSS3 names,
    /// calibrated theme aliases, Chinese names, and <c>clear</c>/<c>transparent</c>).
    /// When <paramref name="allowTransparent"/> is <see langword="false"/>, rejects zero-alpha colors (e.g. for answer text).
    /// </summary>
    public static Components? Resolve(string? raw, bool allowTransparent = true)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        string trimmed = raw.Trim();
        Components? resolved;
        if (trimmed[0] == '#')
        {
            resolved = ParseHex(trimmed);
        }
        else
        {
            string key = Normalize(trimmed);
            if (key.Length == 0)
                return null;

            if (ThemeAliases.TryGetValue(key, out Components theme))
            {
                resolved = theme;
            }
            else if (NaturalAliases.TryGetValue(key, out Components natural))
            {
                resolved = natural;
            }
            else if (CssByName.TryGetValue(key, out Components css))
            {
                string grayKey = key.Replace("grey", "gray", StringComparison.Ordinal);
                if (!string.Equals(grayKey, key, StringComparison.Ordinal) &&
                    CssByName.TryGetValue(grayKey, out Components grayCanon))
                {
                    resolved = css with { Canonical = grayCanon.Canonical };
                }
                else
                {
                    resolved = css;
                }
            }
            else
            {
                resolved = null;
            }
        }

        if (resolved is { } c && !allowTransparent && c.Alpha == 0)
            return null;
        return resolved;
    }

    /// <summary>Returns exact W3C sRGB components ignoring Skydive theme overrides.</summary>
    public static Components? W3cComponents(string? raw)
    {
        string key = Normalize(raw);
        return key.Length > 0 && CssByName.TryGetValue(key, out Components css) ? css : null;
    }

    private static int HexNibble(char c) =>
        c <= '9' ? c - '0' : c - 'a' + 10;
}
