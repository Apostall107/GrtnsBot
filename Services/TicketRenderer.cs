using System.Text;
using Discord;
using LfgBot.Models;

namespace LfgBot.Services;

public static class TicketRenderer
{
    public const string DefaultCategoryName = "Tickets";
    /// <summary>Общая категория неактивных тикетов (создаётся скрытой, когда появляется первый).</summary>
    public const string InactiveCategoryName = "Inactive tickets";

    // ---------- Панель в канале ----------
    /// <summary>Тексты по умолчанию — <see cref="PanelDefs.Tickets"/>, свои — из веб-админки (PanelTextStore).</summary>
    public static (Embed Embed, MessageComponent Components) Panel(PanelText? text = null)
    {
        var def = PanelDefs.Tickets;
        var embed = new EmbedBuilder()
            .WithTitle(def.Title(text))
            .WithColor(def.Color(text))
            .WithDescription(def.Description(text))
            .Build();

        var comps = new ComponentBuilder()
            .WithButton(def.Label(text, "start"), "ticket:start", ButtonStyle.Primary, new Emoji("🎫"))
            .Build();

        return (embed, comps);
    }

    // ---------- Выбор проекта ----------
    public static MessageComponent ProjectPicker(ulong gid, IReadOnlyList<TicketProject> projects)
    {
        var menu = new SelectMenuBuilder()
            .WithCustomId("ticket:project")
            .WithPlaceholder(Tx.Get(gid, "ticket.pickPlaceholder"));

        foreach (var p in projects.Take(TicketStore.MaxProjects))
        {
            var desc = Tx.Clip(Tx.Get(gid, "ticket.pickOption", ("project", p.Name)), 100);
            menu.AddOption(p.Name, p.Key, desc.Length == 0 ? null : desc);
        }

        return new ComponentBuilder().WithSelectMenu(menu).Build();
    }

    /// <summary>Кнопки подтикетов проекта — выбор перед анкетой / созданием (эфемерно, после кнопки или пункта проекта).</summary>
    public static MessageComponent RecipientPicker(TicketProject project)
    {
        var builder = new ComponentBuilder();
        for (var i = 0; i < Math.Min(project.Recipients.Count, TicketRecipient.MaxRecipients); i++)
            builder.WithButton(RecipientButton(project, project.Recipients[i], "ticket:to"), row: i / 5);
        return builder.Build();
    }

    /// <summary>Кнопка подтикета; prefix — ticket:to (эфемерный выбор) или ticket:opento (панель в канале).</summary>
    public static ButtonBuilder RecipientButton(TicketProject project, TicketRecipient r, string prefix) => new ButtonBuilder()
        .WithLabel(Tx.Clip(r.Name, 80))
        .WithCustomId($"{prefix}:{project.Key}:{r.Id}")
        .WithEmote(LfgProjectStore.ToEmote(r.Emoji) ?? new Emoji("🎫"))
        .WithStyle(Style(r.Color));

    private static ButtonStyle Style(string? color) => color switch
    {
        "Grey" => ButtonStyle.Secondary, "Green" => ButtonStyle.Success, "Red" => ButtonStyle.Danger, _ => ButtonStyle.Primary
    };

    // ---------- Сообщение внутри тикета ----------
    public const int MaxCustomTextLength = 4000;

