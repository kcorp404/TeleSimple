using TdLib;
using TeleSimple.Core.Calls;

namespace TeleSimple.Core.Telegram;

public partial class TdSession
{
    /// <summary>Starts a private call; media runs on <see cref="CallEngine"/> once TDLib reports it ready.</summary>
    public Task<TdApi.CallId> CreateCallAsync(long userId, bool isVideo) =>
        SendAsync(new TdApi.CreateCall { UserId = userId, Protocol = CallEngine.Protocol(), IsVideo = isVideo });

    public Task AcceptCallAsync(int callId) =>
        SendAsync(new TdApi.AcceptCall { CallId = callId, Protocol = CallEngine.Protocol() });

    public Task DiscardCallAsync(int callId, bool isDisconnected, int durationSeconds, bool isVideo) =>
        SendAsync(new TdApi.DiscardCall { CallId = callId, IsDisconnected = isDisconnected, InviteLink = "", Duration = durationSeconds, IsVideo = isVideo, ConnectionId = 0 });

    public void SendCallSignaling(int callId, byte[] data) =>
        Post(new TdApi.SendCallSignalingData { CallId = callId, Data = data });

    public Task RateCallAsync(int callId, int rating, string comment = "") =>
        SendAsync(new TdApi.SendCallRating { CallId = new TdApi.InputCall.InputCallDiscarded { CallId = callId }, Rating = rating, Comment = comment, Problems = [] });
}
