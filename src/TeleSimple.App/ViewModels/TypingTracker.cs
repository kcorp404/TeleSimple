using System.Windows.Threading;
using TdLib;
using TeleSimple.Core.Telegram;
using TeleSimple.Services;

namespace TeleSimple.ViewModels;

/// <summary>
/// Tracks chat actions ("typing", "recording voice"...) per chat. Telegram resends actions every
/// ~5s while ongoing, so entries expire after 6s without a refresh.
/// </summary>
public sealed class TypingTracker : IDisposable
{
    private readonly TdSession _session;
    private readonly Dictionary<long, Dictionary<long, (TdApi.ChatAction Action, DateTime Expires, TdApi.MessageSender Sender)>> _state = new();
    private readonly DispatcherTimer _timer;
    public event Action<long>? Changed;

    public TypingTracker(TdSession session)
    {
        _session = session;
        session.Cache.ChatActionReceived += OnAction;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Expire();
        _timer.Start();
    }

    private void OnAction(ChatActionEvent e) => AppHost.Current.Post(() =>
    {
        var senderKey = ChatInfo.SenderKey(e.Sender);
        if (senderKey == _session.Cache.MyUserId) return;
        if (!_state.TryGetValue(e.ChatId, out var map)) _state[e.ChatId] = map = new();
        if (e.Action is TdApi.ChatAction.ChatActionCancel) map.Remove(senderKey);
        else map[senderKey] = (e.Action, DateTime.UtcNow.AddSeconds(6), e.Sender);
        Changed?.Invoke(e.ChatId);
    });

    private void Expire()
    {
        var now = DateTime.UtcNow;
        foreach (var (chatId, map) in _state.ToList())
        {
            var expired = map.Where(kv => kv.Value.Expires < now).Select(kv => kv.Key).ToList();
            if (expired.Count == 0) continue;
            foreach (var k in expired) map.Remove(k);
            Changed?.Invoke(chatId);
        }
    }

    /// <summary>Clears a sender's action when their message arrives (Telegram stops showing typing).</summary>
    public void OnMessageFrom(long chatId, TdApi.MessageSender? sender)
    {
        if (_state.TryGetValue(chatId, out var map) && map.Remove(ChatInfo.SenderKey(sender))) Changed?.Invoke(chatId);
    }

    public string? Describe(long chatId, bool isGroup)
    {
        if (!_state.TryGetValue(chatId, out var map) || map.Count == 0) return null;
        var entries = map.Values.ToList();
        var verb = Verb(entries[0].Action);
        if (!isGroup) return verb + "…";
        string Name(TdApi.MessageSender s) => s is TdApi.MessageSender.MessageSenderUser u && _session.Cache.GetUser(u.UserId) is { } user && user.FirstName.Length > 0
            ? user.FirstName : ChatInfo.SenderName(s, _session.Cache);
        return entries.Count switch
        {
            1 => $"{Name(entries[0].Sender)} is {verb}…",
            2 => $"{Name(entries[0].Sender)} and {Name(entries[1].Sender)} are {verb}…",
            _ => $"{entries.Count} people are {verb}…",
        };
    }

    private static string Verb(TdApi.ChatAction a) => a switch
    {
        TdApi.ChatAction.ChatActionRecordingVoiceNote => "recording a voice message",
        TdApi.ChatAction.ChatActionUploadingVoiceNote => "sending a voice message",
        TdApi.ChatAction.ChatActionRecordingVideoNote => "recording a video message",
        TdApi.ChatAction.ChatActionUploadingVideoNote => "sending a video message",
        TdApi.ChatAction.ChatActionUploadingPhoto => "sending a photo",
        TdApi.ChatAction.ChatActionUploadingVideo => "sending a video",
        TdApi.ChatAction.ChatActionRecordingVideo => "recording a video",
        TdApi.ChatAction.ChatActionUploadingDocument => "sending a file",
        TdApi.ChatAction.ChatActionChoosingSticker => "choosing a sticker",
        TdApi.ChatAction.ChatActionChoosingLocation => "choosing a location",
        TdApi.ChatAction.ChatActionChoosingContact => "choosing a contact",
        TdApi.ChatAction.ChatActionStartPlayingGame => "playing a game",
        TdApi.ChatAction.ChatActionWatchingAnimations => "watching an animation",
        _ => "typing",
    };

    public void Dispose()
    {
        _timer.Stop();
        _session.Cache.ChatActionReceived -= OnAction;
    }
}
