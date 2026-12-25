using TdLib;
using TeleSimple.Core.Telegram;

namespace TeleSimple.Core.WhatsApp;

/// <summary>WhatsApp sends individual photo messages without Telegram album IDs.</summary>
public static class PhotoGallery
{
    private static bool Eligible(TdApi.Message message) =>
        message.MediaAlbumId == 0 && message.ReplyTo == null && message.SelfDestructType == null &&
        message.Content is TdApi.MessageContent.MessagePhoto { HasSpoiler: false, Photo.Sizes.Length: > 0 };

    public static bool CanJoin(TdApi.Message a, TdApi.Message b) =>
        Eligible(a) && Eligible(b) && a.ChatId == b.ChatId && a.IsOutgoing == b.IsOutgoing &&
        a.SenderId != null && b.SenderId != null && ChatInfo.SenderKey(a.SenderId) == ChatInfo.SenderKey(b.SenderId) &&
        Math.Abs((long)a.Date - b.Date) <= 120 &&
        DateTimeOffset.FromUnixTimeSeconds(a.Date).LocalDateTime.Date == DateTimeOffset.FromUnixTimeSeconds(b.Date).LocalDateTime.Date;

    // Finish just the runs at the edges. A jump to an unread message or search result
    // can start halfway through a batch in either direction.
    public static async Task<IReadOnlyList<TdApi.Message>> CompleteAsync(WaSession session,
        IReadOnlyList<TdApi.Message> page, bool includeNewer = true, bool includeOlder = true)
    {
        if (page.Count == 0 || session.IsSignal) return page;
        var result = page.ToList();
        async Task Extend(TdApi.Message edge, bool newer)
        {
            const int size = 100;
            while (Eligible(edge))
            {
                var neighbours = await session.GetHistoryAsync(edge.ChatId, edge.Id, newer ? 1 - size : 0, size, onlyLocal: true);
                var previous = edge.Id;
                foreach (var next in newer ? neighbours.Reverse() : neighbours)
                {
                    if (newer ? next.Id <= previous : next.Id >= previous) continue;
                    if (!CanJoin(edge, next)) return;
                    result.Add(next);
                    edge = next;
                }
                if (edge.Id == previous || neighbours.Count < size) break;
            }
        }
        if (includeNewer) await Extend(page[0], true);
        if (includeOlder) await Extend(page[^1], false);
        return result.OrderByDescending(m => m.Id).ToArray();
    }
}
