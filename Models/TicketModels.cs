namespace LfgBot.Models;

/// <summary>Проект (игра), в который подаются заявки: WWM, Aion 2 и т.д.</summary>
public sealed class TicketProject
{
    public string Key { get; set; } = IdGen.New();
    public string Name { get; set; } = "";
    /// <summary>Роли, которые выдаются по Approve.</summary>
    public List<ulong> MemberRoleIds { get; set; } = [];
    /// <summary>Роли руководства: видят тикеты проекта и могут нажимать Approve.</summary>
    public List<ulong> StaffRoleIds { get; set; } = [];
    /// <summary>Отдельные люди в руководстве (помимо ролей): видят тикеты, могут Approve / Done.</summary>
    public List<ulong> StaffUserIds { get; set; } = [];
    /// <summary>Отдельные люди, которым можно открыть тикет (помимо ролей OpenRoleIds).</summary>
    public List<ulong> OpenUserIds { get; set; } = [];
    /// <summary>Проект бота (LfgProjectStore), к которому относится эта тикет-система. null — «Общее».</summary>
    public string? GroupProjectKey { get; set; }
    /// <summary>
    /// Подпроект: ключ основного тикет-проекта (вкладка внутри него, напр. WWM → «Заявка на ГВГ»). Подпроект не виден
    /// в основной панели тикетов — только в панелях подпроектов. Открыть его по умолчанию могут участники основного
    /// проекта (роли, выдаваемые его Approve) и его руководство.
    /// </summary>
    public string? ParentKey { get; set; }
    /// <summary>Кто может открыть тикет этого проекта (пусто — все или роли проекта GroupProjectKey). См. OpenRequireAll.</summary>
    public List<ulong> OpenRoleIds { get; set; } = [];
    /// <summary>true — нужны ВСЕ роли из OpenRoleIds; false — достаточно одной.</summary>
    public bool OpenRequireAll { get; set; }
    /// <summary>Категория для каналов тикетов. null — общая категория «Tickets».</summary>
    public ulong? CategoryId { get; set; }
    /// <summary>Свой текст в сообщении тикета: под системной информацией, над кнопками. null — нет блока.</summary>
    public string? CustomText { get; set; }
    /// <summary>Анкета включена: перед созданием тикета заявитель заполняет вопросы (окно Discord или сайт).</summary>
    public bool FormEnabled { get; set; }
    /// <summary>Вопросы анкеты (до 5 — лимит окна Discord).</summary>
    public List<TicketQuestion> Questions { get; set; } = [];
    /// <summary>Закрывать тикет без сообщений N дней (с предупреждением за сутки). null — не закрывать.</summary>
    public int? AutoCloseDays { get; set; }
    /// <summary>
    /// Кнопки подтикетов (например, разбор по билдам): заявитель выбирает одну при открытии. Ревьюверы кнопки видят и ведут
    /// только её тикеты; руководство проекта — все. Пусто — выбора нет.
    /// </summary>
    public List<TicketRecipient> Recipients { get; set; } = [];
    /// <summary>true — на панели подпроектов сразу эти кнопки вместо одной кнопки проекта.</summary>
    public bool RecipientsOnPanel { get; set; }
}

/// <summary>Кнопка подтикета: своё название и вид, свои ревьюверы (роли и/или люди), по желанию свой текст и анкета.</summary>
public sealed class TicketRecipient
{
    /// <summary>Discord: до 25 кнопок в сообщении (5 рядов по 5).</summary>
    public const int MaxRecipients = 25;
    public const int MaxName = 80;

    public string Id { get; set; } = IdGen.New();
    public string Name { get; set; } = "";
    public List<ulong> RoleIds { get; set; } = [];
    public List<ulong> UserIds { get; set; } = [];
    /// <summary>Эмодзи на кнопке (юникод или &lt;:name:id&gt;). null — 🎫.</summary>
    public string? Emoji { get; set; }
    /// <summary>Цвет кнопки: Blurple (по умолчанию) / Grey / Green / Red.</summary>
    public string? Color { get; set; }
    /// <summary>Свой текст в сообщении тикета. null — текст проекта.</summary>
    public string? Text { get; set; }
    /// <summary>true — своя анкета (<see cref="Questions"/>, пусто — без анкеты); false — анкета проекта.</summary>
    public bool OwnForm { get; set; }
    public List<TicketQuestion> Questions { get; set; } = [];
}

