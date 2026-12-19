using System.Windows;
using System.Windows.Controls;
using QRCoder;
using TeleSimple.Core.WhatsApp;
using TeleSimple.ViewModels;

namespace TeleSimple.Services;

internal static class CompanionDialog
{
    public static void Show(ChatViewModel chat, bool schedule)
    {
        var composer = chat.Composer;
        if (chat.Session is not WaSession session) return;
        if (schedule && (composer.ReplyTo != null || composer.Editing != null || composer.IsSending ||
                         !composer.HasText || composer.Text.Length > 4096))
        {
            MainViewModel.Notify("Schedule a standalone text message of up to 4,096 characters.", true);
            return;
        }
        try
        {
            var (owner, recipient) = session.CompanionAddress(chat.ChatId);
            using var cloud = new CloudCompanion();
            var draft = composer.Text;
            var dialog = new DialogWindow(schedule ? "Schedule via companion" : "Scheduled messages", 475);
            dialog.AddText(chat.Title, false);
            if (schedule)
            {
                var preview = dialog.AddText(draft.Length > 240 ? draft[..240] + "…" : draft);
                preview.MaxHeight = 88;
            }
            dialog.AddText("This linked device can send while your PC sleeps. It can read messages like any linked device. Only link your own phone.");
            var state = dialog.AddText("Connecting to Google Cloud…", false);
            var qr = new Image { Width = 252, Height = 252, Visibility = Visibility.Collapsed };
            dialog.Body.Children.Add(qr);
            var rows = new StackPanel();
            dialog.Body.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 235, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            var close = dialog.AddButton("Close", "Btn.Ghost", isCancel: true, result: false);
            var refresh = dialog.AddButton("Refresh", "Btn.Secondary");
            var link = dialog.AddButton("Link phone", "Btn.Primary");
            var send = dialog.AddButton("Choose time", "Btn.Primary");
            link.Visibility = send.Visibility = Visibility.Collapsed;
            using var closed = new CancellationTokenSource();
            bool writing = false;
            dialog.Closing += (_, e) => { if (writing) e.Cancel = true; };
            dialog.Closed += (_, _) => closed.Cancel();

            async Task Run(Func<Task> action)
            {
                refresh.IsEnabled = send.IsEnabled = link.IsEnabled = rows.IsEnabled = false;
                try { await action(); }
                catch (CompanionException ex) { state.Text = ex.Message; }
                catch (Exception)
                {
                    state.Text = writing ? "No confirmation. Check Scheduled messages before trying again."
                        : "Connection failed. Check the internet and Google Cloud sign-in, then refresh.";
                }
                finally
                {
                    writing = false;
                    close.IsEnabled = refresh.IsEnabled = send.IsEnabled = link.IsEnabled = rows.IsEnabled = true;
                }
            }

            async Task Load(bool pair)
            {
                qr.Visibility = link.Visibility = send.Visibility = Visibility.Collapsed;
                rows.Children.Clear();
                var status = await cloud.CallAsync(pair ? "pair" : "status");
                for (var i = 0; pair && i < 55 && string.IsNullOrEmpty(status["me"]?.ToString()); i++)
                {
                    if (status["qr"]?.ToString() is { Length: > 0 } code)
                    {
                        using var gen = new QRCodeGenerator();
                        using var data = gen.CreateQrCode(code, QRCodeGenerator.ECCLevel.M);
                        qr.Source = ImageCache.FromBytes(new PngByteQRCode(data).GetGraphic(8));
                        qr.Visibility = Visibility.Visible;
                        state.Text = "WhatsApp on your phone → Linked devices → Link a device. Scan this code.";
                    }
                    else state.Text = "Waiting for WhatsApp…";
                    await Task.Delay(2000, closed.Token);
                    status = await cloud.CallAsync("status");
                }
                qr.Source = null;
                qr.Visibility = Visibility.Collapsed;
                var account = status["me"]?.ToString();
                if (!string.IsNullOrEmpty(account) && account != owner)
                {
                    state.Text = "A different phone is linked. Switch WhatsApp accounts or unlink the companion on that phone.";
                    return;
                }
                var response = await cloud.CallAsync("list", owner, recipient);
                var connected = response["me"]?.ToString() == owner;
                link.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
                send.Visibility = schedule && connected ? Visibility.Visible : Visibility.Collapsed;
                state.Text = connected ? "Connected · Times shown in your local time zone"
                    : "Offline or unlinked. Reconnect within 15 minutes of the send time or the message will expire.";
                if (schedule) return;
                if (connected) state.Text = "Local times · Unknown means WhatsApp may have accepted the send. Check your phone before retrying.";
                foreach (var item in response["jobs"]!.AsArray())
                {
                    var id = item!["id"]!.ToString();
                    var when = DateTimeOffset.FromUnixTimeSeconds(item["due"]!.GetValue<long>()).LocalDateTime;
                    var label = item["state"]!.ToString();
                    var row = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
                    if (label == "queued")
                    {
                        var cancel = new Button { Content = "Cancel", Style = (Style)dialog.FindResource("Btn.Secondary") };
                        DockPanel.SetDock(cancel, Dock.Right);
                        row.Children.Add(cancel);
                        cancel.Click += async (_, _) => await Run(async () =>
                        {
                            writing = true;
                            close.IsEnabled = false;
                            await cloud.CallAsync("cancel", owner, recipient, id);
                            writing = false;
                            await Load(false);
                        });
                    }
                    var text = new TextBlock { Text = $"{when:g} · {label}\n{item["text"]}", TextWrapping = TextWrapping.Wrap, MaxHeight = 75 };
                    text.SetResourceReference(FrameworkElement.StyleProperty, "Text.Base");
                    row.Children.Add(text);
                    rows.Children.Add(row);
                }
                if (rows.Children.Count == 0 && connected) state.Text = "Connected · Nothing scheduled in this chat.";
            }

            dialog.Loaded += async (_, _) => await Run(() => Load(false));
            refresh.Click += async (_, _) => await Run(() => Load(false));
            link.Click += async (_, _) => await Run(() => Load(true));
            send.Click += async (_, _) => await Run(async () =>
            {
                var when = Dialogs.PickDateTime("Schedule for " + chat.Title, DateTime.Now.AddHours(1), dialog);
                if (when == null) return;
                if (when <= DateTime.Now.AddSeconds(30) || TimeZoneInfo.Local.IsInvalidTime(when.Value)
                    || TimeZoneInfo.Local.IsAmbiguousTime(when.Value))
                    throw new CompanionException("Choose a future time outside the daylight-saving clock change.");
                if (session.CompanionAddress(chat.ChatId) != (owner, recipient) || composer.Text != draft)
                    throw new CompanionException("The chat or draft changed. Reopen the scheduler.");
                writing = true;
                close.IsEnabled = false;
                state.Text = "Saving encrypted message…";
                var id = Guid.NewGuid().ToString("N");
                var response = await cloud.CallAsync("schedule", owner, recipient, id, new DateTimeOffset(when.Value).ToUnixTimeSeconds(), draft);
                if (response["id"]?.ToString() != id || response["state"]?.ToString() != "queued")
                    throw new CompanionException("Check Scheduled messages before trying again.");
                writing = false;
                if (composer.Text == draft) composer.Text = "";
                dialog.DialogResult = true;
                MainViewModel.Notify($"Scheduled for {when:g} · {chat.Title}");
            });
            dialog.ShowDialog();
        }
        catch (Exception)
        {
            MainViewModel.Notify("Connect WhatsApp and check this Windows profile’s companion configuration.", true);
        }
    }
}
