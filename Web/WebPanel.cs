using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Discord;
using Discord.WebSocket;
using LfgBot.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace LfgBot.Web;

/// <summary>
/// Веб-админка бота: ASP.NET Core в том же процессе, вход через Discord OAuth2.
/// Слушает только Web:Urls (по умолчанию http://127.0.0.1:5080) — наружу её отдаёт Caddy с HTTPS.
/// Доступ решает <see cref="PanelAccess"/>: владелец бота и те, кому он выдал права в разделе Access.
/// </summary>
public static class WebPanel
{
    public const string Policy = "Panel";
    public const string DiscordScheme = "Discord";
    public const string CsrfHeader = "X-Panel";

    public static void AddWebPanel(this WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        builder.WebHost.UseUrls(config["Web:Urls"] ?? "http://127.0.0.1:5080");

        var services = builder.Services;
        // Без Client Secret схема Discord не регистрируется: иначе её проверка опций роняла бы каждый запрос
        var loginConfigured = !string.IsNullOrWhiteSpace(config["Web:ClientId"]) &&
                              !string.IsNullOrWhiteSpace(config["Web:ClientSecret"]);
        services.AddSingleton(new WebPanelState(loginConfigured));
        services.AddHttpClient();
        services.AddHttpContextAccessor();
        // Ответы API (JSON) сжимаются: списки ростера, групп, архива в разы меньше. Самый быстрый уровень — почти без затрат CPU.
        // Статика сжата заранее (MapStatic), её middleware не трогает. Секретов в теле ответов нет (CSRF — постоянный заголовок).
        services.AddResponseCompression(o =>
        {
            o.EnableForHttps = true;
            o.MimeTypes = ["application/json", "application/problem+json"];
            o.Providers.Add<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProvider>();
            o.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>();
        });
        services.Configure<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Fastest);
        services.Configure<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Fastest);
        services.AddSingleton<WebAccessStore>();
        services.AddSingleton<PanelAccess>();
        services.AddSingleton<IAuthorizationHandler, PanelAccessHandler>();

        // Ключи шифрования cookie — в data/, чтобы после перезапуска бота не приходилось входить заново
        var keysPath = config["Web:KeysPath"] ?? "data/web-keys";
        services.AddDataProtection()
            .SetApplicationName("GreatnessBotPanel")
            .PersistKeysToFileSystem(new DirectoryInfo(keysPath));

        // За Caddy: настоящая схема (https) и IP клиента из X-Forwarded-*; прокси — только localhost
        services.Configure<ForwardedHeadersOptions>(o =>
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);

        var auth = services.AddAuthentication(o =>
            {
                o.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                o.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            })
            .AddCookie(o =>
            {
                o.Cookie.Name = "gb_panel";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                o.ExpireTimeSpan = TimeSpan.FromDays(7);
                o.SlidingExpiration = true;
                // Это API для своей страницы: вместо редиректов — коды 401/403
                o.Events.OnRedirectToLogin = ctx =>
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
                o.Events.OnRedirectToAccessDenied = ctx =>
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
            });

        if (loginConfigured) AddDiscordLogin(auth, config);

        services.AddAuthorization(o => o.AddPolicy(Policy, p => p
            .RequireAuthenticatedUser()
            .AddRequirements(new PanelAccessRequirement())));
    }

    private static void AddDiscordLogin(AuthenticationBuilder auth, IConfiguration config)
    {
        auth.AddOAuth(DiscordScheme, o =>
        {
            o.ClientId = config["Web:ClientId"] ?? "";
            o.ClientSecret = config["Web:ClientSecret"] ?? "";
            o.CallbackPath = "/signin-discord";
            o.AuthorizationEndpoint = "https://discord.com/oauth2/authorize";
            o.TokenEndpoint = "https://discord.com/api/oauth2/token";
            o.UserInformationEndpoint = "https://discord.com/api/users/@me";
            o.Scope.Add("identify");
            o.UsePkce = true;
            o.SaveTokens = false;
            o.CorrelationCookie.SameSite = SameSiteMode.Lax;
            o.CorrelationCookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;

            o.Events.OnCreatingTicket = async ctx =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, ctx.Options.UserInformationEndpoint);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ctx.AccessToken);
                using var response = await ctx.Backchannel.SendAsync(request, ctx.HttpContext.RequestAborted);
                response.EnsureSuccessStatusCode();

                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ctx.HttpContext.RequestAborted));
                var user = doc.RootElement;
                var id = user.GetProperty("id").GetString() ?? "";
                var username = user.TryGetProperty("username", out var u) ? u.GetString() : null;
                var globalName = user.TryGetProperty("global_name", out var g) && g.ValueKind == JsonValueKind.String ? g.GetString() : null;
                var avatar = user.TryGetProperty("avatar", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;

                ctx.Identity!.AddClaim(new Claim(ClaimTypes.NameIdentifier, id));
                ctx.Identity.AddClaim(new Claim(ClaimTypes.Name, globalName ?? username ?? id));
                if (avatar is not null) ctx.Identity.AddClaim(new Claim(PanelClaims.Avatar, avatar));
            };

            // Отказ на странице Discord или ошибка обмена кода — назад на главную с пометкой
            o.Events.OnRemoteFailure = ctx =>
            {
                ctx.Response.Redirect("/?login=failed");
                ctx.HandleResponse();
                return Task.CompletedTask;
            };
        });
    }

    public static void UseWebPanel(this WebApplication app)
    {
        app.UseForwardedHeaders();
        app.UseResponseCompression();
        app.UseAuthentication();
        app.UseAuthorization();

        var configured = app.Services.GetRequiredService<WebPanelState>().LoginConfigured;

        app.MapGet("/login", (HttpContext ctx) => configured
            ? Results.Challenge(new AuthenticationProperties { RedirectUri = "/" }, [DiscordScheme])
            : Results.Text("Discord login is not configured: set Web:ClientSecret (env Web__ClientSecret).", statusCode: 503));

        app.MapPost("/logout", async (HttpContext ctx) =>
        {
            if (ctx.Request.Headers[CsrfHeader] != "1") return Results.BadRequest();
            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.NoContent();
        });

        // Статика вшита в exe (Web/wwwroot)
        MapStatic(app, "/", "index.html", "text/html; charset=utf-8");
        MapStatic(app, "/app.js", "app.js", "text/javascript; charset=utf-8");
        MapStatic(app, "/app.css", "app.css", "text/css; charset=utf-8");
        MapStatic(app, "/icons.js", "icons.js", "text/javascript; charset=utf-8");
        // Шрифт Inter (OFL) — свой, без внешних CDN; файлы не меняются → кэш на год
        foreach (var font in new[] { "inter-latin-wght-normal.woff2", "inter-latin-ext-wght-normal.woff2",
                     "inter-cyrillic-wght-normal.woff2", "inter-cyrillic-ext-wght-normal.woff2" })
            MapStatic(app, $"/fonts/{font}", $"fonts/{font}", "font/woff2", "public, max-age=31536000, immutable");

        // Корабль: тот же сайт как point-and-click игра (исходники — папка ship). На его экранах открывается /ship/page —
        // обычная страница сайта без шапки и меню; только её можно показывать внутри страницы, и только с того же адреса.
        MapStatic(app, "/ship", "ship/index.html", "text/html; charset=utf-8");
        MapStatic(app, "/ship/ship.css", "ship/ship.css", "text/css; charset=utf-8");
        MapStatic(app, "/ship/ship.js", "ship/ship.js", "text/javascript; charset=utf-8", level: System.IO.Compression.CompressionLevel.Optimal);
        MapStatic(app, "/ship/page", "index.html", "text/html; charset=utf-8", framed: true);
        // Звуки и текстуры: в имени файла его хеш → кэш на год
        foreach (var asset in Assembly.GetExecutingAssembly().GetManifestResourceNames()
                     .Select(n => n.Replace('\\', '/')).Where(n => n.StartsWith("wwwroot/ship/assets/", StringComparison.Ordinal)))
            MapStatic(app, asset["wwwroot".Length..], asset["wwwroot/".Length..],
                asset.EndsWith(".ogg", StringComparison.Ordinal) ? "audio/ogg" : "image/jpeg", "public, max-age=31536000, immutable");

        // Иконка сайта = аватар бота (берётся из Discord, кэшируется на час). Пока бот не подключился (сразу после
        // перезапуска) или Discord не ответил — встроенная копия иконки, а не 404: иначе браузер запоминает «нет иконки».
        var defaultIcon = ReadResource("favicon-default.png");
        app.MapGet("/favicon.png", async (HttpContext ctx, DiscordSocketClient client, IHttpClientFactory http) =>
        {
            byte[]? bytes = null;
            try { bytes = await BotAvatar.GetAsync(client, http); } catch (Exception) { /* Discord недоступен */ }
            ctx.Response.Headers.CacheControl = bytes is null ? "no-cache" : "public, max-age=3600";
            return Results.Bytes(bytes ?? defaultIcon, "image/png");
        });
        app.MapMethods("/favicon.ico", ["GET", "HEAD"], () => Results.Redirect("/favicon.png?v=3"));

        PanelApi.Map(app);
    }

    /// <summary>
    /// Файл сайта: сжатые версии (brotli, gzip) готовятся один раз при старте; ETag — браузер получает 304,
    /// если файл не менялся (после обновления бота хеш другой — скачает новый).
    /// </summary>
    private static void MapStatic(WebApplication app, string route, string file, string contentType, string cache = "no-cache",
        System.IO.Compression.CompressionLevel level = System.IO.Compression.CompressionLevel.SmallestSize, bool framed = false)
    {
        var bytes = ReadResource(file);
        var etag = "\"" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..16] + "\"";
        var compressible = contentType.StartsWith("text/", StringComparison.Ordinal);
        var br = compressible ? Compress(bytes, s => new System.IO.Compression.BrotliStream(s, level)) : null;
        var gz = compressible ? Compress(bytes, s => new System.IO.Compression.GZipStream(s, level)) : null;
        app.MapGet(route, (HttpContext ctx) =>
        {
            var headers = ctx.Response.Headers;
            headers.CacheControl = cache;
            headers["X-Content-Type-Options"] = "nosniff";
            headers["X-Frame-Options"] = framed ? "SAMEORIGIN" : "DENY";
            headers["Referrer-Policy"] = "same-origin";
            headers.ContentSecurityPolicy =
                "default-src 'self'; img-src 'self' https://cdn.discordapp.com data:; style-src 'self'; script-src 'self'; frame-ancestors " + (framed ? "'self'" : "'none'");
            headers.ETag = etag;
            if (compressible) headers.Vary = "Accept-Encoding";
            if (ctx.Request.Headers.IfNoneMatch.ToString().Contains(etag, StringComparison.Ordinal))
                return Results.StatusCode(StatusCodes.Status304NotModified);

            var accept = ctx.Request.Headers.AcceptEncoding.ToString();
            if (br is not null && accept.Contains("br", StringComparison.OrdinalIgnoreCase))
            {
                headers.ContentEncoding = "br";
                return Results.Bytes(br, contentType);
            }
            if (gz is not null && accept.Contains("gzip", StringComparison.OrdinalIgnoreCase))
            {
                headers.ContentEncoding = "gzip";
                return Results.Bytes(gz, contentType);
            }
            return Results.Bytes(bytes, contentType);
        });
    }

    private static byte[] Compress(byte[] data, Func<Stream, Stream> wrap)
    {
        using var ms = new MemoryStream();
        using (var z = wrap(ms)) z.Write(data);
        return ms.ToArray();
    }

    private static byte[] ReadResource(string file)
    {
        // Собранный на Windows: %(RecursiveDir) даёт «fonts\», имя ресурса — «wwwroot/fonts\file». Ищем без учёта вида слеша.
        var assembly = Assembly.GetExecutingAssembly();
        var wanted = $"wwwroot/{file}";
        var name = assembly.GetManifestResourceNames().FirstOrDefault(n => n.Replace('\\', '/') == wanted)
                   ?? throw new InvalidOperationException($"Embedded web file {wanted} not found.");
        using var stream = assembly.GetManifestResourceStream(name)
                           ?? throw new InvalidOperationException($"Embedded web file {wanted} not found.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}

public sealed record WebPanelState(bool LoginConfigured);

/// <summary>Аватар бота для иконки сайта: скачивается с CDN Discord и держится в памяти час.</summary>
public static class BotAvatar
{
    private static byte[]? _bytes;
    private static DateTimeOffset _loadedAt;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<byte[]?> GetAsync(DiscordSocketClient client, IHttpClientFactory http)
    {
        if (_bytes is not null && DateTimeOffset.UtcNow - _loadedAt < TimeSpan.FromHours(1)) return _bytes;
        if (client.CurrentUser is not { } bot) return _bytes;

        await Gate.WaitAsync();
        try
        {
            if (_bytes is not null && DateTimeOffset.UtcNow - _loadedAt < TimeSpan.FromHours(1)) return _bytes;
            var url = bot.GetAvatarUrl(ImageFormat.Png, 128) ?? bot.GetDefaultAvatarUrl();
            _bytes = await http.CreateClient().GetByteArrayAsync(url);
            _loadedAt = DateTimeOffset.UtcNow;
        }
        catch (HttpRequestException)
        {
            // CDN недоступен — отдаём то, что было
        }
        finally
        {
            Gate.Release();
        }
        return _bytes;
    }
}

public static class PanelClaims
{
    public const string Avatar = "urn:discord:avatar";

    public static ulong? UserId(this ClaimsPrincipal user) =>
        ulong.TryParse(user.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var id) ? id : null;
}

/// <summary>
/// Кто может пользоваться сайтом.
/// Админ-разделы: владелец бота (всё, включая Access) и те, кому он выдал права в разделе Access (<see cref="WebAccessStore"/>).
/// Раздел Member: у кого на сервере есть роль «участник» (Settings → Member roles), и владелец.
/// Проверка идёт на каждый запрос, поэтому изменения действуют сразу.
/// </summary>
public sealed class PanelAccess(BotOwner owner, WebAccessStore grants, BotSettingsStore settings, DiscordSocketClient client,
    IHttpContextAccessor http)
{
    private static readonly string[] OwnerPermissions = [.. PanelPermissions.Grantable, PanelPermissions.Access];

    /// <summary>Заголовок, которым владелец включает «вид обычного участника».</summary>
    public const string ViewAsHeader = "X-View-As";

    public bool IsOwner(ulong? userId) => userId is { } id && owner.Is(id);

    /// <summary>
    /// Владелец смотрит сайт как обычный участник: на запросы с заголовком X-View-As: member у него нет админ-прав
    /// (и на сервере, не только в интерфейсе). Действует только для владельца.
    /// </summary>
    public bool ViewingAsMember(ulong? userId) =>
        IsOwner(userId) && http.HttpContext?.Request.Headers[ViewAsHeader].ToString() == "member";

    /// <summary>Админ-права (разделы). Пусто — не админ.</summary>
    public IReadOnlyList<string> Permissions(ulong? userId) =>
        ViewingAsMember(userId) ? Array.Empty<string>()
        : IsOwner(userId) ? OwnerPermissions : userId is { } id ? grants.GetPermissions(id) : Array.Empty<string>();

    public bool IsAdmin(ulong? userId) => Permissions(userId).Count > 0;

    public bool Has(ulong? userId, string permission) => Permissions(userId).Contains(permission);

    /// <summary>Участник сервера: есть одна из ролей «участник» (или владелец бота).</summary>
    public bool IsMember(ulong? userId, ulong guildId)
    {
        if (userId is not { } id) return false;
        if (owner.Is(id)) return client.GetGuild(guildId) is not null;
        var roles = settings.GetMemberRoles(guildId);
        return roles.Count > 0 && client.GetGuild(guildId)?.GetUser(id) is { } member && member.Roles.Any(r => roles.Contains(r.Id));
    }

    public IReadOnlyList<ulong> MemberGuilds(ulong? userId) =>
        client.Guilds.Where(g => IsMember(userId, g.Id)).Select(g => g.Id).ToList();

    public bool IsAllowed(ulong? userId) => IsAdmin(userId) || MemberGuilds(userId).Count > 0;
}

public sealed class PanelAccessRequirement : IAuthorizationRequirement { }

public sealed class PanelAccessHandler(PanelAccess access) : AuthorizationHandler<PanelAccessRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, PanelAccessRequirement requirement)
    {
        if (access.IsAllowed(context.User.UserId())) context.Succeed(requirement);
        return Task.CompletedTask;
    }
}
