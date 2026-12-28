using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;

namespace LfgBot.Services;

/// <summary>Скриншот персонажа или билда: сообщение бота с файлом в закрытом канале Discord (сам файл на сервере не хранится).</summary>
public sealed record Screenshot(ulong MessageId, ulong ChannelId, DateTimeOffset At);

/// <summary>
/// Билд персонажа (проекты с <see cref="LfgProject.HasBuilds"/>, например WWM): два класса и свой GS.
/// Порядок классов не важен: A + B и B + A — одна и та же пара (<see cref="SamePair"/>).
/// </summary>
public sealed record CharacterBuild
{
    public string Id { get; init; } = "";
    public string? Name { get; init; }
    public ulong ClassRoleId { get; init; }
    public ulong ClassRoleId2 { get; init; }
    public int? Gs { get; init; }
    public DateTimeOffset? GsUpdatedAt { get; init; }
    public List<Screenshot>? Shots { get; init; }

    public bool SamePair(CharacterBuild other) =>
        (ClassRoleId == other.ClassRoleId && ClassRoleId2 == other.ClassRoleId2) ||
        (ClassRoleId == other.ClassRoleId2 && ClassRoleId2 == other.ClassRoleId);
}

/// <summary>Класс (роль сервера, которая есть у игрока) и заметка к персонажу.</summary>
public sealed class CharacterInfo
{
    public ulong? ClassRoleId { get; set; }
    public string? Comment { get; set; }
    /// <summary>Gear score персонажа (для требований сборов).</summary>
    public int? Gs { get; set; }
    /// <summary>Когда GS меняли последний раз (для напоминания обновить GS).</summary>
    public DateTimeOffset? GsUpdatedAt { get; set; }
    /// <summary>Привязка к официальной оружейной (aion2.plaync.com) и последние данные оттуда.</summary>
    public ArmoryLink? Armory { get; set; }
    /// <summary>Фракция персонажа (1 — Elyos, 2 — Asmodians) и сервер (ID с официального сайта).</summary>
    public int? Race { get; set; }
    public int? ServerId { get; set; }
    /// <summary>Билды персонажа (null — нет). Показываются только в проектах, где билды включены.</summary>
    public List<CharacterBuild>? Builds { get; set; }
    /// <summary>Скриншоты самого персонажа (в проектах с билдами они у билдов).</summary>
    public List<Screenshot>? Shots { get; set; }
    /// <summary>Все скриншоты: персонажа и его билдов.</summary>
    [JsonIgnore] public IReadOnlyList<Screenshot> AllShots => [.. Shots ?? [], .. (Builds ?? []).SelectMany(b => b.Shots ?? [])];
    /// <summary>Сколько скриншотов у того, чем играют: у билда или у самого персонажа.</summary>
    [JsonIgnore] public int ShotCount => (Build is { } b ? b.Shots : Shots)?.Count ?? 0;

    /// <summary>Билд, с которым персонаж играет (только в результате <see cref="CharacterStore.GetPlay"/>): класс и GS — его.</summary>
    [JsonIgnore] public CharacterBuild? Build { get; set; }
    /// <summary>Классы: один у персонажа, два у билда.</summary>
    [JsonIgnore] public IReadOnlyList<ulong> ClassIds =>
        Build is { } b ? [b.ClassRoleId, b.ClassRoleId2] : ClassRoleId is { } id ? [id] : [];

    public bool IsEmpty => ClassRoleId is null && Comment is null && Gs is null && Armory is null && Race is null && ServerId is null &&
                           Builds is not { Count: > 0 } && Shots is not { Count: > 0 };

    public CharacterInfo Copy() => new()
    {
        ClassRoleId = ClassRoleId, Comment = Comment, Gs = Gs, GsUpdatedAt = GsUpdatedAt, Race = Race, ServerId = ServerId,
        Armory = Armory is null ? null : Armory with { }, Builds = Builds?.ToList(), Build = Build,
        Shots = Shots?.ToList()
    };

