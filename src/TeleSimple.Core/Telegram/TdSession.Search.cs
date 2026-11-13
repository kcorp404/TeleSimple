using TdLib;

namespace TeleSimple.Core.Telegram;

public enum MediaFilter { All, Photos, Videos, PhotosAndVideos, Files, Links, Music, Voice, Gifs, Pinned }

public sealed record GlobalSearchResult(IReadOnlyList<long> Chats, IReadOnlyList<long> PublicChats, IReadOnlyList<long> Contacts, IReadOnlyList<TdApi.Message> Messages, string NextOffset);

public sealed partial class TdSession
{
    public static TdApi.SearchMessagesFilter ToTdFilter(MediaFilter f) => f switch
    {
        MediaFilter.Photos => new TdApi.SearchMessagesFilter.SearchMessagesFilterPhoto(),
        MediaFilter.Videos => new TdApi.SearchMessagesFilter.SearchMessagesFilterVideo(),
        MediaFilter.PhotosAndVideos => new TdApi.SearchMessagesFilter.SearchMessagesFilterPhotoAndVideo(),
        MediaFilter.Files => new TdApi.SearchMessagesFilter.SearchMessagesFilterDocument(),
        MediaFilter.Links => new TdApi.SearchMessagesFilter.SearchMessagesFilterUrl(),
        MediaFilter.Music => new TdApi.SearchMessagesFilter.SearchMessagesFilterAudio(),
        MediaFilter.Voice => new TdApi.SearchMessagesFilter.SearchMessagesFilterVoiceNote(),
        MediaFilter.Gifs => new TdApi.SearchMessagesFilter.SearchMessagesFilterAnimation(),
        MediaFilter.Pinned => new TdApi.SearchMessagesFilter.SearchMessagesFilterPinned(),
        _ => new TdApi.SearchMessagesFilter.SearchMessagesFilterEmpty(),
    };

    /// <summary>Searches chats, public usernames, contacts and messages in parallel (as Telegram's global search does).</summary>
    public async Task<GlobalSearchResult> SearchGlobalAsync(string query, CancellationToken ct = default)
    {
        query = query.Trim();
        if (query.Length == 0) return new GlobalSearchResult([], [], [], [], "");

        var local = SendAsync(new TdApi.SearchChats { Query = query, Limit = 30 });
        var server = SendAsync(new TdApi.SearchChatsOnServer { Query = query, Limit = 30 });
        var contacts = SendAsync(new TdApi.SearchContacts { Query = query, Limit = 30 });
        Task<TdApi.Chats>? publicChats = query.TrimStart('@').Length >= 4
            ? SendAsync(new TdApi.SearchPublicChats { Query = query.TrimStart('@') }) : null;
        var messages = SendAsync(new TdApi.SearchMessages
        {
            ChatList = null, Query = query, Offset = "", Limit = 40,
            Filter = new TdApi.SearchMessagesFilter.SearchMessagesFilterEmpty(),
        });

        static async Task<T?> Safe<T>(Task<T>? t) where T : class
        {
            if (t == null) return null;
            try { return await t.ConfigureAwait(false); }
            catch (TdRequestException) { return null; }
        }

        var chatIds = new List<long>();
        foreach (var id in (await Safe(local).ConfigureAwait(false))?.ChatIds ?? []) if (!chatIds.Contains(id)) chatIds.Add(id);
        foreach (var id in (await Safe(server).ConfigureAwait(false))?.ChatIds ?? []) if (!chatIds.Contains(id)) chatIds.Add(id);
        ct.ThrowIfCancellationRequested();
        var pub = ((await Safe(publicChats).ConfigureAwait(false))?.ChatIds ?? []).Where(id => !chatIds.Contains(id)).ToList();
        var contactIds = (await Safe(contacts).ConfigureAwait(false))?.UserIds ?? [];
        var msgs = await Safe(messages).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new GlobalSearchResult(chatIds, pub, contactIds, msgs?.Messages ?? [], msgs?.NextOffset ?? "");
    }

    public async Task<(IReadOnlyList<TdApi.Message> Messages, string NextOffset)> SearchMessagesAsync(string query, string offset, MediaFilter filter = MediaFilter.All, int limit = 40)
    {
        var result = await SendAsync(new TdApi.SearchMessages
        {
            ChatList = null, Query = query, Offset = offset, Limit = limit, Filter = ToTdFilter(filter),
        }).ConfigureAwait(false);
        return (result.Messages ?? [], result.NextOffset ?? "");
    }

    /// <summary>Searches inside a chat. fromMessageId = 0 starts from the newest message.</summary>
    public async Task<(IReadOnlyList<TdApi.Message> Messages, long NextFrom, int Total)> SearchChatAsync(long chatId, string query, MediaFilter filter, long fromMessageId = 0, int limit = 50, TdApi.MessageSender? sender = null)
    {
        var result = await SendAsync(new TdApi.SearchChatMessages
        {
            ChatId = chatId, Query = query, SenderId = sender, FromMessageId = fromMessageId,
            Offset = 0, Limit = limit, Filter = ToTdFilter(filter),
        }).ConfigureAwait(false);
        return (result.Messages ?? [], result.NextFromMessageId, result.TotalCount);
    }

    public async Task<IReadOnlyList<TdApi.Message>> GetCallLogAsync(bool onlyMissed = false)
    {
        var result = await SendAsync(new TdApi.SearchCallMessages { Offset = "", Limit = 100, OnlyMissed = onlyMissed }).ConfigureAwait(false);
        return result.Messages ?? [];
    }

    public async Task<IReadOnlyList<long>> GetRecentChatsAsync()
    {
        try
        {
            var r = await SendAsync(new TdApi.GetTopChats { Category = new TdApi.TopChatCategory.TopChatCategoryUsers(), Limit = 10 }).ConfigureAwait(false);
            return r.ChatIds ?? [];
        }
        catch (TdRequestException)
        {
            return [];
        }
    }
}
