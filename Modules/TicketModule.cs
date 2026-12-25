using System.Collections.Concurrent;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using LfgBot.Models;
using LfgBot.Services;

namespace LfgBot.Modules;

[RequireContext(ContextType.Guild)]
public sealed class TicketModule(TicketStore store, BotOwner botOwner, PanelService panels, AuditLog audit, TicketService tickets, TicketMessageService messages, UserDmStore prefs,
    LfgProjectStore lfgProjects) : InteractionModuleBase<SocketInteractionContext>
{
    private string NoAccessText => T("lfg.noAccess");

    private string T(string key, params (string Name, object? Value)[] args) => Tx.Get(Context.Guild?.Id ?? 0, key, args);

    // Проект бота, к которому привязана тикет-система (null — «Общее» или проект удалён)
    private LfgProject? GroupOf(TicketProject p) => p.GroupProjectKey is { } k ? lfgProjects.Find(Context.Guild.Id, k) : null;
    private TicketProject? ParentOf(TicketProject p) => p.ParentKey is { } k ? store.FindProject(Context.Guild.Id, k) : null;
    private bool Allowed(TicketProject p) => botOwner.Is(Context.User.Id) || TicketService.CanOpen(p, (IGuildUser)Context.User, GroupOf(p), ParentOf(p));

    private SocketMessageComponent Component => (SocketMessageComponent)Context.Interaction;

    // ================= Панель =================

    [SlashCommand("ticket-panel", "Post the ticket panel with instructions in this channel")]
    [RequireBotAdmin]
    public async Task PanelCommand()
    {
        if (await GetChannelAsync(Context.Interaction.ChannelId ?? 0) is not { } channel)
        {
            await RespondAsync(NoAccessText, ephemeral: true);
            return;
        }

        await panels.PostAsync(channel, Context.Guild.Id, "tickets");
        await RespondAsync("Ticket panel posted.", ephemeral: true);
    }

    [ComponentInteraction("ticket:start")]
    public async Task OnStart()
    {
        // Основная панель — как раньше: один шаг, только тикет-системы без проекта (подпроекты — в своих панелях)
        var all = store.GetProjects(Context.Guild.Id).Where(p => GroupOf(p) is null && ParentOf(p) is null).ToList();
        if (all.Count == 0)
        {
            await RespondAsync(T("ticket.noProjects"), ephemeral: true);
            return;
        }

        var projects = all.Where(Allowed).ToList();
        if (projects.Count == 0)
        {
            await RespondAsync(T("ticket.noneForYou"), ephemeral: true);
            return;
        }

        await RespondAsync(T("ticket.pick"),
            components: TicketRenderer.ProjectPicker(Context.Guild.Id, projects), ephemeral: true);
    }

    // ================= Создание тикета =================

    /// <summary>Выбор в эфемерном меню основной панели.</summary>
    [ComponentInteraction("ticket:project")]
    public Task OnProjectSelected(string[] values) => OpenAsync(values[0], fromPanel: false);

    /// <summary>Кнопка тикет-системы на панели подпроекта (публичное сообщение — его не трогаем).</summary>
    [ComponentInteraction("ticket:open:*")]
    public Task OnPanelButton(string key) => OpenAsync(key, fromPanel: true);

    /// <summary>Кнопка подтикета в эфемерном выборе (после кнопки или пункта проекта).</summary>
    [ComponentInteraction("ticket:to:*:*")]
    public Task OnRecipientSelected(string key, string recipientId) => OpenAsync(key, fromPanel: false, recipientId);

    /// <summary>Кнопка подтикета прямо на панели в канале.</summary>
    [ComponentInteraction("ticket:opento:*:*")]
    public Task OnPanelRecipientButton(string key, string recipientId) => OpenAsync(key, fromPanel: true, recipientId);

    private async Task OpenAsync(string key, bool fromPanel, string? recipientId = null)
    {
        var project = store.FindProject(Context.Guild.Id, key);
        if (project is null)
        {
            await RespondAsync(T("ticket.projectGone"), ephemeral: true);
            return;
        }

        if (!Allowed(project))
        {
            await RespondAsync(T("ticket.cantOpen", ("project", project.Name)), ephemeral: true);
            return;
        }

        // Все роли, которые выдаёт Approve, уже есть — тикет не нужен (для всех, включая владельца бота)
        if (TicketService.AlreadyHasRoles(project, (IGuildUser)Context.User) is { } hasRoles)
        {
            await RespondAsync(hasRoles, ephemeral: true, allowedMentions: AllowedMentions.None);
            return;
        }

        // Один активный тикет в каждой тикет-системе, какая бы кнопка ни была нажата
        if (tickets.OpenTicket(Context.Guild, Context.User.Id, project) is { } open)
        {
            await RespondAsync(T("ticket.alreadyOpen", ("project", TicketRenderer.TicketName(project, open.Recipient)), ("channel", $"<#{open.TextChannelId}>")), ephemeral: true);
            return;
        }

        // Есть кнопки подтикетов — сначала выбор
        if (project.Recipients.Count > 0 && project.Recipients.All(r => r.Id != recipientId))
        {
            var pick = recipientId is null ? T("ticket.recipientPick", ("project", project.Name)) : T("ticket.recipientGone");
            var picker = TicketRenderer.RecipientPicker(project);
            if (fromPanel) await RespondAsync(pick, components: picker, ephemeral: true);
            else await Component.UpdateAsync(m => { m.Content = pick; m.Components = picker; });
            return;
        }
        var recipient = project.Recipients.Find(r => r.Id == recipientId);
        recipientId = recipient?.Id; // null — кнопок у проекта нет (или убрали, пока выбор был открыт)

        // Анкета включена — сначала окно с вопросами, тикет создаётся после отправки
        if (TicketService.QuestionsOf(project, recipientId).Count > 0)
        {
            await RespondWithModalAsync(TicketRenderer.FormModal(Context.Guild.Id, project, recipientId));
            return;
        }

        if (fromPanel)
        {
            // Публичная панель: новый эфемерный ответ, сама панель не меняется
            await Component.DeferLoadingAsync(ephemeral: true);
            var (t, err) = await tickets.CreateAsync(Context.Guild, (IGuildUser)Context.User, project, [], "discord", recipientId);
            await FollowupAsync(t is not null ? TicketService.OpenedText(t) : $"❌ {err}", ephemeral: true);
            return;
        }

        await DeferAsync(ephemeral: true);
        var (ticket, error) = await tickets.CreateAsync(Context.Guild, (IGuildUser)Context.User, project, [], "discord", recipientId);
        await Component.ModifyOriginalResponseAsync(m =>
        {
            m.Content = ticket is not null ? TicketService.OpenedText(ticket) : $"❌ {error}";
            m.Components = new ComponentBuilder().Build();
        });
    }

    [ModalInteraction("ticket:form:*")]
    public Task OnFormSubmitted(string projectKey, TicketFormModal modal) => SubmitFormAsync(projectKey, null);

    /// <summary>Анкета тикета с выбранной кнопкой подтикета.</summary>
    [ModalInteraction("ticket:formto:*:*")]
    public Task OnFormToSubmitted(string projectKey, string recipientId, TicketFormModal modal) => SubmitFormAsync(projectKey, recipientId);

    private async Task SubmitFormAsync(string projectKey, string? recipientId)
    {
        var project = store.FindProject(Context.Guild.Id, projectKey);
        if (project is null)
        {
            await RespondAsync(T("ticket.projectGone"), ephemeral: true);
            return;
        }

        if (!Allowed(project))
        {
            await RespondAsync(T("ticket.cantOpen", ("project", project.Name)), ephemeral: true);
            return;
        }

        var data = ((SocketModal)Context.Interaction).Data.Components;
        var answers = TicketService.QuestionsOf(project, recipientId)
            .Select((q, i) => new TicketAnswer
            {
                Question = q.Label,
                Answer = data.FirstOrDefault(c => c.CustomId == $"q{i}")?.Value ?? ""
            })
            .ToList();

        await DeferAsync(ephemeral: true);
        var (ticket, error) = await tickets.CreateAsync(Context.Guild, (IGuildUser)Context.User, project, answers, "discord", recipientId);
        await FollowupAsync(ticket is not null ? TicketService.OpenedText(ticket) : $"❌ {error}", ephemeral: true);
    }

    // ================= Approve =================

    [ComponentInteraction("ticket:approve:*")]
    public async Task OnApprove(string ticketId)
    {
        var ticket = FindOwnTicket(ticketId);
        if (ticket is not { InactiveAt: null })
        {
            await RespondAsync(T("ticket.gone"), ephemeral: true);
            return;
        }

        var project = store.FindProject(ticket.GuildId, ticket.ProjectKey);
        if (project is null)
        {
            await RespondAsync(T("ticket.projectDeleted"), ephemeral: true);
            return;
        }

        if (!CanPress(project, ticket, TicketButton.Approve))
        {
            await RespondAsync(T(project.MemberRoleIds.Count == 0 || ticket.Recipient is not null ? "ticket.onlyStaffPress" : "ticket.onlyStaffApprove", ("project", project.Name)), ephemeral: true);
            return;
        }

        if (ticket.ApprovedBy is not null)
        {
            await RespondAsync(T("ticket.alreadyApproved"), ephemeral: true);
            return;
        }

        var roleIds = project.MemberRoleIds.ToList();
        await DeferAsync();

        // Тикет без ролей (разбор с ментором и т.п.): «Готово» — отметить, сообщить, закрыть
        if (roleIds.Count == 0)
        {
            var done = store.UpdateTicket(ticketId, t => t.ApprovedBy = Context.User.Id) ?? ticket;
            audit.FromDiscord(Context.Guild.Id, Context.User, "tickets", "Marked ticket done",
                $"{project.Name} · applicant {(Context.Guild.GetUser(ticket.UserId)?.DisplayName ?? ticket.UserId.ToString())}");
            var (dEmbeds, dComps) = TicketRenderer.TicketMessage(done, project);
            await Component.ModifyOriginalResponseAsync(m => { m.Embeds = dEmbeds; m.Components = dComps; });
            await FollowupAsync(T("ticket.doneMsg", ("applicant", $"<@{ticket.UserId}>"), ("by", $"<@{Context.User.Id}>")) + "\n" +
                TicketService.FinishText(Context.Guild.Id, project, TicketButton.Approve),
                allowedMentions: new AllowedMentions { UserIds = [ticket.UserId] });
            if (await Context.Client.Rest.GetUserAsync(ticket.UserId) is { } u) await NotifyApprovedAsync(u, project, []);
            tickets.FinishLater(done, TicketButton.Approve, Context.User, "approved", null);
            return;
        }

        var applicant = await Context.Client.Rest.GetGuildUserAsync(ticket.GuildId, ticket.UserId);
        if (applicant is null)
        {
            await FollowupAsync(T("ticket.applicantLeft"), ephemeral: true);
            return;
        }

        // Выдаём по одной, чтобы при ошибке знать, какая роль не выдалась
        var failed = new List<ulong>();
        foreach (var roleId in roleIds)
        {
            try
            {
                await applicant.AddRoleAsync(roleId);
            }
            catch (Discord.Net.HttpException)
            {
                failed.Add(roleId);
            }
        }

        if (failed.Count == roleIds.Count)
        {
            await FollowupAsync(T("ticket.rolesFailed", ("roles", Mentions(failed))), ephemeral: true, allowedMentions: AllowedMentions.None);
            return;
        }

        var updated = store.UpdateTicket(ticketId, t => t.ApprovedBy = Context.User.Id) ?? ticket;
        audit.FromDiscord(Context.Guild.Id, Context.User, "tickets", "Approved ticket",
            $"{project.Name} · applicant {(Context.Guild.GetUser(ticket.UserId)?.DisplayName ?? ticket.UserId.ToString())}");
        var (embeds, comps) = TicketRenderer.TicketMessage(updated, project);
        await Component.ModifyOriginalResponseAsync(m =>
        {
            m.Embeds = embeds;
            m.Components = comps;
        });

        var granted = roleIds.Except(failed).ToList();
        await FollowupAsync(T("ticket.approvedMsg", ("applicant", $"<@{ticket.UserId}>"), ("by", $"<@{Context.User.Id}>"), ("roles", Mentions(granted))),
            allowedMentions: new AllowedMentions { UserIds = [ticket.UserId] });

        // Не все роли выдались — тикет не закрываем, чтобы руководство могло исправить и выдать вручную
        if (failed.Count > 0)
        {
            await FollowupAsync(T("ticket.rolesPartlyFailed", ("roles", Mentions(failed))),
                ephemeral: true, allowedMentions: AllowedMentions.None);
            return;
        }

        await FollowupAsync(TicketService.FinishText(Context.Guild.Id, project, TicketButton.Approve));
        await NotifyApprovedAsync(applicant, project, granted);
        tickets.FinishLater(updated, TicketButton.Approve, Context.User, "approved", null);
    }

    /// <summary>ЛС заявителю: каналы тикета сейчас исчезнут, а итог должен остаться у него.</summary>
    private async Task NotifyApprovedAsync(IUser applicant, TicketProject project, IEnumerable<ulong> roleIds)
    {
        if (!prefs.Allowed(Context.Guild.Id, applicant.Id, "ticketResult")) return;
        var list = roleIds.ToList();
        var roles = string.Join(", ", list.Select(id => Context.Guild.GetRole(id)?.Name ?? "role").Select(Format.Sanitize));
        try
        {
            await applicant.SendMessageAsync(list.Count == 0
                ? T("ticket.dm.done", ("project", Format.Sanitize(project.Name)), ("server", Format.Sanitize(Context.Guild.Name)))
                : T("ticket.dm.approved", ("project", Format.Sanitize(project.Name)),
                    ("server", Format.Sanitize(Context.Guild.Name)), ("roles", roles)));
        }
        catch (Discord.Net.HttpException)
        {
            // у человека закрыты ЛС — ничего страшного
        }
    }

    private static string Mentions(IEnumerable<ulong> roleIds) => string.Join(", ", roleIds.Select(r => $"<@&{r}>"));

    // ================= Close =================

    [ComponentInteraction("ticket:close:*")]
    public async Task OnClose(string ticketId)
    {
        if (FindOwnTicket(ticketId) is not { } ticket)
        {
            await RespondAsync(T("ticket.gone"), ephemeral: true);
            return;
        }
        if (!CanClose(ticket))
        {
            await RespondAsync(OnlyFor(store.FindProject(ticket.GuildId, ticket.ProjectKey), ticket, TicketButton.Close), ephemeral: true);
            return;
        }

        var buttons = new ComponentBuilder()
            .WithButton(T("ticket.close.confirm"), $"ticket:closeok:{ticketId}", ButtonStyle.Danger, new Emoji("🗑️"))
            .Build();

        await RespondAsync(T(ClosesToInactive(ticket) ? "ticket.hide.question" : "ticket.close.question"),
            components: buttons, ephemeral: true);
    }

    [ComponentInteraction("ticket:closeok:*")]
    public async Task OnCloseConfirmed(string ticketId)
    {
        var ticket = FindOwnTicket(ticketId);
        if (ticket is null)
        {
            await Component.UpdateAsync(m =>
            {
                m.Content = T("ticket.close.already");
                m.Components = new ComponentBuilder().Build();
            });
            return;
        }
        if (!CanClose(ticket)) // настройку могли поменять, пока был открыт вопрос
        {
            await RespondAsync(OnlyFor(store.FindProject(ticket.GuildId, ticket.ProjectKey), ticket, TicketButton.Close), ephemeral: true);
            return;
        }

        await Component.UpdateAsync(m =>
        {
            m.Content = T("ticket.close.closing");
            m.Components = new ComponentBuilder().Build();
        });

        audit.FromDiscord(Context.Guild.Id, Context.User, "tickets", ClosesToInactive(ticket) ? "Finished ticket (inactive)" : "Closed ticket",
            $"{store.FindProject(ticket.GuildId, ticket.ProjectKey)?.Name ?? "Deleted project"} · applicant " +
            (Context.Guild.GetUser(ticket.UserId)?.DisplayName ?? ticket.UserId.ToString()));
        // Неактивный тикет этой кнопкой удаляют совсем
        if (ticket.InactiveAt is not null) await tickets.CloseAsync(ticket, "closed", Context.User, null);
        else await tickets.FinishAsync(ticket, TicketButton.Close, "closed", Context.User, null);
    }

    private bool ClosesToInactive(Ticket ticket) => ticket.InactiveAt is null &&
        store.FindProject(ticket.GuildId, ticket.ProjectKey)?.ButtonOf(TicketButton.Close).ToInactive == true;

    private bool CanClose(Ticket ticket) => store.FindProject(ticket.GuildId, ticket.ProjectKey) is not { } project ||
        (ticket.InactiveAt is null ? CanPress(project, ticket, TicketButton.Close) : IsStaff(project, ticket));

    // ================= Взять в работу, позвать =================

    [ComponentInteraction("ticket:claim:*")]
    public async Task OnClaim(string ticketId)
    {
        if (await PressAsync(ticketId, TicketButton.Claim) is not var (ticket, project)) return;
        await DeferAsync();
        // Повторное нажатие тем же человеком — отказаться; другой ревьювер забирает тикет себе
        var mine = ticket.ClaimedBy == Context.User.Id;
        var updated = store.UpdateTicket(ticketId, t => t.ClaimedBy = mine ? null : Context.User.Id) ?? ticket;
        var (embeds, comps) = TicketRenderer.TicketMessage(updated, project);
        await Component.ModifyOriginalResponseAsync(m => { m.Embeds = embeds; m.Components = comps; });
        await FollowupAsync(T(mine ? "ticket.released" : "ticket.claimed", ("user", $"<@{Context.User.Id}>")), allowedMentions: AllowedMentions.None);
    }

    [ComponentInteraction("ticket:ping:*")]
    public async Task OnPingReviewers(string ticketId)
    {
        if (await PressAsync(ticketId, TicketButton.Ping) is not var (ticket, project) || !await CooldownAsync($"ping:{ticketId}", TimeSpan.FromMinutes(30))) return;
        await DeferAsync(ephemeral: true);
        if (!await messages.PingReviewersAsync(Context.Channel, ticket, project, Context.User.Id)) await FollowupAsync(T("ticket.noReviewers"), ephemeral: true);
    }

    [ComponentInteraction("ticket:call:*")]
    public async Task OnCallApplicant(string ticketId)
    {
        if (await PressAsync(ticketId, TicketButton.Call) is not var (ticket, _) || !await CooldownAsync($"call:{ticketId}", TimeSpan.FromMinutes(10))) return;
        await RespondAsync(T("ticket.callMsg", ("applicant", $"<@{ticket.UserId}>"), ("by", $"<@{Context.User.Id}>")),
            allowedMentions: new AllowedMentions { UserIds = [ticket.UserId] });
    }

    /// <summary>Активный тикет и его проект, если кнопку можно нажать; иначе отвечает отказом и возвращает null.</summary>
    private async Task<(Ticket Ticket, TicketProject Project)?> PressAsync(string ticketId, string button)
    {
        if (FindOwnTicket(ticketId) is not { InactiveAt: null } ticket || store.FindProject(ticket.GuildId, ticket.ProjectKey) is not { } project)
        {
            await RespondAsync(T("ticket.gone"), ephemeral: true);
            return null;
        }
        if (CanPress(project, ticket, button)) return (ticket, project);
        await RespondAsync(OnlyFor(project, ticket, button), ephemeral: true);
        return null;
    }

    /// <summary>Отказ: кому доступна кнопка.</summary>
    private string OnlyFor(TicketProject? project, Ticket ticket, string button) => T(ticket.InactiveAt is null ? project?.PressedBy(button) switch
    {
        TicketButton.Applicant => "ticket.onlyApplicantPress",
        TicketButton.ApplicantStaff => "ticket.onlyApplicantStaffPress",
        _ => "ticket.onlyStaffPress"
    } : "ticket.onlyStaffPress", ("project", project?.Name));

    private static readonly ConcurrentDictionary<string, DateTimeOffset> Pinged = new();

    /// <summary>Чтобы кнопкой нельзя было заспамить пингами.</summary>
    private async Task<bool> CooldownAsync(string key, TimeSpan pause)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var old in Pinged.Where(p => now - p.Value > TimeSpan.FromHours(1))) Pinged.TryRemove(old);
        if (Pinged.TryGetValue(key, out var last) && now - last < pause)
        {
            await RespondAsync(T("ticket.pingWait", ("time", $"<t:{(last + pause).ToUnixTimeSeconds()}:R>")), ephemeral: true);
            return false;
        }
        Pinged[key] = now;
        return true;
    }

    /// <summary>Вернуть неактивный тикет в работу (его канал видят только администраторы).</summary>
    [ComponentInteraction("ticket:reopen:*")]
    public async Task OnReopen(string ticketId)
    {
        if (FindOwnTicket(ticketId) is not { InactiveAt: not null } ticket || store.FindProject(ticket.GuildId, ticket.ProjectKey) is not { } project)
        {
            await RespondAsync(T("ticket.gone"), ephemeral: true);
            return;
        }
        if (!IsStaff(project, ticket))
        {
            await RespondAsync(T("ticket.onlyStaffPress", ("project", project.Name)), ephemeral: true);
            return;
        }
        await DeferAsync(ephemeral: true);
        var error = await tickets.ReopenAsync(Context.Guild, ticket);
        if (error is null)
            audit.FromDiscord(Context.Guild.Id, Context.User, "tickets", "Returned inactive ticket",
                $"{project.Name} · applicant {(Context.Guild.GetUser(ticket.UserId)?.DisplayName ?? ticket.UserId.ToString())}");
        await FollowupAsync(error is null ? TicketService.OpenedText(store.FindTicket(ticketId) ?? ticket) : $"❌ {error}", ephemeral: true);
    }

    // ================= Deny =================

    [ComponentInteraction("ticket:deny:*")]
    public async Task OnDeny(string ticketId)
    {
        var ticket = FindOwnTicket(ticketId);
        var project = ticket is null ? null : store.FindProject(ticket.GuildId, ticket.ProjectKey);
        if (ticket is null || project is null)
        {
            await RespondAsync(T("ticket.gone"), ephemeral: true);
            return;
        }
        if (!CanPress(project, ticket, TicketButton.Deny))
        {
            await RespondAsync(T(ticket.Recipient is not null ? "ticket.onlyStaffPress" : "ticket.onlyStaffDeny", ("project", project.Name)), ephemeral: true);
            return;
        }
        if (ticket.ApprovedBy is not null)
        {
            await RespondAsync(T("ticket.alreadyApproved"), ephemeral: true);
            return;
        }
        await RespondWithModalAsync(TicketRenderer.DenyModal(Context.Guild.Id, ticket.Id));
    }

    [ModalInteraction("ticket:denyok:*")]
    public async Task OnDenyConfirmed(string ticketId, TicketDenyModal modal)
    {
        var ticket = FindOwnTicket(ticketId);
        var project = ticket is null ? null : store.FindProject(ticket.GuildId, ticket.ProjectKey);
        if (ticket is null || project is null || !CanPress(project, ticket, TicketButton.Deny))
        {
            await RespondAsync(T("ticket.gone"), ephemeral: true);
            return;
        }

        var reason = ((SocketModal)Context.Interaction).Data.Components.FirstOrDefault(c => c.CustomId == "reason")?.Value?.Trim();
        if (string.IsNullOrWhiteSpace(reason)) reason = null;

        await RespondAsync(T("ticket.deniedMsg", ("applicant", $"<@{ticket.UserId}>"), ("by", $"<@{Context.User.Id}>")) +
                           (reason is null ? "" : "\n" + T("ticket.reason", ("reason", Format.Sanitize(reason)))) +
                           "\n" + TicketService.FinishText(Context.Guild.Id, project, TicketButton.Deny),
            allowedMentions: new AllowedMentions { UserIds = [ticket.UserId] });
        audit.FromDiscord(Context.Guild.Id, Context.User, "tickets", "Denied ticket",
            $"{project.Name} · applicant {(Context.Guild.GetUser(ticket.UserId)?.DisplayName ?? ticket.UserId.ToString())}" +
            (reason is null ? "" : $" · {reason}"));
        await tickets.NotifyDeniedAsync(ticket, project, reason);
        tickets.FinishLater(ticket, TicketButton.Deny, Context.User, "denied", reason);
    }

    // ================= Хелперы =================

    /// <summary>Администраторы и владелец бота могут нажать любую кнопку — иначе тикет без доступных ревьюверов не закончить.</summary>
    private bool CanPress(TicketProject project, Ticket ticket, string button) => botOwner.Is(Context.User.Id) ||
        (Context.User is IGuildUser user && (user.GuildPermissions.Administrator || TicketService.CanPress(project, ticket, button, user)));

    private bool IsStaff(TicketProject project, Ticket ticket) =>
        botOwner.Is(Context.User.Id) ||
        (Context.User is IGuildUser user && (user.GuildPermissions.Administrator || TicketService.IsStaff(project, ticket, user)));

    /// <summary>
    /// Тикет этого сервера, и кнопка нажата внутри его текстового канала.
    /// Иначе null — бот ничего не делает с чужими каналами.
    /// </summary>
    private Ticket? FindOwnTicket(string ticketId)
    {
        var ticket = store.FindTicket(ticketId);
        if (ticket is null || ticket.GuildId != Context.Guild.Id) return null;
        return Context.Interaction.ChannelId == ticket.TextChannelId ? ticket : null;
    }

    /// <summary>Удаляет только канал, созданный для этого тикета, и только на этом сервере.</summary>
    private async Task DeleteTicketChannelAsync(Ticket ticket, ulong channelId)
    {
        if (channelId != ticket.TextChannelId && channelId != ticket.VoiceChannelId) return;
        try
        {
            var channel = Context.Guild.GetChannel(channelId);
            if (channel is not null && channel.Guild.Id == ticket.GuildId) await channel.DeleteAsync();
        }
        catch (Discord.Net.HttpException)
        {
            // канал уже удалён
        }
    }

    private async Task<IMessageChannel?> GetChannelAsync(ulong channelId)
    {
        if (Context.Client.GetChannel(channelId) is IMessageChannel cached) return cached;
        try
        {
            return await Context.Client.Rest.GetChannelAsync(channelId) as IMessageChannel;
        }
        catch (Discord.Net.HttpException)
        {
            return null;
        }
    }
}

// Discord.Net registers a [ModalInteraction] handler only when it takes an IModal parameter.
// The windows themselves are built in TicketRenderer; the fields are read from the raw submission.

/// <summary>Окно причины отказа (TicketRenderer.DenyModal).</summary>
public sealed class TicketDenyModal : IModal
{
    public string Title => "Deny the application";

    [ModalTextInput("reason", TextInputStyle.Paragraph)]
    public string? Reason { get; set; }
}

/// <summary>Анкета проекта (TicketRenderer.FormModal), поля q0..q4 — каких нет, остаются пустыми.</summary>
public sealed class TicketFormModal : IModal
{
    public string Title => "Application";

    [ModalTextInput("q0")] public string? Q0 { get; set; }
    [ModalTextInput("q1")] public string? Q1 { get; set; }
    [ModalTextInput("q2")] public string? Q2 { get; set; }
    [ModalTextInput("q3")] public string? Q3 { get; set; }
    [ModalTextInput("q4")] public string? Q4 { get; set; }
}
