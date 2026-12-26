using System.Text.Json;
using System.Text.Json.Serialization;
using Matddns.Models;

namespace Matddns.Services;

public class ConfigService
{
    private readonly PathOptions _paths;
    private readonly AuthService _auth;
    private readonly object _lock = new();
    private AppConfig _config = new();
    private bool _saveBlocked; // config.json exists but is unreadable and couldn't be backed up — don't clobber it
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new TolerantEnumConverterFactory() }
    };

    public ConfigService(PathOptions paths, AuthService auth)
    {
        _paths = paths;
        _auth = auth;
    }

    /// <summary>config.json exists but could not be read nor backed up: Matddns runs on an empty config and saves nothing (platform health: down).</summary>
    public bool SaveBlocked
    {
        get { lock (_lock) return _saveBlocked; }
    }

    public AppConfig Current
    {
        get { lock (_lock) return CloneFrom(_config); }
    }

    /// <summary>Latest config schema version. Bump this and append a step to <see cref="Migrations"/> when the data shape changes.</summary>
    public const int CurrentSchemaVersion = 3;

    /// <summary>
    /// How long a change of the runtime state alone (when a source was last asked, when a rule last ran) may stay unsaved. Such a change is kept in memory
    /// and written with the next real change or after this time, so a quiet install does not rewrite config.json with every poll.
    /// </summary>
    public static readonly TimeSpan StateSaveInterval = TimeSpan.FromMinutes(10);

    private DateTime _lastSave = DateTime.MinValue;
    private bool _stateDirty;

    public void EnsureLoaded()
    {
        lock (_lock)
        {
            var loaded = false;
            if (File.Exists(_paths.ConfigFile))
            {
                try
                {
                    var json = File.ReadAllText(_paths.ConfigFile);
                    var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts);
                    if (cfg != null) { _config = cfg; loaded = true; }
                }
                catch (Exception ex)
                {
                    // The file exists but couldn't be read/parsed. NEVER overwrite it blindly with defaults —
                    // that would destroy the user's data. Preserve a copy first; only self-heal if that worked.
                    _config = new AppConfig();
                    if (TryPreserveCorruptConfig(out var backup))
                    {
                        Console.Error.WriteLine($"[Matddns] config.json is unreadable ({ex.Message}). " +
                            $"Preserved the original as '{Path.GetFileName(backup)}'; starting with a fresh config.");
                    }
                    else
                    {
                        // couldn't even back it up (e.g. transient I/O) — refuse to overwrite; run until fixed
                        _saveBlocked = true;
                        _config.SchemaVersion = CurrentSchemaVersion;
                        Console.Error.WriteLine($"[Matddns] config.json is unreadable ({ex.Message}) and could not be " +
                            "backed up. Refusing to overwrite it - no changes are saved until the file is fixed or removed.");
                        return;
                    }
                }
            }

            // A brand-new config is born at the current schema (nothing to migrate). An existing config
            // written before schema versioning deserializes to SchemaVersion 0 and is migrated up.
            if (!loaded) _config.SchemaVersion = CurrentSchemaVersion;

            _config.PendingDeletes ??= new();
            var changed = RunMigrations(_config);
            // a hand-edited file may carry null for a whole section: the rest of the app relies on them
            _config.Settings ??= new AppSettings();
            _config.Settings.RegionBlock ??= new RegionBlockSettings();
            _config.Settings.RegionBlock.Countries ??= new();
            _config.Settings.Notifications ??= new NotificationSettings();
            _config.Settings.Notifications.Mail ??= new MailSettings();
            _config.Settings.Notifications.Webhook ??= new WebhookSettings();

            // migrate the legacy single Auth account into the Users list
            if (_config.Users.Count == 0 && !string.IsNullOrEmpty(_config.Auth.PasswordHash))
            {
                _config.Users.Add(new UserAccount
                {
                    Username = string.IsNullOrWhiteSpace(_config.Auth.Username) ? "admin" : _config.Auth.Username,
                    PasswordHash = _config.Auth.PasswordHash
                });
                changed = true;
            }

            // seed the initial admin account if there are no users at all: username "admin", password from
            // MATDDNS_ADMIN_PASSWORD or "admin" by default. Change it after the first login (login is rate-limited).
            if (_config.Users.Count == 0)
            {
                var envPw = Environment.GetEnvironmentVariable("MATDDNS_ADMIN_PASSWORD");
                var pw = string.IsNullOrEmpty(envPw) ? AuthService.DefaultPassword : envPw;
                _config.Users.Add(new UserAccount { Username = "admin", PasswordHash = _auth.Hash(pw) });
                changed = true;
            }

            if (changed) SaveInternal();
        }
    }

    // Migrations[i] upgrades a config from schema version i to i+1. Append-only — never reorder or remove.
    private static readonly Action<AppConfig>[] Migrations =
    {
        MigrateV0ToV1,
        MigrateV1ToV2,
        MigrateV2ToV3,
    };

    /// <summary>
    /// Applies every schema migration between the config's stored version and <see cref="CurrentSchemaVersion"/>,
    /// in order, then stamps the new version. Returns true if anything was applied.
    /// </summary>
    private static bool RunMigrations(AppConfig cfg)
    {
        if (cfg.SchemaVersion < 0) cfg.SchemaVersion = 0;
        if (cfg.SchemaVersion >= CurrentSchemaVersion) return false; // already current (or newer, e.g. after a downgrade)
        for (var from = cfg.SchemaVersion; from < CurrentSchemaVersion; from++)
            Migrations[from](cfg);
        cfg.SchemaVersion = CurrentSchemaVersion;
        return true;
    }

    /// <summary>v0 → v1: pre-versioning data fixes (FQDN/zone split, push interval reset, independent rule triggers).</summary>
    private static void MigrateV0ToV1(AppConfig cfg)
    {
        foreach (var g in cfg.Domains)
            foreach (var e in g.Entries)
            {
                // the subdomain used to live in the RecordName override while Hostname held only the zone
                if (string.IsNullOrWhiteSpace(e.Domain)
                    && !string.IsNullOrWhiteSpace(e.RecordName)
                    && e.RecordName is not ("@" or "*")
                    && !string.IsNullOrWhiteSpace(e.Hostname)
                    && !e.Hostname.Equals(e.RecordName, StringComparison.OrdinalIgnoreCase)
                    && !e.Hostname.StartsWith(e.RecordName + ".", StringComparison.OrdinalIgnoreCase))
                {
                    e.Domain = e.Hostname;
                    e.Hostname = $"{e.RecordName}.{e.Hostname}";
                }
            }

        // Push sources are push-driven (never polled): a leftover interval is meaningless
        foreach (var s in cfg.Sources)
            if (s.Kind == SourceKind.Push) s.IntervalSeconds = 0;

        // legacy single trigger -> independent OnChange/Interval; an old "Interval" rule wasn't change-driven
        foreach (var r in cfg.Rules)
            if (r.Trigger == RuleTrigger.Interval) { r.OnChange = false; r.Trigger = RuleTrigger.OnChange; }
    }

    /// <summary>v1 → v2: single Validation enum -> independent ValidatePing / ValidateTcp checkboxes.</summary>
    private static void MigrateV1ToV2(AppConfig cfg)
    {
        foreach (var r in cfg.Rules)
        {
            if (r.Validation == RuleValidation.Ping) r.ValidatePing = true;
            else if (r.Validation == RuleValidation.TcpPort) r.ValidateTcp = true;
            r.Validation = RuleValidation.None; // neutralize so this only applies once
        }
    }

    /// <summary>
    /// v2 → v3: the switches of the log, the live log and the history of IP changes (on: what an install did before), the region block (off), and the real name of a wildcard record.
    /// Written out, so a file that was saved by v3 says what it does; settings that are missing or null are made whole.
    /// </summary>
    private static void MigrateV2ToV3(AppConfig cfg)
    {
        // A wildcard record ("*") added on the domain page was stored under the name of its zone, so Cloudflare (which is given the full name) wrote the
        // apex record instead: it gets its real name. The other providers work by zone and record name and are not affected.
        foreach (var e in (cfg.Domains ?? []).SelectMany(g => g.Entries ?? []))
            if (e.RecordName == "*" && !string.IsNullOrWhiteSpace(e.Domain) && string.Equals(e.Hostname, e.Domain, StringComparison.OrdinalIgnoreCase))
                e.Hostname = "*." + e.Domain;

        cfg.Settings ??= new AppSettings();
        cfg.Settings.LogEnabled = true;
        cfg.Settings.LiveLogEnabled = true;
        cfg.Settings.HistoryEnabled = true;
        cfg.Settings.RegionBlock = new RegionBlockSettings();
    }

    /// <summary>
    /// Raised after a change that matters was made (a page or the API saved something, a source got a new address, a rule a new result); not for a time
    /// stamp alone. The live feed tells the open dashboards. Raised outside the lock: a handler may read the configuration.
    /// </summary>
    public event Action? Changed;

    public void Mutate(Action<AppConfig> mutator)
    {
        lock (_lock)
        {
            var owned = OwnedRecords.Of(_config);
            var targets = RuleTargets.Of(_config);
            mutator(_config);
            OwnedRecords.TrackLeft(owned, _config);
            RuleTargets.ResetChanged(targets, _config); // a rule whose record or account changed writes again
            SaveInternal();
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// A change of the runtime state (the addresses of the sources, the results of the rules) by the updater or the DynDNS receiver. <paramref name="change"/>
    /// answers whether something that matters changed (an address, an error, a result); then the file is written now, otherwise (only a time stamp) at the
    /// latest after <see cref="StateSaveInterval"/>, with the next change or at <see cref="Flush"/>.
    /// </summary>
    public void MutateState(Func<AppConfig, bool> change)
    {
        bool matters;
        lock (_lock)
        {
            matters = change(_config);
            if (matters || DateTime.UtcNow - _lastSave >= StateSaveInterval) SaveInternal();
            else _stateDirty = true;
        }
        if (matters) Changed?.Invoke();
    }

    /// <summary>Writes a runtime state that is still only in memory (at shutdown, and by the updater when it is due).</summary>
    public void Flush(bool onlyWhenDue = false)
    {
        lock (_lock)
        {
            if (_stateDirty && (!onlyWhenDue || DateTime.UtcNow - _lastSave >= StateSaveInterval)) SaveInternal();
        }
    }

    /// <summary>True while a change of the runtime state is only in memory (for the tests).</summary>
    internal bool HasUnsavedState
    {
        get { lock (_lock) return _stateDirty; }
    }

    /// <summary>
    /// Like <see cref="Mutate"/>, but all-or-nothing and with a result: if the function throws (e.g. a validation
    /// error found after part of the change was applied) the in-memory config is restored and nothing is saved.
    /// Used by the management API, where one request can touch several objects.
    /// </summary>
    public T Transact<T>(Func<AppConfig, T> change)
    {
        T result;
        lock (_lock)
        {
            var snapshot = CloneFrom(_config);
            try
            {
                var owned = OwnedRecords.Of(_config);
                var targets = RuleTargets.Of(_config);
                result = change(_config);
                OwnedRecords.TrackLeft(owned, _config);
                RuleTargets.ResetChanged(targets, _config);
                SaveInternal();
            }
            catch
            {
                _config = snapshot;
                throw;
            }
        }
        Changed?.Invoke();
        return result;
    }

    /// <summary>
    /// The configuration as a backup: sources, domain groups, rules and settings with their credentials, in the format of config.json.
    /// The accounts (password hashes) are left out; an import keeps the accounts of the instance it goes into.
    /// </summary>
    public string ExportJson()
    {
        lock (_lock)
        {
            var copy = CloneFrom(_config);
            copy.Users = new();
            copy.Auth = new AuthSection { PasswordHash = "" };
            copy.PendingDeletes = new(); // work of this instance, not configuration
            return JsonSerializer.Serialize(copy, JsonOpts);
        }
    }

    /// <summary>The counts of an import.</summary>
    public sealed record ImportResult(int Sources, int Domains, int Rules);

    /// <summary>
    /// Replaces sources, domain groups, rules and settings with those of <paramref name="json"/> (an <see cref="ExportJson"/> or a config.json);
    /// the accounts stay. An older schema is migrated; the state of the last runs is dropped, so every rule is evaluated again.
    /// Throws <see cref="FormatException"/> when the text is not such a file; then nothing changes.
    /// </summary>
    public ImportResult Import(string json)
    {
        AppConfig? incoming;
        try { incoming = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts); }
        catch (JsonException ex) { throw new FormatException($"Not a Matddns configuration: {ex.Message}"); }
        if (incoming == null || incoming.SchemaVersion > CurrentSchemaVersion)
            throw new FormatException(incoming == null ? "The file is empty." : "The file comes from a newer Matddns; update this one first.");
        if ((incoming.Sources?.Count ?? 0) + (incoming.Domains?.Count ?? 0) + (incoming.Rules?.Count ?? 0) == 0 && !json.Contains("\"sources\"", StringComparison.Ordinal))
            throw new FormatException("Not a Matddns configuration: it has no sources, domains or rules.");

        RunMigrations(incoming);
        incoming.Settings ??= new AppSettings();
        incoming.Settings.RegionBlock ??= new RegionBlockSettings();
        incoming.Settings.RegionBlock.Countries ??= new();
        incoming.Settings.Notifications ??= new NotificationSettings();
        incoming.Settings.Notifications.Mail ??= new MailSettings();
        incoming.Settings.Notifications.Webhook ??= new WebhookSettings();
        incoming.Sources ??= new();
        incoming.Domains ??= new();
        incoming.Rules ??= new();
        foreach (var r in incoming.Rules)
        {
            r.LastRun = null;
            r.LastResult = null;
            r.LastError = null;
            r.LastSourceSignature = null;
            r.FailCount = 0;
        }
        foreach (var e in incoming.Sources.SelectMany(s => s.Entries)) e.LastChecked = null;

        lock (_lock)
        {
            var owned = OwnedRecords.Of(_config);
            _config.Sources = incoming.Sources;
            _config.Domains = incoming.Domains;
            _config.Rules = incoming.Rules;
            _config.Settings = incoming.Settings;
            OwnedRecords.TrackLeft(owned, _config); // a record Matddns created whose entry is not in the import is deleted at the provider
            SaveInternal();
        }
        Changed?.Invoke();
        return new ImportResult(incoming.Sources.Count, incoming.Domains.Count, incoming.Rules.Count);
    }

    public T Read<T>(Func<AppConfig, T> reader)
    {
        lock (_lock) return reader(_config);
    }

    private void SaveInternal()
    {
        if (_saveBlocked) return; // an unreadable config.json we couldn't back up — never clobber it
        _stateDirty = false;
        _lastSave = DateTime.UtcNow;
        var json = JsonSerializer.Serialize(_config, JsonOpts);
        var tmp = _paths.ConfigFile + ".tmp";
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true); // fsync so a crash/power-loss can't leave a truncated file behind
        }
        File.Move(tmp, _paths.ConfigFile, true);
    }

    // Copy an unreadable config.json aside so its data can be recovered. Best effort — a failure here
    // (e.g. transient I/O) tells the caller to refuse overwriting rather than risk data loss.
    private bool TryPreserveCorruptConfig(out string backupPath)
    {
        backupPath = "";
        try
        {
            var stamp = DateTime.UtcNow.ToString("yyyyMMddTHHmmssZ");
            backupPath = _paths.ConfigFile + ".corrupt-" + stamp;
            File.Copy(_paths.ConfigFile, backupPath, overwrite: true);
            return true;
        }
        catch { return false; }
    }

    private static AppConfig CloneFrom(AppConfig src)
    {
        var json = JsonSerializer.Serialize(src, JsonOpts);
        return JsonSerializer.Deserialize<AppConfig>(json, JsonOpts)!;
    }

    // Deserialize enums leniently: an unknown member name (e.g. one added by a newer build, then downgraded)
    // maps to the enum's default instead of throwing — which would otherwise take the entire config down.
    // Serialization stays identical to JsonStringEnumConverter (writes the member name).
    private sealed class TolerantEnumConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type t) => t.IsEnum;
        public override JsonConverter CreateConverter(Type t, JsonSerializerOptions options)
            => (JsonConverter)Activator.CreateInstance(typeof(TolerantEnumConverter<>).MakeGenericType(t))!;
    }

    private sealed class TolerantEnumConverter<T> : JsonConverter<T> where T : struct, Enum
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
                return Enum.TryParse<T>(reader.GetString(), ignoreCase: true, out var v) ? v : default;
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var n) && Enum.IsDefined(typeof(T), n))
                return (T)Enum.ToObject(typeof(T), n);
            reader.Skip();
            return default;
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
            => writer.WriteStringValue(value.ToString());
    }
}
