using System.Globalization;
using Discord.WebSocket;
using LfgBot.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace LfgBot.Web;

/// <summary>Пресеты названий каналов: наборы, применение, возврат прежних названий и смена по датам.</summary>
public static partial class PanelApi
{
    public sealed record ChannelNamesNewBody(string? Name, string? Start);
    public sealed record ChannelNameBody(string? Name, bool On = true);
    public sealed record ChannelNamesPresetBody(string? Name, bool Scheduled, string? From, string? To, List<string>? OffGroups,
        Dictionary<string, ChannelNameBody>? Channels);
    public sealed record ChannelNamesAutoBody(bool On);

    private const int MaxPresetName = 40;

    private static void MapChannelNames(RouteGroupBuilder g)
    {
        g.MapGet("/", (ulong guildId, DiscordSocketClient client, [FromServices] ChannelNamesStore store, [FromServices] ChannelNamesService service,
            [FromServices] TimeService time) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            if (!GuildCache.Loaded(guild)) return Error("The bot is still connecting to Discord. Try again in a minute.");
            service.EnsureDefault(guild);
            var data = store.Get(guildId);
            var known = data.Default?.Channels ?? new();
            var pool = service.Pool(guild);
            var groups = pool.Where(c => known.ContainsKey(c.Id)).GroupBy(ChannelNamesService.GroupOf)
                .Select(x => (Id: x.Key, Category: guild.GetCategoryChannel(x.Key), Channels: x.ToList()))
                .OrderBy(x => x.Category?.Position ?? -1)
                .Select(x => new
                {
                    id = x.Id.ToString(),
                    name = x.Category?.Name,
                    // Сама категория — первой, дальше как в Discord: сначала текстовые, потом голосовые
                    channels = x.Channels.OrderBy(c => c is SocketCategoryChannel ? 0 : ChannelNamesService.IsVoice(c) ? 2 : 1).ThenBy(c => c.Position).Select(c => new
                    {
                        id = c.Id.ToString(),
                        name = c.Name,
                        kind = c is SocketCategoryChannel ? "category" : ChannelNamesService.IsVoice(c) ? "voice" : "text",
                        canRename = ChannelNamesService.CanRename(c)
                    })
                });
            string NameOf(ulong id) => guild.GetChannel(id)?.Name ?? id.ToString();
            return Results.Ok(new
            {
                groups,
                presets = data.Presets.Select(p => new
                {
                    id = p.Id, name = p.Name, isDefault = p.IsDefault, scheduled = p.Scheduled, from = p.From, to = p.To,
                    offGroups = p.OffGroups.Select(x => x.ToString()),
                    channels = p.Channels.ToDictionary(x => x.Key.ToString(), x => new { name = x.Value.Name, on = x.Value.On })
                }),
                activeId = data.ActiveId,
                activeSince = data.ActiveSince?.ToUnixTimeMilliseconds(),
                differs = service.Differs(guild, data),
                autoSwitch = data.AutoSwitch,
                byDateId = service.ByDate(data)?.Id,
                zone = time.ZoneName,
                queue = data.Queue.Select(q => new
                {
                    name = NameOf(q.ChannelId), to = q.Name,
                    at = q.NotBefore > DateTimeOffset.UtcNow ? q.NotBefore.ToUnixTimeMilliseconds() : (long?)null
                }),
                failed = data.Failed.Select(f => new { name = NameOf(f.Key), error = f.Value }),
                undo = data.Previous.Count(p => guild.GetChannel(p.Key) is { } c && c.Name != p.Value),
                snapshots = data.Snapshots.Select(s => new { id = s.Id, at = s.At.ToUnixTimeMilliseconds(), before = s.Before, channels = s.Names.Count }),
                newChannels = service.NewChannels(guild, data).Select(c => c.Name)
            });
        });

