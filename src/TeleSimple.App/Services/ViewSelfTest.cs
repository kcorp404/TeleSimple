using System.Windows;
using System.Windows.Controls;
using TeleSimple.Core.Diagnostics;

namespace TeleSimple.Services;

/// <summary>
/// Diagnostic used by the test pipeline (<c>TeleSimple.exe --selftest-views</c>): instantiates every
/// view, applies templates and runs layout in both themes so XAML resource/template errors surface
/// without a signed-in account. Exit code = number of failing views.
/// </summary>
public static class ViewSelfTest
{
    public static int Run()
    {
        var failures = 0;
        var views = new Func<FrameworkElement>[]
        {
            () => new Views.SetupView(), () => new Views.AuthView(), () => new Views.ShellView(),
            () => new Views.ChatView(), () => new Views.InfoView(), () => new Views.SettingsView(),
            () => new Views.EmojiPanel(),
            () => new Views.PlatformChoiceView { DataContext = new ViewModels.PlatformChoiceViewModel(isAdditional: true) },
            () => new Controls.LottieView(),
        };
        foreach (var dark in new[] { false, true })
        {
            AppHost.Current.Settings.Current.Theme = dark ? Core.Storage.ThemePreference.Dark : Core.Storage.ThemePreference.Light;
            AppHost.Current.Theme.Apply();
            foreach (var make in views)
            {
                try
                {
                    var view = make();
                    var host = new Window { Content = view, Width = 1200, Height = 800, ShowInTaskbar = false, WindowStyle = WindowStyle.None, Left = -20000, Top = -20000 };
                    host.Show();
                    view.ApplyTemplate();
                    host.UpdateLayout();
                    host.Close();
                    Log.Info("selftest", $"{view.GetType().Name} ({(dark ? "dark" : "light")}): ok");
                }
                catch (Exception ex)
                {
                    failures++;
                    Log.Error("selftest", $"view failed ({(dark ? "dark" : "light")})", ex);
                }
            }
            // Message/media templates are data templates: resolve them by key to force parsing.
            try
            {
                var chat = new Views.ChatView();
                foreach (var key in new[] { "MessageTemplate", "ServiceTemplate", "Body.Text", "Body.Media", "Body.Album", "Body.Document", "Body.Voice", "Body.Location", "Body.Contact", "Body.Poll", "Body.Call", "Body.Unsupported", "MediaTile", "DocumentRow", "VoiceRow", "MetaTemplate", "MetaOverlayTemplate" })
                {
                    if (chat.FindResource(key) is DataTemplate t) _ = t.LoadContent();
                }
                Log.Info("selftest", "message templates: ok");
            }
            catch (Exception ex)
            {
                failures++;
                Log.Error("selftest", "message templates failed", ex);
            }
        }
        try
        {
            // Call window template (no call is placed).
            var w = new Views.CallWindow { Left = -20000, Top = -20000, ShowInTaskbar = false };
            w.Show();
            w.UpdateLayout();
            w.Close();
            Log.Info("selftest", "CallWindow: ok");
        }
        catch (Exception ex)
        {
            failures++;
            Log.Error("selftest", "CallWindow failed", ex);
        }
        try
        {
            var d = new DialogWindow("Self-test") { Left = -20000, Top = -20000 };
            d.AddText("text");
            d.AddCheck("check", true);
            d.AddInput("input");
            d.AddButton("OK", "Btn.Primary");
            d.Show();
            d.UpdateLayout();
            d.Close();
            Log.Info("selftest", "dialog: ok");
        }
        catch (Exception ex)
        {
            failures++;
            Log.Error("selftest", "dialog failed", ex);
        }
        try
        {
            var tb = new TextBlock();
            Controls.RichText.SetPlain(tb, "Hi 😀 👍🏽 ❤️ 👨‍👩‍👧");
            var kinds = string.Join(",", tb.Inlines.Select(i => i.GetType().Name));
            Log.Info("selftest", $"emoji: matcher={(Emoji.Wpf.EmojiData.MatchOne != null)} typeface={(Emoji.Wpf.EmojiData.Typeface != null)} inlines=[{kinds}]");
            var probe = Environment.GetEnvironmentVariable("TELESIMPLE_EMOJI_PROBE");
            if (!string.IsNullOrEmpty(probe))
            {
                tb.FontSize = 28;
                var panel = new StackPanel { Background = System.Windows.Media.Brushes.White };
                panel.Children.Add(tb);
                var dark = new TextBlock { FontSize = 28, Foreground = System.Windows.Media.Brushes.White, Background = System.Windows.Media.Brushes.Black };
                Controls.RichText.SetPlain(dark, "dark 😀 👍🏽 ❤️");
                panel.Children.Add(dark);
                var styled = new TextBlock { FontSize = 28 };
                styled.SetResourceReference(FrameworkElement.StyleProperty, "Text.Title");
                Controls.RichText.SetPlain(styled, "styled 😀 👍🏽 ❤️");
                panel.Children.Add(styled);
                var direct = new Emoji.Wpf.TextBlock { Text = "lib 😀 👍🏽 ❤️", FontSize = 28 };
                panel.Children.Add(direct);
                panel.Measure(new Size(600, 200)); panel.Arrange(new Rect(0, 0, 600, 200));
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(600, 200, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                rtb.Render(panel);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                using (var fs = System.IO.File.Create(probe)) enc.Save(fs);
                if (Environment.GetEnvironmentVariable("TELESIMPLE_EMOJI_WINDOW") == "1")
                {
                    panel.Children.Clear();
                    var w2 = new TextBlock { FontSize = 28 }; Controls.RichText.SetPlain(w2, "screen 😀 👍🏽 ❤️");
                    var w3 = new TextBlock { FontSize = 28, Foreground = System.Windows.Media.Brushes.White, Background = System.Windows.Media.Brushes.Black }; Controls.RichText.SetPlain(w3, "screen dark 😀 👍🏽 ❤️");
                    var win = new Window { Title = "EmojiProbe", Width = 600, Height = 200, Content = new StackPanel { Children = { w2, w3 } } };
                    win.Show();
                    var until = DateTime.Now.AddSeconds(6);
                    while (DateTime.Now < until) { System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background); Thread.Sleep(50); }
                    win.Close();
                }
            }
            if (!kinds.Contains("EmojiInline")) { failures++; Log.Error("selftest", "emoji not rendered as colour inlines", null); }
        }
        catch (Exception ex)
        {
            failures++;
            Log.Error("selftest", "emoji probe failed", ex);
        }
        Log.Info("selftest", $"finished with {failures} failure(s)");
        Log.Flush();
        return failures;
    }
}
