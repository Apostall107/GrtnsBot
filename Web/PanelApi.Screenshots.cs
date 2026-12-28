using System.Security.Claims;
using Discord;
using Discord.WebSocket;
using LfgBot.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace LfgBot.Web;

/// <summary>
/// Скриншоты персонажей и билдов: загружает и убирает владелец персонажа, смотрят все, у кого есть доступ к проекту.
/// Файлы живут вложениями в отдельном закрытом канале Discord.
/// </summary>
public static partial class PanelApi
{
    public sealed record ShotsChannelBody(string? ChannelId, bool Create = false);

    private static void MapScreenshotSettings(RouteGroupBuilder lfg)
    {
        lfg.MapGet("/shots-channel", (ulong guildId, DiscordSocketClient client, [FromServices] ScreenshotService shots) =>
            client.GetGuild(guildId) is null ? GuildNotFound()
                : Results.Ok(new { channelId = shots.Channel(guildId)?.Id.ToString(), channel = shots.Channel(guildId)?.Name }));

        lfg.MapPut("/shots-channel", async (ulong guildId, ShotsChannelBody body, DiscordSocketClient client, [FromServices] GuildPrefsStore prefs) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            ulong? id = null;
            var name = "";
            if (body.Create)
            {
                if (await CreatePrivateChannelAsync(guild, "bot-screenshots", "Screenshots of members' characters and builds (My characters on the site). Deleting a message here removes the picture.") is not { } created)
                    return Error("I can't create channels — give the bot Manage Channels, or choose an existing channel.");
                (id, name) = (created.Id, created.Name);
            }
            else if (ParseId(body.ChannelId) is { } picked)
            {
                if (guild.GetTextChannel(picked) is not { } channel) return Error("Channel not found.");
                (id, name) = (channel.Id, channel.Name);
            }
            prefs.Update(guildId, p => p.ShotsChannelId = id);
            return Results.Ok(new { channelId = id?.ToString(), channel = id is null ? null : name });
        });
    }

    private static void MapScreenshots(RouteGroupBuilder me)
    {
        // Скриншоты персонажа (или билда): свои — всегда, чужие — с доступом к проекту (админы видят ростер и карточку любого)
        me.MapGet("/shots", async (ulong guildId, string? user, string? project, string? character, string? build, ClaimsPrincipal viewer,
            DiscordSocketClient client, [FromServices] CharacterStore characters, [FromServices] LfgProjectStore projects,
            [FromServices] ScreenshotService shots, [FromServices] PanelAccess access) =>
        {
            if (client.GetGuild(guildId) is not { } guild) return GuildNotFound();
            var myId = viewer.UserId()!.Value;
            var ownerId = ParseId(user) ?? myId;
            var target = projects.Effective(guildId, string.IsNullOrWhiteSpace(project) ? null : project);
            if (ownerId != myId && !LfgProjectStore.CanUse(guild.GetUser(myId), target) && !access.IsAdmin(myId))
                return Error("You don't have the role of this project.");
            var buildId = string.IsNullOrWhiteSpace(build) ? null : build;
            if (characters.Shots(guildId, ownerId, character ?? "", buildId, projects.Scope(guildId, target?.Key)) is not { } list)
                return Error("Character or build not found — refresh the page.");
            var urls = await Task.WhenAll(list.Select(s => shots.UrlAsync(guildId, s)));
            return Results.Ok(new
            {
                items = list.Select((s, i) => new { id = s.MessageId.ToString(), url = urls[i], at = s.At.ToUnixTimeMilliseconds() }),
                max = CharacterStore.MaxShots,
                maxMb = ScreenshotService.MaxBytes / 1024 / 1024,
                canUpload = ownerId == myId && shots.Channel(guildId) is not null
            });
        });

        // Загрузка: тело запроса — сам файл
        me.MapPost("/characters/{name}/shots", async (ulong guildId, string name, string? project, string? build, HttpRequest request, ClaimsPrincipal user,
            DiscordSocketClient client, [FromServices] CharacterStore characters, [FromServices] LfgProjectStore projects, [FromServices] ScreenshotService shots) =>
        {
            if (CharacterScope(guildId, project, user, client, projects) is not { } scope) return Error("You don't have the role of this project.");
            var tooBig = $"The file is larger than {ScreenshotService.MaxBytes / 1024 / 1024} MB.";
            if (request.ContentLength is null or > ScreenshotService.MaxBytes) return Error(tooBig);
            var me = user.UserId()!.Value;
            var buildId = string.IsNullOrWhiteSpace(build) ? null : build;
            var exact = characters.Get(guildId, me, scope.Value).FirstOrDefault(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (exact is null) return Error("Character not found.");
            var guild = client.GetGuild(guildId)!;
            var played = characters.GetPlay(guildId, me, CharacterStore.Pick(exact, buildId), scope.Value)?.Build;
            // Подпись — чтобы админам в канале было понятно, чьё это
            var caption = $"<@{me}> · {Format.Sanitize(exact)}{(played is null ? "" : " · " + Format.Sanitize(LfgSignupService.BuildLabel(guild, played)))}";

            await shots.UploadGate.WaitAsync(request.HttpContext.RequestAborted);
            try
            {
                using var ms = new MemoryStream((int)request.ContentLength.Value);
                await request.Body.CopyToAsync(ms, request.HttpContext.RequestAborted);
                return await shots.AddAsync(guildId, me, exact, buildId, scope.Value, caption, ms.ToArray()) is { } error ? Error(error) : Results.Ok();
            }
            finally { shots.UploadGate.Release(); }
        });

        me.MapDelete("/characters/{name}/shots/{id}", async (ulong guildId, string name, string id, string? project, string? build, ClaimsPrincipal user,
            DiscordSocketClient client, [FromServices] CharacterStore characters, [FromServices] LfgProjectStore projects, [FromServices] ScreenshotService shots) =>
        {
            if (CharacterScope(guildId, project, user, client, projects) is not { } scope) return Error("You don't have the role of this project.");
            if (ParseId(id) is not { } messageId ||
                characters.RemoveShot(guildId, user.UserId()!.Value, name, string.IsNullOrWhiteSpace(build) ? null : build, messageId, scope.Value) is not { } gone)
                return Error("Screenshot not found.");
            await shots.DeleteFilesAsync(guildId, [gone]);
            return Results.Ok();
        });
    }

    /// <summary>Закрытый служебный канал: виден только боту и админам. null — нет права создавать каналы.</summary>
    private static async Task<ITextChannel?> CreatePrivateChannelAsync(SocketGuild guild, string name, string topic)
    {
        try
        {
            return await guild.CreateTextChannelAsync(name, c =>
            {
                c.Topic = topic;
                c.PermissionOverwrites = new List<Overwrite>
                {
                    new(guild.EveryoneRole.Id, PermissionTarget.Role, new OverwritePermissions(viewChannel: PermValue.Deny)),
                    new(guild.CurrentUser.Id, PermissionTarget.User, new OverwritePermissions(viewChannel: PermValue.Allow,
                        sendMessages: PermValue.Allow, attachFiles: PermValue.Allow, readMessageHistory: PermValue.Allow,
                        manageMessages: PermValue.Allow))
                };
            });
        }
        catch (Discord.Net.HttpException) { return null; }
    }
}