    /// <summary>Копия с классом и GS билда.</summary>
    public CharacterInfo With(CharacterBuild build)
    {
        var info = Copy();
        (info.Build, info.ClassRoleId, info.Gs, info.GsUpdatedAt) = (build, build.ClassRoleId, build.Gs, build.GsUpdatedAt);
        return info;
    }
}

/// <summary>Персонаж в официальной оружейной: ID, сервер и данные последней синхронизации.</summary>
public sealed record ArmoryLink
{
    public string CharacterId { get; init; } = "";
    public int ServerId { get; init; }
    public string? ServerName { get; init; }
    public string? Name { get; init; }
    public string? ClassName { get; init; }
    public int Level { get; init; }
    public int? CombatPower { get; init; }
    public int? ItemLevel { get; init; }
    public string? Legion { get; init; }
    public DateTimeOffset? SyncedAt { get; init; }
    /// <summary>Последняя ошибка синхронизации (например, персонаж не найден).</summary>
    public string? Error { get; init; }
}

/// <summary>Персонаж сервера для ростера: владелец, проект (scope), имя и профиль.</summary>
public sealed record RosterCharacter(ulong UserId, string? Scope, string Name, CharacterInfo? Info)
{
    /// <summary>Значение для меню и запросов: имя, у билда — имя и билд.</summary>
    public string Pick => CharacterStore.Pick(Name, Info?.Build?.Id);
}

/// <summary>
/// Сохранённые ники персонажей пользователя на сервере (data/characters.json)
/// и их профиль — класс-роль и заметка (data/character-info.json).
/// </summary>
public sealed class CharacterStore
{
    public const int MaxCommentLength = 100;

    // В выпадающем списке максимум 25 пунктов, один занят «Новым персонажем»
    public const int MaxPerUser = 24;
    public const int MaxNameLength = 32;
    public const int MaxShots = 3;
    public const int MaxBuilds = 10;
    public const int MaxBuildNameLength = 30;

    // Компактный JSON: синхронизация с официальным армори обновляет персонажей часто
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private readonly object _lock = new();
    private readonly string _path;
    private readonly Dictionary<string, List<string>> _data;
    private readonly string _infoPath;
    private readonly Dictionary<string, CharacterInfo> _info;

    private readonly GuildPrefsStore _prefs;

    public CharacterStore(IConfiguration config, GuildPrefsStore prefs)
    {
        _prefs = prefs;
        _path = config["Storage:CharactersPath"] ?? "data/characters.json";
        _data = DataFiles.Load<Dictionary<string, List<string>>>(_path) ?? new();
        _infoPath = config["Storage:CharacterInfoPath"] ?? "data/character-info.json";
        _info = DataFiles.Load<Dictionary<string, CharacterInfo>>(_infoPath) ?? new();
    }

    /// <summary>scope — проект (см. LfgProjectStore.Scope); null — проект по умолчанию / персонажи до появления проектов.</summary>
    private static string Key(ulong guildId, ulong userId, string? scope = null) =>
        scope is null ? $"{guildId}:{userId}" : $"{guildId}:{userId}@{scope}";

    private static string InfoKey(ulong guildId, ulong userId, string name, string? scope = null) =>
        $"{Key(guildId, userId, scope)}:{name.Trim().ToLowerInvariant()}";

    // Выбор «персонаж + билд» одной строкой: "Имя`билд". Обратной кавычки в именах не бывает (см. Add)
    public static string Pick(string name, string? buildId) => buildId is null ? name : $"{name}`{buildId}";

    public static (string Name, string? BuildId) Split(string pick)
    {
        var at = pick.LastIndexOf('`');
        return at < 0 ? (pick, null) : (pick[..at], pick[(at + 1)..]);
    }

    /// <summary>Профиль для игры: у выбора с билдом класс и GS — билда. Билда больше нет — профиль самого персонажа.</summary>
    public CharacterInfo? GetPlay(ulong guildId, ulong userId, string? pick, string? scope = null)
    {
        if (string.IsNullOrWhiteSpace(pick)) return null;
        var (name, buildId) = Split(pick);
        var info = GetInfo(guildId, userId, name, scope);
        return buildId is not null && info?.Builds?.Find(b => b.Id == buildId) is { } build ? info.With(build) : info;
    }

