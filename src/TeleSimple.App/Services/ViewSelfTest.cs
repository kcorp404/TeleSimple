using System.Threading;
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
                foreach (var key in new[] { "MessageTemplate", "ServiceTemplate", "Body.Text", "Body.Media", "Body.Album", "Body.Gallery", "Body.Document", "Body.Voice", "Body.Location", "Body.Contact", "Body.Poll", "Body.Call", "Body.Unsupported", "MediaTile", "DocumentRow", "VoiceRow", "MetaTemplate", "MetaOverlayTemplate" })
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
            Controls.RichText.SetPlain(tb, "Hi 😀 👍🏽 ❤️ 👨‍👩‍👧 🐦‍🔥 🫩 🇨🇦");
            var glyphs = tb.Inlines.OfType<System.Windows.Documents.InlineUIContainer>().Count(i => i.Child is Controls.EmojiGlyph);
            var total = 0;
            var shown = 0;
            foreach (var group in Core.EmojiCatalog.Groups)
                foreach (var entry in group.Entries.SelectMany(e => new[] { e }.Concat(e.Variants)))
                {
                    total++;
                    if (EmojiRenderer.CanShow(entry.Text)) shown++;
                }
            var drawn = EmojiRenderer.Get("😀", 64);
            var opaque = 0;
            if (drawn != null)
            {
                var pixels = new byte[64 * 64 * 4];
                drawn.CopyPixels(pixels, 64 * 4, 0);
                for (var i = 3; i < pixels.Length; i += 4) if (pixels[i] > 200) opaque++;
            }
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var timed = Core.EmojiCatalog.Groups.SelectMany(g => g.Entries).Take(300).ToList();
            foreach (var entry in timed) EmojiRenderer.Get(entry.Text, 37);
            Log.Info("selftest", $"emoji: glyphs={glyphs} catalogue={total} showable={shown} opaquePixels={opaque} drawMs={timer.Elapsed.TotalMilliseconds / timed.Count:0.00}");
            // Sequences the font doesn't merge must be reported as unsupported, or the picker shows broken cells.
            if (EmojiRenderer.HasGlyph("🐶‍🍕")) { failures++; Log.Error("selftest", "unsupported ZWJ sequence reported as drawable", null); }
            if (EmojiRenderer.HasGlyph("🇨🇦") || !EmojiRenderer.CanShow("🇨🇦")) Log.Info("selftest", "emoji: this font has real country flags");
            if (glyphs != 7) { failures++; Log.Error("selftest", "emoji not rendered as colour glyphs", null); }
            if (opaque < 500) { failures++; Log.Error("selftest", "emoji renderer produced an empty bitmap", null); }
            var probe = Environment.GetEnvironmentVariable("TELESIMPLE_EMOJI_PROBE");
            if (!string.IsNullOrEmpty(probe))
            {
                failures += EmojiProbe.CheckAll();
                EmojiProbe.Write(probe);
                // Needs a stand-in bridge so nothing ever reaches WhatsApp.
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TELESIMPLE_WA_BRIDGE")))
                    failures += EmojiProbe.RunReactionFlow(System.IO.Path.ChangeExtension(probe, ".flow.png"));
            }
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

/// <summary>Offscreen screenshots of emoji rendering and the picker (developer check).</summary>
internal static class EmojiProbe
{
    /// <summary>Draws every emoji in the catalogue and counts any that come out empty.</summary>
    public static int CheckAll()
    {
        var all = Core.EmojiCatalog.Groups.SelectMany(g => g.Entries).SelectMany(e => new[] { e }.Concat(e.Variants)).ToList();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var empty = new List<string>();
        var pixels = new byte[36 * 36 * 4];
        foreach (var entry in all)
        {
            var bitmap = EmojiRenderer.Get(entry.Text, 36);
            var visible = false;
            if (bitmap != null)
            {
                bitmap.CopyPixels(pixels, 36 * 4, 0);
                for (var i = 3; i < pixels.Length && !visible; i += 4) visible = pixels[i] > 40;
            }
            if (!visible) empty.Add(entry.Name);
        }
        Log.Info("selftest", $"emoji: drew {all.Count} with bitmapFont={EmojiRenderer.UsesBitmapFont} in {timer.ElapsedMilliseconds} ms, empty={empty.Count} {string.Join(", ", empty.Take(5))}");
        return empty.Count == 0 ? 0 : 1;
    }

