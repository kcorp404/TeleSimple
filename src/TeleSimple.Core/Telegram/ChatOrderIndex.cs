using TdLib;

namespace TeleSimple.Core.Telegram;

/// <summary>Stable string identity for a TDLib chat list.</summary>
public static class ChatListKey
{
    public const string Main = "main";
    public const string Archive = "archive";
    public static string Folder(int id) => "folder:" + id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static string Of(TdApi.ChatList? list) => list switch
    {
        TdApi.ChatList.ChatListArchive => Archive,
        TdApi.ChatList.ChatListFolder f => Folder(f.ChatFolderId),
        _ => Main,
    };

    public static TdApi.ChatList ToChatList(string key)
    {
        if (key == Archive) return new TdApi.ChatList.ChatListArchive();
        if (key.StartsWith("folder:", StringComparison.Ordinal) &&
            int.TryParse(key.AsSpan(7), System.Globalization.CultureInfo.InvariantCulture, out var id))
            return new TdApi.ChatList.ChatListFolder { ChatFolderId = id };
        return new TdApi.ChatList.ChatListMain();
    }
}

/// <summary>
/// Ordered set of chats for one chat list, maintained from TDLib chat positions.
/// TDLib's rule: chats are sorted by descending (order, chat_id); order 0 means "not in list".
/// </summary>
public sealed class ChatOrderIndex
{
    private sealed class DescendingComparer : IComparer<(long Order, long ChatId)>
    {
        public int Compare((long Order, long ChatId) x, (long Order, long ChatId) y)
        {
            var c = y.Order.CompareTo(x.Order);
            return c != 0 ? c : y.ChatId.CompareTo(x.ChatId);
        }
    }

    private readonly SortedSet<(long Order, long ChatId)> _set = new(new DescendingComparer());
    private readonly Dictionary<long, long> _orders = new();
    private readonly object _gate = new();

    public int Count { get { lock (_gate) return _set.Count; } }

    /// <summary>Sets a chat's order; 0 removes it. Returns true when the index changed.</summary>
    public bool Set(long chatId, long order)
    {
        lock (_gate)
        {
            if (_orders.TryGetValue(chatId, out var old))
            {
                if (old == order) return false;
                _set.Remove((old, chatId));
                _orders.Remove(chatId);
            }
            else if (order == 0) return false;

            if (order != 0)
            {
                _set.Add((order, chatId));
                _orders[chatId] = order;
            }
            return true;
        }
    }

    public long GetOrder(long chatId)
    {
        lock (_gate) return _orders.TryGetValue(chatId, out var o) ? o : 0;
    }

    public bool Contains(long chatId)
    {
        lock (_gate) return _orders.ContainsKey(chatId);
    }

    public List<long> Snapshot()
    {
        lock (_gate) return _set.Select(e => e.ChatId).ToList();
    }

    /// <summary>Position the chat would occupy in <paramref name="ordered"/> (descending order).</summary>
    public static int InsertionIndex(IReadOnlyList<long> ordered, Func<long, long> orderOf, long chatId, long order)
    {
        int lo = 0, hi = ordered.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            var other = ordered[mid];
            var otherOrder = orderOf(other);
            var before = otherOrder > order || (otherOrder == order && other > chatId);
            if (before) lo = mid + 1; else hi = mid;
        }
        return lo;
    }
}
