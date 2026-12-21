using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using RestDeck.Models;

namespace RestDeck.Services;

public sealed record RepoConfig(string Id, string Type, string Uri, string Password, string AccessKeyId = "", string SecretAccessKey = "", string SshKeyPath = "");

/// <param name="Repos">Target repo ids, in the config's repo order; a run backs up to each of them as its own job.</param>
public sealed record PlanConfig(string Id, string Name, IReadOnlyList<string> Repos, IReadOnlyList<string> Paths, IReadOnlyList<string> Excludes, string Cron, Retention Retention, IReadOnlyList<string> Tags)
{
    /// <summary>The single <c>repo</c> of configs written before plans had several; read once by <see cref="FileConfigStore.LoadConfig"/>, never written.</summary>
    [JsonPropertyName("repo"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyRepo { get; init; }
}

public sealed record AppConfig(string Host, string? ResticPath, IReadOnlyList<RepoConfig> Repos, IReadOnlyList<PlanConfig> Plans, IReadOnlyList<string> GlobalExcludes)
{
    public static AppConfig Empty(string host) => new(host, null, [], [], []);
}

public interface IConfigStore
{
    (AppConfig Config, string? Warning) LoadConfig();
    void SaveConfig(AppConfig config);
    IReadOnlyList<TaskRecord> LoadTasks();
    void SaveTasks(IReadOnlyList<TaskRecord> newestFirst);
    string ExcludeFilePath(string planName);
    string WriteExcludeFile(string planName, IReadOnlyList<string> rules);
}

static class ExcludeSlug
{
    // Plan names may contain path separators; the exclude file must stay directly under excludes/.
    public static string For(string planName) =>
        ResticCli.PlanSlug(planName).Replace('/', '-').Replace('\\', '-');
}

public sealed class FileConfigStore(string dir) : IConfigStore
{
    public const int MaxTasks = 200;
    public const int MaxLogLines = 2000;

    const UnixFileMode DirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    const UnixFileMode FileBits = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    string ConfigPath => Path.Combine(dir, "config.json");
    string TasksPath => Path.Combine(dir, "tasks.json");

    public static string DefaultDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "restdeck");

    public (AppConfig Config, string? Warning) LoadConfig()
    {
        string host = Dns.GetHostName();
        if (!File.Exists(ConfigPath))
        {
            // Pin the host now: hostnames drift with the network and restic snapshots are keyed by host.
            var fresh = AppConfig.Empty(host) with { GlobalExcludes = DefaultExcludes.Lines };
            SaveConfig(fresh);
            return (fresh, null);
        }
        try
        {
            var c = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath), Json)
                    ?? throw new JsonException("config is null");
            // A hand-edited file may leave out or null any field: strings become "", null list items are dropped.
            return (c with
            {
                Host = string.IsNullOrEmpty(c.Host) ? host : c.Host,
                Repos = (c.Repos ?? []).OfType<RepoConfig>().Select(r => r with
                {
                    Id = r.Id ?? "",
                    Type = r.Type ?? "",
                    Uri = r.Uri ?? "",
                    Password = r.Password ?? "",
                    AccessKeyId = r.AccessKeyId ?? "",
                    SecretAccessKey = r.SecretAccessKey ?? "",
                    SshKeyPath = r.SshKeyPath ?? "",
                }).ToList(),
                Plans = (c.Plans ?? []).OfType<PlanConfig>().Select(p => p with
                {
                    Id = p.Id ?? "",
                    Name = p.Name ?? "",
                    Repos = Items(p.Repos).Where(r => r.Length > 0).Distinct().ToList() is { Count: > 0 } repos ? repos
                        : string.IsNullOrEmpty(p.LegacyRepo) ? [] : [p.LegacyRepo],
                    LegacyRepo = null,
                    Cron = p.Cron ?? "",
                    Paths = Items(p.Paths),
                    Excludes = Items(p.Excludes),
                    Tags = Items(p.Tags),
                    Retention = p.Retention ?? new Retention(0, 0, 0, 0),
                }).ToList(),
                GlobalExcludes = Items(c.GlobalExcludes),
            }, null);
        }
        catch (JsonException)
        {
            return (AppConfig.Empty(host), MoveAside(ConfigPath));
        }
    }

    static List<string> Items(IReadOnlyList<string>? list) => (list ?? []).OfType<string>().ToList();

    public void SaveConfig(AppConfig config) => WriteAtomic(ConfigPath, JsonSerializer.Serialize(config, Json));

    public IReadOnlyList<TaskRecord> LoadTasks()
    {
        if (!File.Exists(TasksPath)) return [];
        try
        {
            var tasks = JsonSerializer.Deserialize<List<TaskRecord>>(File.ReadAllText(TasksPath), Json)
                        ?? throw new JsonException("tasks is null");
            return tasks.OfType<TaskRecord>().Select(t => t with
            {
                Id = t.Id ?? "",
                Type = t.Type ?? "",
                Plan = t.Plan ?? "",
                Repo = t.Repo ?? "",
                Time = t.Time ?? "",
                Duration = t.Duration ?? "",
                DataAdded = t.DataAdded ?? "",
                Command = t.Command ?? "",
                Logs = t.Logs ?? "",
                Stats = t.Stats is { } stats
                    ? stats with { DataAdded = stats.DataAdded ?? "", Processed = stats.Processed ?? "" }
                    : new TaskStats(0, 0, 0, 0, "", ""),
            }).ToList();
        }
        catch (JsonException)
        {
            MoveAside(TasksPath);
            return [];
        }
    }

    public void SaveTasks(IReadOnlyList<TaskRecord> newestFirst)
    {
        var capped = newestFirst.Take(MaxTasks).Select(t =>
        {
            string[] lines = t.Logs.Split('\n');
            return lines.Length > MaxLogLines ? t with { Logs = string.Join('\n', lines[^MaxLogLines..]) } : t;
        }).ToList();
        WriteAtomic(TasksPath, JsonSerializer.Serialize(capped, Json));
    }

    public string ExcludeFilePath(string planName) => Path.Combine(dir, "excludes", ExcludeSlug.For(planName) + ".exclude");

    public string WriteExcludeFile(string planName, IReadOnlyList<string> rules)
    {
        string path = ExcludeFilePath(planName);
        WriteAtomic(path, string.Concat(rules.Select(r => r + "\n")));
        return path;
    }

    public IDisposable? TryAcquireInstanceLock()
    {
        EnsureDir(dir);
        try
        {
            return new FileStream(Path.Combine(dir, "instance.lock"), System.IO.FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    static void EnsureDir(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }
        Directory.CreateDirectory(path, DirMode);
        File.SetUnixFileMode(path, DirMode); // CreateDirectory's mode is umask-filtered and ignored for existing dirs
    }

    void WriteAtomic(string path, string content)
    {
        EnsureDir(dir);
        EnsureDir(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        var options = new FileStreamOptions { Mode = System.IO.FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = FileBits;
        using (var fs = new FileStream(tmp, options))
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, FileBits); // Create over a stale tmp keeps its old mode
            using var w = new StreamWriter(fs);
            w.Write(content);
        }
        File.Move(tmp, path, overwrite: true);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, FileBits);
    }

    static string MoveAside(string path)
    {
        string dest = $"{path}.broken-{DateTime.Now:yyyyMMdd-HHmmss-fff}";
        File.Move(path, dest);
        return $"{Path.GetFileName(path)} could not be parsed; moved to {dest}";
    }
}

public sealed class MemoryConfigStore(AppConfig? config = null, IReadOnlyList<TaskRecord>? tasks = null) : IConfigStore
{
    public AppConfig Config { get; private set; } = config ?? AppConfig.Empty("test-host");
    public IReadOnlyList<TaskRecord> Tasks { get; private set; } = tasks ?? [];
    public Dictionary<string, string> ExcludeFiles { get; } = [];

    public (AppConfig Config, string? Warning) LoadConfig() => (Config, null);
    public void SaveConfig(AppConfig config) => Config = config;
    public IReadOnlyList<TaskRecord> LoadTasks() => Tasks;
    public void SaveTasks(IReadOnlyList<TaskRecord> newestFirst) => Tasks = newestFirst;
    public string ExcludeFilePath(string planName) => $"/mem/excludes/{ExcludeSlug.For(planName)}.exclude";

    public string WriteExcludeFile(string planName, IReadOnlyList<string> rules)
    {
        string path = ExcludeFilePath(planName);
        ExcludeFiles[path] = string.Concat(rules.Select(r => r + "\n"));
        return path;
    }
}