    /// <summary>Чем может играть персонаж: каждый его билд, а без билдов — он сам.</summary>
    public IReadOnlyList<string> Picks(ulong guildId, ulong userId, string name, string? scope = null) =>
        GetInfo(guildId, userId, name, scope)?.Builds is { Count: > 0 } builds ? builds.Select(b => Pick(name, b.Id)).ToList() : [name];

    /// <summary>Добавить (Id пустой) или изменить билд. null — успех, иначе текст ошибки.</summary>
    public string? SaveBuild(ulong guildId, ulong userId, string name, CharacterBuild build, out string id, string? scope = null)
    {
        id = build.Id;
        var title = build.Name?.Replace("`", "").Trim();
        if (title is { Length: > MaxBuildNameLength }) title = title[..MaxBuildNameLength];
        build = build with { Name = string.IsNullOrEmpty(title) ? null : title, Gs = build.Gs is { } v ? Math.Clamp(v, 0, 99999) : null };
        if (build.ClassRoleId == build.ClassRoleId2) return Tx.Get(guildId, "char.buildClasses");
        lock (_lock)
        {
            if (!_data.TryGetValue(Key(guildId, userId, scope), out var list) || !list.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return Tx.Get(guildId, "char.notFound");
            var key = InfoKey(guildId, userId, name, scope);
            if (!_info.TryGetValue(key, out var info)) info = new CharacterInfo();
            var builds = info.Builds?.ToList() ?? [];
            if (builds.Any(b => b.Id != build.Id && b.SamePair(build) && string.Equals(b.Name, build.Name, StringComparison.OrdinalIgnoreCase)))
                return Tx.Get(guildId, "char.buildDuplicate");
            build = build with { GsUpdatedAt = build.Gs is null ? null : DateTimeOffset.UtcNow };
            if (build.Id.Length == 0)
            {
                if (builds.Count >= MaxBuilds) return Tx.Get(guildId, "char.buildLimit", ("max", MaxBuilds));
                build = build with { Id = Models.IdGen.New() };
                builds.Add(build);
            }
            else
            {
                var at = builds.FindIndex(b => b.Id == build.Id);
                if (at < 0) return Tx.Get(guildId, "char.buildNotFound");
                builds[at] = build with { Shots = builds[at].Shots };
            }
            id = build.Id;
            info.Builds = builds;
            _info[key] = info;
            SaveInfo();
            return null;
        }
    }

    public bool RemoveBuild(ulong guildId, ulong userId, string name, string buildId, string? scope = null)
    {
        lock (_lock)
        {
            var key = InfoKey(guildId, userId, name, scope);
            if (!_info.TryGetValue(key, out var info) || info.Builds?.Any(b => b.Id == buildId) != true) return false;
            var left = info.Builds.Where(b => b.Id != buildId).ToList();
            info.Builds = left.Count > 0 ? left : null;
            if (info.IsEmpty) _info.Remove(key);
            SaveInfo();
            return true;
        }
    }

    /// <summary>Скриншоты персонажа (buildId — билда). null — такого персонажа или билда нет.</summary>
    public IReadOnlyList<Screenshot>? Shots(ulong guildId, ulong userId, string name, string? buildId, string? scope = null)
    {
        lock (_lock)
        {
            if (!Exists(guildId, userId, name, scope)) return null;
            _info.TryGetValue(InfoKey(guildId, userId, name, scope), out var info);
            if (buildId is null) return info?.Shots?.ToList() ?? [];
            return info?.Builds?.Find(b => b.Id == buildId) is { } build ? build.Shots?.ToList() ?? [] : null;
        }
    }

    /// <summary>false — нет персонажа/билда или место уже занято.</summary>
    public bool AddShot(ulong guildId, ulong userId, string name, string? buildId, Screenshot shot, string? scope = null)
    {
        lock (_lock)
        {
            if (Shots(guildId, userId, name, buildId, scope) is not { } list || list.Count >= MaxShots) return false;
            SetShots(InfoKey(guildId, userId, name, scope), buildId, [.. list, shot]);
            return true;
        }
    }

    /// <summary>Убрать скриншот; возвращает его, чтобы удалить и сообщение. null — такого нет.</summary>
    public Screenshot? RemoveShot(ulong guildId, ulong userId, string name, string? buildId, ulong messageId, string? scope = null)
    {
        lock (_lock)
        {
            if (Shots(guildId, userId, name, buildId, scope) is not { } list || list.FirstOrDefault(s => s.MessageId == messageId) is not { } shot) return null;
            SetShots(InfoKey(guildId, userId, name, scope), buildId, list.Where(s => s != shot).ToList());
            return shot;
        }
    }

    private bool Exists(ulong guildId, ulong userId, string name, string? scope) =>
        _data.TryGetValue(Key(guildId, userId, scope), out var names) && names.Any(n => n.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    private void SetShots(string key, string? buildId, List<Screenshot> shots)
    {
        var value = shots.Count > 0 ? shots : null;
        if (!_info.TryGetValue(key, out var info)) info = new CharacterInfo();
        if (buildId is null) info.Shots = value;
        else info.Builds = info.Builds!.Select(b => b.Id == buildId ? b with { Shots = value } : b).ToList();
        if (info.IsEmpty) _info.Remove(key);
        else _info[key] = info;
        SaveInfo();
    }

    /// <summary>Класс и заметка персонажа (null — не заданы).</summary>
    public CharacterInfo? GetInfo(ulong guildId, ulong userId, string? name, string? scope = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        lock (_lock)
            return _info.TryGetValue(InfoKey(guildId, userId, name, scope), out var i)
                ? i.Copy()
                : null;
    }

    /// <summary>Меняет класс и/или заметку. setClass/setComment = false — поле не трогать.</summary>
    /// <param name="fromArmory">Класс из официальной оружейной. Иначе класс привязанного персонажа не меняется.</param>
    public void SetInfo(ulong guildId, ulong userId, string name, bool setClass, ulong? classRoleId, bool setComment, string? comment,
        string? scope = null, bool fromArmory = false)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
        if (comment is { Length: > MaxCommentLength }) comment = comment[..MaxCommentLength];

        lock (_lock)
        {
            var key = InfoKey(guildId, userId, name, scope);
            if (!_info.TryGetValue(key, out var info)) info = new CharacterInfo();
            if (setClass && (fromArmory || !IsLinked(info))) info.ClassRoleId = classRoleId;
            if (setComment) info.Comment = comment;

            if (info.IsEmpty) _info.Remove(key);
            else _info[key] = info;
            SaveInfo();
        }
    }

    /// <summary>GS персонажа (name с билдом — GS этого билда): null — убрать.</summary>
    /// <param name="confirm">Обновить дату, даже если GS не изменился («GS актуален»).</param>
    /// <param name="fromArmory">Значение из официальной оружейной. Иначе GS привязанного персонажа не меняется.</param>
    /// <returns>false — GS этого персонажа берётся из оружейной, вручную не меняется.</returns>
    public bool SetGs(ulong guildId, ulong userId, string name, int? gs, string? scope = null, bool confirm = false, bool fromArmory = false)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        (name, var buildId) = Split(name);
        lock (_lock)
        {
            var key = InfoKey(guildId, userId, name, scope);
            if (!_info.TryGetValue(key, out var info)) info = new CharacterInfo();
            if (buildId is not null)
            {
                if (info.Builds?.FindIndex(b => b.Id == buildId) is not ({ } at and >= 0)) return false;
                var builds = info.Builds.ToList();
                builds[at] = builds[at] with { Gs = gs is { } g ? Math.Clamp(g, 0, 99999) : null, GsUpdatedAt = DateTimeOffset.UtcNow };
                info.Builds = builds;
                SaveInfo();
                return true;
            }
            if (!fromArmory && GsFromArmory(guildId, info)) return false;
            var value = gs is { } v ? Math.Clamp(v, 0, 99999) : (int?)null;
            if (confirm || value != info.Gs || info.GsUpdatedAt is null) info.GsUpdatedAt = DateTimeOffset.UtcNow;
            info.Gs = value;
            if (info.IsEmpty) _info.Remove(key);
            else _info[key] = info;
            SaveInfo();
        }
        return true;
    }