/// <summary>Вопрос анкеты проекта.</summary>
public sealed class TicketQuestion
{
    public const int MaxQuestions = 5;
    public const int MaxLabel = 45;
    public const int MaxPlaceholder = 100;

    public string Id { get; set; } = IdGen.New();
    public string Label { get; set; } = "";
    public string? Placeholder { get; set; }
    /// <summary>true — многострочный ответ.</summary>
    public bool Long { get; set; }
    public bool Required { get; set; } = true;
    public int MaxLength { get; set; } = 200;
    /// <summary>Вопрос о дне рождения (ДД.ММ или ДД.ММ.ГГГГ): ответ проверяется и сразу сохраняется в модуль «Дни рождения».</summary>
    public bool Birthday { get; set; }
}

public sealed class TicketAnswer
{
    public string Question { get; set; } = "";
    public string Answer { get; set; } = "";
}

public sealed class Ticket
{
    public string Id { get; set; } = IdGen.New();
    public ulong GuildId { get; set; }
    public string ProjectKey { get; set; } = "";
    public ulong UserId { get; set; }
    public ulong TextChannelId { get; set; }
    public ulong VoiceChannelId { get; set; }
    /// <summary>Сообщение бота с кнопками Approve/Close. null — тикет создан до этого поля (ищется в канале).</summary>
    public ulong? MessageId { get; set; }
    public ulong? ApprovedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>Ответы анкеты.</summary>
    public List<TicketAnswer> Answers { get; set; } = [];
    /// <summary>Когда бот предупредил об авто-закрытии (null — не предупреждал).</summary>
    public DateTimeOffset? WarnedAt { get; set; }
    /// <summary>Кому адресован тикет — копия на момент открытия (как и права каналов). null — всему руководству.</summary>
    public TicketRecipient? Recipient { get; set; }
}

/// <summary>Закрытый тикет в архиве (data/ticket-archive.json).</summary>
public sealed class TicketArchiveEntry
{
    public string Id { get; set; } = "";
    public ulong GuildId { get; set; }
    public string Project { get; set; } = "";
    /// <summary>Ключ тикет-проекта и его основного проекта (для подпроекта) — для фильтра архива по проектам.</summary>
    public string? ProjectKey { get; set; }
    public string? MainProjectKey { get; set; }
    public ulong UserId { get; set; }
    public string UserName { get; set; } = "";
    public DateTimeOffset OpenedAt { get; set; }
    public DateTimeOffset ClosedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>approved / denied / closed / auto-closed</summary>
    public string Outcome { get; set; } = "closed";
    public ulong? ById { get; set; }
    public string? ByName { get; set; }
    public string? Reason { get; set; }
    /// <summary>Кому был адресован тикет (название адресата).</summary>
    public string? Recipient { get; set; }
    public List<TicketAnswer> Answers { get; set; } = [];
}

public sealed class TicketData
{
    public Dictionary<ulong, List<TicketProject>> Projects { get; set; } = new();
    public List<Ticket> Tickets { get; set; } = [];
}

/// <summary>
/// Панель подпроекта: отдельное сообщение с кнопками тикет-систем одного проекта (например, «WWM — заявки»).
/// Публикуется в свой канал; доступ к каждой системе проверяется при нажатии (свои роли или роли проекта).
/// </summary>
public sealed class TicketPanel
{
    public const int MaxPerGuild = 25;
    /// <summary>Discord: до 25 кнопок в сообщении (5 рядов по 5).</summary>
    public const int MaxTypes = 25;

    public string Id { get; set; } = IdGen.New();
    public ulong GuildId { get; set; }
    public string Title { get; set; } = "Tickets";
    public string? Text { get; set; }
    public string? Color { get; set; }
    /// <summary>Проект бота (LfgProjectStore) — для группировки и фильтра систем в редакторе.</summary>
    public string? ProjectKey { get; set; }
    /// <summary>Ключи тикет-систем (TicketProject.Key) в порядке кнопок.</summary>
    public List<string> TicketKeys { get; set; } = [];
    public ulong? ChannelId { get; set; }
    public ulong? MessageId { get; set; }
    /// <summary>Держать панель внизу канала (StickyPanelService).</summary>
    public bool Sticky { get; set; }
}
