using System.Security.Claims;
using Discord;
using Discord.WebSocket;
using LfgBot.Models;
using LfgBot.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LfgBot.Web;

/// <summary>
/// JSON API веб-админки. Повторяет действия /admin (LFG, Tickets, Temp Voice) и работает
/// с теми же хранилищами, что и бот, поэтому изменения сразу видны и в Discord.
/// ID Discord отдаются строками: в JavaScript числа больше 2^53 теряют точность.
/// </summary>
public static partial class PanelApi
{
    private const int MaxNameLength = 100;
    private const string DefaultCreatorName = "➕ Create room";

    public static void Map(WebApplication app)
    {
        // Кто вошёл — доступно любому вошедшему, чтобы страница могла показать «нет доступа»
        app.MapGet("/api/me", (ClaimsPrincipal user, PanelAccess access, WebPanelState state) =>
        {
            if (user.Identity?.IsAuthenticated != true)
                return Results.Json(new { authenticated = false, loginConfigured = state.LoginConfigured }, statusCode: 401);

            var id = user.UserId();
            var avatar = user.FindFirst(PanelClaims.Avatar)?.Value;
            return Results.Ok(new
            {
                authenticated = true,
                allowed = access.IsAllowed(id),
                isOwner = access.IsOwner(id),
                viewAsMember = access.ViewingAsMember(id),
                isAdmin = access.IsAdmin(id),
                permissions = access.Permissions(id),
                memberGuilds = access.MemberGuilds(id).Select(x => x.ToString()),
                id = id?.ToString(),
                name = user.FindFirst(ClaimTypes.Name)?.Value,
                avatarUrl = avatar is null || id is null ? null : $"https://cdn.discordapp.com/avatars/{id}/{avatar}.png?size=64"
            });
        });

        var api = app.MapGroup("/api")
            .RequireAuthorization(WebPanel.Policy)
            // Журнал: каждое успешное изменение с сайта (см. PanelApi.Audit.cs)
            .AddEndpointFilter(AuditFilter)
            .AddEndpointFilter(async (ctx, next) =>
            {
                // Защита от CSRF: свой заголовок нельзя отправить с чужого сайта без CORS
                var http = ctx.HttpContext;
                if (!HttpMethods.IsGet(http.Request.Method) && http.Request.Headers[WebPanel.CsrfHeader] != "1")
                    return Results.BadRequest(new { error = "Missing X-Panel header." });
                return await next(ctx);
            });

        // Админ видит все сервера бота, участник — только те, где у него роль «участник»
        api.MapGet("/guilds", (ClaimsPrincipal user, PanelAccess access, DiscordSocketClient client, GuildPrefsStore prefs) => Results.Ok(new
        {
            connection = client.ConnectionState.ToString(),
            latency = client.Latency,
            bot = client.CurrentUser is { } me ? new { id = me.Id.ToString(), name = me.Username, avatarUrl = me.GetAvatarUrl() } : null,
            guilds = client.Guilds
                .Where(g => access.IsAdmin(user.UserId()) || access.IsMember(user.UserId(), g.Id))
                .OrderBy(g => g.Name).Select(g => new
            {
                id = g.Id.ToString(),
                name = g.Name,
                isMember = access.IsMember(user.UserId(), g.Id),
                iconUrl = g.IconUrl,
                members = g.MemberCount,
                mascotSeconds = prefs.Get(g.Id).MascotEverySeconds
            })
        }));

        var guild = api.MapGroup("/guilds/{guildId}");
        MapCommon(guild);
        // Каждый модуль — своя группа с проверкой права (владелец бота проходит всегда)
        MapLfg(guild.MapGroup("/lfg").AddEndpointFilter(Require(PanelPermissions.Lfg)));
        var ticketsGroup = guild.MapGroup("/tickets").AddEndpointFilter(Require(PanelPermissions.Tickets));
        MapTickets(ticketsGroup);
        MapVoice(guild.MapGroup("/voice").AddEndpointFilter(Require(PanelPermissions.Voice)));
        MapWelcome(guild.MapGroup("/welcome").AddEndpointFilter(Require(PanelPermissions.Welcome)));
        MapRolePanels(guild.MapGroup("/roles").AddEndpointFilter(Require(PanelPermissions.Roles)));
        var textsGroup = guild.MapGroup("/texts").AddEndpointFilter(Require(PanelPermissions.Texts));
        MapTexts(textsGroup);
        MapPreviews(textsGroup, ticketsGroup);
        MapMember(guild.MapGroup("/me").AddEndpointFilter(RequireMember));
        MapMemberGuild(guild.MapGroup("/me").AddEndpointFilter(RequireMember));
        MapGuides(guild.MapGroup("/me").AddEndpointFilter(RequireMember));
        MapScreenshots(guild.MapGroup("/me").AddEndpointFilter(RequireMember));
        MapMemberArmory(guild.MapGroup("/me").AddEndpointFilter(RequireMember));
        MapMemberRoles(guild.MapGroup("/member-roles").AddEndpointFilter(Require(PanelPermissions.Settings)));
        MapGuideSettings(guild.MapGroup("/lfg").AddEndpointFilter(Require(PanelPermissions.Lfg)));
        MapScreenshotSettings(guild.MapGroup("/lfg").AddEndpointFilter(Require(PanelPermissions.Lfg)));
        MapLfgExtra(guild.MapGroup("/lfg").AddEndpointFilter(Require(PanelPermissions.Lfg)));
        MapGuildTools(guild.MapGroup("/lfg").AddEndpointFilter(Require(PanelPermissions.Lfg)),
            guild.MapGroup("/guild").AddEndpointFilter(Require(PanelPermissions.Guild)),
            guild.MapGroup("/dm-prefs").AddEndpointFilter(Require(PanelPermissions.Settings)));
        MapLog(guild.MapGroup("/log").AddEndpointFilter(Require(PanelPermissions.Log)));
        MapSettings(api.MapGroup("/settings").AddEndpointFilter(Require(PanelPermissions.Settings)));
        // Часовой пояс, автоудаление, напоминание — это настройки LFG: на сайте они во вкладке LFG (право LFG)
        MapSettings(guild.MapGroup("/lfg/settings").AddEndpointFilter(Require(PanelPermissions.Lfg)));
        MapPosts(guild.MapGroup("/posts").AddEndpointFilter(Require(PanelPermissions.Posts)));
        MapAnnounce(guild.MapGroup("/announce").AddEndpointFilter(Require(PanelPermissions.Announce)));
        MapBackup(api.MapGroup("/backup").AddEndpointFilter(Require(PanelPermissions.Access)));
        MapAccess(api.MapGroup("/access").AddEndpointFilter(Require(PanelPermissions.Access)));
        // Только владелец бота (право Access не выдаётся другим)
        MapVoiceNow(guild.MapGroup("/voice-now").AddEndpointFilter(Require(PanelPermissions.Access)));
        MapCharacterTransfer(guild.MapGroup("/characters-transfer").AddEndpointFilter(Require(PanelPermissions.Access)));
        MapBirthdays(guild.MapGroup("/birthdays").AddEndpointFilter(Require(PanelPermissions.Birthdays)));
        MapPages(guild.MapGroup("/pages").AddEndpointFilter(Require(PanelPermissions.Pages)));
        MapChannelNames(guild.MapGroup("/channel-names").AddEndpointFilter(Require(PanelPermissions.ChannelNames)));
        // Медиатека нужна всем, кто пишет посты: объявления, страницы, панели ролей, приветствие
        MapMedia(guild.MapGroup("/media").AddEndpointFilter(RequireAny(PanelPermissions.Media, PanelPermissions.Announce,
            PanelPermissions.Pages, PanelPermissions.Roles, PanelPermissions.Welcome, PanelPermissions.Posts, PanelPermissions.Birthdays)));
    }

    // ================= Общее: сводка, роли, каналы, участники =================

    private static void MapCommon(RouteGroupBuilder g)
    {
        // Общие данные сервера — только для админов (у участника свой раздел /me)
        foreach (var endpoint in MapCommonEndpoints(g)) endpoint.AddEndpointFilter(RequireAnyAdmin);
        foreach (var endpoint in MapMemberCard(g)) endpoint.AddEndpointFilter(RequireAnyAdmin);
        foreach (var endpoint in MapDashboard(g)) endpoint.AddEndpointFilter(RequireAnyAdmin);
    }

    public sealed record SearchRolesBody(List<string>? RoleIds);
    public sealed record MascotBody(int Seconds);

    private static IEnumerable<RouteHandlerBuilder> MapCommonEndpoints(RouteGroupBuilder g)
    {
        yield return g.MapGet("/overview", (ulong guildId, DiscordSocketClient client, ActivityStore activities, LfgStore lfg,
            TicketStore tickets, TempVoiceStore voice, GuildStatsStore stats, [Microsoft.AspNetCore.Mvc.FromServices] TimeService time) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            return Results.Ok(new
            {
                trends = GuildStatsService.Trends(stats, time, guildId, guild.MemberCount, tickets.GetTickets(guildId).Count),
                guild = new { id = guild.Id.ToString(), name = guild.Name, iconUrl = guild.IconUrl, members = guild.MemberCount },
                lfg = new { activities = activities.Get(guildId).Count, groups = ActiveGroups(lfg, guildId).Count },
                tickets = new { projects = tickets.GetProjects(guildId).Count, open = tickets.GetTickets(guildId).Count },
                voice = new { creators = voice.GetCreators(guildId).Count, rooms = LiveRooms(guild, voice).Count }
            });
        });

        // Settings → Quick search: which roles Ctrl+K searches people in
        yield return g.MapGet("/search-roles", (ulong guildId, DiscordSocketClient client, GuildPrefsStore prefs) =>
            client.GetGuild(guildId) is not { } guild ? GuildNotFound()
            : Results.Ok(new { roles = prefs.Get(guildId).SearchRoleIds.Select(id => Role(guild, id)) }));
        yield return g.MapPut("/search-roles", (ulong guildId, SearchRolesBody body, DiscordSocketClient client, GuildPrefsStore prefs) =>
        {
            if (client.GetGuild(guildId) is null) return GuildNotFound();
            var ids = (body.RoleIds ?? []).Select(ParseId).OfType<ulong>().Distinct().ToList();
            prefs.Update(guildId, p => p.SearchRoleIds = ids);
            return Results.Ok();
        }).AddEndpointFilter(Require(PanelPermissions.Settings));

        // Owner tools → Armory auto-update: automatic link & update of characters on a schedule (owner only)
        yield return g.MapGet("/armory-auto", (ulong guildId, GuildPrefsStore prefs, [Microsoft.AspNetCore.Mvc.FromServices] ArmorySyncService sync,
            [Microsoft.AspNetCore.Mvc.FromServices] ArmoryAutoService auto, [Microsoft.AspNetCore.Mvc.FromServices] TimeService time) =>
        {
            var p = prefs.Get(guildId);
            var b = sync.BulkStatus(guildId);
            return Results.Ok(new
            {
                on = p.ArmoryAuto, time = p.ArmoryAutoTime, hours = p.ArmoryAutoHours, zone = time.ZoneName, step = p.ArmoryStepSeconds,
                lastRun = p.ArmoryAutoLastRun?.ToUnixTimeMilliseconds(), next = auto.NextSlot(p.ArmoryAutoTime, p.ArmoryAutoHours).ToUnixTimeMilliseconds(),
                bulk = b is null ? null : new { running = b.Running, total = b.Total, done = b.Done, linked = b.Linked, updated = b.Updated,
                    notFound = b.NotFound, ambiguous = b.Ambiguous, failed = b.Failed, started = b.Started.ToUnixTimeMilliseconds(),
                    finished = b.Finished?.ToUnixTimeMilliseconds(), error = b.Error }
            });
        }).AddEndpointFilter(Require(PanelPermissions.Access));
        yield return g.MapPut("/armory-auto", (ulong guildId, ArmoryAutoBody body, GuildPrefsStore prefs) =>
        {
            prefs.Update(guildId, p =>
            {
                p.ArmoryAuto = body.On;
                if (TimeOnly.TryParse(body.Time, out var t)) p.ArmoryAutoTime = t.ToString("HH:mm");
                p.ArmoryAutoHours = Math.Clamp(body.Hours, 1, 24 * 14);
                if (body.Step is { } st) p.ArmoryStepSeconds = Math.Round(Math.Clamp(st, 0.5, 10), 1);
                p.ArmoryAutoLastRun = DateTimeOffset.UtcNow;   // the new schedule starts from its next time
            });
            return Results.Ok();
        }).AddEndpointFilter(Require(PanelPermissions.Access));