    /// <summary>Персонаж привязан к официальной оружейной: класс и GS берутся оттуда и вручную не меняются.</summary>
    public static bool IsLinked(CharacterInfo? info) => info?.Armory is { Error: null };

    /// <summary>GS персонажа приходит из официальной оружейной (привязан, данные найдены, на сервере GS берётся оттуда).</summary>
    public bool GsFromArmory(ulong guildId, CharacterInfo? info) => info?.Armory is { Error: null } && _prefs.Get(guildId).ArmoryGs != "none";

    /// <summary>Фракция и сервер персонажа (null — не указано).</summary>
    public void SetRealm(ulong guildId, ulong userId, string name, int? race, int? serverId, string? scope = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        lock (_lock)
        {
            var key = InfoKey(guildId, userId, name, scope);
            if (!_info.TryGetValue(key, out var info)) info = new CharacterInfo();
            info.Race = race;
            info.ServerId = serverId;
            if (info.IsEmpty) _info.Remove(key);
            else _info[key] = info;
            SaveInfo();
        }
    }

    /// <summary>Привязка к официальной оружейной (null — отвязать).</summary>
    public void SetArmory(ulong guildId, ulong userId, string name, ArmoryLink? link, string? scope = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        lock (_lock)
        {
            var key = InfoKey(guildId, userId, name, scope);
            if (!_info.TryGetValue(key, out var info)) info = new CharacterInfo();
            info.Armory = link;
            if (info.IsEmpty) _info.Remove(key);
            else _info[key] = info;
            SaveInfo();
        }
    }

