using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LfgBot.Services;

/// <summary>
/// Пресеты названий каналов: применяет выбранный набор, возвращает прежние названия, переключает пресеты по датам.
/// Переименования идут по одному через сохраняемую очередь: Discord разрешает менять имя одного канала примерно
/// 2 раза за 10 минут, лишнее ждёт своей очереди и переживает перезапуск бота.
/// Каналы, которые создаёт сам бот (комнаты, «Create room», тикеты, голос сборов, медиатека), не участвуют совсем.
/// </summary>
public sealed class ChannelNamesService(DiscordSocketClient client, ChannelNamesStore store, TempVoiceStore voice, TicketStore tickets,
    LfgStore lfg, GuildPrefsStore prefs, TimeService time, AuditLog audit, ILogger<ChannelNamesService> logger) : BackgroundService
{
    private const int RenamesPerWindow = 2, MaxErrors = 5;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    /// <summary>Когда бот переименовывал канал — чтобы не упираться в лимит Discord.</summary>
    private readonly ConcurrentDictionary<ulong, List<DateTimeOffset>> _recent = new();
    private readonly SemaphoreSlim _wake = new(0, 1);

    public sealed record Change(ulong ChannelId, string From, string To);

    // ================= Какие каналы участвуют =================

    /// <summary>Каналы и категории сервера, кроме созданных ботом.</summary>
    public List<SocketGuildChannel> Pool(SocketGuild guild)
    {
        var own = voice.GetCreators(guild.Id).Select(c => c.ChannelId)
            .Concat(voice.GetRooms(guild.Id).Select(r => r.ChannelId))
            .Concat(tickets.GetAllTickets(guild.Id).SelectMany(t => new[] { t.TextChannelId, t.VoiceChannelId }))
            .Concat(lfg.Groups.Values.Where(g => g.GuildId == guild.Id).Select(g => g.VoiceChannelId ?? 0))
            .Append(prefs.Get(guild.Id).MediaChannelId ?? 0)
            .Append(prefs.Get(guild.Id).ShotsChannelId ?? 0)
            .ToHashSet();
        return guild.Channels
            // Канал незнакомого Discord.Net типа — просто SocketGuildChannel: расчёт прав для него падает с «Unknown channel type»
            .Where(c => c is SocketCategoryChannel or INestedChannel and not SocketThreadChannel && !own.Contains(c.Id) && !(c is SocketCategoryChannel && IsTicketCategory(c.Name)))
            .OrderBy(c => c.Position).ThenBy(c => c.Id)
            .ToList();
    }

    /// <summary>Общие категории тикетов бот создаёт и ищет по названию: «Tickets», «Inactive tickets», «Inactive tickets 2»…</summary>
    private static bool IsTicketCategory(string name) =>
        name.Equals(TicketRenderer.DefaultCategoryName, StringComparison.OrdinalIgnoreCase) ||
        Regex.IsMatch(name, $@"^{Regex.Escape(TicketRenderer.InactiveCategoryName)}( \d+)?$", RegexOptions.IgnoreCase);

    /// <summary>Группа канала: его категория (для самой категории — она же), 0 — без категории.</summary>
    public static ulong GroupOf(SocketGuildChannel channel) =>
        channel is SocketCategoryChannel ? channel.Id : (channel as INestedChannel)?.CategoryId ?? 0;

    public static bool IsVoice(SocketGuildChannel channel) => channel is SocketVoiceChannel;

    /// <summary>Хватает ли боту прав переименовать канал.</summary>
    public static bool CanRename(SocketGuildChannel channel)
    {
        var p = channel.Guild.CurrentUser.GetPermissions(channel);
        return p.ViewChannel && p.ManageChannel && (!IsVoice(channel) || p.Connect);
    }

    /// <summary>Так Discord запишет название: у текстовых каналов строчные буквы и дефисы вместо пробелов.</summary>
    public static string AsDiscordWrites(SocketGuildChannel channel, string name) =>
        channel is SocketCategoryChannel || IsVoice(channel) ? name : Regex.Replace(name.Trim().ToLowerInvariant(), @"\s+", "-");

    // ================= Пресеты =================

    /// <summary>Первое открытие модуля: пресет «Default» из текущих названий.</summary>
    public void EnsureDefault(SocketGuild guild)
    {
        if (!GuildCache.Loaded(guild) || store.Get(guild.Id).Default is not null) return;
        var names = CurrentNames(guild);
        store.Update(guild.Id, g =>
        {
            if (g.Default is null) g.Presets.Insert(0, new ChannelNamePreset { Name = "Default", IsDefault = true, Channels = names });
            return true;
        });
    }

    public Dictionary<ulong, ChannelNameEntry> CurrentNames(SocketGuild guild) =>
        Pool(guild).ToDictionary(c => c.Id, c => new ChannelNameEntry { Name = c.Name });

    /// <summary>Каналы, появившиеся после создания «Default».</summary>
    public List<SocketGuildChannel> NewChannels(SocketGuild guild, GuildChannelNames g) =>
        g.Default is { } d ? Pool(guild).Where(c => !d.Channels.ContainsKey(c.Id)).ToList() : [];

    /// <summary>Добавить новые каналы в «Default» с их текущими названиями; уже сохранённые названия не меняются.</summary>
    public int AddNewChannels(SocketGuild guild)
    {
        var pool = Pool(guild);
        return store.Update(guild.Id, g => g.Default is { } d
            ? pool.Count(c => d.Channels.TryAdd(c.Id, new ChannelNameEntry { Name = c.Name }))
            : 0);
    }

    /// <summary>Что изменит пресет прямо сейчас. «Default» возвращает все названия: его переключатели — только заготовка для новых пресетов.</summary>
    public List<Change> Changes(SocketGuild guild, GuildChannelNames g, ChannelNamePreset preset)
    {
        var list = new List<Change>();
        foreach (var channel in Pool(guild))
        {
            if (!preset.Channels.TryGetValue(channel.Id, out var entry) || entry.Name is not { } name) continue;
            if (!preset.IsDefault && (!entry.On || preset.OffGroups.Contains(GroupOf(channel)))) continue;
            // Канал ещё ждёт переименования из прошлого раза — сравнивать надо с тем, что есть сейчас
            if (!IsNamed(g, channel, name)) list.Add(new Change(channel.Id, channel.Name, AsDiscordWrites(channel, name)));
        }
        return list;
    }

    /// <summary>Каналы, названия которых разошлись с активным пресетом (ждущие переименования не считаются).</summary>
    public int Differs(SocketGuild guild, GuildChannelNames g)
    {
        if (g.Find(g.ActiveId) is not { } active) return 0;
        var waiting = g.Queue.Select(q => q.ChannelId).ToHashSet();
        return Changes(guild, g, active).Count(c => !waiting.Contains(c.ChannelId));
    }

    private static bool IsNamed(GuildChannelNames g, SocketGuildChannel channel, string name)
    {
        var wanted = AsDiscordWrites(channel, name);
        return channel.Name == name || channel.Name == wanted ||
               g.Applied.TryGetValue(channel.Id, out var a) && a.Wanted == wanted && a.Got == channel.Name;
    }

    /// <summary>Применить пресет. Прошлая незаконченная очередь заменяется. Возвращает число каналов или null, если пресета нет.</summary>
    public int? Apply(SocketGuild guild, string presetId, bool auto = false)
    {
        var count = store.Update<int?>(guild.Id, g =>
        {
            if (g.Find(presetId) is not { } preset) return null;
            var changes = Changes(guild, g, preset);
            Start(guild, g, changes, preset.Name);
            g.SetActive(preset.Id);
            if (auto) g.AutoTargetId = preset.Id;
            return changes.Count;
        });
        Wake();
        return count;
    }

    /// <summary>Поставить смену в очередь: снапшот, запомнить прежние названия для «вернуть».</summary>
    private void Start(SocketGuild guild, GuildChannelNames g, List<Change> changes, string reason)
    {
        if (changes.Count > 0) TakeSnapshot(guild, g, reason);
        if (changes.Count > 0 || g.Queue.Count > 0)
        {
            // Вернуть надо и те каналы, до которых прошлая очередь успела дойти, а эта смена их не трогает
            var before = g.Queue.Count > 0 ? new Dictionary<ulong, string>(g.Previous) : [];
            foreach (var c in changes) before.TryAdd(c.ChannelId, c.From);
            if (g.Queue.Count == 0) g.PreviousActiveId = g.ActiveId;
            g.Previous = before;
        }
        Enqueue(g, changes);
    }

    /// <summary>Названия всех каналов сейчас. Такой же, как последний, не добавляется, чтобы копии не вытесняли полезные.</summary>
    private void TakeSnapshot(SocketGuild guild, GuildChannelNames g, string before)
    {
        var names = Pool(guild).ToDictionary(c => c.Id, c => c.Name);
        if (g.Snapshots.FirstOrDefault() is { } last && last.Names.Count == names.Count &&
            names.All(n => last.Names.TryGetValue(n.Key, out var old) && old == n.Value)) return;
        g.Snapshots.Insert(0, new ChannelNamesSnapshot { Before = before, ActiveId = g.ActiveId, Names = names });
        if (g.Snapshots.Count > ChannelNamesStore.MaxSnapshots) g.Snapshots.RemoveRange(ChannelNamesStore.MaxSnapshots, g.Snapshots.Count - ChannelNamesStore.MaxSnapshots);
    }

    /// <summary>Что изменит возврат к снапшоту. Каналы, которых в нём нет, не трогаются.</summary>
    public List<Change> Changes(SocketGuild guild, ChannelNamesSnapshot snapshot) => Pool(guild)
        .Where(c => snapshot.Names.TryGetValue(c.Id, out var name) && name != c.Name)
        .Select(c => new Change(c.Id, c.Name, snapshot.Names[c.Id])).ToList();

    /// <summary>Вернуть названия из снапшота. null — его уже нет.</summary>
    public int? Restore(SocketGuild guild, string snapshotId)
    {
        var count = store.Update<int?>(guild.Id, g =>
        {
            if (g.Snapshots.Find(s => s.Id == snapshotId) is not { } snapshot) return null;
            var changes = Changes(guild, snapshot);
            Start(guild, g, changes, "names put back");
            g.SetActive(g.Find(snapshot.ActiveId)?.Id);
            return changes.Count;
        });
        Wake();
        return count;
    }

    /// <summary>Вернуть названия, которые были до последнего применения.</summary>
    public int Undo(SocketGuild guild)
    {
        var pool = Pool(guild).ToDictionary(c => c.Id);
        var count = store.Update(guild.Id, g =>
        {
            var changes = g.Previous
                .Where(p => pool.TryGetValue(p.Key, out var c) && c.Name != p.Value)
                .Select(p => new Change(p.Key, pool[p.Key].Name, p.Value)).ToList();
            if (changes.Count > 0) TakeSnapshot(guild, g, "names put back");
            Enqueue(g, changes);
            g.SetActive(g.PreviousActiveId);
            g.PreviousActiveId = null;
            g.Previous = new();
            return changes.Count;
        });
        Wake();
        return count;
    }

    private static void Enqueue(GuildChannelNames g, List<Change> changes)
    {
        var waits = g.Queue.ToDictionary(q => q.ChannelId, q => q.NotBefore);
        g.Queue = changes.Select(c => new PendingRename { ChannelId = c.ChannelId, Name = c.To, NotBefore = waits.GetValueOrDefault(c.ChannelId) }).ToList();
        g.Failed = new();
    }

    /// <summary>Пресет, который должен стоять сегодня по датам.</summary>
    public ChannelNamePreset? ByDate(GuildChannelNames g) => g.Presets.Find(p => !p.IsDefault && p.IsOn(time.Today)) ?? g.Default;

    /// <summary>На что бот сам сменит названия прямо сейчас, если пресеты станут такими, как в g. null — ничего не изменится.</summary>
    public (ChannelNamePreset Preset, List<Change> Changes)? SwitchNow(SocketGuild guild, GuildChannelNames g) =>
        g.AutoSwitch && ByDate(g) is { } target && target.Id != g.AutoTargetId && Changes(guild, g, target) is { Count: > 0 } changes
            ? (target, changes) : null;

    /// <summary>Проверить даты сейчас, не дожидаясь следующей минуты.</summary>
    public void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { /* уже разбужен */ }
    }

    // ================= Фоновая работа =================

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                foreach (var guildId in store.Guilds())
                {
                    if (client.ConnectionState != ConnectionState.Connected || client.GetGuild(guildId) is not { } guild || !GuildCache.Loaded(guild)) continue;
                    try
                    {
                        SwitchByDate(guild);
                        await DrainAsync(guild, stoppingToken);
                    }
                    catch (Exception e) when (e is not OperationCanceledException) { logger.LogWarning(e, "Channel names on {Guild} failed", guildId); }
                }
                await _wake.WaitAsync(TimeSpan.FromSeconds(20), stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // остановка
        }
    }

    private void SwitchByDate(SocketGuild guild)
    {
        var g = store.Get(guild.Id);
        if (!g.AutoSwitch || ByDate(g) is not { } target || target.Id == g.AutoTargetId) return;
        if (!SafetyValve.Allow(guild.Id, "channel-names", 6, TimeSpan.FromHours(24), "switching channel names by date")) return;
        if (Apply(guild, target.Id, auto: true) is { } count)
            audit.FromSystem(guild.Id, "channelnames", "Switched channel names by date", $"preset: {target.Name} · channels: {count}");
    }

    /// <summary>Переименовать всё, чему подошло время; остальное остаётся в очереди.</summary>
    private async Task DrainAsync(SocketGuild guild, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            // Очередь могли заменить, пока шло прошлое переименование, поэтому каждый раз читается заново
            if (store.Get(guild.Id).Queue.Find(q => q.NotBefore <= now) is not { } next) return;
            if (NextSlot(next.ChannelId) is { } slot && slot > now) { Postpone(guild.Id, next, slot); continue; }
            await RenameAsync(guild, next, token);
        }
    }

    private async Task RenameAsync(SocketGuild guild, PendingRename next, CancellationToken token)
    {
        // Нет в кеше ≠ удалён: пробуем позже
        if (guild.GetChannel(next.ChannelId) is not { } channel) { Retry(guild.Id, next, "The channel wasn't found."); return; }
        // С момента постановки в очередь канал мог стать каналом бота (например, «Create room»)
        if (Pool(guild).All(c => c.Id != channel.Id) || channel.Name == next.Name) { Finish(guild.Id, next); return; }

        double? wait = null;
        var options = new RequestOptions
        {
            CancelToken = token,
            AuditLogReason = "Channel names preset",
            // Не ждать лимит внутри запроса (до 10 минут) — остальные каналы переименуются сразу
            RetryMode = RetryMode.RetryTimeouts | RetryMode.Retry502,
            RatelimitCallback = info => { if (info.RetryAfter is { } s) wait = Math.Max(wait ?? 0, s); return Task.CompletedTask; }
        };
        var before = channel.Name;
        try
        {
            await channel.ModifyAsync(c => c.Name = next.Name, options);
        }
        catch (Exception e) when (e is Discord.Net.RateLimitedException || e is Discord.Net.HttpException { HttpCode: System.Net.HttpStatusCode.TooManyRequests })
        {
            Postpone(guild.Id, next, DateTimeOffset.UtcNow + (wait is { } s and > 0 ? TimeSpan.FromSeconds(Math.Min(s, 3600) + 1) : Window));
            return;
        }
        catch (Discord.Net.HttpException e) when (e.HttpCode is System.Net.HttpStatusCode.Forbidden)
        {
            Finish(guild.Id, next, error: "The bot needs Manage Channels here.");
            return;
        }
        catch (Discord.Net.HttpException e) when (e.DiscordCode is DiscordErrorCode.UnknownChannel)
        {
            Finish(guild.Id, next, error: "The channel was deleted.");
            return;
        }
        catch (Discord.Net.HttpException e) when (e.HttpCode is System.Net.HttpStatusCode.BadRequest)
        {
            Finish(guild.Id, next, error: $"Discord didn't accept the name: {e.Reason ?? "bad request"}");
            return;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Couldn't rename channel {Channel}", next.ChannelId);
            Retry(guild.Id, next, "Discord didn't answer.");
            return;
        }

        var hits = _recent.GetOrAdd(channel.Id, _ => []);
        lock (hits) hits.Add(DateTimeOffset.UtcNow);
        // Новое имя приходит событием; Discord мог записать его чуть иначе
        for (var i = 0; i < 20 && guild.GetChannel(channel.Id)?.Name == before; i++) await Task.Delay(100, token);
        Finish(guild.Id, next, got: guild.GetChannel(channel.Id)?.Name is { } name && name != before ? name : next.Name);
    }

    /// <summary>Когда канал снова можно переименовать (null — уже можно).</summary>
    private DateTimeOffset? NextSlot(ulong channelId)
    {
        if (!_recent.TryGetValue(channelId, out var hits)) return null;
        lock (hits)
        {
            hits.RemoveAll(t => DateTimeOffset.UtcNow - t > Window);
            return hits.Count < RenamesPerWindow ? null : hits[^RenamesPerWindow] + Window + TimeSpan.FromSeconds(1);
        }
    }

    private void Postpone(ulong guildId, PendingRename item, DateTimeOffset until) => Edit(guildId, item, q => q.NotBefore = until);

    private void Retry(ulong guildId, PendingRename item, string error)
    {
        if (item.Errors + 1 >= MaxErrors) { Finish(guildId, item, error: error); return; }
        Edit(guildId, item, q => { q.Errors++; q.NotBefore = DateTimeOffset.UtcNow.AddMinutes(q.Errors); });
    }

    private void Finish(ulong guildId, PendingRename item, string? got = null, string? error = null) => store.Update(guildId, g =>
    {
        if (got is not null) g.Applied[item.ChannelId] = new AppliedName { Wanted = item.Name, Got = got };
        if (Same(g, item) is not { } q) return false;   // очередь уже заменили
        g.Queue.Remove(q);
        if (error is not null) g.Failed[item.ChannelId] = error;
        return true;
    });

    private void Edit(ulong guildId, PendingRename item, Action<PendingRename> change) => store.Update(guildId, g =>
    {
        if (Same(g, item) is { } q) change(q);
        return true;
    });

    private static PendingRename? Same(GuildChannelNames g, PendingRename item) => g.Queue.Find(q => q.ChannelId == item.ChannelId && q.Name == item.Name);
}
