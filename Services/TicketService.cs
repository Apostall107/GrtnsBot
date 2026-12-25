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

    /// <summary>Уже открытый тикет этого проекта, с любой кнопкой подтикета (каналы которого ещё существуют). Устаревший — убирается.</summary>
    public Ticket? OpenTicket(SocketGuild guild, ulong userId, TicketProject project)
    {
        var existing = store.FindOpenTicket(guild.Id, userId, project.Key);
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
        if (OpenTicket(guild, user.Id, project) is { } open)
            return (null, Tx.Get(guild.Id, "ticket.alreadyOpen", ("project", TicketRenderer.TicketName(project, open.Recipient)), ("channel", $"<#{open.TextChannelId}>")));
        var questions = QuestionsOf(project, recipient?.Id);
        if (Validate(questions, answers, guild.Id) is { } invalid) return (null, invalid);

        // Вопрос о дне рождения: дата сразу в модуль «Дни рождения» (перезапишет прежнюю)
        foreach (var q in questions.Where(q => q.Birthday))
            if (answers.FirstOrDefault(x => x.Question == q.Label)?.Answer?.Trim() is { Length: > 0 } ans &&
                LfgBot.Modules.BirthdayModule.TryParse(ans, out var bday))
                birthdays.Set(guild.Id, user.Id, bday);

        var lockKey = $"{guild.Id}:{user.Id}:{project.Key}";
        if (!_creating.TryAdd(lockKey, 0)) return (null, Tx.Get(guild.Id, "ticket.creating"));
        try
        {
            // Прошлый тикет с этой же кнопкой неактивен — вернуть его, а не создавать новый
            if (store.FindInactiveTicket(guild.Id, user.Id, project.Key, recipient?.Id) is { } old && guild.GetTextChannel(old.TextChannelId) is not null)
            {
                if (await ReopenAsync(guild, old, answers) is { } reopenError) return (null, reopenError);
                audit.Add(guild.Id, user.Id, user.DisplayName, source, "tickets", "Opened ticket (returned from inactive)",
                    project.Name + (recipient is null ? "" : $" · {recipient.Name}"));
                return (store.FindTicket(old.Id) ?? old, null);
            }

            var categoryId = await EnsureCategoryAsync(guild, project);
            var access = await AccessOfAsync(guild, project, recipient, user.Id);
            var overwrites = new Optional<IEnumerable<Overwrite>>(BuildOverwrites(guild, access));

            ITextChannel? text = null;
            if (project.TextChannel || !project.VoiceChannel)
                text = await guild.CreateTextChannelAsync(TicketRenderer.TextChannelName(project, user, recipient), p =>
                {
                    p.CategoryId = categoryId;
                    p.PermissionOverwrites = overwrites;
                    p.Topic = Tx.Get(guild.Id, "ticket.topic", ("project", TicketRenderer.DisplayName(project)), ("user", user.Username));
                });

            IVoiceChannel? voice = null;
            if (project.VoiceChannel)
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
                    if (text is not null) await text.DeleteAsync(); // не оставляем полутикет
                    throw;
                }
            // Без текстового канала сообщение тикета — в чате голосового
            var main = text ?? voice!;

            var ticket = new Ticket
            {
                GuildId = guild.Id,
                ProjectKey = project.Key,
                UserId = user.Id,
                TextChannelId = main.Id,
                VoiceChannelId = voice?.Id ?? 0,
                Access = Granted(access),
                Answers = Clean(answers),
                Recipient = Snapshot(recipient)
            };
            store.AddTicket(ticket);
            audit.Add(guild.Id, user.Id, user.DisplayName, source, "tickets", "Opened ticket",
                project.Name + (recipient is null ? "" : $" · {recipient.Name}"));

            try
            {
                await messages.PostAsync(main, ticket, project);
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
        if (store.FindTicket(ticket.Id) is not { } current) return false;
        store.RemoveTicket(ticket.Id);
        // Неактивный уже записан в архив, когда закончился его разбор
        if (current.InactiveAt is null) Archive(ticket, outcome, by, reason);
        return true;
    }

    public async Task DeleteChannelsAsync(Ticket ticket)
    {
        var guild = client.GetGuild(ticket.GuildId);
        foreach (var id in new[] { ticket.VoiceChannelId, ticket.TextChannelId }.Where(id => id != 0).Distinct())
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

    /// <summary>Закончить тикет кнопкой: сделать неактивным или закрыть — как настроена кнопка проекта.</summary>
    public Task FinishAsync(Ticket ticket, string button, string outcome, IUser? by, string? reason) =>
        store.FindProject(ticket.GuildId, ticket.ProjectKey)?.ButtonOf(button).ToInactive == true
            ? DeactivateAsync(ticket, outcome, by, reason)
            : CloseAsync(ticket, outcome, by, reason);

    /// <summary><see cref="FinishAsync"/> через <see cref="CloseDelay"/> — чтобы все увидели итог.</summary>
    public void FinishLater(Ticket ticket, string button, IUser? by, string outcome, string? reason) => _ = Task.Run(async () =>
    {
        try
        {
            await Task.Delay(CloseDelay);
            await FinishAsync(ticket, button, outcome, by, reason);
        }
        catch (Exception ex)
        {
            // каналы могли удалить вручную — тикет уже убран из списка
            logger.LogDebug(ex, "Finishing ticket {TicketId} failed", ticket.Id);
        }
    });

    /// <summary>«Тикет закроется / скроется через N секунд» — по настройке кнопки.</summary>
    public static string FinishText(ulong guildId, TicketProject project, string button) =>
        Tx.Get(guildId, project.ButtonOf(button).ToInactive ? "ticket.hidingIn" : "ticket.closingIn", ("seconds", (int)CloseDelay.TotalSeconds));

    /// <summary>Ответ заявителю: тикет создан или возвращён.</summary>
    public static string OpenedText(Ticket t) =>
        Tx.Get(t.GuildId, t.Reopened > 0 ? "ticket.reopened" : "ticket.created", ("channel", $"<#{t.TextChannelId}>"));

    // ================= Неактивные тикеты =================

    // Права каналов меняются по одному: возврат, скрытие и обновление доступа не должны перебить друг друга
    private readonly SemaphoreSlim _channels = new(1, 1);

    /// <summary>Разбор закончен: запись в архив, каналы скрыты от всех, отдельный голосовой удалён. Вернётся при новом открытии.</summary>
    public async Task DeactivateAsync(Ticket ticket, string outcome, IUser? by, string? reason)
    {
        await _channels.WaitAsync();
        try
        {
            if (store.FindTicket(ticket.Id) is not { InactiveAt: null } current) return;
            Archive(current, outcome, by, reason);
            store.UpdateTicket(ticket.Id, t =>
            {
                t.InactiveAt = DateTimeOffset.UtcNow;
                t.Outcome = outcome;
                t.WarnedAt = null;
            });
            await HideAsync(ticket.Id);
        }
        finally
        {
            _channels.Release();
        }
        if (store.FindTicket(ticket.Id) is { } hidden) await RedrawAsync(hidden);
    }

    /// <summary>Неактивный тикет, который не удалось скрыть сразу (Discord был недоступен), — скрыть сейчас.</summary>
    public async Task EnsureHiddenAsync(SocketGuild guild, Ticket ticket)
    {
        var extraVoice = ticket.VoiceChannelId != 0 && ticket.VoiceChannelId != ticket.TextChannelId;
        var visible = guild.GetTextChannel(ticket.TextChannelId)?.PermissionOverwrites
            .Any(o => o.TargetId != client.CurrentUser.Id && o.Permissions.ViewChannel == PermValue.Allow) == true;
        if (!extraVoice && !visible) return;
        await _channels.WaitAsync();
        try { await HideAsync(ticket.Id); }
        finally { _channels.Release(); }
    }

    // Вызывать под _channels
    private async Task HideAsync(string ticketId)
    {
        if (store.FindTicket(ticketId) is not { InactiveAt: not null } t || client.GetGuild(t.GuildId) is not { } guild) return;
        try
        {
            if (guild.GetTextChannel(t.TextChannelId) is { } main)
            {
                var hidden = new Optional<IEnumerable<Overwrite>>(BuildOverwrites(guild, []));
                // Сначала скрыть: переезд может не удаться (категория заполнена), а доступ должен закрыться в любом случае
                await main.ModifyAsync(c => c.PermissionOverwrites = hidden);
                try
                {
                    var category = await EnsureInactiveCategoryAsync(guild, store.FindProject(guild.Id, t.ProjectKey));
                    if (main.CategoryId != category) await main.ModifyAsync(c => { c.CategoryId = category; c.PermissionOverwrites = hidden; });
                }
                catch (Discord.Net.HttpException ex)
                {
                    logger.LogWarning(ex, "Moving inactive ticket {TicketId} to its category failed", t.Id);
                }
            }
            // Тикет только с голосовым: переписка в его чате, поэтому канал остаётся скрытым и вернётся вместе с тикетом
            if (t.VoiceChannelId == 0 || t.VoiceChannelId == t.TextChannelId) return;
            if (guild.GetVoiceChannel(t.VoiceChannelId) is { } voice) await voice.DeleteAsync();
            store.UpdateTicket(t.Id, x => x.VoiceChannelId = 0);
        }
        catch (Discord.Net.HttpException ex)
        {
            logger.LogWarning(ex, "Hiding the channels of inactive ticket {TicketId} failed — will be retried", t.Id);
        }
    }

    /// <summary>
    /// Вернуть неактивный тикет: снова открыть канал по текущим настройкам, убрать старое сообщение и отправить новое с пингом.
    /// answers — новая анкета (null — оставить прежнюю). null — успех, иначе текст ошибки.
    /// </summary>
    public async Task<string?> ReopenAsync(SocketGuild guild, Ticket ticket, IReadOnlyList<TicketAnswer>? answers = null)
    {
        await _channels.WaitAsync();
        try
        {
            if (store.FindTicket(ticket.Id) is not { InactiveAt: not null } t) return Tx.Get(guild.Id, "ticket.gone");
            if (store.FindProject(guild.Id, t.ProjectKey) is not { } project) return Tx.Get(guild.Id, "ticket.projectDeleted");
            if (guild.GetTextChannel(t.TextChannelId) is not { } channel) return Tx.Get(guild.Id, "ticket.gone");
            if (store.FindOpenTicket(guild.Id, t.UserId, t.ProjectKey) is not null) return Tx.Get(guild.Id, "ticket.otherOpen", ("project", project.Name));
            var recipient = TicketAccess.Current(project, t.Recipient);
            var access = await AccessOfAsync(guild, project, recipient, t.UserId);
            var overwrites = new Optional<IEnumerable<Overwrite>>(BuildOverwrites(guild, access));
            ulong voiceId = t.VoiceChannelId;
            try
            {
                var categoryId = await EnsureCategoryAsync(guild, project);
                // Голосовой удаляется вместе с уходом в неактивные — создать снова, если он включён
                if (project.VoiceChannel && (voiceId == 0 || guild.GetVoiceChannel(voiceId) is null) &&
                    ((IGuildUser?)guild.GetUser(t.UserId) ?? await client.Rest.GetGuildUserAsync(guild.Id, t.UserId)) is { } user)
                    voiceId = (await guild.CreateVoiceChannelAsync(TicketRenderer.VoiceChannelName(project, user, recipient), p =>
                    {
                        p.CategoryId = categoryId;
                        p.PermissionOverwrites = overwrites;
                    })).Id;
                await channel.ModifyAsync(c => { c.CategoryId = categoryId; c.PermissionOverwrites = overwrites; });
            }
            catch (Discord.Net.HttpException ex)
            {
                logger.LogWarning(ex, "Failed to return ticket {TicketId}", t.Id);
                if (voiceId != 0 && voiceId != t.VoiceChannelId) store.UpdateTicket(t.Id, x => x.VoiceChannelId = voiceId); // уберёт EnsureHiddenAsync
                return Tx.Get(guild.Id, "ticket.createFailed", ("error", ex.DiscordCode?.ToString() ?? ex.HttpCode.ToString()));
            }

            var oldMessage = t.MessageId;
            var updated = store.UpdateTicket(t.Id, x =>
            {
                x.InactiveAt = null;
                x.Outcome = null;
                x.ApprovedBy = null;
                x.ClaimedBy = null;
                x.WarnedAt = null;
                x.MessageId = null;
                x.CreatedAt = DateTimeOffset.UtcNow; // новый разбор: в архиве и статистике — отдельная запись
                x.Reopened++;
                x.VoiceChannelId = voiceId;
                x.Recipient = Snapshot(recipient);
                x.Access = Granted(access);
                if (answers is not null) x.Answers = Clean(answers);
            }) ?? t;
            if (oldMessage is { } id)
                try { await channel.DeleteMessageAsync(id); } catch (Discord.Net.HttpException) { /* уже удалено */ }
            try { await messages.PostAsync(channel, updated, project); }
            catch (Exception ex) { logger.LogWarning(ex, "Ticket {TicketId} is returned, but its message was not posted", t.Id); }
            return null;
        }
        finally
        {
            _channels.Release();
        }
    }

    // ================= Доступ к открытым тикетам =================

    /// <summary>
    /// Привести права открытых тикетов к текущим спискам (сохранили настройки, у людей сменились роли). Меняются только те
    /// права, которые ставил бот; добавленное в канал вручную остаётся.
    /// </summary>
    public async Task SyncAccessAsync(SocketGuild guild, string? projectKey = null)
    {
        if (!GuildCache.Loaded(guild)) return;
        foreach (var ticket in store.GetTickets(guild.Id).Where(t => projectKey is null || t.ProjectKey == projectKey))
        {
            await _channels.WaitAsync();
            try
            {
                await SyncTicketAsync(guild, ticket.Id);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to update the access of ticket {TicketId}", ticket.Id);
            }
            finally
            {
                _channels.Release();
            }
        }
    }

    private async Task SyncTicketAsync(SocketGuild guild, string ticketId)
    {
        if (store.FindTicket(ticketId) is not { InactiveAt: null } t || store.FindProject(guild.Id, t.ProjectKey) is not { } project) return;
        if (guild.GetTextChannel(t.TextChannelId) is not { } main) return;
        var recipient = TicketAccess.Current(project, t.Recipient);
        var wanted = await AccessOfAsync(guild, project, recipient, t.UserId);
        // Тикеты, созданные до этого поля: права бота — те, что уже стоят в канале и совпадают со списками
        var have = t.Access ?? main.PermissionOverwrites
            .Where(o => wanted.TryGetValue(o.TargetId, out var w) && w.Allow == (o.Permissions.ViewChannel == PermValue.Allow))
            .ToDictionary(o => o.TargetId, o => o.Permissions.ViewChannel == PermValue.Allow);
        var changed = wanted.Where(w => !have.TryGetValue(w.Key, out var allow) || allow != w.Value.Allow).Select(w => w.Key)
            .Concat(have.Keys.Where(id => !wanted.ContainsKey(id))).ToHashSet();
        if (changed.Count > 0)
        {
            var add = BuildOverwrites(guild, wanted).Where(o => changed.Contains(o.TargetId)).ToList();
            foreach (var channel in new SocketGuildChannel?[] { main, t.VoiceChannelId == t.TextChannelId ? null : guild.GetVoiceChannel(t.VoiceChannelId) })
                if (channel is not null)
                {
                    var next = channel.PermissionOverwrites.Where(o => !changed.Contains(o.TargetId)).Concat(add).ToList();
                    await channel.ModifyAsync(c => c.PermissionOverwrites = new Optional<IEnumerable<Overwrite>>(next));
                }
        }
        if (changed.Count > 0 || t.Access is null)
            store.UpdateTicket(t.Id, x =>
            {
                x.Access = Granted(wanted);
                x.Recipient = Snapshot(recipient);
            });
    }

    /// <summary>После сохранения настроек проекта: доступ и сообщения его открытых тикетов (в фоне).</summary>
    public void ApplySettings(SocketGuild guild, string projectKey) => _ = Task.Run(async () =>
    {
        try
        {
            await SyncAccessAsync(guild, projectKey);
            await messages.RefreshProjectAsync(guild.Id, projectKey);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Applying ticket settings to open tickets failed");
        }
    });

    private async Task RedrawAsync(Ticket ticket)
    {
        try { await messages.RefreshAsync(ticket, store.FindProject(ticket.GuildId, ticket.ProjectKey)); }
        catch (Exception ex) { logger.LogDebug(ex, "Ticket {TicketId}: message not refreshed", ticket.Id); }
    }

    private static List<TicketAnswer> Clean(IEnumerable<TicketAnswer> answers) => answers.Where(a => !string.IsNullOrWhiteSpace(a.Answer))
        .Select(a => new TicketAnswer { Question = a.Question, Answer = a.Answer.Trim() }).ToList();

    private static TicketRecipient? Snapshot(TicketRecipient? r) => r is null ? null : new TicketRecipient
    {
        Id = r.Id, Name = r.Name, RoleIds = r.RoleIds.ToList(), UserIds = r.UserIds.ToList(),
        ViewerRoleIds = r.ViewerRoleIds.ToList(), ViewerUserIds = r.ViewerUserIds.ToList(),
        HiddenRoleIds = r.HiddenRoleIds.ToList(), HiddenUserIds = r.HiddenUserIds.ToList()
    };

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

        return await CreateHiddenCategoryAsync(guild, TicketRenderer.DefaultCategoryName);
    }

    /// <summary>Discord: не больше 50 каналов в категории.</summary>
    private const int MaxInCategory = 50;

    /// <summary>
    /// Категория неактивных тикетов: выбранная в проекте (или в основном проекте), иначе общая «Inactive tickets». Бот создаёт её
    /// сам, а когда в ней не осталось места — следующую («Inactive tickets 2»).
    /// </summary>
    private async Task<ulong?> EnsureInactiveCategoryAsync(SocketGuild guild, TicketProject? project)
    {
        if (project?.InactiveCategoryId is { } id && guild.GetCategoryChannel(id) is not null) return id;
        if (project?.ParentKey is { } pk && store.FindProject(guild.Id, pk) is { InactiveCategoryId: { } pid } && guild.GetCategoryChannel(pid) is not null) return pid;
        for (var n = 1; ; n++)
        {
            var name = n == 1 ? TicketRenderer.InactiveCategoryName : $"{TicketRenderer.InactiveCategoryName} {n}";
            var existing = guild.CategoryChannels.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (existing is null) return await CreateHiddenCategoryAsync(guild, name);
            if (existing.Channels.Count < MaxInCategory) return existing.Id;
        }
    }

    private async Task<ulong> CreateHiddenCategoryAsync(SocketGuild guild, string name)
    {
        var hidden = new Overwrite[]
        {
            new(guild.EveryoneRole.Id, PermissionTarget.Role, OverwritePermissions.InheritAll.Modify(viewChannel: PermValue.Deny)),
            new(client.CurrentUser.Id, PermissionTarget.User,
                OverwritePermissions.InheritAll.Modify(viewChannel: PermValue.Allow, manageChannel: PermValue.Allow))
        };
        var created = await guild.CreateCategoryChannelAsync(name, p => p.PermissionOverwrites = new Optional<IEnumerable<Overwrite>>(hidden));
        return created.Id;
    }

    /// <summary>Может вести этот тикет (Approve / Deny / Done): руководство проекта или ревьюверы его кнопки.</summary>
    public static bool IsStaff(TicketProject project, Ticket ticket, IGuildUser user)
    {
        var r = TicketAccess.Current(project, ticket.Recipient);
        if (TicketAccess.IsHidden(project, r, user.Id, user.RoleIds)) return false;
        return user.RoleIds.Any(project.StaffRoleIds.Contains) || project.StaffUserIds.Contains(user.Id) ||
               (r is not null && (user.RoleIds.Any(r.RoleIds.Contains) || r.UserIds.Contains(user.Id)));
    }

    /// <summary>Может ли человек нажать кнопку внутри тикета (TicketProject.PressedBy).</summary>
    public static bool CanPress(TicketProject project, Ticket ticket, string button, IGuildUser user) => project.PressedBy(button) switch
    {
        TicketButton.Anyone => true,
        TicketButton.Staff => IsStaff(project, ticket, user),
        _ => IsReviewer(project, ticket, user)
    };

    /// <summary>Разбирает этот тикет: ревьювер его кнопки, а без кнопок подтикетов — руководство проекта.</summary>
    public static bool IsReviewer(TicketProject project, Ticket ticket, IGuildUser user)
    {
        if (TicketAccess.Current(project, ticket.Recipient) is not { } r) return IsStaff(project, ticket, user);
        return !TicketAccess.IsHidden(project, r, user.Id, user.RoleIds) &&
               (user.RoleIds.Any(r.RoleIds.Contains) || r.UserIds.Contains(user.Id));
    }

    /// <summary>Доступ к тикету (TicketAccess). Удалённые с сервера роли пропускаем: из-за них Discord отклонил бы создание канала.</summary>
    private static async Task<Dictionary<ulong, (bool Role, bool Allow)>> AccessOfAsync(SocketGuild guild, TicketProject project,
        TicketRecipient? recipient, ulong applicantId)
    {
        // Исключение роли закрывает доступ её людям лично — для этого нужен полный список участников
        if (TicketAccess.HiddenRoles(project, recipient).Count > 0 && !guild.HasAllMembers) await guild.DownloadUsersAsync();
        return TicketAccess.Compute(project, recipient, applicantId,
                guild.Users.Select(u => (u.Id, (IReadOnlyCollection<ulong>)u.Roles.Select(r => r.Id).ToList())))
            .Where(a => !a.Value.Role || guild.GetRole(a.Key) is not null).ToDictionary(a => a.Key, a => a.Value);
    }

    private static Dictionary<ulong, bool> Granted(Dictionary<ulong, (bool Role, bool Allow)> access) => access.ToDictionary(a => a.Key, a => a.Value.Allow);

    /// <summary>Права канала тикета: закрыт для всех, открыт боту и тем, кто в access (пусто — неактивный, скрыт от всех).</summary>
    private List<Overwrite> BuildOverwrites(SocketGuild guild, Dictionary<ulong, (bool Role, bool Allow)> access)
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
            new(client.CurrentUser.Id, PermissionTarget.User, member.Modify(manageChannel: PermValue.Allow))
        };
        var denied = OverwritePermissions.InheritAll.Modify(viewChannel: PermValue.Deny, connect: PermValue.Deny);
        overwrites.AddRange(access.Where(a => a.Key != guild.EveryoneRole.Id && a.Key != client.CurrentUser.Id)
            .Select(a => new Overwrite(a.Key, a.Value.Role ? PermissionTarget.Role : PermissionTarget.User, a.Value.Allow ? member : denied)));
        return overwrites;
    }
}

