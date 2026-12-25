using Discord.WebSocket;
using LfgBot.Models;
using LfgBot.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace LfgBot.Web;

/// <summary>Панели подпроектов: отдельные сообщения с кнопками тикет-систем одного проекта.</summary>
public static partial class PanelApi
{
    public sealed record TicketPanelBody(string? Title, string? Text, string? Color, string? ProjectKey, List<string>? TicketKeys,
        Dictionary<string, PanelButtonsBody>? Buttons = null, bool? Sticky = null);
    /// <summary>Кнопки подтикетов одного подпроекта, изменённые в окне панели.</summary>
    public sealed record PanelButtonsBody(List<RecipientBody>? Recipients, bool OnPanel);

    private static object TicketPanelDto(SocketGuild? guild, TicketPanel p) => new
    {
        id = p.Id, title = p.Title, text = p.Text, color = p.Color, projectKey = p.ProjectKey, ticketKeys = p.TicketKeys, sticky = p.Sticky,
        channelId = p.ChannelId?.ToString(),
        channel = p.ChannelId is { } c ? guild?.GetTextChannel(c)?.Name : null,
        jumpUrl = p.ChannelId is { } ch && p.MessageId is { } m ? $"https://discord.com/channels/{p.GuildId}/{ch}/{m}" : null
    };

    private static void MapTicketPanels(RouteGroupBuilder g)
    {
        g.MapGet("/panels", (ulong guildId, DiscordSocketClient client, TicketStore tickets,
            [FromServices] TicketPanelStore panels, [FromServices] LfgProjectStore lfgProjects) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            return Results.Ok(new
            {
                panels = panels.Get(guildId).Select(p => TicketPanelDto(guild, p)),
                types = tickets.GetProjects(guildId).Select(p => new { key = p.Key, name = p.Name, groupProjectKey = p.GroupProjectKey, parentKey = p.ParentKey,
                    recipients = p.Recipients.Select(r => RecipientDto(guild, r)), recipientsOnPanel = p.RecipientsOnPanel,
                    // Кнопки подтикетов, если они стоят на панели вместо одной кнопки проекта
                    buttons = p.RecipientsOnPanel ? p.Recipients.Select(r => new { name = r.Name, emoji = r.Emoji, color = r.Color ?? "Blurple" }) : [] }),
                // Основные тикет-проекты — панель подпроектов собирается для одного из них
                groups = tickets.GetProjects(guildId).Where(p => p.ParentKey is null).Select(p => new { key = p.Key, name = p.Name })
            });
        });

        g.MapPost("/panels", (ulong guildId, TicketPanelBody body, DiscordSocketClient client, [FromServices] TicketPanelStore panels) =>
        {
            var panel = new TicketPanel
            {
                GuildId = guildId,
                Title = string.IsNullOrWhiteSpace(body.Title) ? "Tickets" : Tx.Clip(body.Title.Trim(), 256),
                ProjectKey = string.IsNullOrWhiteSpace(body.ProjectKey) ? null : body.ProjectKey
            };
            if (panels.Save(panel) is { } error) return Error(error);
            return Results.Ok(TicketPanelDto(client.GetGuild(guildId), panel));
        });

