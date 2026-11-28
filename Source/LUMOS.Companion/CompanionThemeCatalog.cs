using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Media;

namespace LUMOS.Companion;

/// <summary>
/// Declarative visual theme for LUMOS Companion (supports built-in Mosaic and Aura themes
/// plus user/developer JSON themes under %LOCALAPPDATA%/LUMOS-Companion/themes/*.json or
/// unified LUMUI presentation pack JSON descriptors).
/// </summary>
public sealed record CompanionThemeDefinition(
    String Id,
    String Name,
    Boolean IsBuiltIn,
    Boolean ShowTopBar,
    String TopBarBadge,
    String[] BackdropColors,
    String CardTopColor,
    String CardBottomColor,
    String CardBorderColor,
    Double CardCornerRadius,
    Double ControlCornerRadius,
    Boolean SemiboldTitle,
    String TitleColor,
    String StatusColor,
    String SubtitleColor,
    String InputBackground,
    String InputBorder,
    String AccentColor,
    String AccentBottomColor,
    String ButtonForeground,
    String SwitcherBackground,
    String InactivePillBackground,
    String InactivePillBorder,
    String InactivePillForeground)
{
    public static readonly CompanionThemeDefinition Mosaic = new(
        Id: "mosaic",
        Name: "Mosaic",
        IsBuiltIn: true,
        ShowTopBar: false,
        TopBarBadge: "Mosaic",
        BackdropColors: ["#000000"],
        CardTopColor: "#00000000",
        CardBottomColor: "#00000000",
        CardBorderColor: "#00000000",
        CardCornerRadius: 0,
        ControlCornerRadius: 0,
        SemiboldTitle: false,
        TitleColor: "#FFFFFF",
        StatusColor: "#B8B8B8",
        SubtitleColor: "#888888",
        InputBackground: "#141414",
        InputBorder: "#333333",
        AccentColor: "#1F9AD9",
        AccentBottomColor: "#1F9AD9",
        ButtonForeground: "#FFFFFF",
        SwitcherBackground: "#00000000",
        InactivePillBackground: "#141414",
        InactivePillBorder: "#333333",
        InactivePillForeground: "#B8B8B8");

    public static readonly CompanionThemeDefinition Aura = new(
        Id: "aura",
        Name: "Aura",
        IsBuiltIn: true,
        ShowTopBar: true,
        TopBarBadge: "Aura",
        BackdropColors: ["#803472", "#B86CAD", "#9886C6", "#7AC4DC", "#5ABCE0", "#8498D6", "#4068B6"],
        CardTopColor: "#CC22272F",
        CardBottomColor: "#DB13171D",
        CardBorderColor: "#55FFFFFF",
        CardCornerRadius: 10,
        ControlCornerRadius: 6,
        SemiboldTitle: true,
        TitleColor: "#FFFFFF",
        StatusColor: "#E6ECF2",
        SubtitleColor: "#BAC4D0",
        InputBackground: "#CC101318",
        InputBorder: "#55FFFFFF",
        AccentColor: "#8CC63F",
        AccentBottomColor: "#70A62C",
        ButtonForeground: "#0E1508",
        SwitcherBackground: "#CC161A20",
        InactivePillBackground: "#303640",
        InactivePillBorder: "#44FFFFFF",
        InactivePillForeground: "#DCE4EE");

    public IBrush CreateBackdropBrush()
    {
        if (BackdropColors.Length <= 1)
        {
            return new SolidColorBrush(ParseColor(BackdropColors.Length == 1 ? BackdropColors[0] : "#000000", Colors.Black));
        }

        LinearGradientBrush lgb = new()
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative)
        };
        for (Int32 i = 0; i < BackdropColors.Length; i++)
        {
            Double offset = BackdropColors.Length == 1 ? 0.0 : (Double)i / (BackdropColors.Length - 1);
            lgb.GradientStops.Add(new GradientStop(ParseColor(BackdropColors[i], Colors.Black), offset));
        }

        return lgb;
    }

    public IBrush CreateCardBrush()
    {
        Color top = ParseColor(CardTopColor, Colors.Transparent);
        Color bot = ParseColor(CardBottomColor, top);
        if (top == bot) return new SolidColorBrush(top);
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(top, 0),
                new GradientStop(bot, 1)
            }
        };
    }

    public IBrush CreateAccentButtonBrush()
    {
        Color top = ParseColor(AccentColor, Color.Parse("#1F9AD9"));
        Color bot = ParseColor(AccentBottomColor, top);
        if (top == bot) return new SolidColorBrush(top);
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(top, 0),
                new GradientStop(bot, 1)
            }
        };
    }

    public static Color ParseColor(String? value, Color fallback)
    {
        if (String.IsNullOrWhiteSpace(value)) return fallback;
        return Color.TryParse(value.Trim(), out Color parsed) ? parsed : fallback;
    }
}

