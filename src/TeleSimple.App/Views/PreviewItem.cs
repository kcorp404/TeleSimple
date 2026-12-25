using System.IO;
using TdLib;
using TeleSimple.Controls;
using TeleSimple.Core;
using TeleSimple.Services;

namespace TeleSimple.Views;

internal enum PreviewType { Image, Video, Document, Gif, Music, Voice }

internal sealed record PreviewItem(TdApi.Message Message, TdApi.File File, string Name, string Kind,
    PreviewType Type, TdApi.Minithumbnail? Mini = null, int Duration = 0)
{
    public string Icon => Type switch
    {
        PreviewType.Image => Glyph.Image,
        PreviewType.Video => Glyph.Video,
        PreviewType.Document => Glyph.Document,
        PreviewType.Gif => Glyph.Gif,
        PreviewType.Voice => Glyph.Mic,
        _ => Glyph.Music
    };
    public long Id => Message.Id;
    public string? GalleryLabel
    {
        get
        {
            var reactions = Message.InteractionInfo?.Reactions?.Reactions ?? [];
            var emojis = string.Concat(reactions.Select(r => r.Type).OfType<TdApi.ReactionType.ReactionTypeEmoji>().Select(r => r.Emoji));
            var label = $"{emojis}  {MessagePreview.Caption(Message.Content)}".Trim();
            return label.Length == 0 ? null : label;
        }
    }
    public string GalleryDescription => $"{DateTimeOffset.FromUnixTimeSeconds(Message.Date).LocalDateTime:g}  {GalleryLabel}".Trim();
    public bool IsPhoto => Type == PreviewType.Image;
    public bool IsAudio => Type is PreviewType.Music or PreviewType.Voice;
    public bool IsPdf => Type == PreviewType.Document;
    public bool Loops => Type == PreviewType.Gif;
    public string Label => Duration > 0 ? Formatting.Duration(Duration) : Kind;

    public static PreviewItem? From(TdApi.Message message, bool revealed = false)
    {
        string NameOr(string? name, string fallback) => string.IsNullOrWhiteSpace(name) ? fallback : name;
        switch (message.Content)
        {
            case TdApi.MessageContent.MessagePhoto p when revealed || !p.HasSpoiler:
                var size = p.Photo.Sizes.MaxBy(s => (long)s.Width * s.Height);
                return size == null ? null : new(message, size.Photo, $"photo_{message.Id}.jpg", "Photo", PreviewType.Image, p.Photo.Minithumbnail);
            case TdApi.MessageContent.MessageVideo v when revealed || !v.HasSpoiler:
                return new(message, v.Video.Video_, NameOr(v.Video.FileName, $"video_{message.Id}.mp4"),
                    "Video", PreviewType.Video, v.Video.Minithumbnail, v.Video.Duration);
            case TdApi.MessageContent.MessageAnimation a when revealed || !a.HasSpoiler:
                return new(message, a.Animation.Animation_, NameOr(a.Animation.FileName, $"animation_{message.Id}.mp4"),
                    "Animation", PreviewType.Gif, a.Animation.Minithumbnail, a.Animation.Duration);
            case TdApi.MessageContent.MessageVideoNote n:
                return new(message, n.VideoNote.Video, $"note_{message.Id}.mp4", "Video note", PreviewType.Video,
                    n.VideoNote.Minithumbnail, n.VideoNote.Duration);
            case TdApi.MessageContent.MessageDocument d:
                var doc = d.Document;
                if (PdfPreview.IsAvailable && (PdfPreview.IsPdf(doc.FileName) || doc.MimeType == "application/pdf"))
                    return new(message, doc.Document_, NameOr(doc.FileName, "Document.pdf"), "PDF", PreviewType.Document, doc.Minithumbnail);
                if (Path.GetExtension(doc.FileName)?.ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".webp")
                    return new(message, doc.Document_, doc.FileName, "Photo", PreviewType.Image, doc.Minithumbnail);
                if (Path.GetExtension(doc.FileName)?.ToLowerInvariant() is ".mp4" or ".mov" or ".m4v" or ".webm")
                    return new(message, doc.Document_, doc.FileName, "Video", PreviewType.Video, doc.Minithumbnail);
                return null;
            case TdApi.MessageContent.MessageAudio a:
                return new(message, a.Audio.Audio_, NameOr(a.Audio.FileName, "Audio"), "Audio", PreviewType.Music, Duration: a.Audio.Duration);
            case TdApi.MessageContent.MessageVoiceNote v:
                return new(message, v.VoiceNote.Voice, $"voice_{message.Id}.ogg", "Voice message", PreviewType.Voice, Duration: v.VoiceNote.Duration);
            default:
                return null;
        }
    }
}
