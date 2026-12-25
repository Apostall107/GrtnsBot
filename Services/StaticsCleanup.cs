using System.Text.Json;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace LfgBot.Services;

/// <summary>
/// Разовая уборка после удаления статиков (решение владельца): посты статиков и их панели удаляются из Discord,
/// затем удаляется data/statics.json. Что удалить не вышло (нет доступа, сбой) — остаётся в файле без составов
/// и повторяется при следующем запуске. Убирать нечего — не делает ничего.
/// </summary>
public sealed class StaticsCleanup(DiscordSocketClient client, PanelTextStore panels, IConfiguration config, AuditLog audit, ILogger<StaticsCleanup> logger)
{
    private const string PanelKey = "statics";
    private const int MaxPerGuild = 200;

    /// <summary>Из старого файла нужен только адрес поста: составы и заявки не читаются и обратно не пишутся.</summary>
    private sealed record OldPost(ulong GuildId, ulong ChannelId, ulong MessageId);

    /// <summary>Панель без кода нельзя перепубликовать: sticky-запись остановила бы и другие sticky-панели канала.</summary>
    public void Unstick()
    {
        foreach (var guild in client.Guilds)
        foreach (var p in panels.GetPosted(guild.Id, PanelKey).Where(p => p.Sticky))
            panels.SetSticky(guild.Id, PanelKey, p.MessageId, false);
    }

    /// <summary>Вызывать, когда серверы загружены в кеш.</summary>
    public async Task RunAsync()
    {
        var path = config["Storage:StaticsPath"] ?? "data/statics.json";
        // Файла нет — уже убрано. Без этой проверки DataFiles.Load вернул бы его из автобэкапа
        var hasFile = File.Exists(path);
        var posts = hasFile ? DataFiles.Load<List<OldPost>>(path) : [];
        var left = new List<OldPost>();

        foreach (var byGuild in (posts ?? []).Where(p => p.MessageId != 0).GroupBy(p => p.GuildId))
        {
            // Бота на сервере больше нет — удалять там нечего
            if (client.GetGuild(byGuild.Key) is not { } guild) continue;
            var list = byGuild.ToList();
            left.AddRange(await DeleteAllAsync(guild, list, "statics-posts", "Deleted posts of the removed Statics feature"));
        }

        foreach (var guild in client.Guilds)
        {
            var posted = panels.GetPosted(guild.Id, PanelKey).Select(p => new OldPost(guild.Id, p.ChannelId, p.MessageId)).ToList();
            var kept = await DeleteAllAsync(guild, posted, "statics-panels", "Deleted panels of the removed Statics feature");
            foreach (var p in posted.Except(kept)) panels.Untrack(guild.Id, PanelKey, p.MessageId);
            if (panels.GetText(guild.Id, PanelKey) is not null) panels.SetText(guild.Id, PanelKey, null);
        }

        // posts == null — файл повреждён и не восстановлен: не трогаем
        if (!hasFile || posts is null) return;
        if (left.Count > 0)
        {
            DataFiles.Save(path, JsonSerializer.Serialize(left));
            logger.LogWarning("{Count} posts of statics could not be deleted — will try again on the next start", left.Count);
            return;
        }
        File.Delete(path);
        logger.LogInformation("Statics cleanup is done, {Path} deleted", path);
    }

    /// <summary>Удалить сообщения; возвращает те, что удалить не вышло.</summary>
    private async Task<List<OldPost>> DeleteAllAsync(SocketGuild guild, List<OldPost> list, string kind, string action)
    {
        if (list.Count == 0) return [];
        if (!GuildCache.Loaded(guild) || !SafetyValve.AllowBatch(guild.Id, kind, list.Count, MaxPerGuild, "deleting posts of the removed Statics feature"))
            return list;
        var left = new List<OldPost>();
        foreach (var p in list)
            if (!await DeleteAsync(p)) left.Add(p);
        audit.FromSystem(guild.Id, "lfg", action, $"{list.Count - left.Count} of {list.Count}");
        return left;
    }

    /// <summary>true — сообщения больше нет (удалили сейчас или Discord сказал, что его или канала уже нет).</summary>
    private async Task<bool> DeleteAsync(OldPost p)
    {
        try
        {
            var channel = client.GetChannel(p.ChannelId) as IMessageChannel
                          ?? await client.Rest.GetChannelAsync(p.ChannelId) as IMessageChannel;
            // REST отвечает null только на 404: канала нет
            if (channel is not null) await channel.DeleteMessageAsync(p.MessageId);
            return true;
        }
        catch (Discord.Net.HttpException ex) when (ex.DiscordCode is DiscordErrorCode.UnknownMessage or DiscordErrorCode.UnknownChannel)
        {
            return true;
        }
        catch (Exception ex) when (ex is Discord.Net.HttpException or HttpRequestException or TimeoutException or OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not delete message {Message} in channel {Channel}", p.MessageId, p.ChannelId);
            return false;
        }
    }
}