    /// <summary>
    /// Сообщение тикета: embed с системной информацией, под ним (если задан) embed со своим текстом проекта,
    /// ниже — кнопки. В тексте {applicant} → упоминание заявителя, {project} → название проекта.
    /// </summary>
    public static (Embed[] Embeds, MessageComponent Components) TicketMessage(Ticket t, TicketProject? p)
    {
        var gid = t.GuildId;
        var sb = new StringBuilder();
        sb.AppendText(Tx.Get(gid, "ticket.msg.applicant", ("user", $"<@{t.UserId}>")));
        if (t.VoiceChannelId != 0) sb.AppendText(Tx.Get(gid, "ticket.msg.voice", ("channel", $"<#{t.VoiceChannelId}>")));
        if (t.Recipient is { } to)
            sb.AppendText(Tx.Get(gid, "ticket.msg.recipient", ("recipient", Format.Sanitize(to.Name)),
                ("mentions", string.Join(", ", to.RoleIds.Select(r => $"<@&{r}>").Concat(to.UserIds.Select(u => $"<@{u}>"))))));
        if (p is not null && p.StaffRoleIds.Count + p.StaffUserIds.Count > 0)
            sb.AppendText(Tx.Get(gid, "ticket.msg.leadership", ("roles", string.Join(", ",
                p.StaffRoleIds.Select(r => $"<@&{r}>").Concat(p.StaffUserIds.Select(u => $"<@{u}>"))))));
        if (p is { MemberRoleIds.Count: > 0 })
            sb.AppendText(Tx.Get(gid, "ticket.msg.roles", ("roles", string.Join(", ", p.MemberRoleIds.Select(r => $"<@&{r}>")))));
        if (t.ClaimedBy is { } claimed && t.InactiveAt is null)
            sb.AppendText(Tx.Get(gid, "ticket.msg.claimed", ("user", $"<@{claimed}>")));
        // Общая подсказка описывает стандартные Approve / Deny / Close — со своими кнопками она была бы неверной
        var status = t.InactiveAt is { } since
            ? Tx.Get(gid, "ticket.msg.inactive", ("time", $"<t:{since.ToUnixTimeSeconds()}:R>"))
            : t.ApprovedBy is { } by
                ? Tx.Get(gid, "ticket.msg.approved", ("user", $"<@{by}>"))
                : p is { Buttons.Count: > 0 } || p is { Recipients.Count: > 0 } ? "" : Tx.Get(gid, "ticket.msg.howTo");
        if (status.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine(status);
        }

        var embed = new EmbedBuilder()
            .WithTitle(Tx.Get(gid, "ticket.msg.title", ("project", DisplayName(p))))
            .WithDescription(sb.ToString())
            .WithColor(Tx.Color(gid, t.InactiveAt is not null ? "color.ticket.inactive" : t.ApprovedBy is null ? "color.ticket.open" : "color.ticket.approved"))
            .WithFooter(Tx.Get(gid, "ticket.msg.footer", ("id", t.Id)))
            .WithTimestamp(t.CreatedAt)
            .Build();

        var embeds = new List<Embed> { embed };
        if (t.Answers.Count > 0)
        {
            var form = new EmbedBuilder().WithTitle(Tx.Get(gid, "ticket.msg.formTitle")).WithColor(Tx.Color(gid, "color.ticket.form"));
            foreach (var a in t.Answers.Take(25))
                form.AddField(Clip(a.Question, 256), Clip(a.Answer, 1024));
            embeds.Add(form.Build());
        }
        // Все embed вместе — не больше 6000 символов, иначе Discord отклонит сообщение (длинная анкета + длинный текст)
        var left = EmbedBuilder.MaxEmbedLength - embeds.Sum(e => e.Length);
        // Свой текст кнопки подтикета — вместо текста проекта
        var customText = p?.Recipients.Find(r => r.Id == t.Recipient?.Id)?.Text ?? p?.CustomText;
        if (p is not null && !string.IsNullOrWhiteSpace(customText) && left > 0)
            embeds.Add(new EmbedBuilder()
                .WithDescription(Clip(ApplyPlaceholders(customText, t, p), left))
                .WithColor(Tx.Color(gid, "color.ticket.custom"))
                .Build());

        // Без ролей на Approve (разбор POV с ментором и т.п.) — «✅ Готово» вместо Approve/Deny
        var withRoles = p is null || p.MemberRoleIds.Count > 0;
        var builder = new ComponentBuilder();
        if (t.InactiveAt is not null)
        {
            // Неактивный видят только администраторы: вернуть в работу или удалить совсем
            builder.WithButton(Tx.Get(gid, "ticket.reopenButton"), $"ticket:reopen:{t.Id}", ButtonStyle.Success, new Emoji("♻️"))
                .WithButton(PanelDefs.Label(gid, PanelDefs.TicketMessage, "close"), $"ticket:close:{t.Id}", ButtonStyle.Danger, new Emoji("🔒"));
            return (embeds.ToArray(), builder.Build());
        }
        void Add(string kind, string label, string emoji, ButtonStyle style, bool disabled, int row = 0)
        {
            var b = p?.ButtonOf(kind);
            if (b is { Enabled: false }) return;
            builder.WithButton(Clip(b?.Label ?? label, 80), $"ticket:{kind}:{t.Id}", b?.Color is null ? style : Style(b.Color),
                LfgProjectStore.ToEmote(b?.Emoji) ?? new Emoji(emoji), disabled: disabled, row: row);
        }
        Add(TicketButton.Approve, withRoles ? PanelDefs.Label(gid, PanelDefs.TicketMessage, "approve") : Tx.Get(gid, "ticket.doneButton"), "✅",
            ButtonStyle.Success, t.ApprovedBy is not null);
        if (withRoles) Add(TicketButton.Deny, PanelDefs.Label(gid, PanelDefs.TicketMessage, "deny"), "❌", ButtonStyle.Secondary, t.ApprovedBy is not null);
        Add(TicketButton.Close, PanelDefs.Label(gid, PanelDefs.TicketMessage, "close"), "🔒", ButtonStyle.Danger, false);
        if (p is not null)
        {
            Add(TicketButton.Claim, Tx.Get(gid, "ticket.claimButton"), "🙋", ButtonStyle.Primary, t.ApprovedBy is not null, 1);
            Add(TicketButton.Ping, Tx.Get(gid, "ticket.pingButton"), "🔔", ButtonStyle.Secondary, t.ApprovedBy is not null, 1);
            Add(TicketButton.Call, Tx.Get(gid, "ticket.callButton"), "📣", ButtonStyle.Secondary, t.ApprovedBy is not null, 1);
        }
        return (embeds.ToArray(), builder.Build());
    }