        // Owner tools → Mascot: how often the mascot flies by (owner only)
        yield return g.MapPut("/mascot", (ulong guildId, MascotBody body, DiscordSocketClient client, GuildPrefsStore prefs) =>
        {
            if (client.GetGuild(guildId) is null) return GuildNotFound();
            prefs.Update(guildId, p => p.MascotSeconds = Math.Clamp(body.Seconds, 0, 7 * 86400));
            return Results.Ok();
        }).AddEndpointFilter(Require(PanelPermissions.Access));

        yield return g.MapGet("/roles", (ulong guildId, DiscordSocketClient client) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            return Results.Ok(guild.Roles
                .Where(r => !r.IsEveryone && !r.IsManaged)
                .OrderByDescending(r => r.Position)
                .Select(r => new { id = r.Id.ToString(), name = r.Name, color = r.Colors.PrimaryColor.RawValue == 0 ? null : $"#{r.Colors.PrimaryColor.RawValue:x6}",
                    icon = r.Emoji is { } e && !string.IsNullOrWhiteSpace(e.Name) ? e.Name : null, iconUrl = r.GetIconUrl() }));
        });

        yield return g.MapGet("/channels", (ulong guildId, DiscordSocketClient client) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            var me = guild.CurrentUser;

            var text = guild.TextChannels
                .Where(c => c is not SocketVoiceChannel and not SocketThreadChannel)
                .OrderBy(c => c.Position)
                .Select(c =>
                {
                    var p = me.GetPermissions(c);
                    return new
                    {
                        id = c.Id.ToString(),
                        name = c.Name,
                        category = c.Category?.Name,
                        canPost = p.ViewChannel && p.SendMessages && p.EmbedLinks
                    };
                });
            var voiceChannels = guild.VoiceChannels
                .Where(c => c is not SocketStageChannel)
                .OrderBy(c => c.Position)
                .Select(c => new { id = c.Id.ToString(), name = c.Name, category = c.Category?.Name });
            var categories = guild.CategoryChannels
                .OrderBy(c => c.Position)
                .Select(c => new { id = c.Id.ToString(), name = c.Name });

            return Results.Ok(new { text, voice = voiceChannels, categories });
        });

        yield return g.MapGet("/members", (ulong guildId, string? q, string? scope, DiscordSocketClient client, GuildPrefsStore prefs) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            // Ctrl+K: only people with the roles chosen in Settings (if any)
            var only = scope == "search" ? prefs.Get(guildId).SearchRoleIds : [];
            var query = (q ?? "").Trim();
            bool Has(string? text) => text is not null && text.Contains(query, StringComparison.OrdinalIgnoreCase);
            bool Starts(string? text) => text is not null && text.StartsWith(query, StringComparison.OrdinalIgnoreCase);
            // Ник на сервере, глобальное имя и логин; сначала те, что начинаются с запроса
            var list = guild.Users
                .Where(u => !u.IsBot)
                .Where(u => only.Count == 0 || u.Roles.Any(r => only.Contains(r.Id)))
                .Where(u => query.Length == 0 || Has(u.DisplayName) || Has(u.GlobalName) || Has(u.Username))
                .OrderByDescending(u => query.Length > 0 && (Starts(u.DisplayName) || Starts(u.GlobalName) || Starts(u.Username)))
                .ThenBy(u => u.DisplayName)
                .Take(20)
                .Select(u => Member(guild, u.Id));
            return Results.Ok(list);
        });
    }

    // ================= LFG =================

    private static void MapLfg(RouteGroupBuilder g)
    {
        g.MapGet("/activities", (ulong guildId, DiscordSocketClient client, ActivityStore activities) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            return Results.Ok(activities.Get(guildId).Select(a => new
            {
                key = a.Key,
                name = a.Name,
                role = Role(guild, a.RoleId),
                projectKey = a.ProjectKey,
                minGs = a.MinGs,
                limitByCp = a.LimitByCp
            }));
        });

        g.MapPost("/activities", (ulong guildId, ActivityBody body, DiscordSocketClient client, ActivityStore activities, LfgProjectStore projects) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            var name = (body.Name ?? "").Trim();
            if (name.Length is 0 or > MaxNameLength) return Error($"The name must be 1–{MaxNameLength} characters.");
            if (ParseId(body.RoleId) is not { } roleId || guild.GetRole(roleId) is null) return Error("Pick a role to ping.");
            var projectKey = string.IsNullOrWhiteSpace(body.ProjectKey) ? null : body.ProjectKey;
            if (projectKey is not null && projects.Find(guildId, projectKey) is null) return Error("Project not found.");

            if (body.MinGs is < 0 or > 99999999) return Error("Minimum: 0–99999999.");
            var error = activities.Add(guildId, name, roleId, projectKey, body.MinGs is > 0 ? body.MinGs : null, body.LimitByCp);
            return error is null ? Results.Ok() : Error(error);
        });

        // Переименовать активность / сменить роль. Уже опубликованные сборы не меняются.
        g.MapPut("/activities/{key}", (ulong guildId, string key, ActivityBody body, DiscordSocketClient client, ActivityStore activities) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            var name = (body.Name ?? "").Trim();
            if (name.Length is 0 or > MaxNameLength) return Error($"The name must be 1–{MaxNameLength} characters.");
            if (ParseId(body.RoleId) is not { } roleId || guild.GetRole(roleId) is null) return Error("Pick a role to ping.");
            if (body.MinGs is < 0 or > 99999999) return Error("Minimum: 0–99999999.");
            var error = activities.Update(guildId, key, name, roleId, body.MinGs is > 0 ? body.MinGs : null, body.LimitByCp);
            return error is null ? Results.Ok() : Error(error);
        });

        // Активность → проект (пусто — общая для всех проектов)
        g.MapPut("/activities/{key}/project", (ulong guildId, string key, LfgPanelProjectBody body, ActivityStore activities, LfgProjectStore projects) =>
        {
            var projectKey = string.IsNullOrWhiteSpace(body.ProjectKey) ? null : body.ProjectKey;
            if (projectKey is not null && projects.Find(guildId, projectKey) is null) return Error("Project not found.");
            return activities.SetProject(guildId, key, projectKey) ? Results.Ok() : Error("Activity not found.");
        });

        g.MapDelete("/activities/{key}", (ulong guildId, string key, ActivityStore activities) =>
            activities.Remove(guildId, key) is null ? Error("Activity not found.") : Results.Ok());

        g.MapGet("/groups", async (ulong guildId, DiscordSocketClient client, LfgStore lfg, LfgProjectStore projects) =>
        {
            if (client.GetGuild(guildId) is { } g0) await WarmMembersAsync(client, g0, GroupPeople(lfg, guildId));
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            var defaultProject = projects.DefaultKey(guildId);
            return Results.Ok(ActiveGroups(lfg, guildId).Select(x => new
            {
                id = x.Id,
                projectKey = x.ProjectKey ?? defaultProject,
                activity = x.ActivityName,
                owner = x.OwnerId == 0 ? null : Member(guild, x.OwnerId),
                channel = guild.GetTextChannel(x.ChannelId)?.Name,
                startsAt = x.StartsAt?.ToUnixTimeMilliseconds(),
                expiresAt = x.ExpiresAt.ToUnixTimeMilliseconds(),
                filled = x.FilledCount,
                size = x.Slots.Count,
                jumpUrl = LfgSignupService.JumpUrl(x),
                voiceUrl = x.VoiceChannelId is { } vc ? $"https://discord.com/channels/{x.GuildId}/{vc}" : null,
                started = x.StartsAt is null || x.StartsAt <= DateTimeOffset.UtcNow,
                requirements = x.HasRequirements ? new { roles = x.RequiredRoleIds.Select(id => Role(guild, id)), minGs = x.MinGs, limitByCp = x.LimitByCp } : null,
                note = x.Note,
                history = x.History.AsEnumerable().Reverse().Take(100).Select(h => new { at = h.At.ToUnixTimeMilliseconds(), member = Member(guild, h.UserId), text = h.Text }),
                slots = x.Slots.Select(s => new
                {
                    role = (s.TakenAs ?? s.Role).Label(),
                    emoji = (s.TakenAs ?? s.Role).Emoji(),
                    slotRole = s.Role.Label(),
                    locked = s.Locked,
                    member = s.UserId is { } u ? Member(guild, u) : null,
                    character = s.CharacterName,
                    classRole = s.ClassRoleId is { } cr ? Role(guild, cr) : null,
                    classIcon = s.ClassIcon,
                    classRole2 = s.ClassRoleId2 is { } s2 ? Role(guild, s2) : null,
                    classIcon2 = s.ClassIcon2,
                    build = s.Build,
                    comment = s.Comment,
                    gs = s.Gs,
                            cp = s.Cp,
                    attended = s.Attended,
                    requiredRole = SlotRequiredRole(guild, s),
                    requiredClasses = SlotClasses(guild, s),
                    ready = s.Ready,
                    noRequirement = x.RequiredRoleIds.Count > 0 && s.Requirement == SlotRequirement.Open
                }),
                reserve = x.Reserve.Select(r => new
                {
                    attended = x.NoShows.Any(n => n.UserId == r.UserId) ? false : (bool?)null,
                    role = r.Role.Label(),
                    emoji = r.Role.Emoji(),
                    member = Member(guild, r.UserId),
                    character = r.CharacterName,
                    classRole = r.ClassRoleId is { } rr ? Role(guild, rr) : null,
                    classIcon = r.ClassIcon,
                    classRole2 = r.ClassRoleId2 is { } r2 ? Role(guild, r2) : null,
                    classIcon2 = r.ClassIcon2,
                    build = r.Build,
                    comment = r.Comment,
                    gs = r.Gs,
                            cp = r.Cp
                })
            }));
        });

        g.MapPost("/groups/{groupId}/close", async (ulong guildId, string groupId, LfgStore lfg, LfgSignupService signup) =>
        {
            if (!lfg.Groups.TryGetValue(groupId, out var group) || group.GuildId != guildId)
                return Error("This group is no longer active.");

            await group.Gate.WaitAsync();
            try
            {
                if (lfg.Groups.TryRemove(groupId, out _))
                {
                    group.IsClosed = true;
                    lfg.RecordClosed(group, "force-closed");
                    lfg.SaveGroups();
                    await signup.DeleteMessagesAsync(group); // пост и напоминание
                }
            }
            finally
            {
                group.Gate.Release();
            }
            return Results.Ok();
        });

        // ?project=key — панель сразу привязывается к проекту (сборы с неё идут под этот проект)
        g.MapPost("/panel", (ulong guildId, string? project, ChannelBody body, DiscordSocketClient client, PanelService panels,
            PanelTextStore texts, LfgProjectStore projects) =>
        {
            var key = string.IsNullOrWhiteSpace(project) ? null : project;
            if (key is not null && projects.Find(guildId, key) is null) return Task.FromResult(Error("Project not found."));
            return PostAsync(client, guildId, body.ChannelId, async ch =>
            {
                var message = await panels.PostAsync(ch, guildId, "lfg");
                if (key is not null) texts.SetPanelProject(guildId, "lfg", message.Id, key);
            });
        });
    }

    // ================= Tickets =================

    private static object QuestionDto(TicketQuestion q) => new
    {
        id = q.Id, label = q.Label, placeholder = q.Placeholder, @long = q.Long, required = q.Required, maxLength = q.MaxLength, birthday = q.Birthday
    };

    private static object RecipientDto(SocketGuild guild, TicketRecipient r) => new
    {
        id = r.Id, name = r.Name, abbreviation = r.Abbreviation, roles = r.RoleIds.Select(id => Role(guild, id)), users = r.UserIds.Select(id => Member(guild, id)),
        emoji = r.Emoji, color = r.Color ?? "Blurple", text = r.Text, ownForm = r.OwnForm, questions = r.Questions.Select(QuestionDto),
        access = AccessDto(guild, r.ViewerRoleIds, r.ViewerUserIds, r.HiddenRoleIds, r.HiddenUserIds)
    };

    /// <summary>Наблюдатели и исключения проекта или кнопки.</summary>
    private static object AccessDto(SocketGuild guild, List<ulong> viewerRoles, List<ulong> viewerUsers, List<ulong> hiddenRoles, List<ulong> hiddenUsers) => new
    {
        viewerRoles = viewerRoles.Select(id => Role(guild, id)), viewerUsers = viewerUsers.Select(id => Member(guild, id)),
        hiddenRoles = hiddenRoles.Select(id => Role(guild, id)), hiddenUsers = hiddenUsers.Select(id => Member(guild, id))
    };

    private static (List<ulong> ViewerRoles, List<ulong> ViewerUsers, List<ulong> HiddenRoles, List<ulong> HiddenUsers) ParseAccess(SocketGuild guild, TicketAccessBody a)
    {
        List<ulong> Roles(List<string>? ids) => ParseIds(ids).Where(id => guild.GetRole(id) is not null && id != guild.EveryoneRole.Id).Take(10).ToList();
        List<ulong> Users(List<string>? ids) => ParseIds(ids).Take(25).ToList();
        return (Roles(a.ViewerRoleIds), Users(a.ViewerUserIds), Roles(a.HiddenRoleIds), Users(a.HiddenUserIds));
    }

    private static object ButtonDto(TicketProject p, string kind)
    {
        var b = p.ButtonOf(kind);
        return new { kind, enabled = b.Enabled, label = b.Label, emoji = b.Emoji, color = b.Color, who = b.Who, toInactive = b.ToInactive };
    }

    private static (List<TicketButton>? Buttons, string? Error) ParseTicketButtons(List<TicketButtonBody> body)
    {
        var buttons = new List<TicketButton>();
        foreach (var kind in TicketButton.Kinds)
        {
            if (body.Find(b => b.Kind == kind) is not { } b) continue;
            var label = string.IsNullOrWhiteSpace(b.Label) ? null : b.Label.Trim();
            if (label is { Length: > 80 }) return (null, "Button in the ticket: up to 80 characters.");
            var emoji = string.IsNullOrWhiteSpace(b.Emoji) ? null : b.Emoji.Trim();
            if (emoji is not null && !Emote.TryParse(emoji, out _) && !Emoji.TryParse(emoji, out _))
                return (null, "Button in the ticket: use one emoji (😀) or a server emoji (<:name:id>).");
            buttons.Add(new TicketButton
            {
                Kind = kind, Enabled = b.Enabled, Label = label, Emoji = emoji, ToInactive = b.ToInactive,
                Who = b.Who is TicketButton.Reviewers or TicketButton.Staff or TicketButton.Anyone ||
                      (b.Who is TicketButton.Applicant or TicketButton.ApplicantStaff && TicketButton.ForApplicant.Contains(kind)) ? b.Who : null,
                Color = b.Color is "Blurple" or "Grey" or "Green" or "Red" ? b.Color : null
            });
        }
        return (buttons, null);
    }

    /// <summary>
    /// Исключать можно только тех, кто иначе видел бы тикет, и не администраторов (от них Discord канал не скроет).
    /// Проверяются только новые записи: старые могли устареть, когда у людей сменились роли.
    /// </summary>
    private static string? CheckHidden(SocketGuild guild, TicketProject before, TicketProject after)
    {
        bool Sees(TicketProject p, TicketRecipient? r, SocketGuildUser u) => TicketAccess.SeeingUsers(p, r).Contains(u.Id) ||
            u.Roles.Any(x => p.StaffRoleIds.Contains(x.Id) || p.ViewerRoleIds.Contains(x.Id) || r?.RoleIds.Contains(x.Id) == true || r?.ViewerRoleIds.Contains(x.Id) == true);
        string? Check(TicketRecipient? r, IEnumerable<ulong> roles, IEnumerable<ulong> users)
        {
            // Исключение проекта действует на все кнопки: достаточно, чтобы человек видел тикеты хотя бы одной
            var scopes = r is null && after.Recipients.Count > 0 ? after.Recipients.Cast<TicketRecipient?>().ToList() : [r];
            var at = r is null ? "" : $"Button \"{r.Name}\": ";
            foreach (var id in roles)
            {
                if (guild.GetRole(id) is not { } role) continue;
                if (role.Permissions.Administrator) return $"{at}@{role.Name} has the Administrator permission — Discord always shows it every channel.";
                if (!scopes.Any(s => after.StaffRoleIds.Contains(id) || after.ViewerRoleIds.Contains(id) || s?.RoleIds.Contains(id) == true ||
                        s?.ViewerRoleIds.Contains(id) == true || role.Members.Any(m => Sees(after, s, m))))
                    return $"{at}nobody with @{role.Name} sees these tickets anyway — remove it from “Hidden from”.";
            }
            foreach (var id in users)
            {
                if (guild.GetUser(id) is not { } user) continue;
                if (user.GuildPermissions.Administrator) return $"{at}{user.DisplayName} is an administrator — Discord always shows them every channel.";
                if (!scopes.Any(s => Sees(after, s, user))) return $"{at}{user.DisplayName} doesn't see these tickets anyway — remove them from “Hidden from”.";
            }
            return null;
        }
        if (Check(null, after.HiddenRoleIds.Except(before.HiddenRoleIds), after.HiddenUserIds.Except(before.HiddenUserIds)) is { } error) return error;
        foreach (var r in after.Recipients)
        {
            var old = before.Recipients.Find(x => x.Id == r.Id);
            if (Check(r, r.HiddenRoleIds.Except(old?.HiddenRoleIds ?? []), r.HiddenUserIds.Except(old?.HiddenUserIds ?? [])) is { } e) return e;
        }
        return null;
    }

    /// <summary>Роли ревьюверов, которых Discord не уведомит: упоминать роль нельзя, а у бота нет Mention Everyone.</summary>
    private static string? PingWarning(SocketGuild guild, TicketProject p)
    {
        if (guild.CurrentUser.GuildPermissions.MentionEveryone) return null;
        var silent = (p.Recipients.Count > 0 ? p.Recipients.SelectMany(r => r.RoleIds) : p.StaffRoleIds).Distinct()
            .Select(guild.GetRole).Where(r => r is { IsMentionable: false }).Select(r => "@" + r.Name).ToList();
        return silent.Count == 0 ? null
            : $"Saved, but {string.Join(", ", silent)} won't be notified about new tickets: allow everyone to mention the role, or give the bot “Mention @everyone, @here and All Roles”.";
    }

    /// <summary>Настройки, от которых зависят открытые тикеты: доступ и кнопки (изменились — обновить их).</summary>
    private static string TicketLook(TicketProject p) => System.Text.Json.JsonSerializer.Serialize(new
    {
        p.StaffRoleIds, p.StaffUserIds, p.MemberRoleIds, p.ViewerRoleIds, p.ViewerUserIds, p.HiddenRoleIds, p.HiddenUserIds, p.Buttons,
        Recipients = p.Recipients.Select(r => new { r.Id, r.RoleIds, r.UserIds, r.ViewerRoleIds, r.ViewerUserIds, r.HiddenRoleIds, r.HiddenUserIds })
    });

    /// <summary>Что из тикет-проекта видно на опубликованных панелях (изменилось — панели перерисовать).</summary>
    private static string PanelLook(TicketProject p) => p.Name + (p.RecipientsOnPanel
        ? "\n" + string.Join("\n", p.Recipients.Select(r => $"{r.Id}|{r.Name}|{r.Emoji}|{r.Color}")) : "");

    /// <summary>Поменялся ли свой текст у существующих кнопок (тогда перерисовать открытые тикеты).</summary>
    private static bool ButtonTextsChanged(TicketProject existing, List<TicketRecipient> updated) =>
        existing.Recipients.Any(o => updated.Find(r => r.Id == o.Id)?.Text != o.Text);

    /// <summary>Анкета из формы: до 5 вопросов (лимит окна Discord), подпись до 45 символов.</summary>
    private static (List<TicketQuestion>? Questions, string? Error) ParseQuestions(List<QuestionBody> body)
    {
        if (body.Count > TicketQuestion.MaxQuestions) return (null, $"Up to {TicketQuestion.MaxQuestions} questions (Discord form limit).");
        var questions = new List<TicketQuestion>();
        foreach (var q in body)
        {
            var label = (q.Label ?? "").Trim();
            if (label.Length is 0 or > TicketQuestion.MaxLabel) return (null, $"Question text: 1–{TicketQuestion.MaxLabel} characters.");
            var placeholder = string.IsNullOrWhiteSpace(q.Placeholder) ? null : q.Placeholder.Trim();
            if (placeholder is { Length: > TicketQuestion.MaxPlaceholder }) return (null, $"Hint: up to {TicketQuestion.MaxPlaceholder} characters.");
            questions.Add(new TicketQuestion
            {
                Id = string.IsNullOrWhiteSpace(q.Id) ? IdGen.New() : q.Id,
                Label = label,
                Placeholder = placeholder,
                Required = q.Required,
                Birthday = q.Birthday,
                Long = !q.Birthday && q.Long,
                MaxLength = q.Birthday ? 10 : Math.Clamp(q.MaxLength ?? (q.Long ? 1000 : 200), 1, 4000)
            });
        }
        return (questions, null);
    }

    private static string? CleanAbbreviation(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Кнопки подтикетов из формы проекта.</summary>
    private static (List<TicketRecipient>? Recipients, string? Error) ParseRecipients(SocketGuild guild, TicketProject existing, List<RecipientBody> body)
    {
        if (body.Count > TicketRecipient.MaxRecipients) return (null, $"Up to {TicketRecipient.MaxRecipients} buttons (Discord limit per message).");
        var recipients = new List<TicketRecipient>();
        foreach (var r in body)
        {
            var label = (r.Name ?? "").Trim();
            if (label.Length is 0 or > TicketRecipient.MaxName) return (null, $"Button text: 1–{TicketRecipient.MaxName} characters.");
            if (recipients.Any(x => x.Name.Equals(label, StringComparison.OrdinalIgnoreCase))) return (null, $"Button \"{label}\" is listed twice.");
            if (r.Abbreviation?.Trim().Length > TicketRecipient.MaxAbbreviation) return (null, $"Button \"{label}\": abbreviation — up to {TicketRecipient.MaxAbbreviation} characters.");
            var emoji = string.IsNullOrWhiteSpace(r.Emoji) ? null : r.Emoji.Trim();
            if (emoji is not null && !Emote.TryParse(emoji, out _) && !Emoji.TryParse(emoji, out _))
                return (null, $"Button \"{label}\": use one emoji (😀) or a server emoji (<:name:id>).");
            var text = string.IsNullOrWhiteSpace(r.Text) ? null : r.Text.Trim();
            if (text is { Length: > TicketRenderer.MaxCustomTextLength })
                return (null, $"Button \"{label}\": the ticket text is limited to {TicketRenderer.MaxCustomTextLength} characters.");
            var (questions, formError) = ParseQuestions(r.Questions ?? []);
            if (questions is null) return (null, $"Button \"{label}\": {formError}");
            // Без id (только что добавлена и сохранена ещё раз) — по названию, чтобы опубликованные кнопки не устарели
            var known = existing.Recipients.Find(x => r.Id is null ? x.Name.Equals(label, StringComparison.OrdinalIgnoreCase) : x.Id == r.Id);
            var item = new TicketRecipient
            {
                Id = known is not null && recipients.All(x => x.Id != known.Id) ? known.Id : IdGen.New(),
                Name = label,
                Abbreviation = r.Abbreviation is null ? known?.Abbreviation : CleanAbbreviation(r.Abbreviation),
                RoleIds = ParseIds(r.RoleIds).Where(id => guild.GetRole(id) is not null).Distinct().Take(10).ToList(),
                UserIds = ParseIds(r.UserIds).Distinct().Take(25).ToList(),
                Emoji = emoji,
                Color = r.Color is "Grey" or "Green" or "Red" ? r.Color : null,
                Text = text,
                OwnForm = r.OwnForm,
                Questions = questions
            };
            if (r.Access is { } access) (item.ViewerRoleIds, item.ViewerUserIds, item.HiddenRoleIds, item.HiddenUserIds) = ParseAccess(guild, access);
            else if (known is not null) (item.ViewerRoleIds, item.ViewerUserIds, item.HiddenRoleIds, item.HiddenUserIds) =
                (known.ViewerRoleIds, known.ViewerUserIds, known.HiddenRoleIds, known.HiddenUserIds);
            if (item.RoleIds.Count + item.UserIds.Count == 0) return (null, $"Button \"{label}\": add at least one reviewer (a role or a person).");
            recipients.Add(item);
        }
        return (recipients, null);
    }

    private static void MapTickets(RouteGroupBuilder g)
    {
        // Проекты бота — чтобы привязать к ним тикет-системы (панели подпроектов)
        g.MapGet("/groups", (ulong guildId, [Microsoft.AspNetCore.Mvc.FromServices] LfgProjectStore lfgProjects) =>
            Results.Ok(lfgProjects.GetProjects(guildId).Select(p => new { key = p.Key, name = p.Name })));

        MapTicketPanels(g);
        g.MapGet("/emojis", (ulong guildId, DiscordSocketClient client) => EmojisAsync(guildId, client));

        g.MapGet("/projects", (ulong guildId, DiscordSocketClient client, TicketStore tickets) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            var open = tickets.GetTickets(guildId);
            return Results.Ok(tickets.GetProjects(guildId).Select(p => new
            {
                key = p.Key,
                name = p.Name,
                staffRoles = p.StaffRoleIds.Select(id => Role(guild, id)),
                staffUsers = p.StaffUserIds.Select(id => Member(guild, id)),
                openUsers = p.OpenUserIds.Select(id => Member(guild, id)),
                recipients = p.Recipients.Select(r => RecipientDto(guild, r)),
                recipientsOnPanel = p.RecipientsOnPanel,
                memberRoles = p.MemberRoleIds.Select(id => Role(guild, id)),
                openRoles = p.OpenRoleIds.Select(id => Role(guild, id)),
                openRequireAll = p.OpenRequireAll,
                groupProjectKey = p.GroupProjectKey,
                parentKey = p.ParentKey,
                category = p.CategoryId is { } c ? new { id = c.ToString(), name = guild.GetCategoryChannel(c)?.Name } : null,
                customText = p.CustomText,
                formEnabled = p.FormEnabled,
                questions = p.Questions.Select(QuestionDto),
                autoCloseDays = p.AutoCloseDays,
                access = AccessDto(guild, p.ViewerRoleIds, p.ViewerUserIds, p.HiddenRoleIds, p.HiddenUserIds),
                buttons = TicketButton.Kinds.Select(k => ButtonDto(p, k)),
                voiceChannel = p.VoiceChannel,
                abbreviation = p.Abbreviation,
                serverNick = p.UsesServerNick(),
                inactiveDeleteDays = p.InactiveDeleteDays,
                inactiveCategoryId = p.InactiveCategoryId?.ToString(),
                open = open.Count(t => t.ProjectKey == p.Key)
            }));
        });

        g.MapPost("/projects", (ulong guildId, ProjectBody body, DiscordSocketClient client, TicketStore tickets) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            var name = (body.Name ?? "").Trim();
            if (name.Length is 0 or > MaxNameLength) return Error($"The name must be 1–{MaxNameLength} characters.");
            // Роль на Approve необязательна: тикет без ролей (разбор POV с ментором) закрывается кнопкой «Готово»
            ulong? roleId = ParseId(body.MemberRoleId) is { } rid && guild.GetRole(rid) is not null ? rid : null;
            if (!string.IsNullOrWhiteSpace(body.MemberRoleId) && roleId is null) return Error("That role no longer exists.");

            var group = string.IsNullOrWhiteSpace(body.GroupProjectKey) ? null : body.GroupProjectKey;
            var parent = string.IsNullOrWhiteSpace(body.ParentKey) ? null : body.ParentKey;
            if (parent is not null && tickets.FindProject(guildId, parent) is not { ParentKey: null })
                return Error("The main project must be a main (top-level) project.");
            var error = tickets.AddProject(guildId, name, roleId, group, parent);
            if (error is not null) return Error(error);
            var created = tickets.GetProjects(guildId).FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            return Results.Ok(new { key = created?.Key });
        });

        g.MapPut("/projects/{key}", async (ulong guildId, string key, ProjectUpdateBody body, DiscordSocketClient client,
            TicketStore tickets, TicketMessageService ticketMessages, TicketService service, [Microsoft.AspNetCore.Mvc.FromServices] TicketPanelService ticketPanels) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            var existing = tickets.FindProject(guildId, key);
            if (existing is null) return Error("This project no longer exists.");

            var staff = ParseIds(body.StaffRoleIds).Where(id => guild.GetRole(id) is not null).Take(10).ToList();
            var staffUsers = body.StaffUserIds is null ? null : ParseIds(body.StaffUserIds).Distinct().Take(25).ToList();
            var openUsers = body.OpenUserIds is null ? null : ParseIds(body.OpenUserIds).Distinct().Take(50).ToList();
            var members = ParseIds(body.MemberRoleIds).Where(id => guild.GetRole(id) is not null).Take(10).ToList();
            var openRoles = ParseIds(body.OpenRoleIds).Where(id => guild.GetRole(id) is not null).Take(10).ToList();
            // Подпроект: основной проект должен существовать, быть верхнего уровня; у самого проекта не должно быть подпроектов
            var parentChange = body.ParentKey;
            if (parentChange is { Length: > 0 } newParent)
            {
                if (newParent == key) return Error("A project can't be a sub-project of itself.");
                if (tickets.FindProject(guildId, newParent) is not { ParentKey: null })
                    return Error("The main project must be a main (top-level) project.");
                if (tickets.GetProjects(guildId).Any(x => x.ParentKey == key))
                    return Error("This project has sub-projects itself — it can't become a sub-project.");
            }
            ulong? category = ParseId(body.CategoryId) is { } c && guild.GetCategoryChannel(c) is not null ? c : null;
            var text = string.IsNullOrWhiteSpace(body.CustomText) ? null : body.CustomText.Trim();
            if (text is { Length: > TicketRenderer.MaxCustomTextLength })
                return Error($"The ticket text is limited to {TicketRenderer.MaxCustomTextLength} characters.");

            List<TicketQuestion>? questions = null;
            if (body.Questions is not null)
            {
                (questions, var formError) = ParseQuestions(body.Questions);
                if (formError is not null) return Error(formError);
            }
            // Кнопки подтикетов: название и хотя бы одна роль или человек (null — форма их не прислала, не менять)
            List<TicketRecipient>? recipients = null;
            if (body.Recipients is not null)
            {
                (recipients, var buttonError) = ParseRecipients(guild, existing, body.Recipients);
                if (buttonError is not null) return Error(buttonError);
            }
            var onPanel = body.RecipientsOnPanel ?? existing.RecipientsOnPanel;
            if (ticketPanels.CheckPanels(guildId, [new TicketProject { Key = key, Recipients = recipients ?? existing.Recipients, RecipientsOnPanel = onPanel }]) is { } tooMany)
                return Error(tooMany);
            if (body.FormEnabled == true && (questions ?? existing.Questions).Count == 0) return Error("Add at least one question to enable the form.");
            if (body.Abbreviation?.Trim().Length > TicketRecipient.MaxAbbreviation) return Error($"Abbreviation: up to {TicketRecipient.MaxAbbreviation} characters.");
            if (body.InactiveDeleteDays is < 0 or > 3650) return Error("Delete inactive tickets: 1–3650 days (0 = never).");
            List<TicketButton>? buttons = null;
            if (body.Buttons is not null)
            {
                (buttons, var buttonsError) = ParseTicketButtons(body.Buttons);
                if (buttonsError is not null) return Error(buttonsError);
                var shown = new TicketProject { Buttons = buttons! };
                if (!TicketButton.Finishing.Any(k => (k != TicketButton.Deny || members.Count > 0) && shown.ButtonOf(k).Enabled))
                    return Error("Leave at least one button inside the ticket — otherwise nobody could finish it.");
            }
            var access = body.Access is null ? (existing.ViewerRoleIds, existing.ViewerUserIds, existing.HiddenRoleIds, existing.HiddenUserIds) : ParseAccess(guild, body.Access);
            if (CheckHidden(guild, existing, new TicketProject
                {
                    StaffRoleIds = staff, StaffUserIds = staffUsers ?? existing.StaffUserIds, Recipients = recipients ?? existing.Recipients,
                    ViewerRoleIds = access.Item1, ViewerUserIds = access.Item2, HiddenRoleIds = access.Item3, HiddenUserIds = access.Item4
                }) is { } hiddenError) return Error(hiddenError);
            if (body.AutoCloseDays is < 2 or > 90) return Error("Auto-close: 2–90 days (empty = off).");
            var newName = string.IsNullOrWhiteSpace(body.Name) ? existing.Name : body.Name.Trim();
            if (newName.Length > MaxNameLength) return Error($"The name must be 1–{MaxNameLength} characters.");
            if (tickets.GetProjects(guildId).Any(x => x.Key != key && x.Name.Equals(newName, StringComparison.OrdinalIgnoreCase)))
                return Error($"Project \"{newName}\" already exists.");

            var textChanged = text != existing.CustomText || newName != existing.Name ||
                (recipients is not null && ButtonTextsChanged(existing, recipients));
            // existing меняется при сохранении — вид панелей запомнить до него
            var panelBefore = PanelLook(existing);
            var lookBefore = TicketLook(existing);
            tickets.UpdateProject(guildId, key, p =>
            {
                p.StaffRoleIds = staff;
                if (staffUsers is not null) p.StaffUserIds = staffUsers;
                if (openUsers is not null) p.OpenUserIds = openUsers;
                if (recipients is not null) p.Recipients = recipients;
                p.RecipientsOnPanel = onPanel;
                p.MemberRoleIds = members;
                p.OpenRoleIds = openRoles;
                if (body.OpenRequireAll is { } ora) p.OpenRequireAll = ora;
                if (body.GroupProjectKey is { } gk) p.GroupProjectKey = gk.Length == 0 ? null : gk;
                if (parentChange is { } pc) p.ParentKey = pc.Length == 0 ? null : pc;
                p.CategoryId = category;
                p.CustomText = text;
                if (body.FormEnabled is { } fe) p.FormEnabled = fe;
                if (questions is not null) p.Questions = questions;
                p.AutoCloseDays = body.AutoCloseDays;
                (p.ViewerRoleIds, p.ViewerUserIds, p.HiddenRoleIds, p.HiddenUserIds) = access;
                if (buttons is not null) p.Buttons = buttons;
                p.VoiceChannel = body.VoiceChannel ?? p.VoiceChannel;
                if (body.Abbreviation is { } abbreviation) p.Abbreviation = CleanAbbreviation(abbreviation);
                // Выбор по умолчанию не запоминаем: он меняется, если проект станет подпроектом или наоборот
                if (body.ServerNick is { } serverNick) p.ServerNick = serverNick == p.ParentKey is not null ? null : serverNick;
                p.InactiveDeleteDays = body.InactiveDeleteDays ?? p.InactiveDeleteDays;
                if (body.InactiveCategoryId is { } ic) p.InactiveCategoryId = ParseId(ic) is { } icId && guild.GetCategoryChannel(icId) is not null ? icId : null;
                p.Name = newName;
            });
            if (panelBefore != PanelLook(tickets.FindProject(guildId, key)!)) await ticketPanels.RefreshAllAsync(guildId); // кнопки на панелях подпроектов

            // Доступ или кнопки поменялись — обновить права и сообщения открытых тикетов в фоне
            var saved = tickets.FindProject(guildId, key)!;
            var lookChanged = lookBefore != TicketLook(saved);
            if (lookChanged) service.ApplySettings(guild, key);

            // Свой текст поменялся — перерисовываем уже открытые тикеты проекта
            var refreshed = textChanged && !lookChanged && tickets.GetTickets(guildId).Any(t => t.ProjectKey == key)
                ? await ticketMessages.RefreshProjectAsync(guildId, key)
                : (Updated: 0, Total: 0);

            return Results.Ok(new
            {
                warning = PingWarning(guild, saved),
                ticketsUpdated = refreshed.Updated,
                ticketsTotal = refreshed.Total
            });
        });

        g.MapDelete("/projects/{key}", async (ulong guildId, string key, TicketStore tickets,
            [Microsoft.AspNetCore.Mvc.FromServices] TicketPanelService ticketPanels) =>
        {
            if (tickets.RemoveProject(guildId, key) is null) return Error("Project not found.");
            await ticketPanels.RefreshAllAsync(guildId); // убрать кнопку удалённой системы с панелей подпроектов
            return Results.Ok();
        });

        g.MapGet("/open", (ulong guildId, DiscordSocketClient client, TicketStore tickets) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            return Results.Ok(tickets.GetAllTickets(guildId).OrderBy(t => t.CreatedAt).Select(t =>
            {
                var project = tickets.FindProject(guildId, t.ProjectKey);
                return new
                {
                    id = t.Id,
                    project = project?.Name ?? "Deleted project",
                    applicant = Member(guild, t.UserId),
                    recipient = t.Recipient?.Name,
                    textChannel = guild.GetTextChannel(t.TextChannelId)?.Name,
                    voiceChannel = guild.GetVoiceChannel(t.VoiceChannelId)?.Name,
                    jumpUrl = $"https://discord.com/channels/{guildId}/{t.TextChannelId}",
                    approvedBy = t.ApprovedBy is { } by ? Member(guild, by) : null,
                    createdAt = t.CreatedAt.ToUnixTimeMilliseconds(),
                    answers = t.Answers.Select(x => new { question = x.Question, answer = x.Answer }),
                    // Без ролей на Approve — «Done», отказа нет; что станет с тикетом потом — по настройке кнопки
                    hasRoles = project is null || project.MemberRoleIds.Count > 0,
                    approveHides = project?.ButtonOf(TicketButton.Approve).ToInactive ?? false,
                    denyHides = project?.ButtonOf(TicketButton.Deny).ToInactive ?? false,
                    inactiveAt = t.InactiveAt?.ToUnixTimeMilliseconds(),
                    outcome = t.Outcome,
                    deletesAt = t.InactiveAt is { } since && project is { InactiveDeleteDays: > 0 and var days } ? since.AddDays(days).ToUnixTimeMilliseconds() : (long?)null
                };
            }));
        });

        // Архив закрытых тикетов с поиском
        g.MapGet("/archive", (ulong guildId, string? outcome, string? q, string? project, int? skip, int? take, TicketArchiveStore archive,
            TicketStore tickets) =>
        {
            var size = Math.Clamp(take ?? 50, 10, 200);
            // Фильтр по основному проекту: он сам и его подпроекты (старые записи без ключей — по названию)
            Func<TicketArchiveEntry, bool>? filter = null;
            if (!string.IsNullOrWhiteSpace(project))
            {
                var all = tickets.GetProjects(guildId);
                var family = all.Where(p => p.Key == project || p.ParentKey == project).ToList();
                var keys = family.Select(p => p.Key).ToHashSet();
                var names = family.Select(p => p.Name).Concat(family.Select(TicketRenderer.DisplayName)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                filter = e => e.MainProjectKey == project || (e.ProjectKey is { } k ? keys.Contains(k) : names.Contains(e.Project));
            }
            var list = archive.Query(guildId, outcome, q, null, Math.Max(0, skip ?? 0), size + 1, filter);
            return Results.Ok(new
            {
                more = list.Count > size,
                entries = list.Take(size).Select(e => new
                {
                    id = e.Id,
                    project = e.Project,
                    userId = e.UserId.ToString(),
                    userName = e.UserName,
                    openedAt = e.OpenedAt.ToUnixTimeMilliseconds(),
                    closedAt = e.ClosedAt.ToUnixTimeMilliseconds(),
                    outcome = e.Outcome,
                    byName = e.ByName,
                    reason = e.Reason,
                    recipient = e.Recipient,
                    answers = e.Answers.Select(a => new { question = a.Question, answer = a.Answer })
                })
            });
        });

        g.MapPost("/open/{ticketId}/close", async (ulong guildId, string ticketId, ClaimsPrincipal user, DiscordSocketClient client,
            TicketStore tickets, TicketService service) =>
        {
            var t = tickets.FindTicket(ticketId);
            if (t is null || t.GuildId != guildId) return Error("This ticket is already closed.");
            var by = user.UserId() is { } uid ? client.GetUser(uid) : null;
            await service.CloseAsync(t, "closed", by, "Force-closed on the site");
            return Results.Ok();
        });

        // Вернуть неактивный тикет в работу: канал снова открыт, новое сообщение с пингом
        g.MapPost("/open/{ticketId}/reopen", async (ulong guildId, string ticketId, DiscordSocketClient client, TicketStore tickets, TicketService service) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            if (tickets.FindTicket(ticketId) is not { InactiveAt: not null } t || t.GuildId != guildId) return Error("This ticket is not inactive any more.");
            return await service.ReopenAsync(guild, t) is { } error ? Error(StripMarkdown(error)) : Results.Ok();
        });

        // Approve / Deny с сайта — как кнопки в тикете: роли или ЛС с причиной, сообщение в тикете, закрытие через 15 с
        g.MapPost("/open/{ticketId}/approve", async (ulong guildId, string ticketId, ClaimsPrincipal user, DiscordSocketClient client,
            TicketStore tickets, TicketService service, TicketMessageService messages) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            var t = tickets.FindTicket(ticketId);
            if (t is null || t.GuildId != guildId) return Error("This ticket is already closed.");
            if (t.InactiveAt is not null) return Error("This ticket is inactive — return it to work first.");
            if (t.ApprovedBy is not null) return Error("This application is already approved.");
            var project = tickets.FindProject(guildId, t.ProjectKey);
            if (project is null) return Error("This project was deleted.");
            var roleIds = project.MemberRoleIds.Where(id => guild.GetRole(id) is not null).ToList();
            if (roleIds.Count == 0 && project.MemberRoleIds.Count > 0) return Error("The roles of this project were deleted — set them again.");
            if (roleIds.Count == 0)
            {
                // Тикет без ролей — «Готово»
                var me0 = user.UserId()!.Value;
                var by0 = (IUser?)client.GetUser(me0) ?? await client.Rest.GetUserAsync(me0);
                var done = tickets.UpdateTicket(ticketId, x => x.ApprovedBy = me0) ?? t;
                try { await messages.RefreshAsync(done, project); } catch (Exception) { /* сообщение тикета могли удалить */ }
                if (guild.GetTextChannel(t.TextChannelId) is { } ch0)
                    await ch0.SendMessageAsync(Tx.Get(guildId, "ticket.doneMsg", ("applicant", $"<@{t.UserId}>"), ("by", $"<@{me0}>" + Tx.Get(guildId, "ticket.viaWebsite"))) + "\n" +
                        TicketService.FinishText(guildId, project, TicketButton.Approve),
                        allowedMentions: new AllowedMentions { UserIds = [t.UserId] });
                await service.NotifyApprovedAsync(done, project, []);
                service.FinishLater(done, TicketButton.Approve, by0, "approved", null);
                return Results.Ok(new { closed = true });
            }

            IGuildUser? applicant = guild.GetUser(t.UserId);
            applicant ??= await client.Rest.GetGuildUserAsync(guildId, t.UserId);
            if (applicant is null) return Error("The applicant has left the server.");

            var failed = new List<ulong>();
            foreach (var roleId in roleIds)
            {
                try { await applicant.AddRoleAsync(roleId); }
                catch (Discord.Net.HttpException) { failed.Add(roleId); }
            }
            if (failed.Count == roleIds.Count)
                return Error("I couldn't give the roles — the bot needs Manage Roles and its role above them in Server Settings → Roles.");

            var me = user.UserId()!.Value;
            var by = (IUser?)client.GetUser(me) ?? await client.Rest.GetUserAsync(me);
            var updated = tickets.UpdateTicket(ticketId, x => x.ApprovedBy = me) ?? t;
            try { await messages.RefreshAsync(updated, project); } catch (Exception) { /* сообщение тикета могли удалить */ }

            var granted = roleIds.Except(failed).ToList();
            var mentions = string.Join(", ", granted.Select(r => $"<@&{r}>"));
            var channel = guild.GetTextChannel(t.TextChannelId);
            var byText = $"<@{me}>" + Tx.Get(guildId, "ticket.viaWebsite");
            var approvedText = Tx.Get(guildId, "ticket.approvedMsg", ("applicant", $"<@{t.UserId}>"), ("by", byText), ("roles", mentions));
            if (failed.Count > 0)
            {
                if (channel is not null)
                    await channel.SendMessageAsync(approvedText + "\n" +
                        Tx.Get(guildId, "ticket.rolesPartlyFailed", ("roles", string.Join(", ", failed.Select(r => $"<@&{r}>")))),
                        allowedMentions: new AllowedMentions { UserIds = [t.UserId] });
                return Results.Ok(new { closed = false, warning = "Some roles couldn't be given — the ticket stays open." });
            }

            if (channel is not null)
                await channel.SendMessageAsync(approvedText + "\n" + TicketService.FinishText(guildId, project, TicketButton.Approve),
                    allowedMentions: new AllowedMentions { UserIds = [t.UserId] });
            await service.NotifyApprovedAsync(updated, project, granted);
            service.FinishLater(updated, TicketButton.Approve, by, "approved", null);
            return Results.Ok(new { closed = true });
        });

        g.MapPost("/open/{ticketId}/deny", async (ulong guildId, string ticketId, DenyBody body, ClaimsPrincipal user, DiscordSocketClient client,
            TicketStore tickets, TicketService service) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            var t = tickets.FindTicket(ticketId);
            if (t is null || t.GuildId != guildId) return Error("This ticket is already closed.");
            if (t.InactiveAt is not null) return Error("This ticket is inactive — return it to work first.");
            if (t.ApprovedBy is not null) return Error("This application is already approved.");
            var project = tickets.FindProject(guildId, t.ProjectKey);
            var reason = string.IsNullOrWhiteSpace(body.Reason) ? null : body.Reason.Trim();
            if (reason is { Length: > 500 }) return Error("Reason: up to 500 characters.");

            var me = user.UserId()!.Value;
            var by = (IUser?)client.GetUser(me) ?? await client.Rest.GetUserAsync(me);
            if (guild.GetTextChannel(t.TextChannelId) is { } channel)
                await channel.SendMessageAsync(
                    Tx.Get(guildId, "ticket.deniedMsg", ("applicant", $"<@{t.UserId}>"), ("by", $"<@{me}>" + Tx.Get(guildId, "ticket.viaWebsite"))) +
                    (reason is null ? "" : "\n" + Tx.Get(guildId, "ticket.reason", ("reason", Format.Sanitize(reason)))) +
                    "\n" + TicketService.FinishText(guildId, project ?? new TicketProject(), TicketButton.Deny),
                    allowedMentions: new AllowedMentions { UserIds = [t.UserId] });
            await service.NotifyDeniedAsync(t, project, reason);
            service.FinishLater(t, TicketButton.Deny, by, "denied", reason);
            return Results.Ok();
        });

        g.MapPost("/panel", (ulong guildId, ChannelBody body, DiscordSocketClient client, PanelService panels) =>
            PostAsync(client, guildId, body.ChannelId, ch => panels.PostAsync(ch, guildId, "tickets")));
    }

    // ================= Temp Voice =================

    private static void MapVoice(RouteGroupBuilder g)
    {
        g.MapGet("/creators", (ulong guildId, DiscordSocketClient client, TempVoiceStore voice) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            return Results.Ok(voice.GetCreators(guildId).Select(c =>
            {
                var channel = guild.GetVoiceChannel(c.ChannelId);
                return new
                {
                    channelId = c.ChannelId.ToString(),
                    name = channel?.Name,
                    category = channel?.Category?.Name,
                    exists = channel is not null,
                    template = c.NameTemplate,
                    limit = c.UserLimit,
                    placement = c.Placement,
                    roomCategoryId = c.RoomCategoryId?.ToString(),
                    roomCategory = c.RoomCategoryId is { } rc ? guild.GetCategoryChannel(rc)?.Name : null,
                    bitrateKbps = c.BitrateKbps,
                    creatorBitrateKbps = channel is null ? (int?)null : channel.Bitrate / 1000,
                    maxBitrateKbps = guild.MaxBitrate / 1000,
                    deleteDelay = c.DeleteDelaySeconds,
                    startLocked = c.StartLocked,
                    allowMemberPrefs = c.AllowMemberPrefs,
                    postPanel = c.PostPanel,
                    maxRooms = c.MaxRooms,
                    rooms = voice.GetRooms(guildId).Count(r => r.CreatorChannelId == c.ChannelId)
                };
            }));
        });

        // Настройки создателя: где появляются комнаты, категория, битрейт, задержка удаления, …
        g.MapPut("/creators/{channelId}/settings", async (ulong guildId, ulong channelId, CreatorSettingsBody body, DiscordSocketClient client,
            TempVoiceStore voice, TempRoomManager rooms) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            if (voice.GetCreator(channelId) is not { } creator || creator.GuildId != guildId) return Error("That channel is not a 'join to create' channel.");
            if (body.Placement is not null && !TempRoomPlacement.All.Contains(body.Placement)) return Error("Unknown placement.");
            ulong? category = ParseId(body.RoomCategoryId) is { } c ? c : null;
            if (category is { } cat && guild.GetCategoryChannel(cat) is null) return Error("Category not found.");
            if (body.BitrateKbps is { } kb && (kb < 8 || kb > guild.MaxBitrate / 1000)) return Error($"Bitrate: 8–{guild.MaxBitrate / 1000} kbps on this server.");
            if (body.DeleteDelay is < 0 or > 3600) return Error("Delete delay: 0–3600 seconds.");
            if (body.MaxRooms is < 0 or > 100) return Error("Room limit: 0–100 (0 = no limit).");
            var oldCategory = creator.RoomCategoryId ?? guild.GetVoiceChannel(channelId)?.CategoryId;
            voice.UpdateCreator(channelId, x =>
            {
                x.Placement = body.Placement ?? x.Placement;
                x.RoomCategoryId = category;
                x.BitrateKbps = body.BitrateKbps;
                x.DeleteDelaySeconds = body.DeleteDelay ?? x.DeleteDelaySeconds;
                x.StartLocked = body.StartLocked;
                x.AllowMemberPrefs = body.AllowMemberPrefs;
                x.PostPanel = body.PostPanel;
                x.MaxRooms = body.MaxRooms ?? x.MaxRooms;
            });
            // Сразу расставить уже открытые комнаты по новой настройке
            var newCategory = category ?? guild.GetVoiceChannel(channelId)?.CategoryId;
            await rooms.ReorderCategoryAsync(guild, newCategory);
            if (oldCategory != newCategory) await rooms.ReorderCategoryAsync(guild, oldCategory);
            return Results.Ok();
        });

        // Новый канал-создатель
        g.MapPost("/creators/new", async (ulong guildId, NewCreatorBody body, DiscordSocketClient client,
            TempVoiceStore voice, TempRoomManager rooms, ILoggerFactory logs) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            if (!ValidLimit(body.Limit)) return Error("The limit must be a number from 0 to 99.");

            var name = string.IsNullOrWhiteSpace(body.Name) ? DefaultCreatorName : body.Name.Trim();
            if (name.Length > MaxNameLength) return Error($"The name is limited to {MaxNameLength} characters.");
            ulong? category = ParseId(body.CategoryId) is { } c && guild.GetCategoryChannel(c) is not null ? c : null;

            IVoiceChannel channel;
            try
            {
                channel = await guild.CreateVoiceChannelAsync(name, p =>
                {
                    if (category is { } id) p.CategoryId = id;
                });
            }
            catch (Discord.Net.HttpException ex)
            {
                logs.CreateLogger("WebPanel").LogWarning(ex, "Failed to create a voice channel");
                return Error("I couldn't create the channel — I need Manage Channels.");
            }

            voice.SetCreator(new TempVoiceCreator
            {
                GuildId = guildId,
                ChannelId = channel.Id,
                NameTemplate = Template(body.Template),
                UserLimit = body.Limit is > 0 ? body.Limit : null
            });
            await rooms.ReorderCategoryAsync(guild, category, channel.Id);
            return Results.Ok();
        });

        // Существующий голосовой канал → создатель (или обновить настройки создателя)
        g.MapPut("/creators/{channelId}", async (ulong guildId, ulong channelId, CreatorBody body, DiscordSocketClient client,
            TempVoiceStore voice, TempRoomManager rooms) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            if (!ValidLimit(body.Limit)) return Error("The limit must be a number from 0 to 99.");
            var channel = guild.GetVoiceChannel(channelId);
            if (channel is null) return Error("Voice channel not found.");
            if (voice.GetRoom(channelId) is not null) return Error("That channel is a temporary room — pick a normal voice channel.");

            var isNew = voice.GetCreator(channelId) is null;
            voice.SetCreator(new TempVoiceCreator
            {
                GuildId = guildId,
                ChannelId = channelId,
                NameTemplate = Template(body.Template),
                UserLimit = body.Limit is > 0 ? body.Limit : null
            });
            if (isNew) await rooms.ReorderCategoryAsync(guild, channel.CategoryId, channel.Id);
            return Results.Ok();
        });

        g.MapDelete("/creators/{channelId}", (ulong guildId, ulong channelId, TempVoiceStore voice) =>
            voice.GetCreator(channelId)?.GuildId == guildId && voice.RemoveCreator(channelId)
                ? Results.Ok()
                : Error("That channel is not a 'join to create' channel."));

        g.MapGet("/rooms", (ulong guildId, DiscordSocketClient client, TempVoiceStore voice) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            return Results.Ok(LiveRooms(guild, voice).Select(r => new
            {
                channelId = r.Channel.Id.ToString(),
                name = r.Channel.Name,
                owner = Member(guild, r.Room.OwnerId),
                createdFrom = guild.GetVoiceChannel(r.Room.CreatorChannelId)?.Name,
                locked = r.Room.Locked,
                limit = r.Channel.UserLimit,
                inside = r.Channel.ConnectedUsers.Select(u => Member(guild, u.Id))
            }));
        });

        g.MapPost("/rooms/{channelId}/delete", async (ulong guildId, ulong channelId, DiscordSocketClient client, TempVoiceStore voice) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            if (FindRoom(guild, voice, channelId) is not { } r) return Error("This room no longer exists.");
            try
            {
                await r.Channel.DeleteAsync();
            }
            catch (Discord.Net.HttpException)
            {
                return Error("I couldn't delete the room — I need Manage Channels there.");
            }
            voice.RemoveRoom(channelId);
            return Results.Ok();
        });

        g.MapPost("/rooms/{channelId}/owner", async (ulong guildId, ulong channelId, UserBody body, DiscordSocketClient client,
            TempVoiceStore voice) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            if (FindRoom(guild, voice, channelId) is not { } r) return Error("This room no longer exists.");
            if (ParseId(body.UserId) is not { } targetId || guild.GetUser(targetId) is not { } target) return Error("Member not found.");
            if (target.IsBot) return Error("A bot can't own a room.");
            if (target.Id == r.Room.OwnerId) return Error("This member already owns the room.");

            try
            {
                IUser? oldOwner = (IUser?)guild.GetUser(r.Room.OwnerId) ?? await client.Rest.GetUserAsync(r.Room.OwnerId);
                if (oldOwner is not null) await r.Channel.RemovePermissionOverwriteAsync(oldOwner);
                await r.Channel.AddPermissionOverwriteAsync(target, TempVoiceService.OwnerPermissions);
                voice.UpdateRoom(channelId, room => room.OwnerId = target.Id);
            }
            catch (Discord.Net.HttpException)
            {
                return Error("I couldn't change the room permissions — I need Manage Channels there.");
            }
            return Results.Ok();
        });

        g.MapPost("/panel", (ulong guildId, ChannelBody body, DiscordSocketClient client, PanelService panels) =>
            PostAsync(client, guildId, body.ChannelId, ch => panels.PostAsync(ch, guildId, "rooms")));
    }

    // ================= Тексты панелей =================

    private static void MapTexts(RouteGroupBuilder g)
    {
        g.MapGet("/", (ulong guildId, PanelTextStore texts) => Results.Ok(PanelDefs.All.Concat(PanelDefs.Messages).Select(d =>
        {
            var custom = texts.GetText(guildId, d.Key);
            return new
            {
                key = d.Key,
                // panel — опубликованная панель (заголовок, текст, кнопки); labels — только подписи кнопок в постах бота
                kind = PanelDefs.Messages.Contains(d) ? "labels" : "panel",
                name = d.Name,
                placeholders = d.Placeholders,
                maxTitle = PanelDef.MaxTitle,
                maxDescription = PanelDef.MaxDescription,
                defaults = new { title = d.DefaultTitle, description = d.DefaultDescription },
                labels = d.Labels.Select(l => new
                {
                    id = l.Id,
                    name = l.Name,
                    @default = l.Default,
                    max = l.MaxLength,
                    value = custom is not null && custom.Labels.TryGetValue(l.Id, out var v) ? v : null
                }),
                title = custom?.Title,
                description = custom?.Description,
                color = custom?.Color,
                defaultColor = $"#{d.DefaultColor:x6}",
                posted = texts.GetPosted(guildId, d.Key).Count
            };
        })));

        g.MapPut("/{key}", async (ulong guildId, string key, PanelTextBody body, PanelTextStore texts, PanelService panels,
            LfgStore lfg, LfgSignupService signup, TicketStore tickets, TicketMessageService ticketMessages) =>
        {
            if (PanelDefs.Find(key) is not { } def) return Error("Unknown panel.");
            var labelsOnly = PanelDefs.Messages.Contains(def);

            // Пустой заголовок = панель без заголовка ("-" тоже); стандартный — кнопкой Reset to default
            var title = labelsOnly ? null
                : body.Title is not null && (string.IsNullOrWhiteSpace(body.Title) || body.Title.Trim() == PanelDef.NoTitle) ? PanelDef.NoTitle
                : Clean(body.Title, def.DefaultTitle);
            var description = labelsOnly ? null : Clean(body.Description, def.DefaultDescription);
            if (title is { Length: > PanelDef.MaxTitle }) return Error($"The title is limited to {PanelDef.MaxTitle} characters.");
            if (description is { Length: > PanelDef.MaxDescription }) return Error($"The text is limited to {PanelDef.MaxDescription} characters.");

            var labels = new Dictionary<string, string>();
            foreach (var l in def.Labels)
            {
                var value = body.Labels is not null && body.Labels.TryGetValue(l.Id, out var v) ? Clean(v, l.Default) : null;
                if (value is null) continue;
                if (value.Length > l.MaxLength) return Error($"{l.Name}: up to {l.MaxLength} characters.");
                labels[l.Id] = value;
            }

            string? color = null;
            if (!labelsOnly && !string.IsNullOrWhiteSpace(body.Color))
            {
                if (Tx.ParseColor(body.Color) is not { } parsed) return Error("Color: use the #rrggbb format.");
                color = parsed.RawValue == def.DefaultColor ? null : $"#{parsed.RawValue:x6}";
            }

            var custom = title is null && description is null && labels.Count == 0 && color is null
                ? null
                : new PanelText { Title = title, Description = description, Color = color, Labels = labels };
            texts.SetText(guildId, key, custom);

            var (updated, total) = await RefreshTextsAsync(guildId, key, panels, lfg, signup, tickets, ticketMessages);
            return Results.Ok(new { panelsUpdated = updated, panelsTotal = total });
        });

        g.MapDelete("/{key}", async (ulong guildId, string key, PanelTextStore texts, PanelService panels,
            LfgStore lfg, LfgSignupService signup, TicketStore tickets, TicketMessageService ticketMessages) =>
        {
            if (PanelDefs.Find(key) is null) return Error("Unknown panel.");
            texts.SetText(guildId, key, null);
            var (updated, total) = await RefreshTextsAsync(guildId, key, panels, lfg, signup, tickets, ticketMessages);
            return Results.Ok(new { panelsUpdated = updated, panelsTotal = total });
        });

        // ---------- Все остальные тексты бота (ответы, ЛС, окна, цвета) — BotTextCatalog ----------
        g.MapGet("/bot", (ulong guildId, BotTextStore store) =>
        {
            var custom = store.GetAll(guildId);
            return Results.Ok(BotTextCatalog.All.Select(d => new
            {
                key = d.Key,
                group = d.Group,
                name = d.Name,
                @default = d.Default,
                value = custom.TryGetValue(d.Key, out var v) ? v : null,
                placeholders = d.Placeholders,
                max = d.Max,
                color = d.IsColor,
                optional = d.Optional,
                refresh = d.Refresh
            }));
        });

        g.MapPut("/bot", async (ulong guildId, BotTextsBody body, BotTextStore store, PanelService panels,
            LfgStore lfg, LfgSignupService signup, TicketStore tickets, TicketMessageService ticketMessages) =>
        {
            if (body.Values is null || body.Values.Count == 0) return Error("Nothing to save.");
            var values = new Dictionary<string, string?>();
            foreach (var (key, raw) in body.Values)
            {
                if (!BotTextCatalog.ByKey.TryGetValue(key, out var def)) return Error($"Unknown text: {key}");
                string? value = null;
                if (def.IsColor)
                {
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        if (Tx.ParseColor(raw) is not { } c) return Error($"{def.Name}: use the #rrggbb format.");
                        value = $"#{c.RawValue:x6}";
                    }
                }
                else if (!string.IsNullOrWhiteSpace(raw))
                {
                    value = raw.Replace("\r\n", "\n");
                    if (value.Trim() == Tx.Empty && !def.Optional) return Error($"{def.Name}: can't be hidden — Discord needs a text here (button, menu, window or a whole message).");
                    if (value.Length > def.Max) return Error($"{def.Name}: up to {def.Max} characters.");
                }
                values[key] = value == def.Default ? null : value;
            }

            var changed = store.Set(guildId, values);
            var (updated, total) = await RefreshBotTextsAsync(guildId, changed, panels, lfg, signup, tickets, ticketMessages);
            return Results.Ok(new { changed = changed.Count, postsUpdated = updated, postsTotal = total });
        });

        g.MapPost("/bot/reset", async (ulong guildId, BotTextsResetBody body, BotTextStore store, PanelService panels,
            LfgStore lfg, LfgSignupService signup, TicketStore tickets, TicketMessageService ticketMessages) =>
        {
            var keys = body.Keys is { Count: > 0 } k ? k : store.GetAll(guildId).Keys.ToList();
            var changed = store.Reset(guildId, keys);
            var (updated, total) = await RefreshBotTextsAsync(guildId, changed, panels, lfg, signup, tickets, ticketMessages);
            return Results.Ok(new { changed = changed.Count, postsUpdated = updated, postsTotal = total });
        });

        // Найти панели, опубликованные до того, как бот начал их запоминать
        g.MapPost("/discover", async (ulong guildId, DiscordSocketClient client, [Microsoft.AspNetCore.Mvc.FromServices] PanelRelinker relinker) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            return Results.Ok(await relinker.RelinkAsync(guild));
        });
    }

    /// <summary>Пусто или совпадает с текстом по умолчанию — null (храним только отличия).</summary>
    private static string? Clean(string? value, string @default)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Replace("\r\n", "\n").Trim();
        return text == @default ? null : text;
    }

    /// <summary>После смены текстов: панели — перерисовать; подписи постов — активные сборы или открытые тикеты.</summary>
    private static async Task<(int Updated, int Total)> RefreshTextsAsync(ulong guildId, string key, PanelService panels,
        LfgStore lfg, LfgSignupService signup, TicketStore tickets, TicketMessageService ticketMessages)
    {
        if (key == PanelDefs.LfgPost.Key)
        {
            var groups = ActiveGroups(lfg, guildId).ToList();
            foreach (var group in groups)
            {
                await group.Gate.WaitAsync();
                try { await signup.RefreshPostAsync(group); }
                finally { group.Gate.Release(); }
            }
            return (groups.Count, groups.Count);
        }
        if (key == PanelDefs.TicketMessage.Key)
        {
            var (updated, total) = (0, 0);
            foreach (var project in tickets.GetProjects(guildId))
            {
                var r = await ticketMessages.RefreshProjectAsync(guildId, project.Key);
                updated += r.Updated;
                total += r.Total;
            }
            return (updated, total);
        }
        return await panels.RefreshAsync(guildId, key);
    }

    /// <summary>После смены текстов бота: перерисовать активные сборы и/или открытые тикеты, если тексты их касаются.</summary>
    private static async Task<(int Updated, int Total)> RefreshBotTextsAsync(ulong guildId, List<string> changedKeys, PanelService panels,
        LfgStore lfg, LfgSignupService signup, TicketStore tickets, TicketMessageService ticketMessages)
    {
        var targets = changedKeys.Select(k => BotTextCatalog.ByKey.TryGetValue(k, out var d) ? d.Refresh : null)
            .Where(r => r is not null).Distinct().ToList();
        var (updated, total) = (0, 0);
        foreach (var target in targets)
        {
            var r = await RefreshTextsAsync(guildId, target!, panels, lfg, signup, tickets, ticketMessages);
            updated += r.Updated;
            total += r.Total;
        }
        return (updated, total);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, (DateTimeOffset At, List<object> List)> BotChannelsCache = new();

    // ================= Сообщения бота: панели и посты =================

    private static void MapPosts(RouteGroupBuilder g)
    {
        // Все запомненные панели с каналами
        g.MapGet("/panels", (ulong guildId, DiscordSocketClient client, PanelTextStore texts) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            return Results.Ok(PanelDefs.All.Select(d => new
            {
                key = d.Key,
                name = d.Name,
                messages = texts.GetPosted(guildId, d.Key).Select(p => new
                {
                    channelId = p.ChannelId.ToString(),
                    messageId = p.MessageId.ToString(),
                    channel = guild.GetTextChannel(p.ChannelId)?.Name,
                    createdAt = SnowflakeUtils.FromSnowflake(p.MessageId).ToUnixTimeMilliseconds(),
                    jumpUrl = $"https://discord.com/channels/{guildId}/{p.ChannelId}/{p.MessageId}",
                    sticky = p.Sticky
                })
            }));
        });

        // Sticky: держать панель внизу канала (бот публикует её заново после новых сообщений)
        g.MapPut("/panels/{key}/{messageId}/sticky", (ulong guildId, string key, ulong messageId, StickyBody body, PanelTextStore texts) =>
            PanelDefs.Find(key) is null ? Error("Unknown panel.")
            : texts.SetSticky(guildId, key, messageId, body.Sticky) ? Results.Ok() : Error("Panel not found — refresh the page."));

        // Перерисовать все панели типа текущим текстом
        g.MapPost("/panels/{key}/refresh", async (ulong guildId, string key, PanelService panels) =>
        {
            if (PanelDefs.Find(key) is null) return Error("Unknown panel.");
            var (updated, total) = await panels.RefreshAsync(guildId, key);
            return Results.Ok(new { panelsUpdated = updated, panelsTotal = total });
        });

        // Последние сообщения бота в канале
        // Каналы, где у бота есть сообщения (последние 50 сообщений каждого канала; кэш 2 минуты, ?refresh=true — заново)
        g.MapGet("/channels", async (ulong guildId, bool? refresh, DiscordSocketClient client) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            if (refresh != true && BotChannelsCache.TryGetValue(guildId, out var cached) && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromMinutes(2))
                return Results.Ok(cached.List);

            var me = client.CurrentUser.Id;
            var gate = new SemaphoreSlim(5);
            var channels = guild.TextChannels.Where(c => c is not SocketThreadChannel)
                .Where(c => guild.CurrentUser.GetPermissions(c) is { ViewChannel: true, ReadMessageHistory: true }).ToList();
            var found = await Task.WhenAll(channels.Select(async c =>
            {
                await gate.WaitAsync();
                try
                {
                    var messages = await c.GetMessagesAsync(50).FlattenAsync();
                    var mine = messages.Where(m => m.Author.Id == me).ToList();
                    return (Channel: c, Count: mine.Count, Last: mine.Count > 0 ? mine.Max(m => m.Timestamp) : (DateTimeOffset?)null);
                }
                catch (Discord.Net.HttpException) { return (Channel: c, Count: 0, Last: (DateTimeOffset?)null); }
                finally { gate.Release(); }
            }));
            var list = found.Where(x => x.Count > 0).OrderByDescending(x => x.Last)
                .Select(x => (object)new
                {
                    id = x.Channel.Id.ToString(),
                    name = x.Channel.Name,
                    voice = x.Channel is SocketVoiceChannel,
                    category = x.Channel.Category?.Name,
                    count = x.Count,
                    lastAt = x.Last?.ToUnixTimeMilliseconds()
                }).ToList();
            BotChannelsCache[guildId] = (DateTimeOffset.UtcNow, list);
            return Results.Ok(list);
        });

        g.MapGet("/channels/{channelId}/messages", async (ulong guildId, ulong channelId, int? limit, DiscordSocketClient client,
            PanelTextStore texts, LfgStore lfg, TicketStore tickets) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            if (guild.GetTextChannel(channelId) is not { } channel) return Error("Text channel not found.");
            var perms = guild.CurrentUser.GetPermissions(channel);
            if (!perms.ViewChannel || !perms.ReadMessageHistory) return Error("I can't read the history of this channel.");

            var take = Math.Clamp(limit ?? 100, 10, 500);
            IEnumerable<IMessage> messages;
            try
            {
                messages = await channel.GetMessagesAsync(take).FlattenAsync();
            }
            catch (Discord.Net.HttpException)
            {
                return Error("I can't read the history of this channel.");
            }

            var ticketChannels = tickets.GetAllTickets(guildId).Select(t => t.TextChannelId).ToHashSet();
            return Results.Ok(messages
                .Where(m => m.Author.Id == client.CurrentUser.Id)
                .OrderByDescending(m => m.Timestamp)
                .Select(m => new
                {
                    messageId = m.Id.ToString(),
                    createdAt = m.Timestamp.ToUnixTimeMilliseconds(),
                    kind = Classify(guildId, channelId, m, texts, lfg, ticketChannels),
                    title = m.Embeds.FirstOrDefault()?.Title,
                    preview = Preview(m),
                    jumpUrl = $"https://discord.com/channels/{guildId}/{channelId}/{m.Id}"
                }));
        });

        // Удалить сообщения бота (по одному или списком). Пост LFG-сбора закрывает сбор, панель забывается.
        g.MapPost("/channels/{channelId}/delete", async (ulong guildId, ulong channelId, DeleteMessagesBody body, DiscordSocketClient client,
            PanelTextStore texts, LfgStore lfg, LfgSignupService signup) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            if (guild.GetTextChannel(channelId) is not { } channel) return Error("Text channel not found.");
            var ids = ParseIds(body.MessageIds).Take(100).ToList();
            if (ids.Count == 0) return Error("Nothing selected.");

            var deleted = 0;
            var failed = 0;
            foreach (var id in ids)
            {
                // Пост сбора — закрываем сбор, как кнопка Force close (удалит пост и напоминание)
                var group = lfg.Groups.Values.FirstOrDefault(x => x.GuildId == guildId && x.MessageId == id);
                if (group is not null)
                {
                    await group.Gate.WaitAsync();
                    try
                    {
                        if (lfg.Groups.TryRemove(group.Id, out _))
                        {
                            group.IsClosed = true;
                            lfg.RecordClosed(group, "force-closed");
                            lfg.SaveGroups();
                            await signup.DeleteMessagesAsync(group);
                        }
                    }
                    finally
                    {
                        group.Gate.Release();
                    }
                    deleted++;
                    continue;
                }

                try
                {
                    if (await channel.GetMessageAsync(id) is { } message && message.Author.Id == client.CurrentUser.Id)
                    {
                        await message.DeleteAsync();
                        deleted++;
                    }
                    else failed++;
                }
                catch (Discord.Net.HttpException)
                {
                    failed++;
                }

                if (texts.KeyOf(guildId, id) is { } key) texts.Untrack(guildId, key, id);
            }

            return Results.Ok(new { deleted, failed });
        });
    }

    private static string Classify(ulong guildId, ulong channelId, IMessage m, PanelTextStore texts, LfgStore lfg, HashSet<ulong> ticketChannels)
    {
        if (texts.KeyOf(guildId, m.Id) is { } key) return $"panel:{key}";

        var ids = m.Components.OfType<ActionRowComponent>().SelectMany(r => r.Components)
            .Select(c => (c as ButtonComponent)?.CustomId ?? (c as SelectMenuComponent)?.CustomId)
            .OfType<string>().ToList();
        foreach (var def in PanelDefs.All)
            if (ids.Contains(def.MarkerCustomId)) return $"panel:{def.Key}";

        if (lfg.Groups.Values.Any(x => x.GuildId == guildId && (x.MessageId == m.Id || x.ReminderMessageId == m.Id)))
            return "lfg-group";
        if (ticketChannels.Contains(channelId)) return "ticket";
        return "other";
    }

    private static string Preview(IMessage m)
    {
        var text = !string.IsNullOrWhiteSpace(m.Content) ? m.Content : m.Embeds.FirstOrDefault()?.Description ?? "";
        text = text.Replace('\n', ' ').Trim();
        return text.Length <= 160 ? text : text[..159] + "…";
    }

    // ================= Доступ к панели (только владелец) =================

    private static void MapAccess(RouteGroupBuilder g)
    {
        g.MapGet("/", (WebAccessStore grants, BotOwner owner, DiscordSocketClient client) => Results.Ok(new
        {
            permissions = PanelPermissions.Grantable,
            owner = FindMember(client, owner.Id),
            grants = grants.GetAll().OrderBy(x => x.Name).Select(x => new
            {
                user = FindMember(client, x.UserId, x.Name),
                permissions = x.Permissions,
                grantedAt = x.GrantedAt.ToUnixTimeMilliseconds()
            })
        }));

        g.MapPut("/{userId}", async (ulong userId, AccessBody body, WebAccessStore grants, BotOwner owner, DiscordSocketClient client) =>
        {
            if (owner.Is(userId)) return Error("The bot owner always has full access.");

            // Имя для списка: из кэша сервера или через REST (если человек не на сервере с ботом)
            string? name = client.Guilds.Select(x => x.GetUser(userId)).FirstOrDefault(u => u is not null)?.DisplayName;
            if (name is null)
            {
                try
                {
                    var user = await client.Rest.GetUserAsync(userId);
                    if (user is null) return Error("Discord user not found — check the ID.");
                    if (user.IsBot) return Error("Bots can't get panel access.");
                    name = user.GlobalName ?? user.Username;
                }
                catch (Discord.Net.HttpException)
                {
                    return Error("Discord user not found — check the ID.");
                }
            }

            var error = grants.Set(userId, name, body.Permissions ?? new List<string>());
            return error is null ? Results.Ok() : Error(error);
        });

        g.MapDelete("/{userId}", (ulong userId, WebAccessStore grants) =>
            grants.Remove(userId) ? Results.Ok() : Error("This person has no access."));
    }

    /// <summary>Участник любого сервера с ботом (для списка доступа).</summary>
    private static object FindMember(DiscordSocketClient client, ulong id, string? fallbackName = null)
    {
        var user = client.Guilds.Select(x => x.GetUser(id)).FirstOrDefault(u => u is not null);
        return new
        {
            id = id.ToString(),
            name = user?.DisplayName ?? fallbackName ?? id.ToString(),
            username = user?.Username,
            avatarUrl = user?.GetDisplayAvatarUrl(size: 64),
            onServer = user is not null
        };
    }

    /// <summary>Фильтр группы: пускает только с правом <paramref name="permission"/>.</summary>
    private static Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> Require(string permission) =>
        async (ctx, next) =>
        {
            var access = ctx.HttpContext.RequestServices.GetRequiredService<PanelAccess>();
            if (!access.Has(ctx.HttpContext.User.UserId(), permission))
                return Results.Json(new { error = "You don't have access to this section." }, statusCode: StatusCodes.Status403Forbidden);
            return await next(ctx);
        };

    private static Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> RequireAny(params string[] permissions) =>
        async (ctx, next) =>
        {
            var access = ctx.HttpContext.RequestServices.GetRequiredService<PanelAccess>();
            var id = ctx.HttpContext.User.UserId();
            if (!permissions.Any(p => access.Has(id, p)))
                return Results.Json(new { error = "You don't have access to this section." }, statusCode: StatusCodes.Status403Forbidden);
            return await next(ctx);
        };

    // ================= Хелперы =================

    private static IResult GuildNotFound() => Results.NotFound(new { error = "The bot is not on this server (or is still connecting)." });

    private static IResult Error(string message) => Results.BadRequest(new { error = message });

    private static ulong? ParseId(string? text) => ulong.TryParse(text, out var id) && id != 0 ? id : null;

    private static List<ulong> ParseIds(IEnumerable<string>? values) =>
        (values ?? []).Select(ParseId).OfType<ulong>().Distinct().ToList();

    private static bool ValidLimit(int? limit) => limit is null or (>= 0 and <= 99);

    private static string? Template(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim()[..Math.Min(text.Trim().Length, MaxNameLength)];

    /// <summary>Своя требуемая роль слота (null — общее требование сбора или без требования).</summary>
    private static object? SlotRequiredRole(SocketGuild guild, Slot s) =>
        s.Classes.Count == 0 && s.Requirement > SlotRequirement.Open ? Role(guild, s.Requirement) : null;

    /// <summary>Свои классы слота (пусто — как у сбора).</summary>
    private static IEnumerable<object> SlotClasses(SocketGuild guild, Slot s) => s.Classes.Select(id => Role(guild, id));

    private static object Role(SocketGuild guild, ulong id)
    {
        var role = guild.GetRole(id);
        return new
        {
            id = id.ToString(),
            name = role?.Name ?? "deleted role",
            color = role is null || role.Colors.PrimaryColor.RawValue == 0 ? null : $"#{role.Colors.PrimaryColor.RawValue:x6}",
            icon = role?.Emoji is { } e && !string.IsNullOrWhiteSpace(e.Name) ? e.Name : null,
            iconUrl = role?.GetIconUrl(),
            exists = role is not null
        };
    }

    private static object Member(SocketGuild guild, ulong id)
    {
        var user = guild.GetUser(id);
        if (user is null && MemberCache.TryGetValue((guild.Id, id), out var c))
            return new { id = id.ToString(), name = c.Name, username = c.Username, avatarUrl = c.Avatar, onServer = c.OnServer };
        return new
        {
            id = id.ToString(),
            name = user?.DisplayName ?? id.ToString(),
            username = user?.Username,
            avatarUrl = user?.GetDisplayAvatarUrl(size: 64),
            onServer = user is not null
        };
    }

    /// <summary>Участники, которых нет в кэше бота (кэш сервера ещё не догружен) — имя и аватар из Discord REST.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(ulong Guild, ulong User),
        (string Name, string? Username, string? Avatar, bool OnServer, DateTimeOffset At)> MemberCache = new();

    /// <summary>Все люди активных сборов сервера: организаторы, участники, резерв.</summary>
    private static IEnumerable<ulong> GroupPeople(LfgStore lfg, ulong guildId) => lfg.Groups.Values.Where(g => g.GuildId == guildId)
        .SelectMany(g => g.Slots.Where(s => s.UserId is not null).Select(s => s.UserId!.Value).Concat(g.Reserve.Select(r => r.UserId)).Append(g.OwnerId));

    /// <summary>Есть ли человек на сервере (кэш бота или подгруженный из Discord).</summary>
    private static bool OnServer(SocketGuild guild, ulong id) =>
        guild.GetUser(id) is not null || (MemberCache.TryGetValue((guild.Id, id), out var c) && c.OnServer);

    /// <summary>Подгрузить из Discord тех, кого нет в кэше (до 40 за раз, повторно — не чаще раза в час); кэш сервера — догрузить в фоне.</summary>
    private static async Task WarmMembersAsync(DiscordSocketClient client, SocketGuild guild, IEnumerable<ulong> ids)
    {
        if (!guild.HasAllMembers) _ = Task.Run(async () => { try { await guild.DownloadUsersAsync(); } catch { /* intent may be off */ } });
        var missing = ids.Distinct().Where(id => guild.GetUser(id) is null &&
            !(MemberCache.TryGetValue((guild.Id, id), out var c) && DateTimeOffset.UtcNow - c.At < TimeSpan.FromHours(1))).Take(40).ToList();
        foreach (var id in missing)
        {
            try
            {
                var gu = await client.Rest.GetGuildUserAsync(guild.Id, id);
                if (gu is not null)
                {
                    MemberCache[(guild.Id, id)] = (gu.DisplayName, gu.Username, gu.GetDisplayAvatarUrl(size: 64), true, DateTimeOffset.UtcNow);
                    continue;
                }
                var u = await client.Rest.GetUserAsync(id);
                MemberCache[(guild.Id, id)] = (u?.GlobalName ?? u?.Username ?? id.ToString(), u?.Username, u?.GetDisplayAvatarUrl(size: 64), false, DateTimeOffset.UtcNow);
            }
            catch
            {
                // нет ответа Discord — покажем ID
            }
        }
    }

    private static List<LfgGroup> ActiveGroups(LfgStore lfg, ulong guildId) => lfg.Groups.Values
        .Where(x => x.GuildId == guildId && !x.IsClosed)
        .OrderBy(x => x.StartsAt ?? x.ExpiresAt)
        .ToList();

    private static List<RoomRef> LiveRooms(SocketGuild guild, TempVoiceStore voice) => voice.GetRooms(guild.Id)
        .Select(r => guild.GetVoiceChannel(r.ChannelId) is { } ch ? new RoomRef(ch, r) : null)
        .OfType<RoomRef>()
        .ToList();

    private static RoomRef? FindRoom(SocketGuild guild, TempVoiceStore voice, ulong channelId)
    {
        var room = voice.GetRoom(channelId);
        if (room is null || room.GuildId != guild.Id) return null;
        return guild.GetVoiceChannel(channelId) is { } channel ? new RoomRef(channel, room) : null;
    }

    /// <summary>Публикует панель в текстовый канал сервера.</summary>
    private static async Task<IResult> PostAsync(DiscordSocketClient client, ulong guildId, string? channelIdText,
        Func<SocketTextChannel, Task> send)
    {
        if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
        if (ParseId(channelIdText) is not { } channelId || guild.GetTextChannel(channelId) is not { } channel)
            return Error("Pick a text channel.");

        try
        {
            await send(channel);
        }
        catch (Discord.Net.HttpException)
        {
            return Error("I can't post there. Give the bot View Channel, Send Messages and Embed Links in that channel.");
        }
        return Results.Ok();
    }
}

