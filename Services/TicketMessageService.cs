using Discord;
using Discord.WebSocket;
using LfgBot.Models;
using Microsoft.Extensions.Logging;

namespace LfgBot.Services;

/// <summary>Отправляет и перерисовывает сообщения открытых тикетов (например, после смены своего текста проекта).</summary>
public sealed class TicketMessageService(DiscordSocketClient client, TicketStore store, ILogger<TicketMessageService> logger)
{
    /// <summary>Скольких последних сообщений канала хватает, чтобы найти сообщение тикета.</summary>
    private const int SearchLimit = 100;

    /// <summary>Отправляет в канал тикета сообщение с кнопками и пингом заявителя и ревьюверов кнопки подтикета (без неё — всего руководства). Наблюдатели и исключения не пингуются.</summary>
    public async Task PostAsync(ITextChannel channel, Ticket ticket, TicketProject project)
    {
        var (embeds, comps) = TicketRenderer.TicketMessage(ticket, project);
        var (roles, staff) = ReviewersOf(ticket, project);
        string? pings = Tx.Get(ticket.GuildId, "ticket.msg.pings", ("applicant", $"<@{ticket.UserId}>"),
            ("leadership", string.Join(" ", roles.Select(r => $"<@&{r}>").Concat(staff.Select(u => $"<@{u}>")))));
        if (string.IsNullOrWhiteSpace(pings)) pings = null;
        var message = await channel.SendMessageAsync(pings, embeds: embeds, components: comps,
            allowedMentions: new AllowedMentions { UserIds = [ticket.UserId, .. staff], RoleIds = roles });
        store.UpdateTicket(ticket.Id, t => t.MessageId = message.Id);
    }

    /// <summary>Кого пинговать как ревьюверов: роли и люди кнопки подтикета (без неё — руководство), без исключённых и самого заявителя.</summary>
    private (List<ulong> Roles, List<ulong> Users) ReviewersOf(Ticket ticket, TicketProject project)
    {
        var guild = client.GetGuild(ticket.GuildId);
        var r = TicketAccess.Current(project, ticket.Recipient);
        // Заявитель может сам быть в руководстве: Discord отклоняет сообщение, если id в allowedMentions повторяется
        var users = (r?.UserIds ?? project.StaffUserIds).Where(u => u != ticket.UserId &&
            !TicketAccess.IsHidden(project, r, u, guild?.GetUser(u)?.Roles.Select(x => x.Id) ?? [])).Distinct().ToList();
        return ((r?.RoleIds ?? project.StaffRoleIds).Except(TicketAccess.HiddenRoles(project, r)).ToList(), users);
    }

    /// <summary>Позвать ревьюверов ещё раз. false — звать некого.</summary>
    public async Task<bool> PingReviewersAsync(IMessageChannel channel, Ticket ticket, TicketProject project, ulong byId)
    {
        var (roles, users) = ReviewersOf(ticket, project);
        // Тикет уже взяли в работу — зовём того, кто его разбирает
        if (ticket.ClaimedBy is { } claimed && claimed != byId) (roles, users) = ([], [claimed]);
        if (roles.Count + users.Count == 0) return false;
        await channel.SendMessageAsync(Tx.Get(ticket.GuildId, "ticket.pingMsg", ("by", $"<@{byId}>"),
                ("reviewers", string.Join(" ", roles.Select(r => $"<@&{r}>").Concat(users.Select(u => $"<@{u}>"))))),
            allowedMentions: new AllowedMentions { UserIds = users, RoleIds = roles });
        return true;
    }

    /// <summary>Тикет без сообщения с кнопками (не отправилось при создании): найти его в канале, а если нет — отправить.</summary>
    public async Task RepairAsync(SocketGuild guild, Ticket ticket)
    {
        // Совсем свежий тикет ещё может создаваться
        if (ticket.MessageId is not null || DateTimeOffset.UtcNow - ticket.CreatedAt < TimeSpan.FromMinutes(10)) return;
        if (store.FindProject(guild.Id, ticket.ProjectKey) is not { } project) return;
        if (guild.GetTextChannel(ticket.TextChannelId) is not { } channel) return;

        var (found, complete) = await FindTicketMessageAsync(channel, ticket);
        if (found is not null)
        {
            store.UpdateTicket(ticket.Id, t => t.MessageId = found.Id);
            return;
        }
        if (!complete) return; // длинная переписка: сообщение может быть выше — не дублируем
        if (!SafetyValve.Allow(guild.Id, "ticket-message", 5, TimeSpan.FromHours(1), "posting missing ticket messages")) return;
        await PostAsync(channel, ticket, project);
        logger.LogInformation("Posted the missing message of ticket {TicketId}", ticket.Id);
    }

    /// <summary>Обновляет все открытые тикеты проекта. Возвращает (обновлено, всего).</summary>
    public async Task<(int Updated, int Total)> RefreshProjectAsync(ulong guildId, string projectKey)
    {
        var project = store.FindProject(guildId, projectKey);
        var open = store.GetTickets(guildId).Where(t => t.ProjectKey == projectKey).ToList();
        var updated = 0;

        foreach (var ticket in open)
        {
            try
            {
                if (await RefreshAsync(ticket, project)) updated++;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to refresh ticket {TicketId}", ticket.Id);
            }
        }

        return (updated, open.Count);
    }

    public async Task<bool> RefreshAsync(Ticket ticket, TicketProject? project)
    {
        if (client.GetGuild(ticket.GuildId)?.GetTextChannel(ticket.TextChannelId) is not { } channel) return false;

        var message = ticket.MessageId is { } id
            ? await channel.GetMessageAsync(id) as IUserMessage
            : (await FindTicketMessageAsync(channel, ticket)).Message;
        if (message is null || message.Author.Id != client.CurrentUser.Id) return false;

        if (ticket.MessageId is null) store.UpdateTicket(ticket.Id, t => t.MessageId = message.Id);

        var (embeds, comps) = TicketRenderer.TicketMessage(ticket, project);
        await message.ModifyAsync(m =>
        {
            m.Embeds = embeds;
            m.Components = comps;
        });
        return true;
    }

    /// <summary>Для тикетов, созданных до сохранения MessageId: сообщение бота с кнопкой этого тикета. Complete — просмотрен весь канал.</summary>
    private async Task<(IUserMessage? Message, bool Complete)> FindTicketMessageAsync(ITextChannel channel, Ticket ticket)
    {
        var suffix = $":{ticket.Id}";
        var messages = (await channel.GetMessagesAsync(SearchLimit).FlattenAsync()).ToList();
        var message = messages
            .OfType<IUserMessage>()
            .Where(m => m.Author.Id == client.CurrentUser.Id)
            .FirstOrDefault(m => m.Components
                .OfType<ActionRowComponent>()
                .SelectMany(r => r.Components)
                .OfType<ButtonComponent>()
                .Any(b => b.CustomId is { } id && id.StartsWith("ticket:") && id.EndsWith(suffix)));
        return (message, messages.Count < SearchLimit);
    }
}
