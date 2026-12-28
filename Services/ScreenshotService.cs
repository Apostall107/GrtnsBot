using System.Collections.Concurrent;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;

namespace LfgBot.Services;

/// <summary>
/// Скриншоты персонажей и билдов: файлы лежат вложениями в отдельном закрытом канале Discord (LFG → General → Settings),
/// сервер бота хранит только ID сообщения. Ссылки Discord на вложения живут около суток, поэтому свежая берётся при каждом просмотре.
/// Сообщение не нашлось — скриншот показывается как потерянный, сам бот его не забывает (убирает владелец).
/// </summary>
public sealed class ScreenshotService(DiscordSocketClient client, GuildPrefsStore prefs, CharacterStore characters, ILogger<ScreenshotService> logger)
{
    public const int MaxBytes = MediaService.MaxBytes;
    private static readonly TimeSpan UrlTtl = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<ulong, (DateTimeOffset At, string Url)> _urls = new();

    /// <summary>Файлы проходят через память: на слабом сервере не больше двух загрузок одновременно.</summary>
    public SemaphoreSlim UploadGate { get; } = new(2, 2);

    /// <summary>Канал, куда кладутся новые скриншоты (null — не выбран или удалён: загрузка выключена).</summary>
    public SocketTextChannel? Channel(ulong guildId) =>
        prefs.Get(guildId).ShotsChannelId is { } id ? client.GetGuild(guildId)?.GetTextChannel(id) : null;

    /// <summary>Положить файл в канал и привязать к персонажу или билду. null — успех, иначе текст ошибки.</summary>
    public async Task<string?> AddAsync(ulong guildId, ulong userId, string name, string? buildId, string? scope, string caption, byte[] data)
    {
        if (Channel(guildId) is not { } channel) return "Screenshots are not set up yet — an admin chooses the channel in LFG → General → Settings.";
        if (data.Length == 0) return "The file is empty.";
        if (data.Length > MaxBytes) return $"The file is larger than {MaxBytes / 1024 / 1024} MB.";
        // Тип — по содержимому: имени файла от участника не верим
        if (MediaService.Sniff(data) is not { } ext) return "Only PNG, JPG, GIF and WebP images.";
        if (characters.Shots(guildId, userId, name, buildId, scope) is not { } now) return "Character or build not found — refresh the page.";
        if (now.Count >= CharacterStore.MaxShots) return $"Up to {CharacterStore.MaxShots} screenshots.";

        IUserMessage message;
        try
        {
            using var stream = new MemoryStream(data);
            message = await channel.SendFileAsync(stream, "screenshot" + ext, caption, allowedMentions: AllowedMentions.None);
        }
        catch (Discord.Net.HttpException ex)
        {
            logger.LogWarning(ex, "Screenshot upload failed in {Guild}", guildId);
            return "The bot can't post in the screenshots channel — it needs View Channel, Send Messages and Attach Files there.";
        }
        var shot = new Screenshot(message.Id, channel.Id, DateTimeOffset.UtcNow);
        if (characters.AddShot(guildId, userId, name, buildId, shot, scope)) return null;
        // Пока файл грузился, место заняли или персонажа удалили
        await DeleteFilesAsync(guildId, [shot]);
        return "The screenshot wasn't saved — refresh the page and try again.";
    }

    /// <summary>Свежая ссылка на картинку; null — сообщения или канала больше нет, либо Discord сейчас не отвечает.</summary>
    public async Task<string?> UrlAsync(ulong guildId, Screenshot shot)
    {
        if (_urls.TryGetValue(shot.MessageId, out var known) && DateTimeOffset.UtcNow - known.At < UrlTtl) return known.Url;
        if (client.GetGuild(guildId)?.GetTextChannel(shot.ChannelId) is not { } channel) return null;
        try
        {
            if ((await channel.GetMessageAsync(shot.MessageId))?.Attachments.FirstOrDefault()?.Url is not { } url) return null;
            if (_urls.Count > 500)
                foreach (var (id, old) in _urls)
                    if (DateTimeOffset.UtcNow - old.At >= UrlTtl) _urls.TryRemove(id, out _);
            _urls[shot.MessageId] = (DateTimeOffset.UtcNow, url);
            return url;
        }
        catch (Exception ex) when (ex is Discord.Net.HttpException or HttpRequestException or TimeoutException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Screenshot {Message} of {Guild} unavailable", shot.MessageId, guildId);
            return null;
        }
    }

    /// <summary>Удалить сообщения со скриншотами, которые владелец убрал (сам или вместе с билдом/персонажем).</summary>
    public async Task DeleteFilesAsync(ulong guildId, IReadOnlyCollection<Screenshot> shots)
    {
        foreach (var shot in shots)
        {
            _urls.TryRemove(shot.MessageId, out _);
            if (client.GetGuild(guildId)?.GetTextChannel(shot.ChannelId) is not { } channel) continue;
            try { await channel.DeleteMessageAsync(shot.MessageId); }
            catch (Exception ex) when (ex is Discord.Net.HttpException or HttpRequestException or TimeoutException or TaskCanceledException)
            {
                logger.LogWarning(ex, "Screenshot message {Message} not deleted", shot.MessageId);
            }
        }
    }
}