    /// <summary>Все персонажи сервера (все проекты): для ростера и напоминаний.</summary>
    public IReadOnlyList<RosterCharacter> All(ulong guildId)
    {
        var prefix = $"{guildId}:";
        lock (_lock)
        {
            var result = new List<RosterCharacter>();
            foreach (var (key, names) in _data)
            {
                if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var rest = key[prefix.Length..];
                var at = rest.IndexOf('@');
                var scope = at < 0 ? null : rest[(at + 1)..];
                if (!ulong.TryParse(at < 0 ? rest : rest[..at], out var userId)) continue;
                foreach (var name in names)
                {
                    _info.TryGetValue(InfoKey(guildId, userId, name, scope), out var i);
                    result.Add(new RosterCharacter(userId, scope, name, i?.Copy()));
                }
            }
            return result;
        }
    }

    /// <summary>То же, но в проектах с билдами — строка на каждый билд (класс и GS — билда).</summary>
    public IReadOnlyList<RosterCharacter> AllPlays(ulong guildId, Func<string?, bool> hasBuilds) =>
        All(guildId).SelectMany(c => c.Info?.Builds is { Count: > 0 } builds && hasBuilds(c.Scope)
            ? builds.Select(b => c with { Info = c.Info.With(b) }) : [c]).ToList();

    public IReadOnlyList<string> Get(ulong guildId, ulong userId, string? scope = null)
    {
        lock (_lock)
            return _data.TryGetValue(Key(guildId, userId, scope), out var list) ? list.ToList() : [];
    }

