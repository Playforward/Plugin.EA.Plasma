using System.Text.Json;
using Plugin.EA.DirtySdk.Accounts;

namespace Plugin.EA.Plasma.Accounts;

/// <summary>One player of one game. No password is ever asked for or kept: the console signs in with a ticket.</summary>
public sealed class PlasmaAccount
{
    public long AccountId { get; set; }
    /// <summary>The online id.</summary>
    public string Name { get; set; } = "";
    public string TitleId { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public int SignIns { get; set; }
    public List<PlasmaPersona> Personas { get; set; } = [];
    /// <summary>The game's own names for its stats, and their values.</summary>
    public Dictionary<string, double> Stats { get; set; } = [];
}

public sealed class PlasmaPersona
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>How an update changes the value kept so far. The numbers are the wire's.</summary>
public enum StatUpdateType { Set = 0, Highest = 1, Lowest = 2, Add = 3, Subtract = 4 }

public readonly record struct StatUpdate(string Key, StatUpdateType Type, double Value);

/// <summary>
/// The players of the Plasma games with their personas and stats, in <c>&lt;DataDir&gt;/accounts.json</c>. Read once, when the server starts. A
/// change is written from a timer a moment later, so whoever makes one never waits for the disk; <see cref="Flush"/>
/// and <see cref="Dispose"/> write what is left at once.
/// </summary>
public sealed class PlasmaAccountStore : IDisposable
{
    public const string FileName = "accounts.json";
    private static readonly TimeSpan WriteAfter = TimeSpan.FromSeconds(1), RetryAfter = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly Lock _lock = new(), _writing = new();
    private readonly List<PlasmaAccount> _accounts = [];
    private readonly string? _path;
    private readonly Timer _writer;
    private bool _changed;

    /// <summary>Without a folder nothing is kept past the end of the process.</summary>
    public PlasmaAccountStore(string? dataDir)
    {
        _writer = new Timer(_ => Flush());
        if (string.IsNullOrEmpty(dataDir))
            return;
        _path = Path.Combine(dataDir, FileName);
        try
        {
            if (File.Exists(_path))
                _accounts.AddRange((JsonSerializer.Deserialize<List<PlasmaAccount?>>(File.ReadAllText(_path)) ?? []).OfType<PlasmaAccount>());
        }
        catch (JsonException exception)
        {
            // Not written over: someone may still get the accounts out of it.
            string aside = $"{_path}.unreadable-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
            File.Move(_path, aside, overwrite: true);
            Log.Error(exception, "[ea/plasma] {Path} is not a readable account list; it is now {Aside}, and a new one is started", _path, aside);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Error(exception, "[ea/plasma] {Path} cannot be read; accounts are not kept until the next start", _path);
            _path = null;
        }
    }

    public int Count { get { lock (_lock) return _accounts.Count; } }

    /// <summary>
    /// The account of a player who signs in, made the first time, as the EA base plugin's sessions want it. Its ids stay
    /// the same across restarts, so a game that remembers them finds the same player.
    /// </summary>
    public EaAccount SignIn(string titleId, string name, string origin)
    {
        lock (_lock)
        {
            DateTime now = DateTime.UtcNow;
            PlasmaAccount? account = _accounts.FirstOrDefault(a => a.TitleId == titleId && string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
            if (account is null)
                _accounts.Add(account = new()
                {
                    AccountId = _accounts.Select(a => a.AccountId).DefaultIfEmpty(FirstAccountId).Max() + 1,
                    Name = name, TitleId = titleId, CreatedUtc = now,
                });
            if (account.Personas.Count == 0)        // the online id doubles as the persona
                account.Personas.Add(new() { Id = _accounts.SelectMany(a => a.Personas).Select(p => p.Id).DefaultIfEmpty(FirstPersonaId).Max() + 1, Name = name });
            account.SignIns++;
            account.LastSeenUtc = now;
            Changed();
            EaAccount signedIn = new() { Id = account.AccountId, Name = account.Name, Origin = origin };
            signedIn.Personas.AddRange(account.Personas.Select(p => new EaPersona { Id = p.Id, Name = p.Name }));
            return signedIn;
        }
    }

    /// <summary>The player was here just now.</summary>
    public void Seen(long accountId)
    {
        lock (_lock)
            if (_accounts.Find(a => a.AccountId == accountId) is { } account)
            {
                account.LastSeenUtc = DateTime.UtcNow;
                Changed();
            }
    }

    /// <summary>The account with this id, or the one that has a persona with it. A copy.</summary>
    public PlasmaAccount? Find(string titleId, long id)
    {
        lock (_lock)
            return _accounts.Find(a => a.TitleId == titleId && (a.AccountId == id || a.Personas.Any(p => p.Id == id))) is not { } a ? null : new()
            {
                AccountId = a.AccountId, Name = a.Name, TitleId = a.TitleId, CreatedUtc = a.CreatedUtc, LastSeenUtc = a.LastSeenUtc, SignIns = a.SignIns,
                Personas = [.. a.Personas.Select(p => new PlasmaPersona { Id = p.Id, Name = p.Name })], Stats = new(a.Stats),
            };
    }

    /// <summary>A stat that was never written counts as 0. Returns how many were taken.</summary>
    public int UpdateStats(long accountId, IEnumerable<StatUpdate> updates)
    {
        lock (_lock)
        {
            if (_accounts.Find(a => a.AccountId == accountId) is not { } account)
                return 0;
            int taken = 0;
            foreach ((string key, StatUpdateType type, double value) in updates)
            {
                bool known = account.Stats.TryGetValue(key, out double old);
                double next = type switch
                {
                    StatUpdateType.Highest => Math.Max(old, value),
                    StatUpdateType.Lowest => Math.Min(old, value),
                    StatUpdateType.Add => old + value,
                    StatUpdateType.Subtract => old - value,
                    _ => value,
                };
                // A client can send anything; JSON has no infinity, and the file has to stay of a sane size.
                if (key.Length is 0 or > MaxStatKey || !double.IsFinite(next) || (!known && account.Stats.Count >= MaxStats))
                    continue;
                account.Stats[key] = next;
                taken++;
            }
            account.LastSeenUtc = DateTime.UtcNow;
            Changed();
            return taken;
        }
    }

    private const long FirstAccountId = 1_000_000, FirstPersonaId = 2_000_000;
    public const int MaxStats = 5000, MaxStatKey = 63;

    /// <summary>Writes what changed. The file is whole at any moment: the new one takes the old one's place.</summary>
    public void Flush()
    {
        if (_path is null)
            return;
        lock (_writing)
        {
            byte[] json;
            lock (_lock)
            {
                if (!_changed)
                    return;
                _changed = false;
                json = JsonSerializer.SerializeToUtf8Bytes(_accounts, Json);
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllBytes(_path + ".tmp", json);
                File.Move(_path + ".tmp", _path, overwrite: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Log.Error(exception, "[ea/plasma] {Path} could not be written; trying again in {Seconds} s", _path, RetryAfter.TotalSeconds);
                lock (_lock)
                    Changed(RetryAfter);
            }
        }
    }

    public void Dispose()
    {
        _writer.Dispose();
        Flush();
    }

    /// <summary>Inside the lock. Changes that follow before the write go along with it.</summary>
    private void Changed(TimeSpan? after = null)
    {
        if (_changed)
            return;
        _changed = true;
        try { _writer.Change(after ?? WriteAfter, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }     // the server is stopping
    }
}
