using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using TdLib;
using TeleSimple.Core;
using TeleSimple.Core.Telegram;
using TeleSimple.Services;

namespace TeleSimple.ViewModels;

public enum AvatarKind { Normal, SavedMessages, Deleted, Replies }

/// <summary>Avatar state: initials + palette slot, upgraded to the real photo once TDLib downloads it.</summary>
public sealed partial class AvatarModel : ObservableObject
{
    [ObservableProperty] private string _initials = "";
    [ObservableProperty] private int _colorIndex;
    [ObservableProperty] private ImageSource? _image;
    [ObservableProperty] private AvatarKind _kind;
    private int _fileId;

    public static AvatarModel ForChat(TdSession session, TdApi.Chat chat)
    {
        var m = new AvatarModel();
        m.UpdateFromChat(session, chat);
        return m;
    }

    public static AvatarModel ForUser(TdSession session, TdApi.User? user)
    {
        var m = new AvatarModel();
        m.UpdateFromUser(session, user);
        return m;
    }

    public static AvatarModel ForSender(TdSession session, TdApi.MessageSender? sender) => sender switch
    {
        TdApi.MessageSender.MessageSenderUser u => ForUser(session, session.Cache.GetUser(u.UserId)),
        TdApi.MessageSender.MessageSenderChat c when session.Cache.GetChat(c.ChatId) is { } chat => ForChat(session, chat),
        _ => new AvatarModel { Initials = "?" },
    };

    public void UpdateFromChat(TdSession session, TdApi.Chat chat)
    {
        var kind = ChatInfo.KindOf(chat, session.Cache);
        if (kind == ChatKind.SavedMessages)
        {
            Kind = AvatarKind.SavedMessages;
            Image = null;
            return;
        }
        Kind = AvatarKind.Normal;
        Initials = Formatting.Initials(chat.Title);
        ColorIndex = PaletteIndex(chat.AccentColorId, chat.Id);
        Load(session, chat.Photo?.Small, chat.Photo?.Minithumbnail);
    }

    public void UpdateFromUser(TdSession session, TdApi.User? user)
    {
        if (user == null) { Initials = "?"; return; }
        if (user.Type is TdApi.UserType.UserTypeDeleted) { Kind = AvatarKind.Deleted; Initials = ""; Image = null; return; }
        Kind = AvatarKind.Normal;
        Initials = Formatting.Initials(ChatInfo.UserName(user));
        ColorIndex = PaletteIndex(user.AccentColorId, user.Id);
        Load(session, user.ProfilePhoto?.Small, user.ProfilePhoto?.Minithumbnail);
    }

    private static int PaletteIndex(int accentColorId, long id) =>
        accentColorId is >= 0 and < 7 ? accentColorId : (int)(Math.Abs(id) % 7);

    private async void Load(TdSession session, TdApi.File? file, TdApi.Minithumbnail? mini)
    {
        if (file == null)
        {
            _fileId = 0;
            Image = null;
            return;
        }
        if (file.Id == _fileId && Image != null) return;
        _fileId = file.Id;
        var cached = TdSession.IsFileReady(file) ? ImageCache.TryGet(file.Local.Path, 96) : null;
        if (cached != null) { Image = cached; return; }
        if (Image == null && mini != null) Image = ImageCache.FromBytes(mini.Data);
        var path = await session.DownloadAsync(file, DownloadPriority.Avatar);
        if (path == null || file.Id != _fileId) return;
        var img = await ImageCache.LoadAsync(path, 96);
        if (img != null && file.Id == _fileId) AppHost.Current.Post(() => Image = img);
    }
}
