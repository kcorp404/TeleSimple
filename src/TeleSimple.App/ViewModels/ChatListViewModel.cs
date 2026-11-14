using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using TeleSimple.Core.Diagnostics;
using TeleSimple.Core.Telegram;
using TeleSimple.Services;

namespace TeleSimple.ViewModels;

public enum ChatFilter { All, Personal, Groups, Channels, Unread }

/// <summary>
/// Ordered chat list for one TDLib list (main/archive/folder) plus an optional local type filter.
/// TDLib updates are coalesced: changed chat ids are collected on the TDLib thread and applied in
/// one dispatcher pass, moving rows in place (no full rebuilds on every message).
/// </summary>
public sealed partial class ChatListViewModel : ObservableObject, IDisposable
{
    private readonly TdSession _session;
    private readonly TypingTracker _typing;
    private readonly Dictionary<long, ChatItemViewModel> _vms = new();
    private readonly HashSet<long> _dirty = new();
    private readonly Dictionary<long, Core.Telegram.ChatChange> _dirtyKinds = new();
    private readonly object _dirtyGate = new();
    private readonly HashSet<string> _completeLists = new();
    private bool _flushScheduled;
    private bool _loading;

    public ObservableCollection<ChatItemViewModel> Items { get; } = [];
    [ObservableProperty] private string _listKey = ChatListKey.Main;
    [ObservableProperty] private ChatFilter _filter = ChatFilter.All;
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private bool _isLoading = true;
    [ObservableProperty] private long _selectedChatId;

    public event Action? CountsChanged;

    public ChatListViewModel(TdSession session, TypingTracker typing)
    {
        _session = session;
        _typing = typing;
        var c = session.Cache;
        c.ChatOrderChanged += OnOrderChanged;
        c.ChatChanged += OnChatChanged;
        c.UserStatusChanged += OnUserStatus;
        c.UserChanged += OnUserStatus;
        typing.Changed += OnTyping;
    }

    public ChatItemViewModel? Find(long chatId) => _vms.TryGetValue(chatId, out var vm) ? vm : null;

    public void SetSource(string listKey, ChatFilter filter)
    {
        ListKey = listKey;
        Filter = filter;
        Rebuild();
        _ = EnsureLoadedAsync(minimum: 40);
    }

    /// <summary>Loads chats until at least <paramref name="minimum"/> are visible or the list is complete.</summary>
    public async Task EnsureLoadedAsync(int minimum = 40)
    {
        if (_loading) return;
        _loading = true;
        IsLoading = true;
        try
        {
            var key = ListKey;
            for (var i = 0; i < 20 && !_completeLists.Contains(key); i++)
            {
                if (Items.Count >= minimum && Filter == ChatFilter.All) break;
                var more = await _session.LoadChatsAsync(key, 100);
                if (!more) _completeLists.Add(key);
                await Task.Delay(30);
                if (Filter != ChatFilter.All && Items.Count >= minimum) break;
            }
        }
        catch (TdRequestException ex)
        {
            Log.Warn("chatlist", "loadChats failed", ex);
            MainViewModel.Notify(ex.Message, isError: true);
        }
        finally
        {
            _loading = false;
            IsLoading = false;
            IsEmpty = Items.Count == 0;
        }
    }

    public Task LoadMoreAsync() => EnsureLoadedAsync(Items.Count + 60);

    private void OnOrderChanged(string listKey, long chatId)
    {
        if (listKey != ListKey && !(listKey == ChatListKey.Main)) return;
        MarkDirty(chatId, Core.Telegram.ChatChange.Positions);
    }

    private void OnChatChanged(long chatId, Core.Telegram.ChatChange change) => MarkDirty(chatId, change);

    private void OnUserStatus(long userId)
    {
        // Private chat ids equal user ids in TDLib.
        if (_vms.ContainsKey(userId)) MarkDirty(userId, Core.Telegram.ChatChange.Other);
    }

    private void OnTyping(long chatId)
    {
        if (_vms.TryGetValue(chatId, out var vm)) vm.TypingText = _typing.Describe(chatId, vm.IsGroup);
    }

    private void MarkDirty(long chatId, Core.Telegram.ChatChange change)
    {
        lock (_dirtyGate)
        {
            _dirty.Add(chatId);
            _dirtyKinds[chatId] = _dirtyKinds.GetValueOrDefault(chatId) | change;
            if (_flushScheduled) return;
            _flushScheduled = true;
        }
        AppHost.Current.Dispatcher.BeginInvoke(Flush, DispatcherPriority.Background);
    }

