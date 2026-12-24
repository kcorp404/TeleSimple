using System.Globalization;
using TdLib;
using TeleSimple.Core;
using TeleSimple.Core.Accounts;
using TeleSimple.Core.Diagnostics;
using TeleSimple.Core.Storage;
using TeleSimple.Core.Telegram;

namespace TeleSimple.Tests;

public sealed class ChatOrderIndexTests
{
    [Fact]
    public void Orders_descending_by_order_then_chat_id()
    {
        var idx = new ChatOrderIndex();
        idx.Set(1, 100);
        idx.Set(2, 300);
        idx.Set(3, 200);
        idx.Set(4, 200);
        Assert.Equal(new long[] { 2, 4, 3, 1 }, idx.Snapshot());
    }

    [Fact]
    public void Zero_order_removes_and_reports_change()
    {
        var idx = new ChatOrderIndex();
        Assert.True(idx.Set(1, 10));
        Assert.False(idx.Set(1, 10));
        Assert.True(idx.Set(1, 0));
        Assert.False(idx.Contains(1));
        Assert.False(idx.Set(1, 0));
    }

    [Fact]
    public void Insertion_index_matches_sorted_position()
    {
        var orders = new Dictionary<long, long> { [5] = 500, [4] = 400, [2] = 200 };
        var list = new List<long> { 5, 4, 2 };
        Assert.Equal(2, ChatOrderIndex.InsertionIndex(list, id => orders[id], 3, 300));
        Assert.Equal(0, ChatOrderIndex.InsertionIndex(list, id => orders[id], 9, 900));
        Assert.Equal(3, ChatOrderIndex.InsertionIndex(list, id => orders[id], 1, 100));
    }

    [Fact]
    public void ChatListKey_round_trips()
    {
        Assert.Equal("main", ChatListKey.Of(ChatListKey.ToChatList("main")));
        Assert.Equal("archive", ChatListKey.Of(ChatListKey.ToChatList("archive")));
        Assert.Equal("folder:7", ChatListKey.Of(ChatListKey.ToChatList("folder:7")));
    }
}

public sealed class TdCacheTests
{
    private static TdApi.Chat Chat(long id, long order, string title = "c") => new()
    {
        Id = id, Title = title, Type = new TdApi.ChatType.ChatTypeBasicGroup { BasicGroupId = id },
        Positions = [new TdApi.ChatPosition { List = new TdApi.ChatList.ChatListMain(), Order = order }],
        NotificationSettings = new TdApi.ChatNotificationSettings { UseDefaultMuteFor = true },
    };

    [Fact]
    public void New_chat_and_position_updates_maintain_main_list()
    {
        var cache = new TdCache();
        cache.Handle(new TdApi.Update.UpdateNewChat { Chat = Chat(1, 10) });
        cache.Handle(new TdApi.Update.UpdateNewChat { Chat = Chat(2, 20) });
        Assert.Equal(new long[] { 2, 1 }, cache.GetList(ChatListKey.Main).Snapshot());

        cache.Handle(new TdApi.Update.UpdateChatPosition
        {
            ChatId = 1, Position = new TdApi.ChatPosition { List = new TdApi.ChatList.ChatListMain(), Order = 30 },
        });
        Assert.Equal(new long[] { 1, 2 }, cache.GetList(ChatListKey.Main).Snapshot());

        // Moving chat 1 to the archive: main order 0, archive order set.
        cache.Handle(new TdApi.Update.UpdateChatPosition { ChatId = 1, Position = new TdApi.ChatPosition { List = new TdApi.ChatList.ChatListMain(), Order = 0 } });
        cache.Handle(new TdApi.Update.UpdateChatPosition { ChatId = 1, Position = new TdApi.ChatPosition { List = new TdApi.ChatList.ChatListArchive(), Order = 5 } });
        Assert.Equal(new long[] { 2 }, cache.GetList(ChatListKey.Main).Snapshot());
        Assert.Equal(new long[] { 1 }, cache.GetList(ChatListKey.Archive).Snapshot());
        Assert.True(ChatInfo.IsArchived(cache.GetChat(1)!));
    }