        g.MapPost("/presets", (ulong guildId, ChannelNamesNewBody body, DiscordSocketClient client, [FromServices] ChannelNamesStore store,
            [FromServices] ChannelNamesService service) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            var name = (body.Name ?? "").Trim();
            var preset = new ChannelNamePreset { Name = name };
            if (body.Start == "current") preset.Channels = service.CurrentNames(guild);
            return store.Update(guildId, d =>
            {
                if (d.Default is null) return Error("Open the page again: the Default preset isn't ready yet.");
                if (NameError(d, name, null) is { } error) return Error(error);
                if (d.Presets.Count >= ChannelNamesStore.MaxPresets) return Error($"No more than {ChannelNamesStore.MaxPresets} presets.");
                if (d.Find(body.Start) is { } source)
                {
                    preset.Channels = source.Channels.ToDictionary(x => x.Key, x => new ChannelNameEntry { Name = x.Value.Name, On = x.Value.On });
                    preset.OffGroups = [.. source.OffGroups];
                }
                else
                {
                    // Что включено в новом пресете, решают переключатели «Default»
                    foreach (var (id, usual) in d.Default.Channels)
                    {
                        if (preset.Channels.TryGetValue(id, out var entry)) entry.On = usual.On;
                        else if (body.Start != "current") preset.Channels[id] = new ChannelNameEntry { On = usual.On };
                    }
                    preset.OffGroups = [.. d.Default.OffGroups];
                }
                d.Presets.Add(preset);
                return Results.Ok(new { id = preset.Id });
            });
        });

        g.MapPut("/presets/{presetId}", (ulong guildId, string presetId, ChannelNamesPresetBody body, DiscordSocketClient client,
            [FromServices] ChannelNamesStore store, [FromServices] ChannelNamesService service, bool confirm = false) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            var allowed = service.Pool(guild).Select(c => c.Id).ToHashSet();
            var names = new Dictionary<ulong, ChannelNameEntry>();
            foreach (var (key, entry) in body.Channels ?? new())
            {
                if (ParseId(key) is not { } id || !allowed.Contains(id)) continue;
                var text = entry.Name?.Trim();
                if (text is { Length: > MaxNameLength }) return Error($"A channel name is limited to {MaxNameLength} characters: “{text[..30]}…”");
                names[id] = new ChannelNameEntry { Name = string.IsNullOrEmpty(text) ? null : text, On = entry.On };
            }
            string? from = null, to = null;
            if (body.Scheduled)
            {
                (from, to) = (YearDay(body.From), YearDay(body.To));
                if (from is null || to is null) return Error("Choose the first and the last day of the period.");
            }
            return ChangePresets(guild, store, service, confirm, d =>
            {
                if (d.Find(presetId) is not { } p) return Error("Preset not found.");
                var name = p.IsDefault ? p.Name : (body.Name ?? "").Trim();
                if (NameError(d, name, p) is { } error) return Error(error);
                if (body.Scheduled && !p.IsDefault)
                {
                    var probe = new ChannelNamePreset { Scheduled = true, From = from, To = to };
                    // Високосный год — чтобы проверить и 29 февраля
                    var days = Enumerable.Range(0, 366).Select(new DateOnly(2028, 1, 1).AddDays).Where(probe.IsOn).ToList();
                    if (d.Presets.Find(x => x != p && days.Any(x.IsOn)) is { } other) return Error($"These dates overlap with “{other.Name}”.");
                }
                p.Name = name;
                if (!p.IsDefault) (p.Scheduled, p.From, p.To) = (body.Scheduled, from ?? p.From, to ?? p.To);
                p.OffGroups = (body.OffGroups ?? []).Select(x => x == "0" ? 0UL : ParseId(x) ?? ulong.MaxValue).Where(x => x != ulong.MaxValue).ToHashSet();
                // Каналы, которых сейчас не видно, остаются в пресете как были
                foreach (var (id, entry) in names) p.Channels[id] = entry;
                return null;
            });
        });

        g.MapDelete("/presets/{presetId}", (ulong guildId, string presetId, DiscordSocketClient client, [FromServices] ChannelNamesStore store,
            [FromServices] ChannelNamesService service, bool confirm = false) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            return ChangePresets(guild, store, service, confirm, d =>
            {
                if (d.Find(presetId) is not { } p) return Error("Preset not found.");
                if (p.IsDefault) return Error("The Default preset can't be deleted.");
                d.Presets.Remove(p);
                if (d.ActiveId == p.Id) d.SetActive(null);
                if (d.PreviousActiveId == p.Id) d.PreviousActiveId = null;
                return null;
            });
        });

        g.MapGet("/presets/{presetId}/preview", (ulong guildId, string presetId, DiscordSocketClient client, [FromServices] ChannelNamesStore store,
            [FromServices] ChannelNamesService service) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            var data = store.Get(guildId);
            if (data.Find(presetId) is not { } p) return Error("Preset not found.");
            return Results.Ok(ChangesDto(guild, service.Changes(guild, data, p)));
        });

        g.MapPost("/presets/{presetId}/apply", (ulong guildId, string presetId, DiscordSocketClient client, [FromServices] ChannelNamesService service) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            if (!GuildCache.Loaded(guild)) return Error("The bot is still connecting to Discord. Try again in a minute.");
            return service.Apply(guild, presetId) is { } count ? Results.Ok(new { count }) : Error("Preset not found.");
        });

        g.MapGet("/snapshots/{snapshotId}/preview", (ulong guildId, string snapshotId, DiscordSocketClient client, [FromServices] ChannelNamesStore store,
            [FromServices] ChannelNamesService service) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            return store.Get(guildId).Snapshots.Find(s => s.Id == snapshotId) is { } snapshot
                ? Results.Ok(ChangesDto(guild, service.Changes(guild, snapshot)))
                : Error("This snapshot is no longer kept.");
        });

        g.MapPost("/snapshots/{snapshotId}/restore", (ulong guildId, string snapshotId, DiscordSocketClient client, [FromServices] ChannelNamesService service) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            if (!GuildCache.Loaded(guild)) return Error("The bot is still connecting to Discord. Try again in a minute.");
            return service.Restore(guild, snapshotId) is { } count ? Results.Ok(new { count }) : Error("This snapshot is no longer kept.");
        });

        g.MapPost("/undo", (ulong guildId, DiscordSocketClient client, [FromServices] ChannelNamesService service) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            if (!GuildCache.Loaded(guild)) return Error("The bot is still connecting to Discord. Try again in a minute.");
            return Results.Ok(new { count = service.Undo(guild) });
        });

        g.MapPost("/new-channels", (ulong guildId, DiscordSocketClient client, [FromServices] ChannelNamesService service) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            if (!GuildCache.Loaded(guild)) return Error("The bot is still connecting to Discord. Try again in a minute.");
            return Results.Ok(new { count = service.AddNewChannels(guild) });
        });

        g.MapPut("/auto", (ulong guildId, ChannelNamesAutoBody body, [FromServices] ChannelNamesStore store, [FromServices] ChannelNamesService service) =>
        {
            store.Update(guildId, d =>
            {
                d.AutoSwitch = body.On;
                d.AutoTargetId = null;   // после включения пресет по дате применяется сразу
                return true;
            });
            service.Wake();
            return Results.Ok();
        });
    }

    /// <summary>
    /// Правка пресетов. Если из-за неё бот тут же сменил бы названия по датам, без confirm ничего не сохраняется:
    /// ответ 409 со списком «было и станет», чтобы человек сначала согласился. change возвращает ошибку или null.
    /// </summary>
    private static IResult ChangePresets(SocketGuild guild, ChannelNamesStore store, ChannelNamesService service, bool confirm, Func<GuildChannelNames, IResult?> change)
    {
        if (!confirm)
        {
            var probe = store.Get(guild.Id);
            if (change(probe) is { } error) return error;
            if (service.SwitchNow(guild, probe) is { } now)
                return Results.Json(new { error = $"This would switch channel names to “{now.Preset.Name}” right away. Reload the page and confirm it.",
                    preset = now.Preset.Name, changes = ChangesDto(guild, now.Changes) }, statusCode: StatusCodes.Status409Conflict);
        }
        var saved = store.Update(guild.Id, d => change(d) ?? Results.Ok());
        service.Wake();
        return saved;
    }

    private static object ChangesDto(SocketGuild guild, List<ChannelNamesService.Change> changes) => changes.Select(c => new
    {
        from = c.From, to = c.To,
        canRename = guild.GetChannel(c.ChannelId) is { } channel && ChannelNamesService.CanRename(channel)
    }).ToList();

    private static string? NameError(GuildChannelNames d, string name, ChannelNamePreset? self) =>
        name.Length is 0 or > MaxPresetName ? $"The preset name must be 1–{MaxPresetName} characters."
        : d.Presets.Any(p => p != self && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ? "There is already a preset with this name."
        : null;

    /// <summary>«MM-dd», существующий день (29 февраля допускается).</summary>
    private static string? YearDay(string? value) =>
        DateOnly.TryParseExact($"2028-{value}", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.ToString("MM-dd", CultureInfo.InvariantCulture) : null;
}