    private void Flush()
    {
        long[] ids;
        Dictionary<long, Core.Telegram.ChatChange> kinds;
        lock (_dirtyGate)
        {
            ids = _dirty.ToArray();
            kinds = new(_dirtyKinds);
            _dirty.Clear();
            _dirtyKinds.Clear();
            _flushScheduled = false;
        }
        if (ids.Length > 60)
        {
            foreach (var id in ids) if (_vms.TryGetValue(id, out var vm)) vm.Refresh(ListKey, kinds[id]);
            Rebuild();
        }
        else
        {
            foreach (var id in ids) Apply(id, kinds[id]);
        }
        IsEmpty = Items.Count == 0 && !IsLoading;
        CountsChanged?.Invoke();
    }

    private bool Matches(long chatId)
    {
        var chat = _session.Cache.GetChat(chatId);
        if (chat == null || !_session.Cache.GetList(ListKey).Contains(chatId)) return false;
        var kind = ChatInfo.KindOf(chat, _session.Cache);
        return Filter switch
        {
            ChatFilter.Personal => ChatInfo.IsPersonal(kind),
            ChatFilter.Groups => ChatInfo.IsGroup(kind),
            ChatFilter.Channels => kind == ChatKind.Channel,
            ChatFilter.Unread => chat.UnreadCount > 0 || chat.IsMarkedAsUnread || chat.Id == SelectedChatId,
            _ => true,
        };
    }

    private ChatItemViewModel GetOrCreate(long chatId)
    {
        if (_vms.TryGetValue(chatId, out var vm)) return vm;
        var chat = _session.Cache.GetChat(chatId)!;
        vm = new ChatItemViewModel(_session, chat);
        vm.Refresh(ListKey);
        vm.TypingText = _typing.Describe(chatId, vm.IsGroup);
        vm.IsSelected = chatId == SelectedChatId;
        _vms[chatId] = vm;
        return vm;
    }

    private void Apply(long chatId, Core.Telegram.ChatChange change)
    {
        var shouldShow = Matches(chatId);
        _vms.TryGetValue(chatId, out var existing);
        var index = existing != null ? Items.IndexOf(existing) : -1;
        if (!shouldShow)
        {
            existing?.Refresh(ListKey, change);
            if (index >= 0) Items.RemoveAt(index);
            return;
        }
        var vm = GetOrCreate(chatId);
        if (existing != null) vm.Refresh(ListKey, change);

        var list = _session.Cache.GetList(ListKey);
        var order = list.GetOrder(chatId);
        var target = ChatOrderIndex.InsertionIndex(new ItemIdList(Items, index), list.GetOrder, chatId, order);
        if (index < 0) Items.Insert(target, vm);
        else if (target != index) Items.Move(index, target); // in-place move keeps selection/focus
    }

    private void Rebuild()
    {
        var snapshot = _session.Cache.GetList(ListKey).Snapshot();
        var wanted = snapshot.Where(Matches).Select(GetOrCreate).ToList();
        // Minimal edit: only reset when the sequence actually differs.
        if (wanted.Count == Items.Count && wanted.SequenceEqual(Items)) return;
        Items.Clear();
        foreach (var vm in wanted)
        {
            vm.Refresh(ListKey);
            Items.Add(vm);
        }
        IsEmpty = Items.Count == 0 && !_loading;
    }

    partial void OnSelectedChatIdChanged(long oldValue, long newValue)
    {
        if (_vms.TryGetValue(oldValue, out var o)) o.IsSelected = false;
        if (_vms.TryGetValue(newValue, out var n)) n.IsSelected = true;
    }

    /// <summary>Pinned chat ids currently shown, in display order (for drag reordering).</summary>
    public long[] PinnedIds() => Items.Where(i => i.IsPinned).Select(i => i.ChatId).ToArray();

    public void Dispose()
    {
        var c = _session.Cache;
        c.ChatOrderChanged -= OnOrderChanged;
        c.ChatChanged -= OnChatChanged;
        c.UserStatusChanged -= OnUserStatus;
        c.UserChanged -= OnUserStatus;
        _typing.Changed -= OnTyping;
    }

    /// <summary>Read-only id projection over the observable collection for binary search.</summary>
    private readonly struct ItemIdList(ObservableCollection<ChatItemViewModel> items, int skip) : IReadOnlyList<long>
    {
        public long this[int index] => items[skip >= 0 && index >= skip ? index + 1 : index].ChatId;
        public int Count => skip >= 0 ? items.Count - 1 : items.Count;
        public IEnumerator<long> GetEnumerator()
        {
            for (var i = 0; i < Count; i++) yield return this[i];
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