    [Fact]
    public void Last_message_update_replaces_positions_without_spurious_removal()
    {
        var cache = new TdCache();
        cache.Handle(new TdApi.Update.UpdateNewChat { Chat = Chat(1, 10) });
        var events = new List<(string, long)>();
        cache.ChatOrderChanged += (k, id) => events.Add((k, id));
        cache.Handle(new TdApi.Update.UpdateChatLastMessage
        {
            ChatId = 1, LastMessage = null,
            Positions = [new TdApi.ChatPosition { List = new TdApi.ChatList.ChatListMain(), Order = 50 }],
        });
        Assert.Single(events);
        Assert.Equal(50, cache.GetList(ChatListKey.Main).GetOrder(1));
    }

    [Fact]
    public void Read_inbox_and_user_status_updates_mutate_cached_objects()
    {
        var cache = new TdCache();
        cache.Handle(new TdApi.Update.UpdateNewChat { Chat = Chat(1, 10) });
        ChatChange seen = ChatChange.None;
        cache.ChatChanged += (_, c) => seen |= c;
        cache.Handle(new TdApi.Update.UpdateChatReadInbox { ChatId = 1, UnreadCount = 7, LastReadInboxMessageId = 99 });
        Assert.Equal(7, cache.GetChat(1)!.UnreadCount);
        Assert.True(seen.HasFlag(ChatChange.Unread));

        cache.Handle(new TdApi.Update.UpdateUser { User = new TdApi.User { Id = 5, FirstName = "Ada", Status = new TdApi.UserStatus.UserStatusOffline { WasOnline = 1 } } });
        cache.Handle(new TdApi.Update.UpdateUserStatus { UserId = 5, Status = new TdApi.UserStatus.UserStatusOnline { Expires = 2 } });
        Assert.True(ChatInfo.IsOnline(cache.GetUser(5)));
    }

    [Fact]
    public void Updates_for_unknown_chats_do_not_throw()
    {
        var cache = new TdCache();
        cache.Handle(new TdApi.Update.UpdateChatTitle { ChatId = 404, Title = "x" });
        Assert.Null(cache.GetChat(404));
    }

    [Fact]
    public void Mute_state_falls_back_to_scope_settings()
    {
        var cache = new TdCache();
        cache.Handle(new TdApi.Update.UpdateNewChat { Chat = Chat(1, 10) });
        Assert.False(ChatInfo.IsMuted(cache.GetChat(1)!, cache));
        cache.Handle(new TdApi.Update.UpdateScopeNotificationSettings
        {
            Scope = new TdApi.NotificationSettingsScope.NotificationSettingsScopeGroupChats(),
            NotificationSettings = new TdApi.ScopeNotificationSettings { MuteFor = 1000 },
        });
        Assert.True(ChatInfo.IsMuted(cache.GetChat(1)!, cache));
    }
}

