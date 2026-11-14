using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using TdLib;
using TeleSimple.Services;
using TeleSimple.ViewModels;

namespace TeleSimple.Controls;

/// <summary>
/// Renders TDLib FormattedText into TextBlock inlines: bold/italic/underline/strike, code and pre
/// blocks, links (with a confirmation for hidden text links), mentions, hashtags, spoilers
/// (click to reveal) and colour emoji (Segoe UI Emoji via Emoji.Wpf).
/// </summary>
public static class RichText
{
    public static readonly DependencyProperty FormattedProperty = DependencyProperty.RegisterAttached(
        "Formatted", typeof(TdApi.FormattedText), typeof(RichText), new PropertyMetadata(null, (d, _) => Rebuild(d as TextBlock)));
    public static TdApi.FormattedText? GetFormatted(DependencyObject o) => (TdApi.FormattedText?)o.GetValue(FormattedProperty);
    public static void SetFormatted(DependencyObject o, TdApi.FormattedText? v) => o.SetValue(FormattedProperty, v);

    /// <summary>Plain text with colour emoji (chat list previews, names).</summary>
    public static readonly DependencyProperty PlainProperty = DependencyProperty.RegisterAttached(
        "Plain", typeof(string), typeof(RichText), new PropertyMetadata(null, (d, e) => RebuildPlain(d as TextBlock, e.NewValue as string)));
    public static string? GetPlain(DependencyObject o) => (string?)o.GetValue(PlainProperty);
    public static void SetPlain(DependencyObject o, string? v) => o.SetValue(PlainProperty, v);

    /// <summary>Width (in en-spaces) reserved at the end for the time/status overlay.</summary>
    public static readonly DependencyProperty TrailingSpaceProperty = DependencyProperty.RegisterAttached(
        "TrailingSpace", typeof(int), typeof(RichText), new PropertyMetadata(0, (d, _) => Rebuild(d as TextBlock)));
    public static int GetTrailingSpace(DependencyObject o) => (int)o.GetValue(TrailingSpaceProperty);
    public static void SetTrailingSpace(DependencyObject o, int v) => o.SetValue(TrailingSpaceProperty, v);

    private static Regex? _emoji;
    private static readonly Regex NeverMatches = new("(?!)");

    /// <summary>Emoji.Wpf builds its matcher in EmojiData.Load(); never cache a fallback before that.</summary>
    private static Regex EmojiRegex
    {
        get
        {
            if (_emoji != null) return _emoji;
            if (Emoji.Wpf.EmojiData.MatchOne == null)
            {
                try { Emoji.Wpf.EmojiData.Load(); }
                catch (Exception ex) { Core.Diagnostics.Log.Warn("emoji", "Emoji data failed to load", ex); return NeverMatches; }
            }
            return _emoji = Emoji.Wpf.EmojiData.MatchOne ?? NeverMatches;
        }
    }

    private static int _fallbacks;

    public static void Warm() => _ = EmojiRegex;

    private static void RebuildPlain(TextBlock? tb, string? text)
    {
        if (tb == null) return;
        tb.Inlines.Clear();
        if (string.IsNullOrEmpty(text)) return;
        AddTextWithEmoji(tb.Inlines, text, null);
    }

    private static void Rebuild(TextBlock? tb)
    {
        if (tb == null) return;
        tb.Inlines.Clear();
        var ft = GetFormatted(tb);
        if (ft?.Text == null) return;
        var text = ft.Text;
        var entities = ft.Entities ?? [];

        // Split the text at every entity boundary, then apply all entities covering each segment.
        var cuts = new SortedSet<int> { 0, text.Length };
        foreach (var e in entities)
        {
            cuts.Add(Math.Clamp(e.Offset, 0, text.Length));
            cuts.Add(Math.Clamp(e.Offset + e.Length, 0, text.Length));
        }
        var points = cuts.ToArray();
        for (var i = 0; i < points.Length - 1; i++)
        {
            var start = points[i];
            var end = points[i + 1];
            if (end <= start) continue;
            var segment = text.Substring(start, end - start);
            var covering = entities.Where(e => e.Offset <= start && e.Offset + e.Length >= end).ToList();
            AddSegment(tb, segment, covering, text);
        }

        var trailing = GetTrailingSpace(tb);
        if (trailing > 0) tb.Inlines.Add(new Run(new string(' ', trailing)) { Foreground = Brushes.Transparent, FontSize = tb.FontSize * 0.8 });
    }