    private static string Clip(string text, int max) =>
        string.IsNullOrWhiteSpace(text) ? "—" : text.Length <= max ? text : text[..(max - 1)] + "…";

    /// <summary>Окно анкеты проекта (вопросы → поля q0..q4); recipientId — выбранная кнопка подтикета, если есть.</summary>
    public static Modal FormModal(ulong gid, TicketProject p, string? recipientId = null)
    {
        var title = Tx.Get(gid, "ticket.formTitle", ("project", p.Recipients.Find(r => r.Id == recipientId)?.Name ?? p.Name));
        var modal = new ModalBuilder()
            .WithTitle(title.Length <= 45 ? title : title[..45])
            .WithCustomId(recipientId is null ? $"ticket:form:{p.Key}" : $"ticket:formto:{p.Key}:{recipientId}");
        var questions = TicketService.QuestionsOf(p, recipientId);
        for (var i = 0; i < questions.Count; i++)
        {
            var q = questions[i];
            modal.AddTextInput(q.Label, $"q{i}", q.Long ? TextInputStyle.Paragraph : TextInputStyle.Short,
                placeholder: q.Placeholder, maxLength: Math.Clamp(q.MaxLength, 1, 4000), required: q.Required);
        }
        return modal.Build();
    }

    /// <summary>Окно причины отказа.</summary>
    public static Modal DenyModal(ulong gid, string ticketId) => new ModalBuilder()
        .WithTitle(Tx.Get(gid, "ticket.deny.title"))
        .WithCustomId($"ticket:denyok:{ticketId}")
        .AddTextInput(Tx.Get(gid, "ticket.deny.label"), "reason", TextInputStyle.Paragraph,
            placeholder: Tx.Get(gid, "ticket.deny.hint"), maxLength: 500, required: false)
        .Build();

