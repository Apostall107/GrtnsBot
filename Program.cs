using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using LfgBot.Services;
using LfgBot.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

// WebApplication вместо обычного Host: в том же процессе работает веб-админка (папка Web/)
var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddUserSecrets<Program>(optional: true);

// Кнопка «Website» в панелях модулей — адрес сайта бота
SiteLink.Configure(builder.Configuration["Web:PublicUrl"]);

// Под systemd (Linux-сервер): логи в формате journald и корректная остановка службы.
// При обычном запуске (Windows, консоль) не делает ничего.
builder.Services.AddSystemd();

builder.Services.AddSingleton(new DiscordSocketConfig
{
    // GuildVoiceStates — временные комнаты.
    // GuildMembers — ЛС-оповещения LFG (привилегированный: включить "Server Members Intent" в Developer Portal → Bot)
    // GuildMessageReactions — роли по реакциям (панели ролей)
    // GuildMessages — кто когда писал (список неактивных; текст сообщений боту не нужен)
    // GuildEmojis — обновления эмодзи сервера без перезапуска
    GatewayIntents = GatewayIntents.Guilds | GatewayIntents.GuildVoiceStates | GatewayIntents.GuildMembers | GatewayIntents.GuildMessageReactions
        | GatewayIntents.GuildMessages | GatewayIntents.GuildEmojis,
    AlwaysDownloadUsers = true,
    LogLevel = LogSeverity.Info
});
builder.Services.AddSingleton<DiscordSocketClient>();
builder.Services.AddSingleton(sp => new InteractionService(
    sp.GetRequiredService<DiscordSocketClient>(),
    new InteractionServiceConfig { LogLevel = LogSeverity.Info, UseCompiledLambda = true, ExitOnMissingModalField = false }));

builder.Services.AddSingleton<BotSettingsStore>();
builder.Services.AddSingleton<GuildPrefsStore>();
builder.Services.AddSingleton<MascotStatsStore>();
builder.Services.AddSingleton<UserDmStore>();
builder.Services.AddSingleton<MemberActivityStore>();
builder.Services.AddSingleton<AuditLog>();
builder.Services.AddSingleton<LfgHistoryStore>();
builder.Services.AddSingleton<LfgStore>();
builder.Services.AddSingleton<LfgTemplateStore>();
builder.Services.AddSingleton<LfgProjectStore>();
builder.Services.AddSingleton<ActivityStore>();
builder.Services.AddSingleton<CharacterStore>();
builder.Services.AddSingleton<TimeService>();
builder.Services.AddSingleton<TicketStore>();
builder.Services.AddSingleton<TempVoiceStore>();
builder.Services.AddSingleton<RoomPrefsStore>();
builder.Services.AddSingleton<TempRoomManager>();
builder.Services.AddSingleton<LfgNotifyStore>();
builder.Services.AddSingleton<LfgNotifier>();
builder.Services.AddSingleton<LfgSignupService>();
builder.Services.AddSingleton<LfgProfileService>();
builder.Services.AddSingleton<BotOwner>();
builder.Services.AddSingleton<AdminStore>();
builder.Services.AddSingleton<TicketMessageService>();
builder.Services.AddSingleton<TicketArchiveStore>();
builder.Services.AddSingleton<TicketService>();
builder.Services.AddSingleton<TicketPanelStore>();
builder.Services.AddSingleton<TicketPanelService>();
builder.Services.AddSingleton<PanelTextStore>();
builder.Services.AddSingleton<BotTextStore>();
builder.Services.AddSingleton<PanelService>();
builder.Services.AddSingleton<PanelRelinker>();
builder.Services.AddSingleton<StaticsCleanup>();
builder.Services.AddHostedService<AutoBackupService>();
builder.Services.AddHostedService<ConnectionWatchdog>();
builder.Services.AddSingleton<LfgPublisher>();
builder.Services.AddSingleton<CommunityStore>();
builder.Services.AddSingleton<GuildStatsStore>();
builder.Services.AddHostedService<GuildStatsService>();
builder.Services.AddSingleton<CommunityService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CommunityService>());
builder.Services.AddSingleton<RecurringLfgStore>();
builder.Services.AddSingleton<AnnouncementStore>();
builder.Services.AddSingleton<AnnouncementTemplateStore>();
builder.Services.AddSingleton<MediaService>();
builder.Services.AddSingleton<ScreenshotService>();
builder.Services.AddSingleton<GuideService>();
builder.Services.AddSingleton<AnnouncementService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AnnouncementService>());
builder.Services.AddHostedService<BotService>();
builder.Services.AddHostedService<GroupCleanupService>();
builder.Services.AddHostedService<MemberActivityTracker>();
builder.Services.AddSingleton<GsReminderService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<GsReminderService>());
builder.Services.AddSingleton<ChannelPageStore>();
builder.Services.AddSingleton<ChannelPageService>();
builder.Services.AddSingleton<BirthdayStore>();
builder.Services.AddSingleton<BirthdayService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<BirthdayService>());
builder.Services.AddSingleton<ChannelNamesStore>();
builder.Services.AddSingleton<ChannelNamesService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ChannelNamesService>());
builder.Services.AddSingleton<OfficialArmory>();
builder.Services.AddSingleton<ArmorySyncService>();
builder.Services.AddSingleton<ArmoryAutoService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ArmoryAutoService>());
builder.Services.AddHostedService<StickyPanelService>();
builder.Services.AddHostedService<RecurringLfgService>();
builder.Services.AddHostedService<TicketAutoCloseService>();
builder.Services.AddHostedService<TempVoiceService>();

// Веб-админка: вход через Discord, слушает только 127.0.0.1 (наружу — через Caddy с HTTPS)
builder.AddWebPanel();

var app = builder.Build();
// Статические хранилища текстов (Tx, PanelDefs.Label) — создать до первых сообщений
app.Services.GetRequiredService<PanelTextStore>();
app.Services.GetRequiredService<BotTextStore>();
app.Services.GetRequiredService<BotOwner>();   // BotOwner.CurrentId for the site checks
// Предохранитель для автоматических действий бота (см. SafetyValve) — пишет «Safety stop» в Log сервера
SafetyValve.Init(app.Services.GetRequiredService<AuditLog>(), app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Safety"));
app.UseWebPanel();

await app.RunAsync();
// Всё, что ещё не записано на диск (хранилища пишут в фоне), — записать перед выходом
DataFiles.FlushAll();
