using TdLib;

namespace TeleSimple.Core.Telegram;

public enum PrivacyLevel { Everybody, Contacts, Nobody }

public sealed partial class TdSession
{
    public Task<TdApi.User> GetMeAsync() => SendAsync(new TdApi.GetMe());

    public async Task<IReadOnlyList<TdApi.Session>> GetActiveSessionsAsync()
    {
        var sessions = await SendAsync(new TdApi.GetActiveSessions()).ConfigureAwait(false);
        return sessions.Sessions_ ?? [];
    }

    public Task TerminateSessionAsync(long sessionId) => SendAsync(new TdApi.TerminateSession { SessionId = sessionId });
    public Task TerminateAllOtherSessionsAsync() => SendAsync(new TdApi.TerminateAllOtherSessions());

    public Task SetNameAsync(string first, string last) => SendAsync(new TdApi.SetName { FirstName = first.Trim(), LastName = last.Trim() });
    public Task SetBioAsync(string bio) => SendAsync(new TdApi.SetBio { Bio = bio });
    public Task SetUsernameAsync(string username) => SendAsync(new TdApi.SetUsername { Username = username.TrimStart('@') });

    public Task SetProfilePhotoAsync(string path) =>
        SendAsync(new TdApi.SetProfilePhoto { Photo = new TdApi.InputChatPhoto.InputChatPhotoStatic { Photo = new TdApi.InputFile.InputFileLocal { Path = path } }, IsPublic = false });

    public static TdApi.UserPrivacySetting PrivacySetting(string key) => key switch
    {
        "phone" => new TdApi.UserPrivacySetting.UserPrivacySettingShowPhoneNumber(),
        "status" => new TdApi.UserPrivacySetting.UserPrivacySettingShowStatus(),
        "photo" => new TdApi.UserPrivacySetting.UserPrivacySettingShowProfilePhoto(),
        "forwards" => new TdApi.UserPrivacySetting.UserPrivacySettingShowLinkInForwardedMessages(),
        "calls" => new TdApi.UserPrivacySetting.UserPrivacySettingAllowCalls(),
        "invites" => new TdApi.UserPrivacySetting.UserPrivacySettingAllowChatInvites(),
        "bio" => new TdApi.UserPrivacySetting.UserPrivacySettingShowBio(),
        "voice" => new TdApi.UserPrivacySetting.UserPrivacySettingAllowPrivateVoiceAndVideoNoteMessages(),
        _ => throw new ArgumentOutOfRangeException(nameof(key)),
    };

    /// <summary>Reads a privacy setting, reduced to its base level; exceptions (allow/deny lists) are preserved on write.</summary>
    public async Task<(PrivacyLevel Level, TdApi.UserPrivacySettingRules Rules)> GetPrivacyAsync(string key)
    {
        var rules = await SendAsync(new TdApi.GetUserPrivacySettingRules { Setting = PrivacySetting(key) }).ConfigureAwait(false);
        return (PrivacyLevelOf(rules), rules);
    }

    public static PrivacyLevel PrivacyLevelOf(TdApi.UserPrivacySettingRules rules)
    {
        // The last "allow all / allow contacts / restrict all" rule decides the base level.
        foreach (var r in (rules.Rules ?? []).Reverse())
        {
            switch (r)
            {
                case TdApi.UserPrivacySettingRule.UserPrivacySettingRuleAllowAll: return PrivacyLevel.Everybody;
                case TdApi.UserPrivacySettingRule.UserPrivacySettingRuleAllowContacts: return PrivacyLevel.Contacts;
                case TdApi.UserPrivacySettingRule.UserPrivacySettingRuleRestrictAll: return PrivacyLevel.Nobody;
            }
        }
        return PrivacyLevel.Nobody;
    }

