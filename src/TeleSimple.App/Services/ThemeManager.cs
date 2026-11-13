using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using TeleSimple.Core.Storage;

namespace TeleSimple.Services;

public sealed record AccentOption(string Key, string Name, Color Light, Color Dark);

/// <summary>
/// The design-token source of truth. Builds every brush from a palette (light/dark × accent)
/// and swaps them into Application resources; XAML only references tokens via DynamicResource.
/// </summary>
public sealed class ThemeManager
{
    public static readonly AccentOption[] Accents =
    [
        new("Evergreen", "Evergreen", C("#17774B"), C("#2F9E6A")),
        new("Teal", "Teal", C("#0E7480"), C("#39B1BC")),
        new("Cobalt", "Cobalt", C("#2D55C8"), C("#7393F0")),
        new("Graphite", "Graphite", C("#33363B"), C("#C4C7CC")),
        new("Plum", "Plum", C("#76407F"), C("#BE8BC8")),
        new("Amber", "Amber", C("#A15C10"), C("#E3A552")),
    ];

    private readonly SettingsStore _settings;
    private ResourceDictionary? _current;
    public bool IsDark { get; private set; }
    public event Action? ThemeChanged;

    public ThemeManager(SettingsStore settings)
    {
        _settings = settings;
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category == UserPreferenceCategory.General && _settings.Current.Theme == ThemePreference.System)
                Application.Current?.Dispatcher.BeginInvoke(Apply);
        };
    }

    public static bool SystemUsesDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch
        {
            return false;
        }
    }

    public void Apply()
    {
        var s = _settings.Current;
        IsDark = s.Theme switch
        {
            ThemePreference.Dark => true,
            ThemePreference.Light => false,
            _ => SystemUsesDarkTheme(),
        };
        var accent = Accents.FirstOrDefault(a => a.Key == s.Accent) ?? Accents[0];
        var dict = Build(IsDark, IsDark ? accent.Dark : accent.Light, s);

        var merged = Application.Current.Resources.MergedDictionaries;
        if (_current != null) merged.Remove(_current);
        merged.Insert(0, dict);
        _current = dict;
        Core.Formatting.Use24Hour = s.Use24HourClock;
        ThemeChanged?.Invoke();
    }

    private static ResourceDictionary Build(bool dark, Color accent, AppSettings s)
    {
        var d = new ResourceDictionary();
        void B(string key, Color c) { var b = new SolidColorBrush(c); b.Freeze(); d[key] = b; d[key + ".Color"] = c; }

        if (!dark)
        {
            B("Bg.App", C("#F5F4F0"));
            B("Bg.Rail", C("#EEEDE8"));
            B("Bg.Surface", C("#FFFFFF"));
            B("Bg.Chat", C("#F7F6F2"));
            B("Bg.Elevated", C("#FFFFFF"));
            B("Bg.Popup", C("#FFFFFF"));
            B("Bg.Hover", C("#0D1B1C1E"));
            B("Bg.Pressed", C("#1A1B1C1E"));
            B("Bg.Selected", C("#ECEBE5"));
            B("Bg.Input", C("#F1F0EB"));
            B("Border.Subtle", C("#E6E4DD"));
            B("Border.Strong", C("#D3D0C7"));
            B("Text.Primary", C("#18191B"));
            B("Text.Secondary", C("#5C5E63"));
            B("Text.Tertiary", C("#8C8E93"));
            B("Text.OnAccent", C("#FFFFFF"));
            B("Bubble.In", C("#FFFFFF"));
            B("Bubble.Out", Mix(accent, C("#FFFFFF"), 0.12));
            B("Bubble.InBorder", C("#E8E6DF"));
            B("Bubble.OutBorder", Mix(accent, C("#FFFFFF"), 0.20));
            B("Danger", C("#BC3D2A"));
            B("Danger.Soft", C("#F8E7E3"));
            B("Warning", C("#A86A12"));
            B("Badge.Muted", C("#A7A9AE"));
            B("Overlay", C("#66101113"));
            B("Code.Bg", C("#0F18191B"));
            B("Shadow", C("#22000000"));
            B("Avatar.Text", C("#FFFFFF"));
        }
        else
        {
            B("Bg.App", C("#0E0F11"));
            B("Bg.Rail", C("#0A0B0C"));
            B("Bg.Surface", C("#151619"));
            B("Bg.Chat", C("#101113"));
            B("Bg.Elevated", C("#1B1C20"));
            B("Bg.Popup", C("#1F2024"));
            B("Bg.Hover", C("#12FFFFFF"));
            B("Bg.Pressed", C("#1CFFFFFF"));
            B("Bg.Selected", C("#23252A"));
            B("Bg.Input", C("#1B1C20"));
            B("Border.Subtle", C("#24262B"));
            B("Border.Strong", C("#33363C"));
            B("Text.Primary", C("#ECECE9"));
            B("Text.Secondary", C("#A3A5AA"));
            B("Text.Tertiary", C("#72757B"));
            B("Text.OnAccent", Lum(accent) > 0.55 ? C("#0E0F11") : C("#FFFFFF"));
            B("Bubble.In", C("#1B1C20"));
            B("Bubble.Out", Mix(accent, C("#151619"), 0.20));
            B("Bubble.InBorder", C("#24262B"));
            B("Bubble.OutBorder", Mix(accent, C("#151619"), 0.28));
            B("Danger", C("#E36A55"));
            B("Danger.Soft", C("#2A1714"));
            B("Warning", C("#E0A24A"));
            B("Badge.Muted", C("#4A4D53"));
            B("Overlay", C("#99000000"));
            B("Code.Bg", C("#14FFFFFF"));
            B("Shadow", C("#66000000"));
            B("Avatar.Text", C("#FFFFFF"));
        }

        B("Accent", accent);
        B("Accent.Hover", dark ? Mix(C("#FFFFFF"), accent, 0.12) : Mix(C("#000000"), accent, 0.10));
        B("Accent.Pressed", dark ? Mix(C("#FFFFFF"), accent, 0.20) : Mix(C("#000000"), accent, 0.20));
        B("Accent.Soft", Mix(accent, dark ? C("#151619") : C("#FFFFFF"), dark ? 0.18 : 0.10));
        B("Text.Link", dark ? Mix(C("#FFFFFF"), accent, 0.15) : accent);
        B("Bubble.OutMeta", dark ? Mix(accent, C("#A3A5AA"), 0.35) : Mix(accent, C("#5C5E63"), 0.45));
        B("Border.Focus", accent);
        B("Online", dark ? C("#3FB57E") : C("#1E8A57"));

        // Restrained avatar palette (desaturated, distinguishable, not "rainbow").
        var avatars = dark
            ? new[] { "#8E5A4F", "#8C7444", "#4F7A5C", "#4C7480", "#56618F", "#7A5788", "#857057" }
            : new[] { "#B07A6C", "#B39552", "#5E9670", "#5A8E9C", "#6C79AE", "#9670A6", "#A88D6C" };
        for (var i = 0; i < avatars.Length; i++) B($"Avatar.{i}", C(avatars[i]));

        var scale = s.MessageFontSize / 14.0;
        d["Font.Message"] = s.MessageFontSize;
        d["Font.Body"] = 13.5;
        d["Font.Small"] = 12.0;
        d["Font.Micro"] = 11.0;
        d["Font.Title"] = 14.5;
        d["Font.Large"] = 20.0;
        d["Font.Emoji.Jumbo"] = 40.0 * Math.Min(scale, 1.3);
        var compact = s.Density == ChatDensity.Compact;
        d["Size.ChatRow"] = compact ? 52.0 : 66.0;
        d["Size.ChatAvatar"] = compact ? 36.0 : 46.0;
        d["Size.MessageGap"] = compact ? 1.0 : 2.0;
        d["Size.GroupGap"] = compact ? 6.0 : 10.0;
        d["Thickness.ChatRow"] = compact ? new Thickness(10, 4, 10, 4) : new Thickness(10, 8, 10, 8);
        return d;
    }

    public static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    /// <summary>Mixes <paramref name="a"/> over <paramref name="b"/> with weight t.</summary>
    public static Color Mix(Color a, Color b, double t) => Color.FromArgb(
        255,
        (byte)Math.Round(a.R * t + b.R * (1 - t)),
        (byte)Math.Round(a.G * t + b.G * (1 - t)),
        (byte)Math.Round(a.B * t + b.B * (1 - t)));

    private static double Lum(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

    public Brush Get(string key) => (Brush)Application.Current.Resources[key];
}
