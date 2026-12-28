using System.Security.Claims;
using System.Text.RegularExpressions;
using Discord;
using Discord.WebSocket;
using LfgBot.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace LfgBot.Web;

/// <summary>Гайды к классам и парам классов: админ привязывает тред Discord, участники проекта читают его на сайте.</summary>
public static partial class PanelApi
{
    public sealed record GuideBody(string? ClassRoleId, string? ClassRoleId2, string? Link);

    private static readonly Regex GuideMentionRe = new(@"<(@&|@!?|#)(\d{1,20})>", RegexOptions.Compiled);

    private static void MapGuideSettings(RouteGroupBuilder lfg)
    {
        lfg.MapGet("/guides", async (ulong guildId, string? project, DiscordSocketClient client, [FromServices] LfgProjectStore projects,
            [FromServices] GuideService guides) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            var target = projects.Effective(guildId, string.IsNullOrWhiteSpace(project) ? null : project);
            object? Class(ulong? id) => id is { } r ? new { role = Role(guild, r), icon = projects.ClassIcon(guildId, guild.GetRole(r), target?.Key) } : null;
            return Results.Ok(new
            {
                hasBuilds = target?.HasBuilds == true,
                classes = projects.EffectiveClassIcons(guildId, target?.Key).Keys.Select(id => Class(id)),
                guides = projects.Guides(guildId, target?.Key).Select(g => new
                {
                    id = g.Id, title = g.Title, url = GuideService.Url(guildId, g), first = Class(g.ClassRoleId), second = Class(g.ClassRoleId2)
                }),
                contentAllowed = await guides.ContentAllowedAsync()
            });
        });

        // Привязать тред к классу или паре (у этих классов уже есть гайд — заменить)
        lfg.MapPut("/guides", async (ulong guildId, string? project, GuideBody body, DiscordSocketClient client, [FromServices] LfgProjectStore projects,
            [FromServices] GuideService guides) =>
        {
            if (client.GetGuild(guildId) is null) return GuildNotFound();
            var target = projects.Effective(guildId, string.IsNullOrWhiteSpace(project) ? null : project);
            var classes = projects.EffectiveClassIcons(guildId, target?.Key);
            if (ParseId(body.ClassRoleId) is not { } first || !classes.ContainsKey(first)) return Error("Pick a class of this project.");
            var second = ParseId(body.ClassRoleId2);
            if (second is { } s && (target?.HasBuilds != true || !classes.ContainsKey(s) || s == first)) return Error("Pick another class of this project as the second one.");
            if (GuideService.ParseLink(guildId, body.Link) is not { } link)
                return Error("Paste a link to a thread of this server: right-click the thread in Discord → Copy Link.");
            var (text, error) = await guides.ReadAsync(guildId, link.ChannelId, link.MessageId, fresh: true);
            if (text is null) return Error(error!);
            projects.SaveGuide(guildId, target?.Key, new ClassGuide
            {
                ClassRoleId = first, ClassRoleId2 = second, ChannelId = link.ChannelId, MessageId = link.MessageId, Title = text.Title
            });
            return Results.Ok(new { title = text.Title, hidden = text.Hidden });
        });

        lfg.MapDelete("/guides/{id}", (ulong guildId, string id, string? project, [FromServices] LfgProjectStore projects) =>
            projects.RemoveGuide(guildId, projects.Effective(guildId, string.IsNullOrWhiteSpace(project) ? null : project)?.Key, id)
                ? Results.Ok() : Error("Guide not found."));
    }

    private static void MapGuides(RouteGroupBuilder me)
    {
        // Какие гайды есть в доступных мне проектах: сайт сам ставит кнопку у подходящих классов и билдов
        me.MapGet("/guides", (ulong guildId, ClaimsPrincipal user, DiscordSocketClient client, [FromServices] LfgProjectStore projects,
            [FromServices] PanelAccess access) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            return Results.Ok(GuideProjects(guild, user.UserId()!.Value, projects, access).SelectMany(key => projects.Guides(guildId, key).Select(g => new
            {
                id = g.Id, project = key, title = g.Title, url = GuideService.Url(guildId, g),
                classes = new[] { g.ClassRoleId, g.ClassRoleId2 }.Where(c => c is not null).Select(c => c!.Value.ToString())
            })));
        });

        me.MapGet("/guides/{id}", async (ulong guildId, string id, ClaimsPrincipal user, DiscordSocketClient client, [FromServices] LfgProjectStore projects,
            [FromServices] PanelAccess access, [FromServices] GuideService guides) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            if (GuideProjects(guild, user.UserId()!.Value, projects, access).SelectMany(key => projects.Guides(guildId, key)).FirstOrDefault(g => g.Id == id) is not { } guide)
                return Error("Guide not found — refresh the page.");
            var (text, error) = await guides.ReadAsync(guildId, guide.ChannelId, guide.MessageId);
            if (text is null) return Error(error!);
            return Results.Ok(new
            {
                title = text.Title, author = guild.GetUser(text.AuthorId)?.DisplayName ?? text.AuthorName, hidden = text.Hidden, more = text.More,
                updated = text.Messages.Max(m => m.EditedTimestamp ?? m.Timestamp).ToUnixTimeMilliseconds(),
                messages = text.Hidden ? [] : text.Messages.Select(m => new
                {
                    content = m.Content,
                    mentions = GuideMentionRe.Matches(m.Content ?? "").Select(x => x.Value).Distinct().ToDictionary(x => x, x => MentionText(guild, x)),
                    files = m.Attachments.Select(a => new { name = a.Filename, url = a.Url, image = a.ContentType?.StartsWith("image/") == true }),
                    // Превью ссылок: сама ссылка уже есть в тексте, показываем заголовок и описание
                    embeds = m.Embeds.Where(e => !string.IsNullOrEmpty(e.Title) || !string.IsNullOrEmpty(e.Description)).Select(e => new
                    {
                        title = e.Title, url = e.Url, description = e.Description, color = e.Color is { } c ? $"#{c.RawValue:x6}" : null,
                        fields = e.Fields.Select(f => new { name = f.Name, value = f.Value, inline = f.Inline })
                    })
                }).ToList<object>()
            });
        });
    }

    /// <summary>Проекты, чьи гайды может читать участник (null — сервер без проектов).</summary>
    private static List<string?> GuideProjects(SocketGuild guild, ulong userId, LfgProjectStore projects, PanelAccess access)
    {
        var all = projects.GetProjects(guild.Id);
        if (all.Count == 0) return [null];
        var member = guild.GetUser(userId);
        return all.Where(p => access.IsAdmin(userId) || LfgProjectStore.CanUse(member, p)).Select(p => (string?)p.Key).ToList();
    }

    private static string MentionText(SocketGuild guild, string code)
    {
        var m = GuideMentionRe.Match(code);
        if (!ulong.TryParse(m.Groups[2].Value, out var id)) return code;
        return m.Groups[1].Value switch
        {
            "#" => $"#{guild.GetChannel(id)?.Name ?? "channel"}",
            "@&" => $"@{guild.GetRole(id)?.Name ?? "role"}",
            _ => $"@{guild.GetUser(id)?.DisplayName ?? "member"}"
        };
    }
}