public sealed record StickyBody(bool Sticky);
public sealed record ActivityBody(string? Name, string? RoleId, string? ProjectKey = null, int? MinGs = null, bool LimitByCp = false);
public sealed record ProjectBody(string? Name, string? MemberRoleId, string? GroupProjectKey = null, string? ParentKey = null);
public sealed record ProjectUpdateBody(List<string>? StaffRoleIds, List<string>? MemberRoleIds, string? CategoryId, string? CustomText,
    bool? FormEnabled = null, List<QuestionBody>? Questions = null, int? AutoCloseDays = null, string? Name = null,
    List<string>? OpenRoleIds = null, bool? OpenRequireAll = null, string? GroupProjectKey = null, string? ParentKey = null,
    List<string>? StaffUserIds = null, List<string>? OpenUserIds = null,
    List<RecipientBody>? Recipients = null, bool? RecipientsOnPanel = null, TicketAccessBody? Access = null, List<TicketButtonBody>? Buttons = null,
    bool? VoiceChannel = null, string? Abbreviation = null, bool? ServerNick = null, int? InactiveDeleteDays = null, string? InactiveCategoryId = null);
/// <summary>Наблюдатели (видят без пинга) и исключения (не видят) проекта или кнопки.</summary>
public sealed record TicketAccessBody(List<string>? ViewerRoleIds, List<string>? ViewerUserIds, List<string>? HiddenRoleIds, List<string>? HiddenUserIds);
public sealed record TicketButtonBody(string? Kind, bool Enabled, string? Label, string? Emoji, string? Color, string? Who, bool ToInactive);
public sealed record RecipientBody(string? Id, string? Name, List<string>? RoleIds, List<string>? UserIds,
    string? Emoji = null, string? Color = null, string? Text = null, bool OwnForm = false, List<QuestionBody>? Questions = null,
    TicketAccessBody? Access = null, string? Abbreviation = null);
public sealed record QuestionBody(string? Id, string? Label, string? Placeholder, bool Long, bool Required, int? MaxLength, bool Birthday = false);
public sealed record ChannelBody(string? ChannelId);
public sealed record UserBody(string? UserId);
public sealed record NewCreatorBody(string? Name, string? CategoryId, string? Template, int? Limit);
public sealed record CreatorBody(string? Template, int? Limit);
public sealed record CreatorSettingsBody(string? Placement, string? RoomCategoryId, int? BitrateKbps, int? DeleteDelay, bool StartLocked,
    bool AllowMemberPrefs = true, bool PostPanel = true, int? MaxRooms = null);
public sealed record PanelTextBody(string? Title, string? Description, Dictionary<string, string>? Labels, string? Color = null);

public sealed record BotTextsBody(Dictionary<string, string?>? Values);

public sealed record BotTextsResetBody(List<string>? Keys);
public sealed record AccessBody(List<string>? Permissions);
public sealed record DeleteMessagesBody(List<string>? MessageIds);

public sealed record DenyBody(string? Reason);