    public static void Write(string path)
    {
        var samples = "💪 😀 😂 🥹 🫩 🫪 ❤️ 🔥 👍🏽 👋🏿 👨‍👩‍👧‍👦 🧑🏻‍❤️‍🧑🏿 🐦‍🔥 🍋‍🟩 ⛓️‍💥 🏃‍➡️ 🧑‍🩰 🫍 🪎 🇨🇦 🇺🇸 🇮🇳 🇯🇵 🇧🇷 🏴󠁧󠁢󠁥󠁮󠁧󠁿 🏴󠁧󠁢󠁳󠁣󠁴󠁿 🏳️‍🌈 🏴‍☠️ 1️⃣ ™ © ❤ ✔";
        var root = new StackPanel { Orientation = Orientation.Horizontal, Background = (System.Windows.Media.Brush)Application.Current.FindResource("Bg.App") };
        var text = new StackPanel { Width = 420, Margin = new Thickness(12) };
        foreach (var size in new[] { 14.0, 20.0, 34.0 })
        {
            var line = new TextBlock { FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
            line.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");
            Controls.RichText.SetPlain(line, samples);
            text.Children.Add(line);
        }
        root.Children.Add(text);
        var picker = new Views.EmojiPicker { Width = 372, Height = 500 };
        root.Children.Add(new Border { Background = (System.Windows.Media.Brush)Application.Current.FindResource("Bg.Popup"), Child = picker, Margin = new Thickness(12), Padding = new Thickness(0, 10, 0, 0) });
        var window = new Window
        {
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, Left = -4000, Top = -4000,
            Width = 860, Height = 540, Content = root,
        };
        window.Show();
        var until = DateTime.Now.AddSeconds(4);
        while (DateTime.Now < until)
        {
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Thread.Sleep(30);
        }
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(860, 540, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using (var fs = System.IO.File.Create(path)) encoder.Save(fs);
        window.Close();
    }

    /// <summary>Real chat view + reaction picker on a seeded WhatsApp account and a stand-in bridge.</summary>
    public static int RunReactionFlow(string png)
    {
        var problems = new List<string>();
        var frame = new System.Windows.Threading.DispatcherFrame();
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        _ = FlowAsync(png, problems).ContinueWith(t =>
        {
            if (t.Exception != null) problems.Add(t.Exception.GetBaseException().ToString());
            dispatcher.BeginInvoke(() => frame.Continue = false);
        }, TaskScheduler.Default);
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        foreach (var p in problems) Log.Error("selftest", "reaction flow: " + p, null);
        Log.Info("selftest", $"reaction flow: {(problems.Count == 0 ? "ok" : problems.Count + " problem(s)")}");
        return problems.Count;
    }

    private static async Task Until(Func<bool> condition, string what, List<string> problems, int ms = 6000)
    {
        var end = DateTime.Now.AddMilliseconds(ms);
        while (!condition())
        {
            if (DateTime.Now > end) { problems.Add("timed out waiting for " + what); return; }
            await Task.Delay(40);
        }
    }

    private static async Task FlowAsync(string png, List<string> problems)
    {
        var host = AppHost.Current;
        var paths = host.Paths;
        const int slot = 7;
        const string me = "15550000001@s.whatsapp.net", jid = "15550000002@s.whatsapp.net";
        System.IO.Directory.CreateDirectory(paths.AccountDirectory(slot));
        System.IO.File.WriteAllBytes(paths.WhatsAppSessionFile(slot), []);
        var key = Core.Storage.SecretStore.GetOrCreateKey(System.IO.Path.Combine(paths.AccountDirectory(slot), "wa.key"));
        var seed = new Core.WhatsApp.WaStore(paths.WhatsAppDataDirectory(slot), key);
        seed.SaveProfile(new Core.WhatsApp.WaProfile { Jid = me, Name = "Probe" });
        var c = seed.GetOrAddChat(jid, out _);
        c.Name = "Test Contact";
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var stored = seed.Add(jid, new Core.WhatsApp.WaMessage { WaId = "A1", Sender = jid, Ts = now - 60, Kind = "text", Text = "New emoji render too 🐦‍🔥 🫩 👍🏽 🧑🏿‍🩰 🇨🇦" }, out _);
        c.Last = stored;
        c.LastTs = stored.Ts;
        c.LastReadInbox = stored.Id;
        // Chat-list previews: emoji at the start, flags, a family, and one cut exactly at the preview limit.
        var previews = new[] { "💪", "💪 strong start", "Flags 🇨🇦 🇺🇸 🇯🇵 🏴󠁧󠁢󠁳󠁣󠁴󠁿 🏳️‍🌈", "Family 👨‍👩‍👧‍👦 and 🐦‍🔥", new string('x', 158) + "💪💪", "Lmk 🥹" };
        var previewJids = new List<string>();
        for (var i = 0; i < previews.Length; i++)
        {
            var pj = $"1555000010{i}@s.whatsapp.net";
            previewJids.Add(pj);
            var pc = seed.GetOrAddChat(pj, out _);
            pc.Name = "Preview " + (i + 1);
            pc.Last = seed.Add(pj, new Core.WhatsApp.WaMessage { WaId = "P" + i, Sender = i == previews.Length - 1 ? me : pj, FromMe = i == previews.Length - 1, Ts = now - 100 - i, Kind = "text", Text = previews[i] }, out _);
            pc.LastTs = pc.Last.Ts;
            pc.LastReadInbox = pc.Last.Id;
        }
        seed.MarkChatsDirty();
        seed.Dispose();

        var session = new Core.WhatsApp.WaSession(paths, slot);
        await session.StartAsync();
        await Until(() => session.IsReady, "session", problems);
        _ = new ViewModels.MainViewModel();
        var typing = new ViewModels.TypingTracker(session);
        var chat = new ViewModels.ChatViewModel(session, null!, typing, Core.WhatsApp.WaSession.ChatIdOf(jid));
        await Until(() => chat.Items.OfType<ViewModels.MessageViewModel>().Any(), "history", problems);
        var message = chat.Items.OfType<ViewModels.MessageViewModel>().First();

        // The message menu: quick row plus the + button.
        var menu = await Views.MessageMenu.BuildAsync(chat, message, null);
        var row = (menu?.Items[0] as ContentControl)?.Content as StackPanel;
        if (row?.Children.Count != 7) problems.Add($"expected 6 quick reactions + plus, got {row?.Children.Count}");
        else if (System.Windows.Automation.AutomationProperties.GetName(row.Children[6]) != "More reactions") problems.Add("last button isn't the plus");

        // Customize: add one to the row, persisted per network.
        var (picker, card) = Views.ReactionPicker.CreateDetached(chat, message, null);
        var view = new Views.ChatView { DataContext = chat, Width = 560 };
        var layout = new Grid { Background = (System.Windows.Media.Brush)Application.Current.FindResource("Bg.App") };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(560) });
        layout.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(card, 1);
        layout.Children.Add(view);
        layout.Children.Add(card);
        var window = new Window
        {
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, Left = -4000, Top = -4000,
            Width = 980, Height = 560, Content = layout,
        };
        window.Show();
        picker.SetEditing(true);
        picker.OnPicked("🦄");
        var saved = host.Settings.Current.QuickReactionsWhatsApp;
        if (saved.Count != 7 || saved[^1] != "🦄") problems.Add("customized row wasn't saved: " + string.Join(" ", saved));
        var menu2 = await Views.MessageMenu.BuildAsync(chat, message, null);
        if (((menu2?.Items[0] as ContentControl)?.Content as StackPanel)?.Children.Count != 8) problems.Add("menu doesn't show the customized row");

        // Telegram-style restriction: stored emoji map to the server's exact spelling.
        Views.QuickReactions.Save(session, ["❤️", "🦄"]);
        var mapped = Views.QuickReactions.For(session, ["❤", "👍"]);
        if (mapped.Count != 1 || mapped[0] != "❤") problems.Add("restricted row wrong: " + string.Join(" ", mapped));
        Views.QuickReactions.Save(session, saved);

        // React with something outside the quick row.
        picker.SetEditing(false);
        picker.OnPicked("\U0001FAE9");
        await Until(() => message.Reactions.Any(r => r.Emoji == "\U0001FAE9" && r.IsChosen), "the reaction", problems);
        chat.Composer.Text = "typing 😀 👍🏽 🐦‍🔥 🇨🇦 stays colour";
        await Task.Delay(1800);
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(980, 560, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(System.Windows.Media.VisualTreeHelper.GetChild(window, 0) as System.Windows.Media.Visual ?? layout);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using (var fs = System.IO.File.Create(png)) encoder.Save(fs);
        window.Close();

        // The real chat-list row template.
        var shellView = new Views.ShellView();
        var rowTemplate = (DataTemplate)shellView.Resources["ChatRowTemplate"];
        var rows = new StackPanel { Width = 360, Background = (System.Windows.Media.Brush)Application.Current.FindResource("Bg.App") };
        var boxes = 0;
        foreach (var pj in previewJids)
        {
            var item = new ViewModels.ChatItemViewModel(session, session.Cache.GetChat(Core.WhatsApp.WaSession.ChatIdOf(pj))!);
            item.Refresh(Core.Telegram.ChatListKey.Main);
            if (item.Preview is { Length: > 0 } shown && char.IsHighSurrogate(shown[^1])) boxes++;
            rows.Children.Add(new ContentControl { Content = item, ContentTemplate = rowTemplate, Height = 66 });
        }
        if (boxes > 0) problems.Add("a preview was cut in the middle of an emoji");
        var previewWindow = new Window { WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, Left = -4000, Top = -4000, Width = 360, Height = 400, Content = rows };
        previewWindow.Show();
        await Task.Delay(1200);
        var previewBitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(360, 400, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        previewBitmap.Render(rows);
        var previewEncoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        previewEncoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(previewBitmap));
        using (var fs = System.IO.File.Create(System.IO.Path.ChangeExtension(png, ".previews.png"))) previewEncoder.Save(fs);
        previewWindow.Close();
        chat.Dispose();
        typing.Dispose();
        await session.CloseAsync();
    }
}