    private static string ApplyPlaceholders(string text, Ticket t, TicketProject p)
    {
        var result = text
            .Replace("{applicant}", $"<@{t.UserId}>", StringComparison.OrdinalIgnoreCase)
            .Replace("{project}", p.Name, StringComparison.OrdinalIgnoreCase);
        return result.Length <= 4096 ? result : result[..4096];
    }

    // ---------- Имена каналов ----------
    /// <summary>Имя основного проекта по ключу (задаёт TicketStore).</summary>
    public static Func<string, (string Name, string? Abbreviation)?> Parent { get; set; } = _ => null;

    /// <summary>Имя для людей: у подпроекта — «Основной · Подпроект».</summary>
    public static string DisplayName(TicketProject? p) =>
        p is null ? "Project" : p.ParentKey is { } k && Parent(k) is { } parent ? $"{parent.Name} · {p.Name}" : p.Name;

    /// <summary>Имя тикета в ответах бота: «PoV · Nameless» (с кнопкой подтикета) или просто проект.</summary>
    public static string TicketName(TicketProject p, TicketRecipient? r) => r is null ? p.Name : $"{p.Name} · {r.Name}";

    /// <summary>
    /// Начало названий каналов: основной проект, подпроект и кнопка — «wwm-pov-nc». Слова, которые уже были, пропускаются;
    /// из нескольких оставшихся берутся первые буквы (числа целиком), одно остаётся как есть. Своя аббревиатура — без сокращения.
    /// </summary>
    public static string ChannelPrefix(TicketProject p, TicketRecipient? to = null)
    {
        var used = new HashSet<string>();
        var parts = new List<string>();
        void Add(string name, string? custom)
        {
            var words = Words(string.IsNullOrWhiteSpace(custom) ? name : custom).Where(w => !used.Contains(w)).Distinct().ToList();
            if (string.IsNullOrWhiteSpace(custom) && words.Count > 1)
                words = [string.Concat(words.Select(w => char.IsDigit(w[0]) ? w : w[..1]))];
            parts.AddRange(words.Where(used.Add));
            used.UnionWith(Words(name));
        }

        if (p.ParentKey is { } k && Parent(k) is { } parent) Add(parent.Name, parent.Abbreviation);
        Add(p.Name, p.Abbreviation);
        if (to is not null) Add(to.Name, to.Abbreviation);
        return parts.Count == 0 ? "ticket" : string.Join('-', parts);
    }

    /// <summary>
    /// Ник заявителя для обоих каналов: имя на сервере или имя профиля — по настройке проекта.
    /// Имя на сервере без букв и цифр (одни эмодзи) текстовому каналу не подходит — тогда имя профиля.
    /// </summary>
    public static string ChannelNick(TicketProject p, IGuildUser user) =>
        p.UsesServerNick() && Words(user.DisplayName).Length > 0 ? user.DisplayName : user.Username;

    /// <summary>Канал тикета: «wwm-pov-nc-ник». Ник (<see cref="ChannelNick"/>) всегда полный.</summary>
    public static string TextChannelName(TicketProject p, string applicant, TicketRecipient? to = null)
    {
        var nick = string.Join('-', Words(applicant));
        var prefix = ChannelPrefix(p, to);
        var max = 100 - nick.Length - 1;
        if (prefix.Length > max) prefix = prefix[..max].TrimEnd('-');
        return nick.Length == 0 ? prefix : $"{prefix}-{nick}";
    }

    public static string VoiceChannelName(TicketProject p, IGuildUser user, TicketRecipient? to = null)
    {
        var name = Tx.Get(user.GuildId, "ticket.voiceName", ("project", ChannelPrefix(p, to)), ("user", ChannelNick(p, user)));
        return name.Length <= 100 ? name : name[..100];
    }

    /// <summary>Слова в нижнем регистре: только буквы и цифры, апостроф слово не делит.</summary>
    private static string[] Words(string value) =>
        new string(value.ToLowerInvariant().Where(c => c is not ('\'' or '’')).Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