        g.MapPut("/panels/{id}", async (ulong guildId, string id, TicketPanelBody body, DiscordSocketClient client, TicketStore tickets,
            TicketMessageService ticketMessages, TicketService ticketService, [FromServices] TicketPanelStore panels, [FromServices] TicketPanelService service) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            if (panels.Find(id) is not { } panel || panel.GuildId != guildId) return Error("This panel no longer exists.");
            var existing = tickets.GetProjects(guildId).Select(p => p.Key).ToHashSet();
            var keys = (body.TicketKeys ?? []).Where(existing.Contains).Distinct().ToList();
            if (keys.Count > TicketPanel.MaxTypes) return Error($"Up to {TicketPanel.MaxTypes} ticket types per panel (Discord: 25 buttons per message).");
            if (body.Text is { Length: > 4096 }) return Error("The text is limited to 4096 characters.");
            // Кнопки подтикетов из этого же окна: сначала проверить всё, потом сохранять
            var changed = new List<TicketProject>();
            foreach (var (key, edit) in body.Buttons ?? [])
            {
                if (tickets.FindProject(guildId, key) is not { } type) continue;
                var (recipients, buttonError) = ParseRecipients(guild, type, edit.Recipients ?? []);
                if (recipients is null) return Error($"{type.Name}: {buttonError}");
                if (CheckHidden(guild, type, new TicketProject
                    {
                        StaffRoleIds = type.StaffRoleIds, StaffUserIds = type.StaffUserIds, Recipients = recipients, ViewerRoleIds = type.ViewerRoleIds,
                        ViewerUserIds = type.ViewerUserIds, HiddenRoleIds = type.HiddenRoleIds, HiddenUserIds = type.HiddenUserIds
                    }) is { } hiddenError) return Error($"{type.Name}: {hiddenError}");
                changed.Add(new TicketProject { Key = key, Name = type.Name, Recipients = recipients, RecipientsOnPanel = edit.OnPanel });
            }
            if ((service.CheckSize(guildId, panel.Title, keys, [.. changed]) ?? service.CheckPanels(guildId, [.. changed], id)) is { } tooMany)
                return Error(tooMany);
            panel.Title = string.IsNullOrWhiteSpace(body.Title) ? panel.Title : Tx.Clip(body.Title.Trim(), 256);
            panel.Text = string.IsNullOrWhiteSpace(body.Text) ? null : body.Text.Trim();
            panel.Color = string.IsNullOrWhiteSpace(body.Color) ? null : body.Color.Trim();
            panel.ProjectKey = string.IsNullOrWhiteSpace(body.ProjectKey) ? null : body.ProjectKey;
            panel.TicketKeys = keys;
            panel.Sticky = body.Sticky ?? panel.Sticky;
            if (panels.Save(panel) is { } error) return Error(error);
            var othersToo = false;
            foreach (var c in changed)
            {
                var type = tickets.FindProject(guildId, c.Key)!;
                othersToo |= PanelLook(type) != PanelLook(c);
                var textChanged = ButtonTextsChanged(type, c.Recipients);
                var lookBefore = TicketLook(type);
                tickets.UpdateProject(guildId, c.Key, p => { p.Recipients = c.Recipients; p.RecipientsOnPanel = c.RecipientsOnPanel; });
                if (lookBefore != TicketLook(tickets.FindProject(guildId, c.Key)!)) ticketService.ApplySettings(guild, c.Key);
                else if (textChanged) await ticketMessages.RefreshProjectAsync(guildId, c.Key);
            }
            // Уже опубликована — сообщение обновится на месте; кнопки подпроекта могут стоять и на других панелях
            if (othersToo) await service.RefreshAllAsync(guildId);
            else await service.RefreshAsync(panel);
            return Results.Ok(TicketPanelDto(client.GetGuild(guildId), panels.Find(id)!));
        });

        // Sticky: держать панель внизу канала (бот публикует её заново после новых сообщений)
        g.MapPut("/panels/{id}/sticky", (ulong guildId, string id, StickyBody body, [FromServices] TicketPanelStore panels) =>
            panels.Find(id) is { } p && p.GuildId == guildId && panels.SetSticky(id, body.Sticky) ? Results.Ok() : Error("This panel no longer exists."));

        g.MapPost("/panels/{id}/post", async (ulong guildId, string id, ChannelBody body,
            [FromServices] TicketPanelStore panels, [FromServices] TicketPanelService service) =>
        {
            if (panels.Find(id) is not { } panel || panel.GuildId != guildId) return Error("This panel no longer exists.");
            if (ParseId(body.ChannelId) is not { } channelId) return Error("Choose a channel.");
            if (await service.PostAsync(panel, channelId) is { } error) return Error(error);
            return Results.Ok(new { ok = true });
        });

        g.MapDelete("/panels/{id}", async (ulong guildId, string id, [FromServices] TicketPanelStore panels, [FromServices] TicketPanelService service) =>
        {
            if (panels.Find(id) is not { } panel || panel.GuildId != guildId) return Error("This panel no longer exists.");
            if (panel.ChannelId is { } c && panel.MessageId is { } m) await service.DeleteAsync(guildId, c, m);
            panels.Delete(id);
            return Results.Ok(new { ok = true });
        });
    }
}
