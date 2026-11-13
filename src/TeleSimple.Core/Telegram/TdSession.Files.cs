using TdLib;
using TeleSimple.Core.Diagnostics;

namespace TeleSimple.Core.Telegram;

public static class DownloadPriority
{
    public const int Avatar = 4;
    public const int Thumbnail = 8;
    public const int Visible = 16;
    public const int UserRequested = 32;
}

public sealed partial class TdSession
{
    public static bool IsFileReady(TdApi.File? file) =>
        file?.Local is { IsDownloadingCompleted: true } local && !string.IsNullOrEmpty(local.Path) && System.IO.File.Exists(local.Path);

    /// <summary>
    /// Downloads a file and resolves with the local path once complete. Concurrent callers for the
    /// same file share one TDLib download. Progress is observable through <see cref="TdCache.FileChanged"/>.
    /// </summary>
    public async Task<string?> DownloadAsync(TdApi.File file, int priority, CancellationToken ct = default)
    {
        if (IsFileReady(file)) return file.Local.Path;
        if (file.Local is { CanBeDownloaded: false }) return null;
        try
        {
            var task = SendAsync(new TdApi.DownloadFile { FileId = file.Id, Priority = priority, Offset = 0, Limit = 0, Synchronous = true });
            if (ct.CanBeCanceled)
            {
                await using var reg = ct.Register(() => Post(new TdApi.CancelDownloadFile { FileId = file.Id, OnlyIfPending = true }));
                var done = await task.ConfigureAwait(false);
                Cache.Remember(done);
                return IsFileReady(done) ? done.Local.Path : null;
            }
            var result = await task.ConfigureAwait(false);
            Cache.Remember(result);
            return IsFileReady(result) ? result.Local.Path : null;
        }
        catch (TdRequestException ex)
        {
            if (!ct.IsCancellationRequested) Log.Warn("files", $"Download of file {file.Id} failed: {ex.Code}");
            return null;
        }
    }

    /// <summary>Starts (or reprioritises) a background download; progress arrives via updateFile.</summary>
    public void StartDownload(int fileId, int priority) =>
        Post(new TdApi.DownloadFile { FileId = fileId, Priority = priority, Offset = 0, Limit = 0, Synchronous = false });

    public void CancelDownload(int fileId) => Post(new TdApi.CancelDownloadFile { FileId = fileId, OnlyIfPending = false });

    public void CancelUpload(int fileId) => Post(new TdApi.CancelPreliminaryUploadFile { FileId = fileId });

    public Task DeleteLocalFileAsync(int fileId) => SendAsync(new TdApi.DeleteFile { FileId = fileId });

    public Task<TdApi.File> GetFileAsync(int fileId) => SendAsync(new TdApi.GetFile { FileId = fileId });

    /// <summary>Adds a file to Telegram's "Downloads" list (shows in Settings → Downloads).</summary>
    public void AddToDownloads(int fileId, long chatId, long messageId) =>
        Post(new TdApi.AddFileToDownloads { FileId = fileId, ChatId = chatId, MessageId = messageId, Priority = DownloadPriority.UserRequested });

    public Task<TdApi.FoundFileDownloads> SearchDownloadsAsync(string query = "", bool onlyCompleted = false) =>
        SendAsync(new TdApi.SearchFileDownloads { Query = query, OnlyActive = false, OnlyCompleted = onlyCompleted, Offset = "", Limit = 100 });

    public Task<TdApi.StorageStatisticsFast> GetStorageStatsAsync() => SendAsync(new TdApi.GetStorageStatisticsFast());

    public Task<TdApi.StorageStatistics> GetStorageStatsByChatAsync() => SendAsync(new TdApi.GetStorageStatistics { ChatLimit = 50 });

    /// <summary>Removes cached media files. Messages remain in the cloud and can be re-downloaded.</summary>
    public Task<TdApi.StorageStatistics> ClearCacheAsync(long[]? chatIds = null, int olderThanDays = 0) =>
        SendAsync(new TdApi.OptimizeStorage
        {
            Size = 0, Ttl = olderThanDays * 86400, Count = 0, ImmunityDelay = 0,
            FileTypes = [], ChatIds = chatIds ?? [], ExcludeChatIds = [], ReturnDeletedFileStatistics = true, ChatLimit = 20,
        });
}