    private static void AddSegment(TextBlock tb, string segment, List<TdApi.TextEntity> entities, string fullText)
    {
        Span container = new Span();
        string? link = null;
        string? confirmLink = null;
        var isSpoiler = false;
        foreach (var e in entities)
        {
            var entityText = SafeSub(fullText, e.Offset, e.Length);
            switch (e.Type)
            {
                case TdApi.TextEntityType.TextEntityTypeBold: container.FontWeight = FontWeights.SemiBold; break;
                case TdApi.TextEntityType.TextEntityTypeItalic: container.FontStyle = FontStyles.Italic; break;
                case TdApi.TextEntityType.TextEntityTypeUnderline: container.TextDecorations.Add(TextDecorations.Underline); break;
                case TdApi.TextEntityType.TextEntityTypeStrikethrough: container.TextDecorations.Add(TextDecorations.Strikethrough); break;
                case TdApi.TextEntityType.TextEntityTypeCode:
                case TdApi.TextEntityType.TextEntityTypePre:
                case TdApi.TextEntityType.TextEntityTypePreCode:
                    container.SetResourceReference(TextElement.FontFamilyProperty, "MonoFont");
                    container.SetResourceReference(TextElement.BackgroundProperty, "Code.Bg");
                    container.FontSize = tb.FontSize * 0.92;
                    break;
                case TdApi.TextEntityType.TextEntityTypeBlockQuote:
                case TdApi.TextEntityType.TextEntityTypeExpandableBlockQuote:
                    container.FontStyle = FontStyles.Italic;
                    container.SetResourceReference(TextElement.ForegroundProperty, "Text.Secondary");
                    break;
                case TdApi.TextEntityType.TextEntityTypeSpoiler: isSpoiler = true; break;
                case TdApi.TextEntityType.TextEntityTypeUrl: link = NormalizeUrl(entityText); break;
                case TdApi.TextEntityType.TextEntityTypeTextUrl tu:
                    link = tu.Url;
                    if (!string.Equals(NormalizeUrl(entityText), NormalizeUrl(tu.Url), StringComparison.OrdinalIgnoreCase)) confirmLink = tu.Url;
                    break;
                case TdApi.TextEntityType.TextEntityTypeEmailAddress: link = "mailto:" + entityText; break;
                case TdApi.TextEntityType.TextEntityTypePhoneNumber: link = "tel:" + entityText; break;
                case TdApi.TextEntityType.TextEntityTypeMention: link = entityText; break; // @username → internal
                case TdApi.TextEntityType.TextEntityTypeMentionName mn: link = "user:" + mn.UserId; break;
                case TdApi.TextEntityType.TextEntityTypeHashtag:
                case TdApi.TextEntityType.TextEntityTypeCashtag: link = "search:" + entityText; break;
                case TdApi.TextEntityType.TextEntityTypeBotCommand: link = "command:" + entityText; break;
            }
        }

        AddTextWithEmoji(container.Inlines, segment, tb);

        if (isSpoiler)
        {
            container.SetResourceReference(TextElement.BackgroundProperty, "Text.Tertiary");
            container.SetResourceReference(TextElement.ForegroundProperty, "Text.Tertiary");
            container.Cursor = Cursors.Hand;
            container.ToolTip = "Spoiler — click to reveal";
            container.MouseLeftButtonUp += (_, e) =>
            {
                container.ClearValue(TextElement.BackgroundProperty);
                container.ClearValue(TextElement.ForegroundProperty);
                container.ToolTip = null;
                e.Handled = true;
            };
        }

        if (link != null)
        {
            var h = new Hyperlink { TextDecorations = null, Cursor = Cursors.Hand };
            h.SetResourceReference(TextElement.ForegroundProperty, "Text.Link");
            h.Inlines.Add(container);
            var target = link;
            var confirm = confirmLink;
            if (target.StartsWith("http", StringComparison.OrdinalIgnoreCase)) h.ToolTip = target;
            h.Click += async (_, e) =>
            {
                e.Handled = true;
                await LinkRouter.OpenAsync(target, confirm != null);
            };
            h.MouseEnter += (_, _) => h.TextDecorations = TextDecorations.Underline;
            h.MouseLeave += (_, _) => h.TextDecorations = null;
            tb.Inlines.Add(h);
        }
        else
        {
            tb.Inlines.Add(container);
        }
    }

