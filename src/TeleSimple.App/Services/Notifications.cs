using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Toolkit.Uwp.Notifications;
using TdLib;
using TeleSimple.Core;
using TeleSimple.Core.Diagnostics;
using TeleSimple.Core.Telegram;
using TeleSimple.ViewModels;

namespace TeleSimple.Services;

/// <summary>
/// Bridges TDLib's notification manager (which already applies Telegram's mute rules, scope
/// settings, mention overrides and "show preview") to Windows toast notifications.
/// </summary>
public static class Notifications
{
    private static ShellViewModel? _shell;
    private static TdSession? _session;
    private static bool _activationHooked;
    private static long _pendingOpenChat;

    public static void Attach(ShellViewModel shell)
    {
        Detach();
        _shell = shell;
        _session = shell.Session;
        _session.Cache.NotificationGroupUpdated += OnGroup;
        _session.Cache.ActiveNotificationsReceived += OnActive;
        HookActivation();
        if (_pendingOpenChat != 0)
        {
            var chat = _pendingOpenChat;
            _pendingOpenChat = 0;
            AppHost.Current.Post(() => _ = shell.OpenChatAsync(chat));
        }
    }

    public static void Detach()
    {
        if (_session != null)
        {
            _session.Cache.NotificationGroupUpdated -= OnGroup;
            _session.Cache.ActiveNotificationsReceived -= OnActive;
        }
        _session = null;
        _shell = null;
    }

    private static void HookActivation()
    {
        if (_activationHooked) return;
        _activationHooked = true;
        try
        {
            ToastNotificationManagerCompat.OnActivated += e =>
            {
                var args = ToastArguments.Parse(e.Argument);
                if (!args.TryGetValue("chatId", out var raw) || !long.TryParse(raw, out var chatId)) return;
                var action = args.TryGetValue("action", out var a) ? a : "open";
                AppHost.Current.Post(async () =>
                {
                    var session = _session;
                    switch (action)
                    {
                        case "reply" when session != null && e.UserInput.TryGetValue("reply", out var text) && text is string s && s.Trim().Length > 0:
                            await MainViewModel.Try(() => session.SendTextAsync(chatId, session.ParseMarkdown(s.Trim())));
                            break;
                        case "read" when session != null:
                            await MainViewModel.Try(() => session.MarkChatReadAsync(chatId));
                            break;
                        default:
                            App.ShowMainWindow();
                            if (_shell != null) await _shell.OpenChatAsync(chatId);
                            else _pendingOpenChat = chatId;
                            break;
                    }
                });
            };
        }
        catch (Exception ex)
        {
            Log.Warn("notify", "Toast activation unavailable", ex);
        }
    }

    private static void OnActive(TdApi.Update.UpdateActiveNotifications u)
    {
        // On startup TDLib replays still-active notifications; we only toast new ones, so nothing to do
        // beyond clearing stale toasts from a previous run.
        try { ToastNotificationManagerCompat.History.Clear(); } catch (Exception ex) { Log.Debug("notify", ex.GetType().Name); }
    }

    private static void OnGroup(TdApi.Update.UpdateNotificationGroup u)
    {
        AppHost.Current.Post(() =>
        {
            foreach (var id in u.RemovedNotificationIds ?? [])
            {
                try { ToastNotificationManagerCompat.History.Remove(id.ToString(), u.NotificationGroupId.ToString()); }
                catch (Exception ex) { Log.Debug("notify", ex.GetType().Name); }
            }
            foreach (var n in u.AddedNotifications ?? []) Show(u, n);
        });
    }

    private static void Show(TdApi.Update.UpdateNotificationGroup group, TdApi.Notification n)
    {
        var session = _session;
        var settings = AppHost.Current.Settings.Current;
        if (session == null || !settings.NotificationsEnabled) return;
        if (AppLock.IsLocked)
        {
            // Locked: no names, no text, no reply box.
            try
            {
                new ToastContentBuilder().AddArgument("action", "open").AddArgument("chatId", n.Type is TdApi.NotificationType.NotificationTypeNewMessage lm ? lm.Message.ChatId : 0)
                    .AddText("TeleSimple").AddText("New message")
                    .AddAudio(new ToastAudio { Silent = n.IsSilent || !settings.NotificationSound })
                    .Show(t => { t.Tag = n.Id.ToString(); t.Group = group.NotificationGroupId.ToString(); });
            }
            catch (Exception ex) { Log.Warn("notify", "Could not show toast", ex); }
            return;
        }
        if (n.Type is not TdApi.NotificationType.NotificationTypeNewMessage nm) return;
        var message = nm.Message;
        if (App.IsWindowActive && _shell?.ActiveChat?.ChatId == message.ChatId) return;

        var chat = session.Cache.GetChat(message.ChatId);
        if (chat == null) return;
        var title = ChatInfo.Title(chat, session.Cache);
        var isGroup = ChatInfo.IsGroup(ChatInfo.KindOf(chat, session.Cache));
        var secret = ChatInfo.KindOf(chat, session.Cache) == ChatKind.Secret;
        string body;
        if (!nm.ShowPreview || !settings.NotificationShowPreview || secret)
            body = "New message";
        else
        {
            var text = MessagePreview.IsService(message.Content) ? MessagePreview.ServiceText(message, session.Cache) : MessagePreview.Summary(message.Content);
            body = isGroup && settings.NotificationShowSender ? $"{ChatInfo.SenderName(message.SenderId, session.Cache)}: {text}" : text;
        }
        if (!settings.NotificationShowSender && !isGroup) title = "TeleSimple";

        try
        {
            var builder = new ToastContentBuilder()
                .AddArgument("action", "open")
                .AddArgument("chatId", message.ChatId)
                .AddText(title, hintMaxLines: 1)
                .AddText(MessagePreview.OneLine(body))
                .AddAudio(new ToastAudio { Silent = n.IsSilent || !settings.NotificationSound });
            if (!secret && ChatInfo.CanSendMessages(chat, session.Cache))
            {
                builder.AddInputTextBox("reply", placeHolderContent: "Reply")
                    .AddButton(new ToastButton().SetContent("Reply").AddArgument("action", "reply").AddArgument("chatId", message.ChatId).SetTextBoxId("reply"))
                    .AddButton(new ToastButton().SetContent("Mark as read").AddArgument("action", "read").AddArgument("chatId", message.ChatId).SetBackgroundActivation());
            }
            builder.Show(t =>
            {
                t.Tag = n.Id.ToString();
                t.Group = group.NotificationGroupId.ToString();
            });
        }
        catch (Exception ex)
        {
            Log.Warn("notify", "Could not show toast", ex);
        }
        if (settings.FlashTaskbar && !App.IsWindowActive) FlashMainWindow();
    }

    public static void ClearForChat(long chatId)
    {
        // TDLib removes the notification group itself once messages are read; toasts follow via RemovedNotificationIds.
        _ = chatId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO { public uint cbSize; public IntPtr hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }

    [DllImport("user32.dll")] private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

    private static void FlashMainWindow()
    {
        var w = Application.Current.MainWindow;
        if (w == null) return;
        var hwnd = new WindowInteropHelper(w).Handle;
        var info = new FLASHWINFO { cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(), hwnd = hwnd, dwFlags = 2 | 12, uCount = 3, dwTimeout = 0 };
        FlashWindowEx(ref info);
    }
}
