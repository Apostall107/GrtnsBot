using LfgBot.Models;

namespace LfgBot.Services;

/// <summary>
/// Кто видит каналы тикета. Видят: заявитель, руководство и наблюдатели проекта, ревьюверы и наблюдатели выбранной кнопки.
/// Человек, указанный лично, важнее роли: добавлен лично — видит, даже если его роль в исключениях; исключён лично — не видит,
/// даже если роль открывает доступ. Роль против роли и один человек в обоих списках — побеждает исключение.
/// Нельзя скрыть только от владельца сервера и администраторов — так устроен Discord.
/// </summary>
public static class TicketAccess
{
    /// <summary>Кнопка подтикета с текущими настройками проекта; удалённая — как была при открытии.</summary>
    public static TicketRecipient? Current(TicketProject project, TicketRecipient? snapshot) =>
        snapshot is null ? null : project.Recipients.Find(r => r.Id == snapshot.Id) ?? snapshot;

    public static HashSet<ulong> HiddenRoles(TicketProject p, TicketRecipient? r) => [.. p.HiddenRoleIds, .. r?.HiddenRoleIds ?? []];
    public static HashSet<ulong> HiddenUsers(TicketProject p, TicketRecipient? r) => [.. p.HiddenUserIds, .. r?.HiddenUserIds ?? []];

    public static bool IsHidden(TicketProject p, TicketRecipient? r, ulong userId, IEnumerable<ulong> roleIds) =>
        HiddenUsers(p, r).Contains(userId) || (!SeeingUsers(p, r).Contains(userId) && roleIds.Any(HiddenRoles(p, r).Contains));

    /// <summary>Роли, которые открывают тикет (без исключённых).</summary>
    public static HashSet<ulong> SeeingRoles(TicketProject p, TicketRecipient? r)
    {
        HashSet<ulong> roles = [.. p.StaffRoleIds, .. p.ViewerRoleIds, .. r?.RoleIds ?? [], .. r?.ViewerRoleIds ?? []];
        roles.ExceptWith(HiddenRoles(p, r));
        return roles;
    }

    /// <summary>Отдельные люди, которым открыт тикет (исключённые ещё не убраны).</summary>
    public static HashSet<ulong> SeeingUsers(TicketProject p, TicketRecipient? r) =>
        [.. p.StaffUserIds, .. p.ViewerUserIds, .. r?.UserIds ?? [], .. r?.ViewerUserIds ?? []];

    /// <summary>
    /// Личные и ролевые права канала: id → (роль ли это, видит ли). Права ролей в Discord складываются, поэтому запрет роли
    /// не помогает тому, у кого есть другая роль с доступом: таким людям доступ закрывается лично.
    /// </summary>
    public static Dictionary<ulong, (bool Role, bool Allow)> Compute(TicketProject p, TicketRecipient? r, ulong applicantId,
        IEnumerable<(ulong Id, IReadOnlyCollection<ulong> Roles)> members)
    {
        var hiddenRoles = HiddenRoles(p, r);
        var hiddenUsers = HiddenUsers(p, r);
        var seeing = SeeingRoles(p, r);
        var result = seeing.ToDictionary(id => id, _ => (Role: true, Allow: true));
        foreach (var id in SeeingUsers(p, r)) result[id] = (false, true);
        foreach (var id in hiddenUsers) result[id] = (false, false);
        if (hiddenRoles.Count > 0)
            foreach (var (id, roles) in members)
                if (!result.ContainsKey(id) && roles.Any(hiddenRoles.Contains) && roles.Any(seeing.Contains))
                    result[id] = (false, false);
        result[applicantId] = (false, true); // свой тикет заявитель видит всегда
        return result;
    }
}
