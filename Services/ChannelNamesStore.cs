using System.Text.Json;
using LfgBot.Models;
using Microsoft.Extensions.Configuration;

namespace LfgBot.Services;

/// <summary>Название одного канала (или самой категории) в пресете.</summary>
public sealed class ChannelNameEntry
{
    /// <summary>null — «не менять».</summary>
    public string? Name { get; set; }
    public bool On { get; set; } = true;
}

/// <summary>Набор названий каналов: «Default» или тематический («Winter»).</summary>
public sealed class ChannelNamePreset
{
    public string Id { get; set; } = IdGen.New();
    public string Name { get; set; } = "";
    public bool IsDefault { get; set; }
    /// <summary>ID канала или категории → название.</summary>
    public Dictionary<ulong, ChannelNameEntry> Channels { get; set; } = new();
    /// <summary>Выключенные группы (ID категории, 0 — каналы без категории). Переключатели каналов внутри при этом не меняются.</summary>
    public HashSet<ulong> OffGroups { get; set; } = [];

    // ---- Период, повторяется каждый год: «MM-dd», обе даты включительно, может переходить через Новый год ----
    public bool Scheduled { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }

    public bool IsOn(DateOnly date)
    {
        if (!Scheduled || From is null || To is null) return false;
        var day = date.ToString("MM-dd");
        bool after = string.CompareOrdinal(day, From) >= 0, before = string.CompareOrdinal(day, To) <= 0;
        return string.CompareOrdinal(From, To) <= 0 ? after && before : after || before;
    }
}

/// <summary>Переименование в очереди.</summary>
public sealed class PendingRename
{
    public ulong ChannelId { get; set; }
    public string Name { get; set; } = "";
    /// <summary>Раньше этого времени не пробовать (лимит Discord или повтор после ошибки).</summary>
    public DateTimeOffset NotBefore { get; set; }
    public int Errors { get; set; }
}

/// <summary>Что просили и что получилось: Discord сам правит названия текстовых каналов (строчные буквы, дефисы).</summary>
public sealed class AppliedName
{
    public string Wanted { get; set; } = "";
    public string Got { get; set; } = "";
}

/// <summary>Названия всех каналов перед сменой — чтобы вернуть их, даже если после неё были другие.</summary>
public sealed class ChannelNamesSnapshot
{
    public string Id { get; set; } = IdGen.New();
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>Перед чем сделан (название пресета или «names put back»).</summary>
    public string Before { get; set; } = "";
    /// <summary>Пресет, который тогда был применён.</summary>
    public string? ActiveId { get; set; }
    public Dictionary<ulong, string> Names { get; set; } = new();
}

public sealed class GuildChannelNames
{
    public List<ChannelNamePreset> Presets { get; set; } = [];
    /// <summary>Последний применённый пресет (null — ещё не применяли или названия вернули).</summary>
    public string? ActiveId { get; set; }
    /// <summary>С какого времени он стоит; null — неизвестно (применён до появления этого поля).</summary>
    public DateTimeOffset? ActiveSince { get; set; }

    /// <summary>Автосмена по датам.</summary>
    public bool AutoSwitch { get; set; }
    /// <summary>Пресет, который автосмена применила последним: пока он не сменится, ручной выбор не перебивается.</summary>
    public string? AutoTargetId { get; set; }

    public List<PendingRename> Queue { get; set; } = [];
    /// <summary>Каналы, которые не удалось переименовать: ID → причина.</summary>
    public Dictionary<ulong, string> Failed { get; set; } = new();
    public Dictionary<ulong, AppliedName> Applied { get; set; } = new();

    /// <summary>Названия до последнего применения (для «вернуть») и пресет, который был тогда.</summary>
    public Dictionary<ulong, string> Previous { get; set; } = new();
    public string? PreviousActiveId { get; set; }

    /// <summary>Снапшоты, новые первыми.</summary>
    public List<ChannelNamesSnapshot> Snapshots { get; set; } = [];

    /// <summary>Сменить активный пресет; время меняется, только если пресет другой.</summary>
    public void SetActive(string? presetId)
    {
        if (ActiveId == presetId) return;
        ActiveId = presetId;
        ActiveSince = presetId is null ? null : DateTimeOffset.UtcNow;
    }

    public ChannelNamePreset? Default => Presets.Find(p => p.IsDefault);
    public ChannelNamePreset? Find(string? id) => Presets.Find(p => p.Id == id);
}

/// <summary>data/channel-names.json — пресеты названий каналов и очередь переименований по серверам.</summary>
public sealed class ChannelNamesStore
{
    public const int MaxPresets = 30, MaxSnapshots = 10;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly object _lock = new();
    private readonly string _path;
    private readonly Dictionary<ulong, GuildChannelNames> _data;

    public ChannelNamesStore(IConfiguration config)
    {
        _path = config["Storage:ChannelNamesPath"] ?? "data/channel-names.json";
        _data = DataFiles.Load<Dictionary<ulong, GuildChannelNames>>(_path) ?? new();
    }

    /// <summary>Копия данных сервера.</summary>
    public GuildChannelNames Get(ulong guildId)
    {
        lock (_lock)
            return _data.TryGetValue(guildId, out var g)
                ? JsonSerializer.Deserialize<GuildChannelNames>(JsonSerializer.Serialize(g))!
                : new GuildChannelNames();
    }

    public IReadOnlyList<ulong> Guilds()
    {
        lock (_lock) return _data.Keys.ToList();
    }

    public T Update<T>(ulong guildId, Func<GuildChannelNames, T> change)
    {
        lock (_lock)
        {
            if (!_data.TryGetValue(guildId, out var g)) _data[guildId] = g = new GuildChannelNames();
            var result = change(g);
            DataFiles.Save(_path, JsonSerializer.Serialize(_data, JsonOptions));
            return result;
        }
    }
}
