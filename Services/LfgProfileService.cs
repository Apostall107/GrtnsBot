using Discord;
using Discord.WebSocket;
using LfgBot.Models;

namespace LfgBot.Services;

/// <summary>
/// Профиль персонажа в сборе: класс (одна из ролей сервера, которые есть у игрока) и заметка.
/// Меню показывается под ответом после записи; то же самое — командами /character class и /character note.
/// </summary>
/// <summary>Персонаж в меню выбора при записи: ник, заметка, иконка класса, GS и боевая мощь (CP).</summary>
public sealed record PickerCharacter(string Name, string? Note, string? Icon, int? Gs = null, int? Cp = null,
    string? BuildId = null, string? Build = null, string? Icon2 = null)
{
    /// <summary>Значение пункта меню: имя, у билда — имя и билд.</summary>
    public string Pick => CharacterStore.Pick(Name, BuildId);
    public string Label => Build is null ? Name : $"{Name} — {Build}";
}

public sealed class LfgProfileService(DiscordSocketClient client, LfgStore store, CharacterStore characters, LfgSignupService signup,
    LfgProjectStore projects)
{
    public const string NoClassValue = "0";

    /// <summary>Роли, которые можно выбрать классом в проекте, сверху — старшие.</summary>
    /// <remarks>Заданы классы (LFG → Classes, свои у проекта или общие) — любой из них, роль иметь не нужно.
    /// Не заданы — роли самого игрока (без @everyone и ролей ботов/интеграций).</remarks>
    public IReadOnlyList<SocketRole> ClassRoles(ulong guildId, ulong userId, string? projectKey = null)
    {
        if (client.GetGuild(guildId) is not { } guild) return new List<SocketRole>();
        // Классы проекта (свои или общие) — любой из них, иметь роль не нужно
        var configured = projects.EffectiveClassIcons(guildId, projectKey);
        if (configured.Count > 0)
            return configured.Keys.Select(guild.GetRole).OfType<SocketRole>()
                .OrderByDescending(r => r.Position).ToList();
        // Классы не настроены — как раньше: роли самого игрока
        if (guild.GetUser(userId) is not { } member) return new List<SocketRole>();
        return member.Roles.Where(r => !r.IsEveryone && !r.IsManaged)
            .OrderByDescending(r => r.Position).ToList();
    }

    /// <summary>Персонажи игрока для выбора при записи в этот сбор (проект сбора): имя, заметка, иконка класса.</summary>
    /// <param name="slotRole">Роль записи: показываются только персонажи, чей класс может её играть (LFG → Classes). null — все.</param>
    public IReadOnlyList<PickerCharacter> PickerList(LfgGroup group, ulong userId, SlotRole? slotRole = null)
    {
        return Pickers(group.GuildId, userId, group.ProjectKey)
            .Where(x => slotRole is not { } r || projects.ClassFits(group.GuildId, group.ProjectKey, x.ClassIds, r))
            .Select(x => x.Character).ToList();
    }

    /// <summary>Персонажи игрока в проекте (для выбора организатором при создании сбора).</summary>
    public IReadOnlyList<PickerCharacter> PickerFor(ulong guildId, ulong userId, string? projectKey) =>
        Pickers(guildId, userId, projectKey).Select(x => x.Character).ToList();

    /// <summary>Персонажи проекта; где включены билды — отдельный пункт на каждый билд.</summary>
    private IEnumerable<(PickerCharacter Character, IReadOnlyList<ulong> ClassIds)> Pickers(ulong guildId, ulong userId, string? projectKey)
    {
        var scope = projects.Scope(guildId, projectKey);
        var guild = client.GetGuild(guildId);
        var builds = projects.HasBuilds(guildId, projectKey);
        string? IconOf(ulong? id) => projects.ClassIcon(guildId, id is { } x ? guild?.GetRole(x) : null, projectKey);
        foreach (var name in characters.Get(guildId, userId, scope))
            foreach (var pick in builds ? characters.Picks(guildId, userId, name, scope) : [name])
            {
                var info = characters.GetPlay(guildId, userId, pick, scope);
                var build = info?.Build;
                yield return (new PickerCharacter(name, info?.Comment, IconOf(info?.ClassRoleId), info?.Gs,
                    info?.Armory is { Error: null } a ? a.CombatPower : null, build?.Id,
                    build is null ? null : LfgSignupService.BuildLabel(guild, build), build is null ? null : IconOf(build.ClassRoleId2)),
                    info?.ClassIds ?? []);
            }
    }

    /// <summary>Роль слота для персонажа по его классу (LFG → Classes): первая из ролей класса; null — класс не задан или играет любую.</summary>
    public SlotRole? OwnerSlotRole(ulong guildId, ulong userId, string? characterName, string? projectKey)
    {
        if (characterName is null) return null;
        var info = characters.GetPlay(guildId, userId, characterName, projects.Scope(guildId, projectKey));
        var roles = projects.SlotRolesOf(guildId, projectKey, info?.ClassIds ?? [], out _);
        return roles.Count > 0 ? roles[0] : null;
    }

    /// <summary>Иконка класса для показа (заданная админом или эмодзи роли).</summary>
    public string? Icon(ulong guildId, IRole? role, string? projectKey = null) => projects.ClassIcon(guildId, role, projectKey);

    /// <summary>
    /// Под ответом о записи — только то, что у персонажа ещё не заполнено: меню класса (класса нет) и кнопка «Note &amp; GS» (GS нет).
    /// Всё заполнено — null: класс и GS меняют на сайте (My characters) или командой /character.
    /// </summary>
    public MessageComponent? Controls(LfgGroup group, ulong userId)
    {
        var current = CurrentEntry(group, userId);
        if (current is null) return null;

        var gid = group.GuildId;
        var info = characters.GetPlay(gid, userId, current.Value.Pick, signup.Scope(group));
        // Проект с билдами: вместо одного класса — сразу билд из двух
        var builds = projects.HasBuilds(gid, group.ProjectKey);
        // Привязанный к оружейной: класс и GS приходят оттуда — вручную не спрашиваем
        var needClass = (builds ? info?.Build is null : info?.ClassRoleId is null) && !CharacterStore.IsLinked(info);
        var needGs = info?.Gs is null && !characters.GsFromArmory(gid, info);
        if (!needClass && !needGs) return null;

        var builder = new ComponentBuilder();
        // Только классы, которые могут играть роль, с которой человек записался
        var taken = group.Slots.Find(s => s.UserId == userId) is { } seat ? seat.TakenAs ?? seat.Role : group.FindReserve(userId)?.Role ?? SlotRole.Any;
        var roles = needClass
            ? ClassRoles(group.GuildId, userId, group.ProjectKey).Where(r => builds || projects.ClassFits(gid, group.ProjectKey, r.Id, taken)).ToList()
            : [];
        if (builds && roles.Count < 2) roles = [];
        if (roles.Count > 0)
        {
            var menu = new SelectMenuBuilder()
                .WithCustomId($"lfgp:class:{group.Id}")
                .WithPlaceholder(Tx.Clip(Tx.Get(gid, builds ? "lfg.profile.buildPlaceholder" : "lfg.profile.classPlaceholder", ("name", Trim(current.Value.Name ?? Tx.Get(gid, "lfg.profile.thisCharacter"), 60))), 150));
            if (builds) menu.WithMinValues(2).WithMaxValues(2);
            else menu.AddOption(Tx.Get(gid, "lfg.profile.noClass"), NoClassValue, Tx.Get(gid, "lfg.profile.noClassOption"));
            foreach (var role in roles.Take(24))
            {
                var option = new SelectMenuOptionBuilder()
                    .WithLabel(Trim(role.Name, 100))
                    .WithValue(role.Id.ToString())
                    .WithDefault(current.Value.ClassRoleId == role.Id);
                if (LfgProjectStore.ToEmote(projects.ClassIcon(group.GuildId, role, group.ProjectKey)) is { } emote) option.WithEmote(emote);
                menu.AddOption(option);
            }
            builder.WithSelectMenu(menu, row: 0);
        }

        if (needGs)
            builder.WithButton(Tx.Get(gid, string.IsNullOrEmpty(current.Value.Comment) ? "lfg.profile.note" : "lfg.profile.editNote"),
                $"lfgp:note:{group.Id}", ButtonStyle.Secondary, new Emoji("💬"), row: 1);
        return roles.Count == 0 && !needGs ? null : builder.Build();
    }

    /// <summary>Окно заметки с текущим текстом. null — человека нет в сборе.</summary>
    public Modal? NoteModal(LfgGroup group, ulong userId)
    {
        if (CurrentEntry(group, userId) is not { } current) return null;
        var gs = characters.GetPlay(group.GuildId, userId, current.Pick, signup.Scope(group))?.Gs;
        var gid = group.GuildId;
        return new ModalBuilder()
            .WithTitle(Tx.Get(gid, "lfg.profile.modalTitle"))
            .WithCustomId($"lfgp:notemodal:{group.Id}")
            .AddTextInput(Tx.Get(gid, "lfg.profile.gsLabel"), "gs", TextInputStyle.Short,
                placeholder: Tx.Get(gid, "lfg.profile.gsHint"), maxLength: 6, required: false, value: gs?.ToString())
            .AddTextInput(Tx.Get(gid, "lfg.profile.noteLabel"), "note", TextInputStyle.Paragraph,
                placeholder: Tx.Get(gid, "lfg.profile.noteHint"), maxLength: CharacterStore.MaxCommentLength,
                required: false, value: current.Comment)
            .Build();
    }

    public Task<string> SetClassAsync(string groupId, ulong userId, string value)
    {
        if (!store.Groups.TryGetValue(groupId, out var group)) return Task.FromResult(Tx.Get(0, "lfg.gone"));

        ulong? roleId = null;
        if (value != NoClassValue)
        {
            if (!ulong.TryParse(value, out var id) || ClassRoles(group.GuildId, userId, group.ProjectKey).All(r => r.Id != id))
                return Task.FromResult(Tx.Get(group.GuildId, "lfg.profile.classUnavailable"));
            roleId = id;
        }
        if (CurrentEntry(group, userId) is { } entry &&
            CharacterStore.IsLinked(characters.GetInfo(group.GuildId, userId, entry.Name, signup.Scope(group))))
            return Task.FromResult(Tx.Get(group.GuildId, "char.classArmory", ("name", Format.Sanitize(entry.Name ?? ""))));

        return UpdateAsync(group, userId, info => (true, roleId, false, null),
            roleId is { } r ? Tx.Get(group.GuildId, "lfg.profile.classSet", ("role", $"<@&{r}>")) : Tx.Get(group.GuildId, "lfg.profile.classRemoved"));
    }

    /// <summary>Меню после записи в проекте с билдами: два класса — новый билд персонажа, запись переходит на него.</summary>
    public async Task<string> AddBuildAsync(string groupId, ulong userId, string[] values)
    {
        if (!store.Groups.TryGetValue(groupId, out var group)) return Tx.Get(0, "lfg.gone");
        var gid = group.GuildId;
        var allowed = ClassRoles(gid, userId, group.ProjectKey).Select(r => r.Id).ToHashSet();
        var ids = values.Select(v => ulong.TryParse(v, out var id) ? id : 0).Where(allowed.Contains).Distinct().ToList();
        if (ids.Count != 2) return Tx.Get(gid, "char.buildClasses");

        var scope = signup.Scope(group);
        string name;
        CharacterBuild build;
        await group.Gate.WaitAsync();
        try
        {
            var slot = group.Slots.Find(s => s.UserId == userId);
            SeatProfile? seat = slot is not null ? slot : group.FindReserve(userId);
            if (seat is null) return Tx.Get(gid, "lfg.profile.notInGroup");
            if (string.IsNullOrWhiteSpace(seat.CharacterName)) return Tx.Get(gid, "lfg.profile.noName");
            var taken = slot is not null ? slot.TakenAs ?? slot.Role : group.FindReserve(userId)!.Role;
            if (!projects.ClassFits(gid, group.ProjectKey, ids, taken))
                return Tx.Get(gid, "lfg.profile.buildRole", ("role", $"{taken.Emoji()} {taken.Label()}"));
            name = seat.CharacterName;
            build = new CharacterBuild
            {
                ClassRoleId = ids[0], ClassRoleId2 = ids[1],
                // GS, введённый до выбора билда, лежит у персонажа
                Gs = characters.GetInfo(gid, userId, name, scope)?.Gs
            };
            if (characters.SaveBuild(gid, userId, name, build, out var id, scope) is { } error) return error;
            seat.BuildId = id;
            signup.ApplyProfile(group, userId);
            store.SaveGroups();
            await signup.RefreshPostAsync(group);
        }
        finally
        {
            group.Gate.Release();
        }
        return Tx.Get(gid, "lfg.profile.buildSaved", ("name", Format.Sanitize(name)),
            ("build", Format.Sanitize(LfgSignupService.BuildLabel(client.GetGuild(gid), build))));
    }

    public Task<string> SetCommentAsync(string groupId, ulong userId, string? comment, string? gsText = null)
    {
        if (!store.Groups.TryGetValue(groupId, out var group)) return Task.FromResult(Tx.Get(0, "lfg.gone"));
        var text = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
        int? gs = null;
        if (!string.IsNullOrWhiteSpace(gsText))
        {
            if (!int.TryParse(gsText.Trim(), out var v) || v is < 0 or > 99999) return Task.FromResult(Tx.Get(group.GuildId, "lfg.profile.badGs"));
            gs = v;
        }
        // GS привязанного персонажа — из оружейной: введённое значение не применяется, в ответе — текущий GS
        var pick = CurrentEntry(group, userId)?.Pick;
        if (characters.GetPlay(group.GuildId, userId, pick, signup.Scope(group)) is { } current && characters.GsFromArmory(group.GuildId, current))
            gs = current.Gs;
        return UpdateAsync(group, userId, info => (false, null, true, text),
            Tx.Get(group.GuildId, "lfg.profile.saved",
                ("note", Tx.Get(group.GuildId, text is null ? "lfg.profile.removed" : "lfg.profile.set")),
                ("gs", gs?.ToString() ?? Tx.Get(group.GuildId, "lfg.profile.removed"))),
            name => characters.SetGs(group.GuildId, userId, pick ?? name, gs, signup.Scope(group)));
    }

    /// <summary>
    /// После /character class|note: обновить все активные сборы, где человек записан этим персонажем.
    /// </summary>
    /// <summary>Персонаж переименован: новое имя во всех активных сборах этого проекта (в группе и резерве).</summary>
    public async Task<int> RenameInGroupsAsync(ulong guildId, ulong userId, string oldName, string newName, string? scope = null)
    {
        var updated = 0;
        foreach (var group in store.Groups.Values.Where(g => g.GuildId == guildId && !g.IsClosed && signup.Scope(g) == scope).ToList())
        {
            await group.Gate.WaitAsync();
            try
            {
                var changed = false;
                foreach (var slot in group.Slots.Where(s => s.UserId == userId &&
                             string.Equals(s.CharacterName, oldName, StringComparison.OrdinalIgnoreCase)))
                {
                    slot.CharacterName = newName;
                    changed = true;
                }
                if (group.FindReserve(userId) is { } reserve && string.Equals(reserve.CharacterName, oldName, StringComparison.OrdinalIgnoreCase))
                {
                    reserve.CharacterName = newName;
                    changed = true;
                }
                if (!changed) continue;
                signup.ApplyProfile(group, userId);
                store.SaveGroups();
                await signup.RefreshPostAsync(group);
                updated++;
            }
            finally
            {
                group.Gate.Release();
            }
        }
        return updated;
    }

    public async Task<int> RefreshCharacterAsync(ulong guildId, ulong userId, string name, string? scope = null)
    {
        var updated = 0;
        // Только сборы того же проекта: у разных проектов персонажи с одинаковым именем — разные
        foreach (var group in store.Groups.Values.Where(g => g.GuildId == guildId && !g.IsClosed && signup.Scope(g) == scope).ToList())
        {
            await group.Gate.WaitAsync();
            try
            {
                var entry = CurrentEntry(group, userId);
                if (entry is null || !string.Equals(entry.Value.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                signup.ApplyProfile(group, userId);
                store.SaveGroups();
                await signup.RefreshPostAsync(group);
                updated++;
            }
            finally
            {
                group.Gate.Release();
            }
        }
        return updated;
    }

    private async Task<string> UpdateAsync(LfgGroup group, ulong userId,
        Func<CharacterInfo?, (bool SetClass, ulong? ClassRoleId, bool SetComment, string? Comment)> change, string okText,
        Action<string>? extra = null)
    {
        string? name;
        await group.Gate.WaitAsync();
        try
        {
            if (CurrentEntry(group, userId) is not { } entry) return Tx.Get(group.GuildId, "lfg.profile.notInGroup");
            name = entry.Name;
            if (string.IsNullOrWhiteSpace(name)) return Tx.Get(group.GuildId, "lfg.profile.noName");

            var scope = signup.Scope(group);
            var (setClass, classRoleId, setComment, comment) = change(characters.GetInfo(group.GuildId, userId, name, scope));
            characters.SetInfo(group.GuildId, userId, name, setClass, classRoleId, setComment, comment, scope);
            extra?.Invoke(name);
            signup.ApplyProfile(group, userId);
            store.SaveGroups();
            await signup.RefreshPostAsync(group);
        }
        finally
        {
            group.Gate.Release();
        }

        // Тот же персонаж может стоять и в других сборах
        await RefreshCharacterAsync(group.GuildId, userId, name!, signup.Scope(group));
        return Tx.Get(group.GuildId, "lfg.profile.done", ("result", okText), ("name", Format.Sanitize(name!)));
    }

    private static (string? Name, ulong? ClassRoleId, string? Comment, string? Pick)? CurrentEntry(LfgGroup group, ulong userId)
    {
        if (group.Slots.Find(s => s.UserId == userId) is { } slot) return (slot.CharacterName, slot.ClassRoleId, slot.Comment, slot.Pick);
        if (group.FindReserve(userId) is { } r) return (r.CharacterName, r.ClassRoleId, r.Comment, r.Pick);
        return null;
    }

    private static string Trim(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
