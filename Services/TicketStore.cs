using System.Text.Json;
using LfgBot.Models;
using Microsoft.Extensions.Configuration;

namespace LfgBot.Services;

/// <summary>Проекты и открытые тикеты, хранятся в JSON — переживают перезапуск бота.</summary>
public sealed class TicketStore
{
    public const int MaxProjects = 25; // лимит пунктов в выпадающем списке

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly object _lock = new();
    private readonly string _path;
    private readonly TicketData _data;

    public TicketStore(IConfiguration config)
    {
        _path = config["Storage:TicketsPath"] ?? "data/tickets.json";
        _data = DataFiles.Load<TicketData>(_path) ?? new();
        // Основной проект для подпроектов — в названиях каналов и сообщении тикета («Where Winds Meet · PoV»)
        TicketRenderer.Parent = key =>
        {
            lock (_lock)
                return _data.Projects.Values.SelectMany(l => l).FirstOrDefault(p => p.Key == key) is { } p ? (p.Name, p.Abbreviation) : null;
        };
    }

    /// <summary>Основной проект подпроекта (или null).</summary>
    public TicketProject? ParentOf(ulong guildId, TicketProject project) =>
        project.ParentKey is { } k ? FindProject(guildId, k) : null;

    // ---------- Проекты ----------

    public IReadOnlyList<TicketProject> GetProjects(ulong guildId)
    {
        lock (_lock)
            return _data.Projects.TryGetValue(guildId, out var list) ? list.ToList() : [];
    }

    public TicketProject? FindProject(ulong guildId, string key)
    {
        lock (_lock)
            return _data.Projects.TryGetValue(guildId, out var list) ? list.Find(p => p.Key == key) : null;
    }

    public string? AddProject(ulong guildId, string name, ulong? memberRoleId, string? groupProjectKey = null, string? parentKey = null)
    {
        lock (_lock)
        {
            if (!_data.Projects.TryGetValue(guildId, out var list))
                _data.Projects[guildId] = list = [];

            if (list.Count >= MaxProjects) return $"Limit of {MaxProjects} projects reached.";
            if (list.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return $"Project \"{name}\" already exists.";

            list.Add(new TicketProject { Name = name, MemberRoleIds = memberRoleId is { } mr ? [mr] : [], GroupProjectKey = groupProjectKey, ParentKey = parentKey });
            Save();
            return null;
        }
    }

    public TicketProject? RemoveProject(ulong guildId, string key)
    {
        lock (_lock)
        {
            if (!_data.Projects.TryGetValue(guildId, out var list)) return null;
            var project = list.Find(p => p.Key == key);
            if (project is null) return null;
            list.Remove(project);
            // Подпроекты удалённого проекта становятся обычными (появятся в основной панели)
            foreach (var child in list.Where(p => p.ParentKey == key)) child.ParentKey = null;
            Save();
            return project;
        }
    }

    public TicketProject? UpdateProject(ulong guildId, string key, Action<TicketProject> update)
    {
        lock (_lock)
        {
            if (!_data.Projects.TryGetValue(guildId, out var list)) return null;
            var project = list.Find(p => p.Key == key);
            if (project is null) return null;
            update(project);
            Save();
            return project;
        }
    }

    // ---------- Тикеты ----------

    /// <summary>Активные тикеты сервера (без неактивных).</summary>
    public IReadOnlyList<Ticket> GetTickets(ulong guildId)
    {
        lock (_lock)
            return _data.Tickets.Where(t => t.GuildId == guildId && t.InactiveAt is null).ToList();
    }

    /// <summary>Все тикеты сервера, у которых есть каналы: активные и неактивные.</summary>
    public IReadOnlyList<Ticket> GetAllTickets(ulong guildId)
    {
        lock (_lock)
            return _data.Tickets.Where(t => t.GuildId == guildId).ToList();
    }

    public Ticket? FindTicket(string id)
    {
        lock (_lock)
            return _data.Tickets.Find(t => t.Id == id);
    }

    /// <summary>Активный тикет человека в этой тикет-системе — он может быть только один, какая бы кнопка ни была нажата.</summary>
    public Ticket? FindOpenTicket(ulong guildId, ulong userId, string projectKey)
    {
        lock (_lock)
            return _data.Tickets.Find(t => t.GuildId == guildId && t.UserId == userId && t.ProjectKey == projectKey && t.InactiveAt is null);
    }

    /// <summary>Неактивный тикет этого человека с той же кнопкой — вернётся при новом открытии (последний, если их несколько).</summary>
    public Ticket? FindInactiveTicket(ulong guildId, ulong userId, string projectKey, string? recipientId = null)
    {
        lock (_lock)
            return _data.Tickets.Where(t => t.GuildId == guildId && t.UserId == userId && t.ProjectKey == projectKey && t.Recipient?.Id == recipientId &&
                t.InactiveAt is not null).MaxBy(t => t.InactiveAt);
    }

    public void AddTicket(Ticket ticket)
    {
        lock (_lock)
        {
            _data.Tickets.Add(ticket);
            Save();
        }
    }

    public void RemoveTicket(string id)
    {
        lock (_lock)
        {
            if (_data.Tickets.RemoveAll(t => t.Id == id) > 0) Save();
        }
    }

    public Ticket? UpdateTicket(string id, Action<Ticket> update)
    {
        lock (_lock)
        {
            var ticket = _data.Tickets.Find(t => t.Id == id);
            if (ticket is null) return null;
            update(ticket);
            Save();
            return ticket;
        }
    }

    private void Save()
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(_path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        DataFiles.Save(_path, JsonSerializer.Serialize(_data, JsonOptions));
    }
}