public sealed class TextTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 13, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Initials_use_first_and_last_word()
    {
        Assert.Equal("AL", Formatting.Initials("Ada Lovelace"));
        Assert.Equal("T", Formatting.Initials("telesimple"));
        Assert.Equal("?", Formatting.Initials("  "));
    }

    [Fact]
    public void File_sizes_and_durations_format()
    {
        Assert.Equal("512 B", Formatting.FileSize(512));
        Assert.Equal("1:05", Formatting.Duration(65));
        Assert.Equal("1:00:00", Formatting.Duration(3600));
    }

    [Fact]
    public void Last_seen_is_relative()
    {
        Assert.Equal("just now", Formatting.LastSeen(Now.AddSeconds(-20), Now));
        Assert.Equal("5 minutes ago", Formatting.LastSeen(Now.AddMinutes(-5), Now));
    }

    [Fact]
    public void Day_headers()
    {
        var today = Now.ToLocalTime().Date;
        Assert.Equal("Today", Formatting.DayHeader(today, Now));
        Assert.Equal("Yesterday", Formatting.DayHeader(today.AddDays(-1), Now));
    }

    [Fact]
    public void Preview_summarises_media_with_captions()
    {
        var photo = new TdApi.MessageContent.MessagePhoto { Caption = new TdApi.FormattedText { Text = "sunset" } };
        Assert.Equal("Photo, sunset", MessagePreview.Summary(photo));
        var voice = new TdApi.MessageContent.MessageVoiceNote { VoiceNote = new TdApi.VoiceNote { Duration = 12 } };
        Assert.Equal("Voice message (0:12)", MessagePreview.Summary(voice));
        Assert.Equal("Unsupported message", MessagePreview.Summary(new TdApi.MessageContent.MessageUnsupported()));
    }

    [Fact]
    public void Chat_list_preview_prefixes_outgoing()
    {
        var cache = new TdCache();
        cache.Handle(new TdApi.Update.UpdateOption { Name = "my_id", Value = new TdApi.OptionValue.OptionValueInteger { Value = 1 } });
        cache.Handle(new TdApi.Update.UpdateUser { User = new TdApi.User { Id = 2, FirstName = "Bo", Type = new TdApi.UserType.UserTypeRegular() } });
        var chat = new TdApi.Chat
        {
            Id = 2, Title = "Bo", Type = new TdApi.ChatType.ChatTypePrivate { UserId = 2 }, Positions = [],
            LastMessage = new TdApi.Message { IsOutgoing = true, Content = new TdApi.MessageContent.MessageText { Text = new TdApi.FormattedText { Text = "hi\nthere" } } },
        };
        var (prefix, text) = MessagePreview.ForChatList(chat, cache);
        Assert.Equal("You", prefix);
        Assert.Equal("hi there", text);
    }

    [Fact]
    public void Service_text_describes_joins()
    {
        var cache = new TdCache();
        cache.Handle(new TdApi.Update.UpdateUser { User = new TdApi.User { Id = 7, FirstName = "Kim", Type = new TdApi.UserType.UserTypeRegular() } });
        var m = new TdApi.Message
        {
            SenderId = new TdApi.MessageSender.MessageSenderUser { UserId = 7 },
            Content = new TdApi.MessageContent.MessageChatAddMembers { MemberUserIds = [7] },
        };
        Assert.Equal("Kim joined the group", MessagePreview.ServiceText(m, cache));
        Assert.True(MessagePreview.IsService(m.Content));
    }
}

public sealed class ErrorTests
{
    [Fact]
    public void Flood_wait_is_humanised()
    {
        var e = new TdApi.Error { Code = 429, Message = "Too Many Requests: retry after 125" };
        Assert.Equal(125, TdErrors.RetryAfter(e));
        Assert.Contains("3 minutes", TdErrors.Describe(e));
    }

    [Fact]
    public void Known_auth_errors_are_friendly()
    {
        Assert.Contains("incorrect", TdErrors.Describe(new TdApi.Error { Code = 400, Message = "PHONE_CODE_INVALID" }));
        Assert.Equal("Incorrect password.", TdErrors.Describe(new TdApi.Error { Code = 400, Message = "PASSWORD_HASH_INVALID" }));
        Assert.Contains("Some Thing", TdErrors.Describe(new TdApi.Error { Code = 400, Message = "SOME_THING" }));
    }

    [Fact]
    public void Phone_numbers_are_normalised()
    {
        Assert.Equal("+447700900123", TdSession.NormalizePhone("+44 (7700) 900-123"));
    }
}