    /// <summary>Добавляет персонажа или поднимает существующего в начало списка (последний использованный — первый).</summary>
    public void Add(ulong guildId, ulong userId, string name, string? scope = null)
    {
        name = name.Replace("`", "").Trim(); // обратные кавычки ломают блок кода с /invite
        if (name.Length == 0) return;
        if (name.Length > MaxNameLength) name = name[..MaxNameLength];

        lock (_lock)
        {
            var key = Key(guildId, userId, scope);
            if (!_data.TryGetValue(key, out var list))
                _data[key] = list = [];

            list.RemoveAll(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
            list.Insert(0, name);
            if (list.Count > MaxPerUser) list.RemoveRange(MaxPerUser, list.Count - MaxPerUser);
            Save();
        }
    }

    /// <summary>Переименовать персонажа (класс, заметка и GS переходят к новому имени). null — успех, иначе текст ошибки.</summary>
    public string? Rename(ulong guildId, ulong userId, string oldName, string newName, string? scope = null)
    {
        newName = newName.Replace("`", "").Trim();
        if (newName.Length == 0) return Tx.Get(guildId, "char.enterName");
        if (newName.Length > MaxNameLength) return Tx.Get(guildId, "char.nameTooLong", ("max", MaxNameLength));

        lock (_lock)
        {
            if (!_data.TryGetValue(Key(guildId, userId, scope), out var list)) return Tx.Get(guildId, "char.notFound");
            var index = list.FindIndex(n => n.Equals(oldName, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return Tx.Get(guildId, "char.notFound");
            if (list.Where((_, i) => i != index).Any(n => n.Equals(newName, StringComparison.OrdinalIgnoreCase)))
                return Tx.Get(guildId, "char.duplicate");

            var oldKey = InfoKey(guildId, userId, list[index], scope);
            var newKey = InfoKey(guildId, userId, newName, scope);
            list[index] = newName;
            Save();
            if (oldKey != newKey && _info.Remove(oldKey, out var info))
            {
                _info[newKey] = info;
                SaveInfo();
            }
            return null;
        }
    }

    public bool Remove(ulong guildId, ulong userId, string name, string? scope = null)
    {
        lock (_lock)
        {
            if (!_data.TryGetValue(Key(guildId, userId, scope), out var list)) return false;
            var removed = list.RemoveAll(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed)
            {
                Save();
                if (_info.Remove(InfoKey(guildId, userId, name, scope))) SaveInfo();
            }
            return removed;
        }
    }

    /// <summary>
    /// Импорт персонажа (перенос с другого инстанса): добавляет в конец списка, профиль — если его нет
    /// (или поверх, когда overwrite). Возвращает "added", "updated", "skipped" или "full".
    /// </summary>
    public string Import(ulong guildId, ulong userId, string? scope, string name, CharacterInfo? info, bool overwrite)
    {
        name = name.Replace("`", "").Trim();
        if (name.Length == 0) return "skipped";
        if (name.Length > MaxNameLength) name = name[..MaxNameLength];
        lock (_lock)
        {
            var key = Key(guildId, userId, scope);
            if (!_data.TryGetValue(key, out var list)) _data[key] = list = [];
            var exists = list.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (!exists)
            {
                if (list.Count >= MaxPerUser) return "full";
                list.Add(name);
                Save();
            }
            var infoKey = InfoKey(guildId, userId, name, scope);
            var hasInfo = _info.TryGetValue(infoKey, out var old);
            if (info is { IsEmpty: false } && (!hasInfo || overwrite))
            {
                var copy = info.Copy();
                // Скриншотов в файле нет: свои остаются у персонажа и у билдов с той же парой и названием
                copy.Shots = old?.Shots;
                copy.Builds = copy.Builds?.Select(b => old?.Builds?.Find(o => o.SamePair(b) && string.Equals(o.Name, b.Name, StringComparison.OrdinalIgnoreCase)) is { } same
                    ? b with { Shots = same.Shots } : b).ToList();
                _info[infoKey] = copy;
                SaveInfo();
                return exists ? "updated" : "added";
            }
            return exists ? "skipped" : "added";
        }
    }

    private void SaveInfo()
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(_infoPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        DataFiles.Save(_infoPath, JsonSerializer.Serialize(_info, JsonOptions));
    }

    private void Save()
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(_path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        DataFiles.Save(_path, JsonSerializer.Serialize(_data, JsonOptions));
    }
}