/// <summary>
/// Раз в час: тикеты проектов с авто-закрытием. Без сообщений N дней — предупреждение,
/// ещё сутки без сообщений после него — тикет закрывается (в архив как auto-closed).
/// Неактивные тикеты: удаляются, когда вышел срок проекта. Доступ открытых тикетов сверяется с настройками и ролями людей —
/// раз в час и сразу при смене ролей.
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
        // У человека сменились роли — исключение по роли должно сработать сразу, а не через час
        client.GuildMemberUpdated += (before, after) =>
        {
            if ((!before.HasValue || !before.Value.Roles.Select(r => r.Id).ToHashSet().SetEquals(after.Roles.Select(r => r.Id))) &&
                store.GetTickets(after.Guild.Id).Any(t => store.FindProject(t.GuildId, t.ProjectKey) is { } p &&
                    TicketAccess.HiddenRoles(p, TicketAccess.Current(p, t.Recipient)).Count > 0))
                _ = Task.Run(() => tickets.SyncAccessAsync(after.Guild));
            return Task.CompletedTask;
        };
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            await GuildCache.WaitAllAsync(client, TimeSpan.FromMinutes(2));
            await RepairMessagesAsync();

            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RepairMessagesAsync();
                foreach (var guild in client.Guilds.Where(GuildCache.Loaded)) await tickets.SyncAccessAsync(guild);
                foreach (var guild in client.Guilds.Where(GuildCache.Loaded))
                foreach (var ticket in store.GetAllTickets(guild.Id))
                {
                    try
                    {
                        if (ticket.InactiveAt is null) await CheckAsync(guild, ticket);
                        else await CheckInactiveAsync(guild, ticket);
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

    /// <summary>Неактивный тикет: срок вышел — удалить каналы (анкета и итог уже в архиве).</summary>
    private async Task CheckInactiveAsync(SocketGuild guild, Ticket ticket)
    {
        await tickets.EnsureHiddenAsync(guild, ticket);
        if (store.FindProject(guild.Id, ticket.ProjectKey) is not { InactiveDeleteDays: > 0 and var days } project) return;
        if (DateTimeOffset.UtcNow - ticket.InactiveAt < TimeSpan.FromDays(days)) return;
        if (!SafetyValve.Allow(guild.Id, "ticket-inactive-delete", 10, TimeSpan.FromHours(1), "deleting inactive tickets")) return;
        audit.FromSystem(guild.Id, "tickets", "Deleted inactive ticket",
            $"{project.Name} · {guild.GetUser(ticket.UserId)?.DisplayName ?? ticket.UserId.ToString()} · inactive for {days} day(s)");
        await tickets.CloseAsync(ticket, "closed", null, null);
    }

    private async Task CheckAsync(SocketGuild guild, Ticket ticket)
    {
        var project = store.FindProject(guild.Id, ticket.ProjectKey);
        // Нажали Done, но бот перезапустился до закрытия — закончить (кнопка уже недоступна)
        if (project is { MemberRoleIds.Count: 0 } && ticket.ApprovedBy is { } by)
        {
            if (!SafetyValve.Allow(guild.Id, "ticket-autoclose", 5, TimeSpan.FromHours(1), "auto-closing inactive tickets")) return;
            await tickets.FinishAsync(ticket, TicketButton.Approve, "approved", client.GetUser(by), null);
            return;
        }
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