public sealed class StorageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "telesimple-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Settings_round_trip_and_survive_corruption()
    {
        var paths = new AppPaths(_root);
        var store = new SettingsStore(paths);
        store.Update(s => { s.Theme = ThemePreference.Dark; s.Accent = "Slate"; s.MessageFontSize = 16; });
        var reloaded = new SettingsStore(paths);
        Assert.Equal(ThemePreference.Dark, reloaded.Current.Theme);
        Assert.Equal("Slate", reloaded.Current.Accent);
        Assert.Equal(16, reloaded.Current.MessageFontSize);

        File.WriteAllText(paths.SettingsFile, "{ not json");
        var recovered = new SettingsStore(paths);
        Assert.Equal(ThemePreference.System, recovered.Current.Theme);
        Assert.True(File.Exists(paths.SettingsFile + ".corrupt"));
    }

    [Fact]
    public void Secrets_are_encrypted_at_rest()
    {
        var path = Path.Combine(_root, "secret.bin");
        SecretStore.WriteString(path, "abcdef0123456789abcdef0123456789");
        var raw = File.ReadAllText(path);
        Assert.DoesNotContain("abcdef0123456789", raw);
        Assert.Equal("abcdef0123456789abcdef0123456789", SecretStore.ReadString(path));
        File.WriteAllBytes(path, [1, 2, 3]);
        Assert.Null(SecretStore.ReadString(path));
    }

    [Fact]
    public void Api_credentials_validate_and_persist()
    {
        Assert.False(ApiCredentials.TryCreate("abc", "0123456789abcdef0123456789abcdef", out _, out _));
        Assert.False(ApiCredentials.TryCreate("123", "short", out _, out _));
        Assert.True(ApiCredentials.TryCreate(" 123 ", "0123456789ABCDEF0123456789abcdef", out var c, out _));
        var store = new ApiCredentialStore(new AppPaths(_root));
        store.Save(c!);
        var loaded = store.Load();
        Assert.Equal(123, loaded!.ApiId);
        Assert.Equal("0123456789abcdef0123456789abcdef", loaded.ApiHash);
        Assert.DoesNotContain(loaded.ApiHash, loaded.ToString());
    }

    [Fact]
    public void Account_registry_adds_and_removes_slots()
    {
        var paths = new AppPaths(_root);
        var reg = new AccountRegistry(paths);
        Assert.Single(reg.Accounts);
        var added = reg.AddSlot();
        Assert.Equal(1, added.Slot);
        reg.Update(1, 42, "Ada", true);
        Assert.Equal("Ada", new AccountRegistry(paths).Get(1).DisplayName);
        reg.Remove(1);
        Assert.Single(new AccountRegistry(paths).Accounts);
    }

    [Fact]
    public void Only_telegram_accounts_count_toward_the_telegram_limit()
    {
        var paths = new AppPaths(_root);
        var registry = new AccountRegistry(paths);
        registry.SetPlatform(0, Platform.WhatsApp);
        var signal = registry.AddSlot(Platform.Signal);
        for (var i = 0; i < 4; i++) registry.AddSlot(Platform.Telegram);

        registry = new AccountRegistry(paths);
        var error = Assert.Throws<InvalidOperationException>(() => registry.AddSlot(Platform.Telegram));
        Assert.Contains("Telegram", error.Message);
        Assert.Throws<InvalidOperationException>(() => registry.SetPlatform(signal.Slot, Platform.Telegram));
        Assert.Equal(Platform.Signal, registry.Get(signal.Slot).Platform);
        Assert.Equal(6, new AccountRegistry(paths).Accounts.Count);

        registry.AddSlot(Platform.WhatsApp);
        registry.AddSlot(Platform.Signal);
        var removed = registry.Accounts.First(a => a.Platform == Platform.Telegram);
        registry.Remove(removed.Slot);
        Assert.Equal(removed.Slot, registry.AddSlot(Platform.Telegram).Slot);
    }

    [Fact]
    public void Log_redacts_phone_numbers()
    {
        Assert.Equal("code sent to [redacted]", Log.Redact("code sent to +44 7700 900123"));
        Assert.Equal("chat 12345 ok", Log.Redact("chat 12345 ok"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
