using Discord;
using Discord.WebSocket;
using LfgBot.Models;
using Microsoft.Extensions.Logging;

namespace LfgBot.Services;

/// <summary>Рендер и публикация панелей подпроектов (кнопка на каждую тикет-систему).</summary>
public sealed class TicketPanelService(DiscordSocketClient client, TicketPanelStore panels, TicketStore tickets, AuditLog audit, ILogger<TicketPanelService> logger)
{
    /// <summary>Тикет-системы панели в её порядке (удалённые пропускаются).</summary>
    public IReadOnlyList<TicketProject> TypesOf(TicketPanel panel)
    {
        var all = tickets.GetProjects(panel.GuildId);
        return panel.TicketKeys.Select(k => all.FirstOrDefault(p => p.Key == k)).OfType<TicketProject>().Take(TicketPanel.MaxTypes).ToList();
    }

    public (Embed Embed, MessageComponent Components) Render(TicketPanel panel)
    {
        var embed = new EmbedBuilder()
            .WithTitle(Tx.Clip(panel.Title, 256))
            .WithColor(Tx.ParseColor(panel.Color) ?? Tx.Color(panel.GuildId, "color.roles.panel"));
        if (!string.IsNullOrWhiteSpace(panel.Text)) embed.WithDescription(Tx.Clip(panel.Text, 4096));
        var comps = new ComponentBuilder();
        var buttons = TypesOf(panel).SelectMany(ButtonsOf).Take(TicketPanel.MaxTypes).ToList();
        for (var i = 0; i < buttons.Count; i++) comps.WithButton(buttons[i], row: i / 5);
        return (embed.Build(), comps.Build());
    }

    /// <summary>Кнопки тикет-системы на панели: одна своя или сразу кнопки её подтикетов (RecipientsOnPanel).</summary>
    private static IEnumerable<ButtonBuilder> ButtonsOf(TicketProject p) => p.RecipientsOnPanel && p.Recipients.Count > 0
        ? p.Recipients.Select(r => TicketRenderer.RecipientButton(p, r, "ticket:opento"))
        : [new ButtonBuilder(Tx.Clip(p.Name, 80), $"ticket:open:{p.Key}", ButtonStyle.Primary, emote: new Emoji("🎫"))];

    /// <summary>
    /// Поместятся ли кнопки панели с такими тикет-системами (лимит Discord — 25). changed — ещё не сохранённые версии некоторых из них.
    /// null — да, иначе текст ошибки.
    /// </summary>
    public string? CheckSize(ulong guildId, string title, IEnumerable<string> keys, params TicketProject[] changed)
    {
        var all = tickets.GetProjects(guildId);
        var count = keys.Select(k => changed.FirstOrDefault(p => p.Key == k) ?? all.FirstOrDefault(p => p.Key == k)).OfType<TicketProject>()
            .Sum(p => p.RecipientsOnPanel && p.Recipients.Count > 0 ? p.Recipients.Count : 1);
        return count <= TicketPanel.MaxTypes ? null
            : $"Panel \"{title}\" would have {count} buttons, Discord allows {TicketPanel.MaxTypes} per message.";
    }

    /// <summary>То же для всех панелей, где есть изменённые тикет-системы (exceptId — панель, которую проверяют отдельно).</summary>
    public string? CheckPanels(ulong guildId, TicketProject[] changed, string? exceptId = null) => panels.Get(guildId)
        .Where(p => p.Id != exceptId && p.TicketKeys.Any(k => changed.Any(c => c.Key == k)))
        .Select(p => CheckSize(guildId, p.Title, p.TicketKeys, changed)).FirstOrDefault(e => e is not null);

    /// <summary>Опубликовать панель в канал (старое сообщение удаляется). null — успех, иначе текст ошибки.</summary>
    public async Task<string?> PostAsync(TicketPanel panel, ulong channelId)
    {
        if (client.GetGuild(panel.GuildId)?.GetTextChannel(channelId) is not { } channel) return "Channel not found.";
        if (TypesOf(panel).Count == 0) return "Add at least one ticket type to the panel first.";
        var (embed, comps) = Render(panel);
        IUserMessage message;
        try { message = await channel.SendMessageAsync(embed: embed, components: comps); }
        catch (Discord.Net.HttpException) { return "I can't post there. Give the bot View Channel, Send Messages and Embed Links in that channel."; }

        var (oldChannel, oldMessage) = (panel.ChannelId, panel.MessageId);
        panels.SetPosted(panel.Id, channel.Id, message.Id);
        if (oldChannel is { } oc && oldMessage is { } om && om != message.Id) await DeleteAsync(panel.GuildId, oc, om);
        return null;
    }

    /// <summary>Перерисовать уже опубликованную панель (после правки). Сообщение удалено — панель считается неопубликованной.</summary>
    public async Task RefreshAsync(TicketPanel panel)
    {
        if (panel.ChannelId is not { } channelId || panel.MessageId is not { } messageId) return;
        // Not in the cache (bot still connecting) — keep it as posted; only a deleted message un-posts the panel
        if (client.GetGuild(panel.GuildId)?.GetTextChannel(channelId) is not { } channel) return;
        if (await channel.GetMessageAsync(messageId) is not IUserMessage message)
        {
            // Sticky-панель успели опубликовать заново, пока шла правка: старого сообщения нет, но панель на месте
            if (panels.Find(panel.Id)?.MessageId != messageId) return;
            if (!SafetyValve.Allow(panel.GuildId, "forget-panel", 3, TimeSpan.FromHours(1), "forgetting posted panels whose messages Discord reports as gone")) return;
            panels.SetPosted(panel.Id, null, null);
            audit.FromSystem(panel.GuildId, "tickets", "Ticket panel marked as not posted — its message was deleted in Discord", $"{panel.Title} · #{channel.Name}");
            return;
        }
        var (embed, comps) = Render(panel);
        try { await message.ModifyAsync(m => { m.Embeds = new[] { embed }; m.Components = comps; }); }
        catch (Discord.Net.HttpException ex) { logger.LogWarning(ex, "Ticket panel {Panel}: refresh failed", panel.Id); }
    }

    /// <summary>Перерисовать все опубликованные панели сервера (например, после переименования тикет-системы).</summary>
    public async Task RefreshAllAsync(ulong guildId)
    {
        foreach (var p in panels.Get(guildId).Where(p => p.MessageId is not null)) await RefreshAsync(p);
    }

    public async Task DeleteAsync(ulong guildId, ulong channelId, ulong messageId)
    {
        try
        {
            if (client.GetGuild(guildId)?.GetTextChannel(channelId) is { } ch) await ch.DeleteMessageAsync(messageId);
        }
        catch (Discord.Net.HttpException) { /* уже удалено */ }
    }
}
