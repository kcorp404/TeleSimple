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
        Log.Info("selftest", $"finished with {failures} failure(s)");
        Log.Flush();
        return failures;
    }
}