/// <summary>
/// Discovers built-in and custom user/developer JSON themes for LUMOS Companion.
/// </summary>
public static class CompanionThemeCatalog
{
    public static String ThemesDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LUMOS-Companion",
        "themes");

    public static String ThemeConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LUMOS-Companion",
        "theme.cfg");

    public static IReadOnlyList<CompanionThemeDefinition> LoadAll()
    {
        List<CompanionThemeDefinition> list =
        [
            CompanionThemeDefinition.Mosaic,
            CompanionThemeDefinition.Aura
        ];

        HashSet<String> seen = new(StringComparer.OrdinalIgnoreCase) { "mosaic", "aura" };
        try
        {
            if (Directory.Exists(ThemesDirectory))
            {
                foreach (String file in Directory.GetFiles(ThemesDirectory, "*.json").OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
                {
                    CompanionThemeDefinition? parsed = TryLoadFromFile(file);
                    if (parsed is not null && seen.Add(parsed.Id))
                    {
                        list.Add(parsed);
                    }
                }
            }
        }
        catch { }

        return list;
    }

    public static CompanionThemeDefinition? TryLoadFromFile(String filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return null;
            String json = File.ReadAllText(filePath, Encoding.UTF8);
            return TryParseJson(json, Path.GetFileNameWithoutExtension(filePath));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Parses either a dedicated LUMOS-Companion theme JSON OR a unified LUMUI / LUMOS
    /// presentation pack JSON (reusing its id, name, base style, and accentPalette automatically).
    /// </summary>
    public static CompanionThemeDefinition? TryParseJson(String json, String? fallbackId = null)
    {
        if (String.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            String id = GetStr(root, "id", fallbackId ?? String.Empty).Trim().ToLowerInvariant();
            if (String.IsNullOrEmpty(id)) return null;
            String name = GetStr(root, "name", id).Trim();

            // Support optional nested "companion" block inside a unified LUMUI presentation pack JSON
            JsonElement themeNode = root.TryGetProperty("companion", out JsonElement compEl) && compEl.ValueKind == JsonValueKind.Object
                ? compEl
                : root;

            String baseStyle = GetStr(themeNode, "baseStyle",
                GetStr(root, "homeScreen", GetStr(root, "launcher", "mosaic"))).Trim();
            Boolean auraBase = baseStyle.Equals("aura", StringComparison.OrdinalIgnoreCase);
            CompanionThemeDefinition b = auraBase ? CompanionThemeDefinition.Aura : CompanionThemeDefinition.Mosaic;

            // Pull first swatch from LUMUI accentPalette if explicit accentColor wasn't given
            String defaultAccent = b.AccentColor;
            if (root.TryGetProperty("accentPalette", out JsonElement palEl) && palEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement sw in palEl.EnumerateArray())
                {
                    String hex = GetStr(sw, "hex", String.Empty).Trim();
                    if (hex.StartsWith('#') && (hex.Length == 7 || hex.Length == 9))
                    {
                        defaultAccent = hex;
                        break;
                    }
                }
            }

            String accent = GetStr(themeNode, "accentColor", defaultAccent);
            String accentBot = GetStr(themeNode, "accentBottomColor", accent);

            String[] backdrop = b.BackdropColors;
            if (themeNode.TryGetProperty("backdropColors", out JsonElement bgArr) && bgArr.ValueKind == JsonValueKind.Array)
            {
                List<String> cols = [];
                foreach (JsonElement item in bgArr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        String? s = item.GetString()?.Trim();
                        if (!String.IsNullOrEmpty(s)) cols.Add(s);
                    }
                }

                if (cols.Count > 0) backdrop = [.. cols];
            }
            else
            {
                String singleBg = GetStr(themeNode, "backdropColor", String.Empty);
                if (!String.IsNullOrEmpty(singleBg)) backdrop = [singleBg];
            }

            String cardBg = GetStr(themeNode, "cardBackground", b.CardTopColor);
            String cardBot = GetStr(themeNode, "cardBottomColor", cardBg == b.CardTopColor ? b.CardBottomColor : cardBg);

            return new CompanionThemeDefinition(
                Id: id,
                Name: name,
                IsBuiltIn: false,
                ShowTopBar: GetBool(themeNode, "showTopBar", b.ShowTopBar),
                TopBarBadge: GetStr(themeNode, "topBarBadge", name),
                BackdropColors: backdrop,
                CardTopColor: cardBg,
                CardBottomColor: cardBot,
                CardBorderColor: GetStr(themeNode, "cardBorder", b.CardBorderColor),
                CardCornerRadius: GetDouble(themeNode, "cardCornerRadius", GetDouble(themeNode, "cornerRadius", b.CardCornerRadius)),
                ControlCornerRadius: GetDouble(themeNode, "controlCornerRadius", GetDouble(themeNode, "cornerRadius", b.ControlCornerRadius)),
                SemiboldTitle: GetBool(themeNode, "semiboldTitle", b.SemiboldTitle),
                TitleColor: GetStr(themeNode, "titleColor", b.TitleColor),
                StatusColor: GetStr(themeNode, "textColor", b.StatusColor),
                SubtitleColor: GetStr(themeNode, "mutedTextColor", b.SubtitleColor),
                InputBackground: GetStr(themeNode, "inputBackground", b.InputBackground),
                InputBorder: GetStr(themeNode, "inputBorder", b.InputBorder),
                AccentColor: accent,
                AccentBottomColor: accentBot,
                ButtonForeground: GetStr(themeNode, "buttonForeground", b.ButtonForeground),
                SwitcherBackground: GetStr(themeNode, "switcherBackground", b.SwitcherBackground),
                InactivePillBackground: GetStr(themeNode, "inactivePillBackground", b.InactivePillBackground),
                InactivePillBorder: GetStr(themeNode, "inactivePillBorder", b.InactivePillBorder),
                InactivePillForeground: GetStr(themeNode, "inactivePillForeground", b.InactivePillForeground));
        }
        catch
        {
            return null;
        }
    }

    public static CompanionThemeDefinition? ImportThemeFile(String sourceFilePath)
    {
        CompanionThemeDefinition? parsed = TryLoadFromFile(sourceFilePath);
        if (parsed is null) return null;
        Directory.CreateDirectory(ThemesDirectory);
        String safeFile = String.Concat(parsed.Id.Select(c => Char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_')) + ".json";
        String dst = Path.Combine(ThemesDirectory, safeFile);
        File.Copy(sourceFilePath, dst, overwrite: true);
        return parsed;
    }

    private static String GetStr(JsonElement el, String prop, String fallback) =>
        el.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? fallback)
            : fallback;

    private static Boolean GetBool(JsonElement el, String prop, Boolean fallback) =>
        el.TryGetProperty(prop, out JsonElement v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean()
            : fallback;

    private static Double GetDouble(JsonElement el, String prop, Double fallback) =>
        el.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out Double d)
            ? Math.Clamp(d, 0.0, 28.0)
            : fallback;
}
