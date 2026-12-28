using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Discord;
using Discord.Rest;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;

namespace LfgBot.Services;

/// <summary>Гайд, прочитанный из Discord. Hidden — сообщения есть, но их текст Discord не отдаёт (выключен Message Content Intent).</summary>
public sealed record GuideText(string Title, ulong AuthorId, string AuthorName, bool Hidden, bool More, IReadOnlyList<IMessage> Messages);

/// <summary>
/// Гайды к классам: ссылка на тред Discord, текст читается при открытии на сайте (кэш 10 минут), на сервере не хранится.
/// Чужие сообщения Discord отдаёт с текстом, только если в Developer Portal → Bot включён Message Content Intent. В подключении к шлюзу
/// бот его НЕ запрашивает: с выключенным переключателем Discord разорвал бы соединение, а для чтения по запросу это не нужно.
/// </summary>
public sealed class GuideService(DiscordSocketClient client, ILogger<GuideService> logger)
{
    private const int MaxMessages = 100;
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);
    private static readonly Regex LinkRe = new(@"^https?://(?:(?:ptb|canary)\.)?discord(?:app)?\.com/channels/(\d{1,20})/(\d{1,20})(?:/(\d{1,20}))?/?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private readonly ConcurrentDictionary<(ulong Channel, ulong? Message), (DateTimeOffset At, GuideText Text)> _cache = new();
    private (DateTimeOffset At, bool? Allowed) _intent;

    /// <summary>Ссылка Discord → канал/тред и сообщение. null — не ссылка на этот сервер.</summary>
    public static (ulong ChannelId, ulong? MessageId)? ParseLink(ulong guildId, string? link) =>
        LinkRe.Match(link?.Trim() ?? "") is { Success: true } m && ulong.TryParse(m.Groups[1].Value, out var g) && g == guildId &&
        ulong.TryParse(m.Groups[2].Value, out var channel)
            ? (channel, ulong.TryParse(m.Groups[3].Value, out var message) ? message : null) : null;

    public static string Url(ulong guildId, ClassGuide g) =>
        $"https://discord.com/channels/{guildId}/{g.ChannelId}{(g.MessageId is { } m ? $"/{m}" : "")}";

    /// <summary>Включён ли Message Content Intent в Developer Portal (null — Discord не ответил).</summary>
    public async Task<bool?> ContentAllowedAsync()
    {
        if (DateTimeOffset.UtcNow - _intent.At < TimeSpan.FromMinutes(1)) return _intent.Allowed;
        bool? allowed = null;
        try
        {
            var flags = (await client.Rest.GetApplicationInfoAsync()).Flags;
            allowed = (flags & (ApplicationFlags.GatewayMessageContent | ApplicationFlags.GatewayMessageContentLimited)) != 0;
        }
        catch (Exception ex) when (IsNetwork(ex)) { logger.LogWarning(ex, "Application flags unavailable"); }
        _intent = (DateTimeOffset.UtcNow, allowed);
        return allowed;
    }

    /// <summary>
    /// Прочитать гайд. Тред — сообщения его автора (комментарии читателей пропускаются), ссылка на сообщение в обычном канале — только оно.
    /// </summary>
    public async Task<(GuideText? Text, string? Error)> ReadAsync(ulong guildId, ulong channelId, ulong? messageId, bool fresh = false)
    {
        var key = (channelId, messageId);
        if (!fresh && _cache.TryGetValue(key, out var known) && DateTimeOffset.UtcNow - known.At < Ttl) return (known.Text, null);
        try
        {
            // Через REST: архивных тредов в кеше шлюза нет
            if (await client.Rest.GetChannelAsync(channelId) is not RestTextChannel channel || channel.GuildId != guildId)
                return (null, "The bot can't see this thread or channel.");
            var thread = channel as RestThreadChannel;
            List<IMessage> all;
            var more = false;
            if (thread is null && messageId is { } single)
                all = await channel.GetMessageAsync(single) is { } one ? [one] : [];
            else
            {
                all = (await channel.GetMessagesAsync(0, Direction.After, MaxMessages).FlattenAsync()).OrderBy(m => m.Id).ToList<IMessage>();
                more = all.Count >= MaxMessages;
                // Тред, начатый с сообщения в канале: само сообщение лежит в родительском канале под тем же ID
                if (thread is not null && all.All(m => m.Id != thread.Id) &&
                    await client.Rest.GetChannelAsync(thread.ParentChannelId) is RestTextChannel parent && await parent.GetMessageAsync(thread.Id) is { } starter)
                    all.Insert(0, starter);
                all.RemoveAll(m => m.Type is not (MessageType.Default or MessageType.Reply));
            }
            if (all.Count == 0) return (null, "There are no messages behind this link.");
            var author = all[0].Author;
            var mine = all.Where(m => m.Author.Id == author.Id).ToList();
            var hidden = author.Id != client.CurrentUser.Id &&
                         mine.All(m => string.IsNullOrEmpty(m.Content) && m.Attachments.Count == 0 && m.Embeds.Count == 0 && m.Stickers.Count == 0);
            var text = new GuideText(channel.Name, author.Id, author.GlobalName ?? author.Username, hidden, more, mine);
            foreach (var (old, entry) in _cache)
                if (DateTimeOffset.UtcNow - entry.At >= Ttl) _cache.TryRemove(old, out _);
            // Скрытый текст не кэшируем: после включения настройки гайд должен открыться сразу
            if (!hidden) _cache[key] = (DateTimeOffset.UtcNow, text);
            return (text, null);
        }
        catch (Discord.Net.HttpException ex)
        {
            logger.LogWarning(ex, "Guide {Channel} unavailable", channelId);
            return (null, "The bot can't read this thread — it needs View Channel and Read Message History there.");
        }
        catch (Exception ex) when (IsNetwork(ex))
        {
            logger.LogWarning(ex, "Guide {Channel} unavailable", channelId);
            return (null, "Discord isn't answering right now — try again later.");
        }
    }

    private static bool IsNetwork(Exception ex) => ex is Discord.Net.HttpException or HttpRequestException or TimeoutException or TaskCanceledException;
}
