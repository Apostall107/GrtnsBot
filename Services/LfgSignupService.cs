using Discord;
using Discord.WebSocket;
using LfgBot.Models;
using Microsoft.Extensions.Logging;

namespace LfgBot.Services;

/// <summary>
/// Общая логика записи и обновления поста сбора: используется на сервере, из ЛС,
/// в меню организатора и для напоминаний.
/// </summary>
public sealed class LfgSignupService(DiscordSocketClient client, LfgStore store, CharacterStore characters, LfgProjectStore projects,
    GuildPrefsStore prefs, UserDmStore userDm, LfgHistoryStore history, BotOwner botOwner, ILogger<LfgSignupService> logger)
{
    /// <summary>Запись в слот или в резерв + сохранение + обновление поста.</summary>
    /// <param name="pick">Имя персонажа или персонаж с билдом (<see cref="CharacterStore.Pick"/>).</param>
    public async Task<string> JoinAsync(LfgGroup group, ulong userId, SlotRole role, string pick)
    {
        if (ProjectBlock(group, userId) is { } blocked) return blocked;
        pick = WithBuild(group, userId, pick);
        var (characterName, buildId) = CharacterStore.Split(pick);
        await group.Gate.WaitAsync();
        try
        {
            // Требования сбора: GS не хватает — только резерв; роль проверяется по слоту (у слота может быть своя).
            // Организатор может перевести из резерва в группу в любом случае.
            var gsUnmet = GsUnmet(group, userId, pick);
            var fits = SlotFilter(group, userId, pick);
            var error = group.TryJoin(userId, role, characterName, out var reserved, forceReserve: gsUnmet is not null, fits: fits, buildId: buildId);
            if (error is not null) return error;
            ApplyProfile(group, userId);

            store.SaveGroups();
            await RefreshPostAsync(group);

            var name = Format.Sanitize(characterName);
            var activity = Format.Sanitize(group.ActivityName);
            var gid = group.GuildId;
            var roleText = $"{role.Emoji()} **{role.Label()}**";
            if (!reserved)
                return Tx.Get(gid, "lfg.sign.joined", ("activity", activity), ("role", roleText), ("name", name));

            var position = group.Reserve.FindIndex(r => r.UserId == userId) + 1;
            var unmet = gsUnmet ?? RoleUnmet(group, role, fits);
            if (unmet is not null && group.Slots.All(s => s.UserId != userId))
                return Tx.Get(gid, "lfg.sign.reserveRequirements", ("requirements", unmet), ("position", position),
                    ("activity", activity), ("name", name));
            return Tx.Get(gid, "lfg.sign.reserveFull", ("role", roleText), ("position", position), ("activity", activity), ("name", name));
        }
        finally
        {
            group.Gate.Release();
        }
    }

    /// <summary>Персонаж выбран без билда, а билды у него есть — берётся первый (введено имя, автопосадка организатора).</summary>
    public string WithBuild(LfgGroup group, ulong userId, string pick)
    {
        var (name, buildId) = CharacterStore.Split(pick);
        if (!projects.HasBuilds(group.GuildId, group.ProjectKey)) return name;
        return buildId is null ? characters.Picks(group.GuildId, userId, name, Scope(group))[0] : pick;
    }

    /// <summary>
    /// Подставляет в слот/резерв класс-роль и заметку выбранного персонажа (из /character или меню после записи).
    /// Вызывать под group.Gate.
    /// </summary>
    public void ApplyProfile(LfgGroup group, ulong userId)
    {
        var slot = group.Slots.Find(s => s.UserId == userId);
        var entry = slot is null ? group.FindReserve(userId) : null;
        SeatProfile? seat = slot is not null ? slot : entry;
        if (seat is null) return;
        var info = characters.GetPlay(group.GuildId, userId, seat.Pick, Scope(group));
        var guild = client.GetGuild(group.GuildId);

        // Класс — просто метка персонажа: роль на сервере у игрока иметь не нужно
        var role = info?.ClassRoleId is { } roleId ? guild?.GetRole(roleId) : null;

        var icon = projects.ClassIcon(group.GuildId, role, group.ProjectKey);
        // Сервер персонажа: из оружейной или указанный вручную; «свой» сервер сбора — по умолчанию для проекта
        var server = OfficialArmory.Tag(info?.Armory?.ServerId ?? info?.ServerId);
        var project = projects.Effective(group.GuildId, group.ProjectKey);
        var armoryPrefs = prefs.ArmoryFor(group.GuildId, project?.Key, project?.Name);
        group.HomeServer = armoryPrefs.Enabled ? OfficialArmory.Tag(armoryPrefs.ServerId) : null;
        var cp = armoryPrefs.Enabled ? info?.Armory is { Error: null } a ? a.CombatPower : null : null;
        if (!armoryPrefs.Enabled) server = null;
        // Билд: второй класс; подпись — если у билда есть имя или по иконкам классы не видны
        var role2 = info?.Build is { } build ? guild?.GetRole(build.ClassRoleId2) : null;
        var icon2 = projects.ClassIcon(group.GuildId, role2, group.ProjectKey);
        seat.Server = server;
        seat.Cp = cp;
        seat.ClassRoleId = role?.Id;
        seat.ClassIcon = icon;
        seat.ClassRoleId2 = role2?.Id;
        seat.ClassIcon2 = icon2;
        seat.Build = info?.Build is { } played && (played.Name is not null || icon is null || icon2 is null) ? BuildLabel(guild, played) : null;
        seat.Comment = info?.Comment;
        seat.Gs = info?.Gs;
    }

    /// <summary>Подпись билда: его имя, иначе «Класс + Класс».</summary>
    public static string BuildLabel(SocketGuild? guild, CharacterBuild build) =>
        build.Name ?? $"{guild?.GetRole(build.ClassRoleId)?.Name ?? "?"} + {guild?.GetRole(build.ClassRoleId2)?.Name ?? "?"}";

    /// <summary>
    /// Заново подставить классы, иконки и GS персонажей во все активные сборы (при старте бота) —
    /// посты, где что-то изменилось или нарисованные старой версией вида, перерисовываются.
    /// </summary>
    public async Task ReapplyProfilesAsync()
    {
        foreach (var group in store.Groups.Values.Where(g => !g.IsClosed).ToList())
        {
            await group.Gate.WaitAsync();
            try
            {
                string Snapshot() => string.Join("|", group.Slots.Select(x => $"{x.UserId}:{x.ClassRoleId}:{x.ClassIcon}:{x.Gs}:{x.Server}:{x.Cp}:{x.ClassRoleId2}:{x.ClassIcon2}:{x.Build}")
                    .Concat(group.Reserve.Select(x => $"{x.UserId}:{x.ClassRoleId}:{x.ClassIcon}:{x.Gs}:{x.Server}:{x.Cp}:{x.ClassRoleId2}:{x.ClassIcon2}:{x.Build}")));
                var before = Snapshot();
                var users = group.Slots.Where(x => x.UserId is not null).Select(x => x.UserId!.Value)
                    .Concat(group.Reserve.Select(x => x.UserId)).Distinct().ToList();
                foreach (var userId in users) ApplyProfile(group, userId);
                // Изменились данные игроков или вид поста (кнопки, разметка) — перерисовать
                if (Snapshot() == before && group.PostVersion == LfgRenderer.PostVersion) continue;
                group.PostVersion = LfgRenderer.PostVersion;
                store.SaveGroups();
                await RefreshPostAsync(group);
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Reapply profiles for group {Id} failed", group.Id);
            }
            finally
            {
                group.Gate.Release();
            }
        }
    }

    /// <summary>
    /// Автозамена: за N минут до старта (LFG settings, по умолчанию 60) свободные слоты занимают первые подходящие из резерва
    /// (по роли, классу и GS). Каждому — ответ под постом с упоминанием и ЛС, если ЛС «перевод из резерва» включены.
    /// </summary>
    public async Task TryAutoPromoteAsync(LfgGroup group)
    {
        var minutes = prefs.Get(group.GuildId).AutoPromoteMinutes;
        if (minutes <= 0 || group.IsClosed || group.StartsAt is not { } start) return;
        var now = DateTimeOffset.UtcNow;
        if (now < start - TimeSpan.FromMinutes(minutes) || now >= start) return;
        if (group.Reserve.Count == 0 || group.Slots.All(s => !s.IsOpen)) return;

        var moved = new List<(ulong UserId, Slot Slot)>();
        await group.Gate.WaitAsync();
        try
        {
            if (group.IsClosed) return;
            foreach (var entry in ReserveByPriority(group))
            {
                if (group.Slots.All(s => !s.IsOpen)) break;
                if (GsUnmet(group, entry.UserId, entry.Pick) is not null) continue;
                var index = group.FindFreeSlot(entry.Role, SlotFilter(group, entry.UserId, entry.Pick));
                if (index < 0) continue;
                moved.Add((entry.UserId, group.PromoteInto(entry, index)));
            }
            if (moved.Count == 0) return;
            store.SaveGroups();
            await RefreshPostAsync(group);
        }
        finally
        {
            group.Gate.Release();
        }

        foreach (var (userId, slot) in moved)
        {
            logger.LogInformation("LFG {GroupId}: {User} moved from the reserve automatically", group.Id, userId);
            try
            {
                if (await GetChannelAsync(group.ChannelId) is { } channel)
                {
                    var role = slot.TakenAs ?? slot.Role;
                    var notice = await channel.SendMessageAsync(Tx.Get(group.GuildId, "lfg.autoPromoted", ("user", $"<@{userId}>"),
                            ("activity", Format.Sanitize(group.ActivityName)), ("role", $"{role.Emoji()} **{role.Label()}**"),
                            ("name", Format.Sanitize(slot.CharacterName ?? "-"))),
                        allowedMentions: new AllowedMentions { UserIds = [userId] },
                        messageReference: new MessageReference(group.MessageId, failIfNotExists: false));
                    // Удалится вместе с постом сбора
                    lock (group.NoticeMessageIds) group.NoticeMessageIds.Add(notice.Id);
                    store.SaveGroups();
                }
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Auto-promote notice for group {GroupId} failed", group.Id);
            }
            await NotifyPromotedAsync(group, userId, slot);
        }
    }

    /// <summary>
    /// Порядок автозамены из резерва: сначала владелец бота, потом надёжность (явка в прошлых сборах, выше — раньше;
    /// без истории считается 100%), при равной — кто раньше записался в резерв.
    /// Роль/класс/GS по-прежнему решают, подходит ли человек под свободный слот.
    /// </summary>
    public List<ReserveEntry> ReserveByPriority(LfgGroup group)
    {
        var reliability = LfgStats.Players(history.Get(group.GuildId, null)).ToDictionary(p => p.UserId, p => p.Reliability);
        return group.Reserve
            .Select((e, i) => (e, i))
            .OrderByDescending(x => botOwner.Is(x.e.UserId))
            .ThenByDescending(x => reliability.GetValueOrDefault(x.e.UserId) ?? 100)
            .ThenBy(x => x.e.JoinedAt)
            .ThenBy(x => x.i)
            .Select(x => x.e)
            .ToList();
    }

    /// <summary>Не хватает GS персонажа (текст требования) или null.</summary>
    public string? GsUnmet(LfgGroup group, ulong userId, string? pick)
    {
        if (userId == group.OwnerId || group.MinGs is not { } min) return null;
        var info = characters.GetPlay(group.GuildId, userId, pick, Scope(group));
        if (group.LimitByCp)
            return (info?.Armory is { Error: null } a ? a.CombatPower ?? 0 : 0) < min
                ? Tx.Get(group.GuildId, "lfg.sign.cpRequirement", ("cp", min))
                : null;
        return (info?.Gs ?? 0) < min
            ? Tx.Get(group.GuildId, "lfg.sign.gsRequirement", ("gs", min))
            : null;
    }

    /// <summary>
    /// Под какие слоты подходит персонаж по классу: у слота свои классы или классы сбора (любой из).
    /// Класс — тот, что задан у персонажа (My characters / после записи). null — под все (требований нет или это организатор).
    /// </summary>
    public Func<Slot, bool>? SlotFilter(LfgGroup group, ulong userId, string? pick)
    {
        if (userId == group.OwnerId || !group.HasClassRequirements) return null;
        // Учитываются только классы проекта: старые требования-роли (не классы) не мешают записи
        var classes = projects.EffectiveClassIcons(group.GuildId, group.ProjectKey).Keys.ToHashSet();
        if (classes.Count == 0) return null;
        var own = characters.GetPlay(group.GuildId, userId, pick, Scope(group))?.ClassIds ?? [];
        return s =>
        {
            var need = group.RequiredFor(s).Where(classes.Contains).ToList();
            return need.Count == 0 || own.Any(need.Contains);
        };
    }

    /// <summary>
    /// Игрок попал в резерв, хотя свободный слот его роли есть — значит, класс персонажа не подошёл.
    /// Текст: классы этих слотов (любой из), иначе null (просто нет мест).
    /// </summary>
    private string? RoleUnmet(LfgGroup group, SlotRole wanted, Func<Slot, bool>? fits)
    {
        if (fits is null || group.FindFreeSlot(wanted) < 0) return null;
        var roles = group.Slots.Where(s => s.IsOpen && !fits(s) && (wanted == SlotRole.Any || s.Role == wanted || s.Role == SlotRole.Any))
            .SelectMany(s => group.RequiredFor(s)).Where(projects.EffectiveClassIcons(group.GuildId, group.ProjectKey).ContainsKey).Distinct().ToList();
        return roles.Count == 0 ? null : string.Join(" / ", roles.Select(id => $"<@&{id}>"));
    }

    /// <summary>Перенос времени сбора: новое время, автоудаление, напоминание, пост и ЛС всем записавшимся.</summary>
    /// <summary>Заметка организатора к сбору (null — убрать). Пост обновляется сразу.</summary>
    public async Task<string?> SetNoteAsync(LfgGroup group, string? note)
    {
        await group.Gate.WaitAsync();
        try
        {
            if (group.IsClosed) return Tx.Get(group.GuildId, "lfg.err.groupClosed");
            group.Note = LfgNote.Clean(note);
            store.SaveGroups();
            await RefreshPostAsync(group);
            return null;
        }
        finally
        {
            group.Gate.Release();
        }
    }

    public async Task<string?> RescheduleAsync(LfgGroup group, DateTimeOffset? startsAt, TimeService time, IUser by)
    {
        List<ulong> members;
        await group.Gate.WaitAsync();
        try
        {
            if (group.IsClosed) return Tx.Get(group.GuildId, "lfg.err.groupClosed");
            group.StartsAt = startsAt;
            group.ExpiresAt = time.ExpiresAt(startsAt);
            group.Reminded = !time.ReminderNeeded(startsAt);
            store.SaveGroups();
            await RefreshPostAsync(group);
            members = group.Slots.Where(s => s.UserId is not null).Select(s => s.UserId!.Value)
                .Concat(group.Reserve.Select(r => r.UserId)).Where(id => id != by.Id).Distinct().ToList();
        }
        finally
        {
            group.Gate.Release();
        }

        var gid = group.GuildId;
        var when = startsAt is { } t ? LfgRenderer.FormatTime(t) : Tx.Get(gid, "lfg.noTime");
        var embed = new EmbedBuilder()
            .WithTitle(Tx.Get(gid, "lfg.dm.timeChangedTitle", ("activity", group.ActivityName)))
            .WithDescription(Tx.Get(gid, "lfg.dm.timeChanged", ("user", $"<@{by.Id}>"), ("time", when)))
            .WithColor(Tx.Color(gid, "color.lfg.timeChanged"))
            .Build();
        var buttons = new ComponentBuilder().WithButton(Tx.Get(gid, "lfg.dm.openGroup"), style: ButtonStyle.Link, url: JumpUrl(group)).Build();
        if (prefs.Dm(gid).LfgTimeChanged) _ = Task.Run(async () =>
        {
            foreach (var id in members.Where(id => !userDm.IsOff(gid, id, "lfgTimeChanged")))
            {
                try
                {
                    var user = client.GetUser(id) as IUser ?? await client.Rest.GetUserAsync(id);
                    if (user is not null) await user.SendMessageAsync(embed: embed, components: buttons);
                    await Task.Delay(1000);
                }
                catch (Discord.Net.HttpException)
                {
                    // закрытые ЛС
                }
            }
        });
        return null;
    }

    /// <summary>Ключ хранения персонажей проекта этого сбора.</summary>
    public string? Scope(LfgGroup group) => projects.Scope(group.GuildId, group.ProjectKey);

    /// <summary>Нет роли проекта сбора — записаться (и выбрать персонажа этого проекта) нельзя. null — можно.</summary>
    public string? ProjectBlock(LfgGroup group, ulong userId)
    {
        var project = projects.Effective(group.GuildId, group.ProjectKey);
        if (LfgProjectStore.CanUse(client.GetGuild(group.GuildId)?.GetUser(userId), project)) return null;
        return Tx.Get(group.GuildId, "lfg.sign.projectRole", ("project", project!.Name),
            ("roles", string.Join(Tx.Get(group.GuildId, "lfg.or"), project.RoleIds.Select(id => $"<@&{id}>"))));
    }

    /// <summary>Юникод-эмодзи роли (иконка-эмодзи из настроек роли), если есть.</summary>
    public static string? IconOf(IRole? role) =>
        role?.Emoji is { } e && !string.IsNullOrWhiteSpace(e.Name) ? e.Name : null;

    /// <summary>Перерисовать пост сбора (и права голоса в комнате сбора). Вызывать под group.Gate.</summary>
    // Объединение правок поста: первая уходит сразу, следующие в течение PostEditGap — одной итоговой правкой
    private static readonly TimeSpan PostEditGap = TimeSpan.FromMilliseconds(1200);
    private sealed class PostSync
    {
        public readonly object Lock = new();
        public Screen? Latest;
        public bool Busy;
    }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PostSync> _postSync = new();

    /// <summary>Перерисовать пост сбора (и его копии). Вызывать под group.Gate: снимок берётся сразу, отправка — с объединением.</summary>
    public async Task RefreshPostAsync(LfgGroup group)
    {
        await SyncVoiceAsync(group);
        var screen = LfgRenderer.Group(group);
        var sync = _postSync.GetOrAdd(group.Id, _ => new PostSync());
        lock (sync.Lock)
        {
            sync.Latest = screen;
            if (sync.Busy) return; // уйдёт следующей правкой
            sync.Busy = true;
            sync.Latest = null;
        }

        await SendPostAsync(group, screen);
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(PostEditGap);
                Screen? next;
                lock (sync.Lock)
                {
                    next = sync.Latest;
                    sync.Latest = null;
                    if (next is null)
                    {
                        sync.Busy = false;
                        _postSync.TryRemove(group.Id, out _);
                        return;
                    }
                }
                if (group.IsClosed || !store.Groups.ContainsKey(group.Id)) continue; // пост уже удалён
                // render the group as it is NOW (not as it was when the edit was queued) — the post never shows an older roster
                var fresh = next;
                if (await group.Gate.WaitAsync(TimeSpan.FromSeconds(5)))
                {
                    try { fresh = LfgRenderer.Group(group); }
                    finally { group.Gate.Release(); }
                }
                await SendPostAsync(group, fresh);
            }
        });
    }

    private async Task SendPostAsync(LfgGroup group, Screen s)
    {
        if (await GetChannelAsync(group.ChannelId) is not { } channel) return;
        try
        {
            await channel.ModifyMessageAsync(group.MessageId, m =>
            {
                // Текст-пинг над постом (с датой) тоже обновляем — чтобы при смене времени дата подтянулась;
                // AllowedMentions.None, чтобы правка не пинговала роль заново
                if (LfgRenderer.PingContent(group) is { } ping) m.Content = ping;
                m.Embeds = new[] { s.Embed! };
                m.Components = s.Components;
                m.AllowedMentions = AllowedMentions.None;
            });
            group.PostStale = false;
            // Копии поста в других каналах
            foreach (var mirror in group.Mirrors.ToList())
            {
                try
                {
                    if (await GetChannelAsync(mirror.ChannelId) is { } mc)
                        await mc.ModifyMessageAsync(mirror.MessageId, m =>
                        {
                            m.Embeds = new[] { s.Embed! };
                            m.Components = s.Components;
                        });
                }
                catch (Discord.Net.HttpException ex) when (ex.DiscordCode is DiscordErrorCode.UnknownMessage or DiscordErrorCode.UnknownChannel)
                {
                    group.Mirrors.Remove(mirror); // копию удалили вручную (только когда Discord так и сказал — не при сбое/лимите)
                }
                catch (Discord.Net.HttpException ex)
                {
                    logger.LogWarning(ex, "Could not update a copy of LFG post {GroupId}", group.Id);
                }
            }
        }
        catch (Discord.Net.HttpException ex) when (ex.DiscordCode == DiscordErrorCode.UnknownMessage)
        {
            // Пост удалили в Discord вручную — сбора больше нет: закрываем его, убираем копии и уведомления
            // в фоне: вызывающий код может держать замок группы
            _ = Task.Run(() => ForgetDeletedPostAsync(group));
        }
        catch (Discord.Net.HttpException ex)
        {
            // Discord refused / rate limit: the post is behind — the cleanup service retries every minute
            group.PostStale = true;
            logger.LogWarning(ex, "Could not update LFG post {GroupId}", group.Id);
        }
    }

    /// <summary>Пост сбора удалён руками в Discord: сбор закрывается (как «deleted»), его копии и служебные сообщения удаляются.</summary>
    private async Task ForgetDeletedPostAsync(LfgGroup group)
    {
        if (!SafetyValve.Allow(group.GuildId, "lfg-deleted", 5, TimeSpan.FromHours(1), "closing LFG groups whose posts Discord reports as deleted")) return;
        if (!await group.Gate.WaitAsync(TimeSpan.FromMinutes(1))) return;
        try
        {
            if (!store.Groups.TryRemove(group.Id, out _)) return;
            group.IsClosed = true;
            store.RecordClosed(group, "deleted");
            store.SaveGroups();
        }
        finally
        {
            group.Gate.Release();
        }
        try { await DeleteMessagesAsync(group); } catch (Exception) { /* главный пост уже удалён */ }
        logger.LogInformation("LFG post of {GroupId} ({Activity}) was deleted in Discord — group closed", group.Id, group.ActivityName);
    }

    /// <summary>ЛС человеку, которого организатор перевёл из резерва в группу.</summary>
    public async Task NotifyPromotedAsync(LfgGroup group, ulong userId, Slot slot)
    {
        if (!userDm.Allowed(group.GuildId, userId, "lfgPromoted")) return;
        try
        {
            var user = client.GetUser(userId) as IUser ?? await client.Rest.GetUserAsync(userId);
            if (user is null) return;

            var gid = group.GuildId;
            var role = slot.TakenAs ?? slot.Role;
            var sb = new System.Text.StringBuilder();
            sb.AppendText(Tx.Get(gid, "lfg.dm.promoted", ("user", $"<@{(group.OwnerId != 0 ? group.OwnerId : client.CurrentUser.Id)}>"),
                ("role", $"{role.Emoji()} **{role.Label()}**"), ("name", Format.Sanitize(slot.CharacterName ?? "-"))));
            if (group.StartsAt is { } startsAt)
                sb.AppendText(Tx.Get(gid, "lfg.post.starts", ("time", LfgRenderer.FormatTime(startsAt))));

            var embed = new EmbedBuilder()
                .WithTitle(Tx.Get(gid, "lfg.dm.promotedTitle", ("activity", group.ActivityName)))
                .WithDescription(sb.ToString())
                .WithColor(Tx.Color(gid, "color.lfg.promoted"))
                .Build();
            var buttons = new ComponentBuilder()
                .WithButton(Tx.Get(gid, "lfg.dm.openGroup"), style: ButtonStyle.Link, url: JumpUrl(group))
                .Build();

            await user.SendMessageAsync(embed: embed, components: buttons);
        }
        catch (Discord.Net.HttpException)
        {
            // закрытые ЛС — пропускаем
        }
    }

    /// <summary>Напоминание за 10 минут: ответ на пост сбора с упоминанием участников.</summary>
    public async Task SendReminderAsync(LfgGroup group)
    {
        await group.Gate.WaitAsync();
        try
        {
            if (group.Reminded || group.IsClosed) return;
            group.Reminded = true;

            var members = group.Slots.Where(s => s.UserId is not null).Select(s => s.UserId!.Value).ToList();
            if (members.Count > 0 && group.StartsAt is { } startsAt &&
                await GetChannelAsync(group.ChannelId) is { } channel)
            {
                // Большой сбор: в первом сообщении до 60 упоминаний (лимит 2000 символов), остальные — следом
                var mentions = string.Join(" ", members.Take(60).Select(id => $"<@{id}>"));
                // Проверка готовности: кнопка «Готов», нажавшие отмечены 🟢 в посте
                var ready = prefs.Get(group.GuildId).ReadyCheck;
                var comps = ready
                    ? new ComponentBuilder().WithButton(Tx.Get(group.GuildId, "lfg.ready.button"), $"lfg:ready:{group.Id}", ButtonStyle.Success, new Emoji("✅")).Build()
                    : null;
                var message = await channel.SendMessageAsync(
                    Tx.Get(group.GuildId, "lfg.reminder", ("activity", Format.Sanitize(group.ActivityName)),
                        ("time", $"<t:{startsAt.ToUnixTimeSeconds()}:R>"), ("members", mentions))
                    + (ready ? Tx.Line(group.GuildId, "lfg.ready.hint") : ""),
                    allowedMentions: new AllowedMentions { UserIds = members.Take(60).ToList() },
                    components: comps,
                    messageReference: new MessageReference(group.MessageId, failIfNotExists: false));
                group.ReminderMessageId = message.Id;
                foreach (var chunk in members.Skip(60).Chunk(80))
                {
                    var extra = await channel.SendMessageAsync(string.Join(" ", chunk.Select(id => $"<@{id}>")),
                        allowedMentions: new AllowedMentions { UserIds = chunk.ToList() },
                        messageReference: new MessageReference(group.MessageId, failIfNotExists: false));
                    lock (group.NoticeMessageIds) group.NoticeMessageIds.Add(extra.Id);
                }
            }

            store.SaveGroups();
        }
        finally
        {
            group.Gate.Release();
        }
    }

    /// <summary>
    /// Голосовая комната сбора: видят и заходят все (как у категории), говорить могут только участники группы.
    /// Создаёт участник группы или организатор. Удаляется вместе с постом.
    /// </summary>
    public async Task<string> CreateVoiceAsync(LfgGroup group, IUser by)
    {
        await group.Gate.WaitAsync();
        try
        {
            var gid = group.GuildId;
            if (group.IsClosed) return Tx.Get(gid, "lfg.err.groupClosed");
            var guild = client.GetGuild(group.GuildId);
            if (guild is null) return "Server not found.";
            if (group.VoiceChannelId is { } existing && guild.GetVoiceChannel(existing) is not null)
                return Tx.Get(gid, "lfg.voice.exists", ("channel", $"<#{existing}>"));
            if (by.Id != group.OwnerId && group.Slots.All(s => s.UserId != by.Id))
                return Tx.Get(gid, "lfg.voice.onlyMembers");

            var postChannel = guild.GetTextChannel(group.ChannelId);
            var name = $"🔊 {group.ActivityName}";
            if (name.Length > 100) name = name[..100];
            // Категория: заданная в админке (проекта или общая), иначе категория канала с постом
            var category = projects.EffectiveVoiceCategory(group.GuildId, group.ProjectKey) is { } chosen && guild.GetCategoryChannel(chosen) is not null
                ? chosen
                : postChannel?.CategoryId;
            var channel = await guild.CreateVoiceChannelAsync(name, p =>
            {
                if (category is { } cat) p.CategoryId = cat;
                p.PermissionOverwrites = new Optional<IEnumerable<Overwrite>>(VoiceOverwrites(guild, group));
            });
            group.VoiceChannelId = channel.Id;
            store.SaveGroups();
            await RefreshPostAsync(group);
            return Tx.Get(group.GuildId, "lfg.voice.created", ("channel", $"<#{channel.Id}>"));
        }
        catch (Discord.Net.HttpException)
        {
            return Tx.Get(group.GuildId, "lfg.voice.failed");
        }
        finally
        {
            group.Gate.Release();
        }
    }

    /// <summary>@everyone: видеть и заходить, без голоса; участники группы и организатор — с голосом.</summary>
    private List<Overwrite> VoiceOverwrites(SocketGuild guild, LfgGroup group)
    {
        var speaker = OverwritePermissions.InheritAll.Modify(viewChannel: PermValue.Allow, connect: PermValue.Allow,
            speak: PermValue.Allow, stream: PermValue.Allow, useVoiceActivation: PermValue.Allow);
        var list = new List<Overwrite>
        {
            new(guild.EveryoneRole.Id, PermissionTarget.Role,
                OverwritePermissions.InheritAll.Modify(viewChannel: PermValue.Allow, connect: PermValue.Allow,
                    speak: PermValue.Deny, stream: PermValue.Deny)),
            new(client.CurrentUser.Id, PermissionTarget.User, speaker.Modify(manageChannel: PermValue.Allow, moveMembers: PermValue.Allow))
        };
        foreach (var id in group.Slots.Where(s => s.UserId is not null).Select(s => s.UserId!.Value).Append(group.OwnerId).Where(id => id != 0).Distinct())
            list.Add(new Overwrite(id, PermissionTarget.User, speaker));
        return list;
    }

    /// <summary>Состав изменился — голос в комнате сбора только у текущих участников. Вызывать под group.Gate.</summary>
    private async Task SyncVoiceAsync(LfgGroup group)
    {
        if (group.VoiceChannelId is not { } id || client.GetGuild(group.GuildId) is not { } guild ||
            guild.GetVoiceChannel(id) is not { } channel) return;
        try
        {
            var wanted = group.Slots.Where(s => s.UserId is not null).Select(s => s.UserId!.Value).Append(group.OwnerId).Where(id => id != 0).ToHashSet();
            foreach (var ow in channel.PermissionOverwrites.Where(o => o.TargetType == PermissionTarget.User &&
                                                                     o.TargetId != client.CurrentUser.Id && !wanted.Contains(o.TargetId)))
                if (guild.GetUser(ow.TargetId) is { } gone) await channel.RemovePermissionOverwriteAsync(gone);
            foreach (var userId in wanted.Where(u => channel.PermissionOverwrites.All(o => o.TargetId != u)))
                if (guild.GetUser(userId) is { } member)
                    await channel.AddPermissionOverwriteAsync(member, OverwritePermissions.InheritAll.Modify(
                        viewChannel: PermValue.Allow, connect: PermValue.Allow, speak: PermValue.Allow,
                        stream: PermValue.Allow, useVoiceActivation: PermValue.Allow));
        }
        catch (Discord.Net.HttpException ex)
        {
            logger.LogWarning(ex, "Could not sync the voice room of group {GroupId}", group.Id);
        }
    }

    /// <summary>Удалить пост сбора и напоминание (только сообщения самого бота).</summary>
    public async Task DeleteMessagesAsync(LfgGroup group)
    {
        foreach (var mirror in group.Mirrors)
        {
            try
            {
                if (await GetChannelAsync(mirror.ChannelId) is { } mc) await mc.DeleteMessageAsync(mirror.MessageId);
            }
            catch (Discord.Net.HttpException) { /* уже удалена */ }
        }
        if (group.VoiceChannelId is { } voiceId && client.GetGuild(group.GuildId)?.GetVoiceChannel(voiceId) is { } voice)
        {
            try { await voice.DeleteAsync(); }
            catch (Discord.Net.HttpException) { /* уже удалена */ }
        }

        if (await GetChannelAsync(group.ChannelId) is not { } channel) return;
        List<ulong> notices;
        lock (group.NoticeMessageIds) notices = group.NoticeMessageIds.ToList();
        foreach (var id in new[] { (ulong?)group.MessageId, group.ReminderMessageId }.Concat(notices.Select(n => (ulong?)n)))
        {
            if (id is not { } messageId || messageId == 0) continue;
            try { await channel.DeleteMessageAsync(messageId); }
            catch (Discord.Net.HttpException) { /* уже удалено вручную */ }
        }
    }

    public static string JumpUrl(LfgGroup g) => $"https://discord.com/channels/{g.GuildId}/{g.ChannelId}/{g.MessageId}";

    private async Task<IMessageChannel?> GetChannelAsync(ulong channelId)
    {
        if (client.GetChannel(channelId) is IMessageChannel cached) return cached;
        try
        {
            return await client.Rest.GetChannelAsync(channelId) as IMessageChannel;
        }
        catch (Discord.Net.HttpException)
        {
            return null;
        }
    }
}
