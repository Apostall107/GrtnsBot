using System.Collections.Concurrent;
using System.Text.Json;
using Discord;
using Discord.WebSocket;
using LfgBot.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LfgBot.Services;

/// <summary>
/// Архив закрытых тикетов: кто, когда, итог, кем, анкета (data/ticket-archive.json).
/// Хранится до 5000 последних записей на КАЖДЫЙ проект/подпроект отдельно — активный проект не вытесняет историю других.
/// </summary>
public sealed class TicketArchiveStore
{
    public const int MaxEntriesPerProject = 5000;

    /// <summary>Корзина хранения: сервер + проект (старые записи без ключа — по названию).</summary>
    private static (ulong, string) Bucket(TicketArchiveEntry e) => (e.GuildId, e.ProjectKey ?? "name:" + e.Project);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private readonly object _lock = new();
    private readonly string _path;
    private readonly List<TicketArchiveEntry> _data;

    public TicketArchiveStore(IConfiguration config)
    {
        _path = config["Storage:TicketArchivePath"] ?? "data/ticket-archive.json";
        _data = DataFiles.Load<List<TicketArchiveEntry>>(_path) ?? [];
    }

    public void Add(TicketArchiveEntry entry)
    {
        lock (_lock)
        {
            _data.Add(entry);
            // Лимит — в пределах проекта этой записи: убрать самые старые записи этого же проекта
            var bucket = Bucket(entry);
            var extra = _data.Count(e => Bucket(e) == bucket) - MaxEntriesPerProject;
            for (var i = 0; i < _data.Count && extra > 0; i++)
                if (Bucket(_data[i]) == bucket) { _data.RemoveAt(i--); extra--; }
            var dir = Path.GetDirectoryName(Path.GetFullPath(_path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            DataFiles.Save(_path, JsonSerializer.Serialize(_data, JsonOptions));
        }
    }

    /// <summary>Новые сверху; поиск по заявителю, проекту, причине и ответам анкеты.</summary>
    public IReadOnlyList<TicketArchiveEntry> Query(ulong guildId, string? outcome, string? search, ulong? userId, int skip, int take,
        Func<TicketArchiveEntry, bool>? filter = null)
    {
        lock (_lock)
        {
            IEnumerable<TicketArchiveEntry> q = _data.Where(e => e.GuildId == guildId);
            if (filter is not null) q = q.Where(filter);
            if (!string.IsNullOrWhiteSpace(outcome)) q = q.Where(e => e.Outcome == outcome);
            if (userId is { } u) q = q.Where(e => e.UserId == u);
            if (!string.IsNullOrWhiteSpace(search))
                q = q.Where(e => e.UserName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                                 e.UserId.ToString().Contains(search.Trim()) ||
                                 e.Project.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                                 (e.ByName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
                                 (e.Reason?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
                                 e.Answers.Any(a => a.Answer.Contains(search, StringComparison.OrdinalIgnoreCase)));
            return q.Reverse().Skip(skip).Take(take).ToList();
        }
    }
}

/// <summary>
/// Создание и закрытие тикетов — общее для кнопок в Discord, /admin и сайта.
/// Каждый закрытый тикет попадает в архив с итогом.
/// </summary>
public sealed class TicketService(
    DiscordSocketClient client,
    TicketStore store,
    TicketArchiveStore archive,
    AuditLog audit,
    UserDmStore prefs,
    BirthdayStore birthdays,
    TicketMessageService messages,
    ILogger<TicketService> logger)
{
    // Защита от двойного клика: пока создаётся тикет, второй не создаём
    private readonly ConcurrentDictionary<string, byte> _creating = new();

    /// <summary>Уже открытый тикет этого проекта и этой кнопки подтикета (каналы которого ещё существуют). Устаревший — убирается.</summary>
    public Ticket? OpenTicket(SocketGuild guild, ulong userId, TicketProject project, string? recipientId = null)
    {
        var existing = store.FindOpenTicket(guild.Id, userId, project.Key, recipientId);
        if (existing is null) return null;
        if (guild.GetTextChannel(existing.TextChannelId) is not null) return existing;
        // channel not found only counts when the server is fully loaded (otherwise it's just not in the cache yet)
        if (!GuildCache.Loaded(guild) || !SafetyValve.Allow(guild.Id, "ticket-forget", 5, TimeSpan.FromHours(1), "closing tickets whose channels are gone")) return existing;
        Archive(existing, "closed", null, "Channels were deleted manually");
        store.RemoveTicket(existing.Id);
        return null;
    }

    /// <summary>Вопросы перед созданием тикета: своя анкета кнопки подтикета или анкета проекта. Пусто — без анкеты.</summary>
    public static IReadOnlyList<TicketQuestion> QuestionsOf(TicketProject project, string? recipientId) =>
        (project.Recipients.Find(r => r.Id == recipientId) is { OwnForm: true } r ? r.Questions : project.FormEnabled ? project.Questions : [])
        .Take(TicketQuestion.MaxQuestions).ToList();

    /// <summary>Проверяет ответы анкеты: обязательные заполнены, длина в пределах.</summary>
    public static string? Validate(IReadOnlyList<TicketQuestion> questions, IReadOnlyList<TicketAnswer> answers, ulong gid = 0)
    {
        foreach (var q in questions)
        {
            var a = answers.FirstOrDefault(x => x.Question == q.Label)?.Answer?.Trim() ?? "";
            if (q.Required && a.Length == 0) return Tx.Get(gid, "ticket.form.required", ("question", q.Label));
            if (a.Length > q.MaxLength) return Tx.Get(gid, "ticket.form.tooLong", ("question", q.Label), ("max", q.MaxLength));
            if (q.Birthday && a.Length > 0 && !LfgBot.Modules.BirthdayModule.TryParse(a, out _))
                return Tx.Get(gid, "ticket.form.badBirthday", ("question", q.Label));
        }
        return null;
    }

    /// <summary>
    /// Может ли пользователь открыть тикет этого типа: свои роли доступа, а если их нет и тип привязан
    /// к проекту бота — роли проекта (любая из них; у проекта без ролей — все).
    /// </summary>
    public static bool CanOpen(TicketProject project, IGuildUser user, LfgProject? group = null, TicketProject? parent = null)
    {
        if (project.OpenUserIds.Contains(user.Id)) return true;
        // Указаны только люди — открыть могут только они
        if (project.OpenRoleIds.Count == 0 && project.OpenUserIds.Count > 0) return false;
        if (project.OpenRoleIds.Count == 0)
        {
            // Подпроект: участники основного проекта (его роли Approve) и его руководство
            if (parent is not null)
                return parent.MemberRoleIds.Count == 0 ||
                       parent.MemberRoleIds.Concat(parent.StaffRoleIds).Any(user.RoleIds.Contains) || parent.StaffUserIds.Contains(user.Id);
            return group is null || group.RoleIds.Count == 0 || group.RoleIds.Any(user.RoleIds.Contains);
        }
        var userRoles = user.RoleIds;
        return project.OpenRequireAll
            ? project.OpenRoleIds.All(userRoles.Contains)
            : project.OpenRoleIds.Any(userRoles.Contains);
    }

    /// <summary>
    /// У человека уже есть ВСЕ роли, которые выдаёт Approve этого проекта, — заявка не нужна (текст отказа или null).
    /// Тикеты без ролей (разбор POV и т.п.) так не проверяются.
    /// </summary>
    public static string? AlreadyHasRoles(TicketProject project, IGuildUser user)
    {
        var guild = user.Guild;
        var roles = project.MemberRoleIds.Where(id => guild.GetRole(id) is not null).ToList();
        if (roles.Count == 0 || !roles.All(user.RoleIds.Contains)) return null;
        return Tx.Get(guild.Id, "ticket.alreadyHasRoles", ("project", project.Name),
            ("roles", string.Join(", ", roles.Select(id => $"<@&{id}>"))));
    }

    /// <summary>Создаёт тикет: приватные текстовый и голосовой каналы, сообщение с анкетой и кнопками.</summary>
    public async Task<(Ticket? Ticket, string? Error)> CreateAsync(SocketGuild guild, IGuildUser user, TicketProject project,
        IReadOnlyList<TicketAnswer> answers, string source, string? recipientId = null)
    {
        var recipient = project.Recipients.Find(r => r.Id == recipientId);
        if (recipient is null && project.Recipients.Count > 0) return (null, Tx.Get(guild.Id, "ticket.recipientGone"));
        if (OpenTicket(guild, user.Id, project, recipient?.Id) is { } open)
            return (null, Tx.Get(guild.Id, "ticket.alreadyOpen", ("project", TicketRenderer.TicketName(project, recipient)), ("channel", $"<#{open.TextChannelId}>")));
        var questions = QuestionsOf(project, recipient?.Id);
        if (Validate(questions, answers, guild.Id) is { } invalid) return (null, invalid);

        // Вопрос о дне рождения: дата сразу в модуль «Дни рождения» (перезапишет прежнюю)
        foreach (var q in questions.Where(q => q.Birthday))
            if (answers.FirstOrDefault(x => x.Question == q.Label)?.Answer?.Trim() is { Length: > 0 } ans &&
                LfgBot.Modules.BirthdayModule.TryParse(ans, out var bday))
                birthdays.Set(guild.Id, user.Id, bday);

        var lockKey = $"{guild.Id}:{user.Id}:{project.Key}:{recipient?.Id}";
        if (!_creating.TryAdd(lockKey, 0)) return (null, Tx.Get(guild.Id, "ticket.creating"));
        try
        {
            var categoryId = await EnsureCategoryAsync(guild, project);
            var overwrites = new Optional<IEnumerable<Overwrite>>(BuildOverwrites(guild, project, recipient, user.Id));

            var text = await guild.CreateTextChannelAsync(TicketRenderer.TextChannelName(project, user, recipient), p =>
            {
                p.CategoryId = categoryId;
                p.PermissionOverwrites = overwrites;
                p.Topic = Tx.Get(guild.Id, "ticket.topic", ("project", TicketRenderer.DisplayName(project)), ("user", user.Username));
            });

            IVoiceChannel voice;
            try
            {
                voice = await guild.CreateVoiceChannelAsync(TicketRenderer.VoiceChannelName(project, user, recipient), p =>
                {
                    p.CategoryId = categoryId;
                    p.PermissionOverwrites = overwrites;
                });
            }
            catch
            {
                await text.DeleteAsync(); // не оставляем полутикет
                throw;
            }

            var ticket = new Ticket
            {
                GuildId = guild.Id,
                ProjectKey = project.Key,
                UserId = user.Id,
                TextChannelId = text.Id,
                VoiceChannelId = voice.Id,
                Answers = answers.Where(a => !string.IsNullOrWhiteSpace(a.Answer))
                    .Select(a => new TicketAnswer { Question = a.Question, Answer = a.Answer.Trim() }).ToList(),
                Recipient = recipient is null ? null : new TicketRecipient
                {
                    Id = recipient.Id, Name = recipient.Name, RoleIds = recipient.RoleIds.ToList(), UserIds = recipient.UserIds.ToList()
                }
            };
            store.AddTicket(ticket);
            audit.Add(guild.Id, user.Id, user.DisplayName, source, "tickets", "Opened ticket",
                project.Name + (recipient is null ? "" : $" · {recipient.Name}"));

            try
            {
                await messages.PostAsync(text, ticket, project);
            }
            catch (Exception ex)
            {
                // Каналы и тикет уже есть — сообщение с кнопками допостит TicketAutoCloseService
                logger.LogWarning(ex, "Ticket {TicketId} is created, but its message was not posted", ticket.Id);
            }
            return (ticket, null);
        }
        catch (Discord.Net.HttpException ex)
        {
            logger.LogWarning(ex, "Failed to create a ticket for {User}", user.Id);
            return (null, Tx.Get(guild.Id, "ticket.createFailed", ("error", ex.DiscordCode?.ToString() ?? ex.HttpCode.ToString())));
        }
        finally
        {
            _creating.TryRemove(lockKey, out _);
        }
    }

    /// <summary>Закрыть тикет: в архив с итогом, убрать из открытых, удалить каналы.</summary>
    public async Task CloseAsync(Ticket ticket, string outcome, IUser? by, string? reason)
    {
        if (!Detach(ticket, outcome, by, reason)) return; // уже закрыт
        await DeleteChannelsAsync(ticket);
    }

    /// <summary>Убрать из открытых и записать в архив (каналы не трогает). false — уже закрыт.</summary>
    public bool Detach(Ticket ticket, string outcome, IUser? by, string? reason)
    {
        if (store.FindTicket(ticket.Id) is null) return false;
        store.RemoveTicket(ticket.Id);
        Archive(ticket, outcome, by, reason);
        return true;
    }

    public async Task DeleteChannelsAsync(Ticket ticket)
    {
        var guild = client.GetGuild(ticket.GuildId);
        foreach (var id in new[] { ticket.VoiceChannelId, ticket.TextChannelId })
        {
            try
            {
                if (guild?.GetChannel(id) is { } channel) await channel.DeleteAsync();
            }
            catch (Discord.Net.HttpException)
            {
                // канал уже удалён
            }
        }
    }

    /// <summary>Пауза перед закрытием после Approve / Deny (чтобы все увидели итог).</summary>
    public static readonly TimeSpan CloseDelay = TimeSpan.FromSeconds(15);

    /// <summary>Закрыть тикет через <see cref="CloseDelay"/> (в архив с итогом, каналы удалить).</summary>
    public void CloseLater(Ticket ticket, IUser? by, string outcome, string? reason) => _ = Task.Run(async () =>
    {
        try
        {
            await Task.Delay(CloseDelay);
            await CloseAsync(ticket, outcome, by, reason);
        }
        catch (Exception)
        {
            // каналы могли удалить вручную — тикет уже убран из списка
        }
    });

    /// <summary>ЛС заявителю об одобрении (каналы тикета скоро исчезнут, итог должен остаться у него).</summary>
    public async Task NotifyApprovedAsync(Ticket ticket, TicketProject project, IEnumerable<ulong> roleIds)
    {
        if (!prefs.Allowed(ticket.GuildId, ticket.UserId, "ticketResult")) return;
        try
        {
            var guild = client.GetGuild(ticket.GuildId);
            var user = client.GetUser(ticket.UserId) as IUser ?? await client.Rest.GetUserAsync(ticket.UserId);
            if (user is null) return;
            var list = roleIds.ToList();
            var roles = string.Join(", ", list.Select(id => guild?.GetRole(id)?.Name ?? "role").Select(Format.Sanitize));
            // Тикет без ролей (разбор POV с ментором и т.п.) — «готово», а не «принят»
            await user.SendMessageAsync(list.Count == 0
                ? Tx.Get(ticket.GuildId, "ticket.dm.done", ("project", Format.Sanitize(project.Name)), ("server", Format.Sanitize(guild?.Name ?? "the server")))
                : Tx.Get(ticket.GuildId, "ticket.dm.approved", ("project", Format.Sanitize(project.Name)),
                    ("server", Format.Sanitize(guild?.Name ?? "the server")), ("roles", roles)));
        }
        catch (Discord.Net.HttpException)
        {
            // закрытые ЛС
        }
    }

    /// <summary>ЛС заявителю об отказе с причиной.</summary>
    public async Task NotifyDeniedAsync(Ticket ticket, TicketProject? project, string? reason)
    {
        if (!prefs.Allowed(ticket.GuildId, ticket.UserId, "ticketResult")) return;
        try
        {
            var user = client.GetUser(ticket.UserId) as IUser ?? await client.Rest.GetUserAsync(ticket.UserId);
            if (user is null) return;
            var guildName = client.GetGuild(ticket.GuildId)?.Name ?? "the server";
            var text = Tx.Get(ticket.GuildId, "ticket.dm.denied", ("project", Format.Sanitize(project?.Name ?? "the project")),
                ("server", Format.Sanitize(guildName)));
            if (!string.IsNullOrWhiteSpace(reason)) text += "\n" + Tx.Get(ticket.GuildId, "ticket.reason", ("reason", Format.Sanitize(reason)));
            await user.SendMessageAsync(text);
        }
        catch (Discord.Net.HttpException)
        {
            // закрытые ЛС
        }
    }

    private void Archive(Ticket ticket, string outcome, IUser? by, string? reason)
    {
        var guild = client.GetGuild(ticket.GuildId);
        archive.Add(new TicketArchiveEntry
        {
            Id = ticket.Id,
            GuildId = ticket.GuildId,
            Project = store.FindProject(ticket.GuildId, ticket.ProjectKey) is { } pr ? TicketRenderer.DisplayName(pr) : "Deleted project",
            ProjectKey = ticket.ProjectKey,
            MainProjectKey = store.FindProject(ticket.GuildId, ticket.ProjectKey)?.ParentKey ?? ticket.ProjectKey,
            UserId = ticket.UserId,
            UserName = guild?.GetUser(ticket.UserId)?.DisplayName ?? client.GetUser(ticket.UserId)?.Username ?? ticket.UserId.ToString(),
            OpenedAt = ticket.CreatedAt,
            Outcome = outcome,
            ById = by?.Id,
            ByName = by is null ? null : (by as IGuildUser)?.DisplayName ?? by.GlobalName ?? by.Username,
            Reason = reason,
            Recipient = ticket.Recipient?.Name,
            Answers = ticket.Answers.ToList()
        });
    }

    /// <summary>Категория проекта, иначе общая «Tickets» (создаётся скрытой при первом тикете).</summary>
    private async Task<ulong?> EnsureCategoryAsync(SocketGuild guild, TicketProject project)
    {
        if (project.CategoryId is { } id && guild.GetCategoryChannel(id) is not null) return id;
        // Подпроект без своей категории — в категорию основного проекта
        if (project.ParentKey is { } pk && store.FindProject(guild.Id, pk) is { CategoryId: { } pid } && guild.GetCategoryChannel(pid) is not null) return pid;

        var existing = guild.CategoryChannels.FirstOrDefault(c =>
            c.Name.Equals(TicketRenderer.DefaultCategoryName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) return existing.Id;

        var hidden = new Overwrite[]
        {
            new(guild.EveryoneRole.Id, PermissionTarget.Role, OverwritePermissions.InheritAll.Modify(viewChannel: PermValue.Deny)),
            new(client.CurrentUser.Id, PermissionTarget.User,
                OverwritePermissions.InheritAll.Modify(viewChannel: PermValue.Allow, manageChannel: PermValue.Allow))
        };
        var created = await guild.CreateCategoryChannelAsync(TicketRenderer.DefaultCategoryName,
            p => p.PermissionOverwrites = new Optional<IEnumerable<Overwrite>>(hidden));
        return created.Id;
    }

    /// <summary>Может вести этот тикет (Approve / Deny / Done): руководство проекта или ревьюверы его кнопки.</summary>
    public static bool IsStaff(TicketProject project, Ticket ticket, IGuildUser user) =>
        user.RoleIds.Any(project.StaffRoleIds.Contains) || project.StaffUserIds.Contains(user.Id) ||
        (ticket.Recipient is { } r && (user.RoleIds.Any(r.RoleIds.Contains) || r.UserIds.Contains(user.Id)));

    /// <summary>Канал видят только заявитель, руководство проекта, ревьюверы выбранной кнопки и сам бот.</summary>
    private List<Overwrite> BuildOverwrites(SocketGuild guild, TicketProject project, TicketRecipient? recipient, ulong applicantId)
    {
        var member = OverwritePermissions.InheritAll.Modify(
            viewChannel: PermValue.Allow,
            sendMessages: PermValue.Allow,
            readMessageHistory: PermValue.Allow,
            attachFiles: PermValue.Allow,
            embedLinks: PermValue.Allow,
            connect: PermValue.Allow,
            speak: PermValue.Allow);

        var overwrites = new List<Overwrite>
        {
            new(guild.EveryoneRole.Id, PermissionTarget.Role, OverwritePermissions.InheritAll.Modify(viewChannel: PermValue.Deny)),
            new(client.CurrentUser.Id, PermissionTarget.User, member.Modify(manageChannel: PermValue.Allow)),
            new(applicantId, PermissionTarget.User, member)
        };
        // Удалённые с сервера роли ревьюверов пропускаем: из-за них Discord отклонил бы создание канала
        var recipientRoles = (recipient?.RoleIds ?? []).Where(id => guild.GetRole(id) is not null);
        overwrites.AddRange(project.StaffRoleIds.Concat(recipientRoles).Distinct()
            .Select(roleId => new Overwrite(roleId, PermissionTarget.Role, member)));
        // Отдельные люди руководства (заявителю доступ есть всегда — выше)
        overwrites.AddRange(project.StaffUserIds.Concat(recipient?.UserIds ?? []).Where(id => id != applicantId).Distinct()
            .Select(id => new Overwrite(id, PermissionTarget.User, member)));
        return overwrites;
    }
}

/// <summary>
/// Раз в час: тикеты проектов с авто-закрытием. Без сообщений N дней — предупреждение,
/// ещё сутки без сообщений после него — тикет закрывается (в архив как auto-closed).
/// Также (и вскоре после запуска) допостит сообщение с кнопками в тикеты, где оно не отправилось.
/// </summary>
public sealed class TicketAutoCloseService(
    DiscordSocketClient client,
    TicketStore store,
    TicketService tickets,
    TicketMessageService messages,
    AuditLog audit,
    ILogger<TicketAutoCloseService> logger) : BackgroundService
{
    private static readonly TimeSpan Grace = TimeSpan.FromHours(24);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            await GuildCache.WaitAllAsync(client, TimeSpan.FromMinutes(2));
            await RepairMessagesAsync();

            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RepairMessagesAsync();
                foreach (var guild in client.Guilds.Where(GuildCache.Loaded))
                foreach (var ticket in store.GetTickets(guild.Id))
                {
                    try
                    {
                        await CheckAsync(guild, ticket);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Auto-close check failed for ticket {Id}", ticket.Id);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // остановка бота
        }
    }

    private async Task RepairMessagesAsync()
    {
        foreach (var guild in client.Guilds.Where(GuildCache.Loaded))
        foreach (var ticket in store.GetTickets(guild.Id).Where(t => t.MessageId is null))
        {
            try
            {
                await messages.RepairAsync(guild, ticket);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to post the missing message of ticket {Id}", ticket.Id);
            }
        }
    }

    private async Task CheckAsync(SocketGuild guild, Ticket ticket)
    {
        var project = store.FindProject(guild.Id, ticket.ProjectKey);
        if (project?.AutoCloseDays is not { } days || days <= 0) return;
        if (guild.GetTextChannel(ticket.TextChannelId) is not { } channel) return;

        var last = (await channel.GetMessagesAsync(1).FlattenAsync()).FirstOrDefault();
        var lastActivity = last?.Timestamp ?? ticket.CreatedAt;
        var now = DateTimeOffset.UtcNow;

        if (ticket.WarnedAt is { } warned)
        {
            // После предупреждения кто-то написал (не бот) — счётчик заново
            if (last is not null && last.Author.Id != client.CurrentUser.Id && last.Timestamp > warned)
            {
                store.UpdateTicket(ticket.Id, t => t.WarnedAt = null);
                return;
            }
            if (now - warned < Grace) return;

            if (!SafetyValve.Allow(guild.Id, "ticket-autoclose", 5, TimeSpan.FromHours(1), "auto-closing inactive tickets")) return;
            audit.FromSystem(guild.Id, "tickets", "Auto-closed inactive ticket",
                $"{project.Name} · {guild.GetUser(ticket.UserId)?.DisplayName ?? ticket.UserId.ToString()}");
            await tickets.CloseAsync(ticket, "auto-closed", null, $"No messages for {days} day(s)"); // причина в архиве (видна только админам)
            return;
        }

        if (now - lastActivity < TimeSpan.FromDays(days) - Grace) return;
        await channel.SendMessageAsync(
            Tx.Get(guild.Id, "ticket.autoCloseWarning", ("applicant", $"<@{ticket.UserId}>")),
            allowedMentions: new AllowedMentions { UserIds = [ticket.UserId] });
        store.UpdateTicket(ticket.Id, t => t.WarnedAt = DateTimeOffset.UtcNow);
    }
}