    public Task SetPrivacyAsync(string key, PrivacyLevel level, TdApi.UserPrivacySettingRules current)
    {
        // Keep user/chat exception lists, replace the base rule.
        var exceptions = (current.Rules ?? []).Where(r => r is
            TdApi.UserPrivacySettingRule.UserPrivacySettingRuleAllowUsers or TdApi.UserPrivacySettingRule.UserPrivacySettingRuleRestrictUsers or
            TdApi.UserPrivacySettingRule.UserPrivacySettingRuleAllowChatMembers or TdApi.UserPrivacySettingRule.UserPrivacySettingRuleRestrictChatMembers or
            TdApi.UserPrivacySettingRule.UserPrivacySettingRuleAllowPremiumUsers or TdApi.UserPrivacySettingRule.UserPrivacySettingRuleAllowBots).ToList();
        TdApi.UserPrivacySettingRule baseRule = level switch
        {
            PrivacyLevel.Everybody => new TdApi.UserPrivacySettingRule.UserPrivacySettingRuleAllowAll(),
            PrivacyLevel.Contacts => new TdApi.UserPrivacySettingRule.UserPrivacySettingRuleAllowContacts(),
            _ => new TdApi.UserPrivacySettingRule.UserPrivacySettingRuleRestrictAll(),
        };
        exceptions.Add(baseRule);
        return SendAsync(new TdApi.SetUserPrivacySettingRules { Setting = PrivacySetting(key), Rules = new TdApi.UserPrivacySettingRules { Rules = exceptions.ToArray() } });
    }

    public async Task<IReadOnlyList<TdApi.MessageSender>> GetBlockedAsync()
    {
        var r = await SendAsync(new TdApi.GetBlockedMessageSenders { BlockList = new TdApi.BlockList.BlockListMain(), Offset = 0, Limit = 100 }).ConfigureAwait(false);
        return r.Senders ?? [];
    }

    public Task<TdApi.ScopeNotificationSettings> GetScopeNotificationsAsync(TdApi.NotificationSettingsScope scope) =>
        SendAsync(new TdApi.GetScopeNotificationSettings { Scope = scope });

    public Task SetScopeMutedAsync(TdApi.NotificationSettingsScope scope, TdApi.ScopeNotificationSettings current, bool muted, bool showPreview)
    {
        current.MuteFor = muted ? MuteForever : 0;
        current.ShowPreview = showPreview;
        return SendAsync(new TdApi.SetScopeNotificationSettings { Scope = scope, NotificationSettings = current });
    }

    public void RemoveNotificationGroup(int groupId, int maxNotificationId) =>
        Post(new TdApi.RemoveNotificationGroup { NotificationGroupId = groupId, MaxNotificationId = maxNotificationId });

    // ---- proxies ----
    public async Task<IReadOnlyList<TdApi.AddedProxy>> GetProxiesAsync()
    {
        var r = await SendAsync(new TdApi.GetProxies()).ConfigureAwait(false);
        return r.Proxies ?? [];
    }

    public Task<TdApi.AddedProxy> AddProxyAsync(string server, int port, TdApi.ProxyType type, bool enable) =>
        SendAsync(new TdApi.AddProxy { Proxy = new TdApi.Proxy { Server = server, Port = port, Type = type }, Enable = enable, Comment = "" });

    public Task EnableProxyAsync(int id) => SendAsync(new TdApi.EnableProxy { ProxyId = id });
    public Task DisableProxyAsync() => SendAsync(new TdApi.DisableProxy());
    public Task RemoveProxyAsync(int id) => SendAsync(new TdApi.RemoveProxy { ProxyId = id });

    public Task AcceptTermsAsync(string id) => SendAsync(new TdApi.AcceptTermsOfService { TermsOfServiceId = id });

    // ---- stickers & GIFs ----
    public async Task<IReadOnlyList<TdApi.StickerSetInfo>> GetInstalledStickerSetsAsync()
    {
        var r = await SendAsync(new TdApi.GetInstalledStickerSets { StickerType = new TdApi.StickerType.StickerTypeRegular() }).ConfigureAwait(false);
        return r.Sets ?? [];
    }

    public Task<TdApi.StickerSet> GetStickerSetAsync(long id) => SendAsync(new TdApi.GetStickerSet { SetId = id });

    public async Task<IReadOnlyList<TdApi.Sticker>> GetRecentStickersAsync()
    {
        var r = await SendAsync(new TdApi.GetRecentStickers { IsAttached = false }).ConfigureAwait(false);
        return r.Stickers_ ?? [];
    }

    public async Task<IReadOnlyList<TdApi.Animation>> GetSavedAnimationsAsync()
    {
        var r = await SendAsync(new TdApi.GetSavedAnimations()).ConfigureAwait(false);
        return r.Animations_ ?? [];
    }

    public Task SaveAnimationAsync(int fileId) =>
        SendAsync(new TdApi.AddSavedAnimation { Animation = new TdApi.InputFile.InputFileId { Id = fileId } });
}