    private static void AddTextWithEmoji(InlineCollection inlines, string text, TextBlock? host)
    {
        var regex = EmojiRegex;
        var last = 0;
        foreach (Match m in regex.Matches(text))
        {
            if (m.Index > last) inlines.Add(new Run(text[last..m.Index]));
            try
            {
                if (Emoji.Wpf.EmojiData.Typeface?.CanRender(m.Value) == false)
                {
                    if (_fallbacks++ < 5) Core.Diagnostics.Log.Info("emoji", $"fallback for U+{string.Join(" U+", m.Value.EnumerateRunes().Select(r => r.Value.ToString("X")))}");
                    inlines.Add(new Run(m.Value));
                }
                else
                {
                    // Emoji.Wpf tints colour glyphs with the inherited foreground on the GPU path, which turns
                    // emoji into white silhouettes in dark theme. A black foreground leaves the colours intact.
                    // Font size is inherited (not frozen) so emoji scale with the surrounding text.
                    inlines.Add(new Emoji.Wpf.EmojiInline { Text = m.Value, Foreground = Brushes.Black, BaselineAlignment = BaselineAlignment.Center });
                }
            }
            catch (Exception)
            {
                inlines.Add(new Run(m.Value));
            }
            last = m.Index + m.Length;
        }
        if (last < text.Length) inlines.Add(new Run(text[last..]));
    }

    private static string SafeSub(string s, int offset, int length)
    {
        offset = Math.Clamp(offset, 0, s.Length);
        length = Math.Clamp(length, 0, s.Length - offset);
        return s.Substring(offset, length);
    }

    private static string NormalizeUrl(string url) =>
        url.Contains("://", StringComparison.Ordinal) || url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("tg:", StringComparison.OrdinalIgnoreCase)
            ? url : "https://" + url;
}

/// <summary>Central handler for links clicked in messages.</summary>
public static class LinkRouter
{
    public static async Task OpenAsync(string target, bool confirmHidden)
    {
        var shell = MainViewModel.Instance.Shell;
        if (target.StartsWith("user:", StringComparison.Ordinal) && long.TryParse(target[5..], out var userId))
        {
            if (shell != null) await shell.OpenUserAsync(userId);
            return;
        }
        if (target.StartsWith("search:", StringComparison.Ordinal))
        {
            if (shell != null) shell.SearchQuery = target[7..];
            return;
        }
        if (target.StartsWith("command:", StringComparison.Ordinal))
        {
            var chat = shell?.ActiveChat;
            if (chat != null && chat.CanSend)
                await MainViewModel.Try(() => chat.Session.SendTextAsync(chat.ChatId, new TdApi.FormattedText { Text = target[8..], Entities = [] }));
            return;
        }
        if (shell != null && await shell.TryOpenInternalLinkAsync(target)) return;
        if (target.StartsWith('@')) return;

        var uri = target.Contains("://", StringComparison.Ordinal) || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) || target.StartsWith("tel:", StringComparison.OrdinalIgnoreCase)
            ? target : "https://" + target;
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https" or "mailto" or "tel"))
        {
            MainViewModel.Notify("This link type can't be opened.", true);
            return;
        }
        if (confirmHidden && !Dialogs.Confirm("Open this link?", parsed.ToString(), "Open")) return;
        try { Process.Start(new ProcessStartInfo(parsed.ToString()) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            MainViewModel.Notify("Windows couldn't open the link.", true);
        }
    }
}
