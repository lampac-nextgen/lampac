using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Net;
using System.Threading;

namespace SISI;

// One transaction updates profiles and all their site assignments in the existing SISI database.
internal static class SisiRoutes
{
    internal sealed class Profile
    {
        public string Title { get; set; }
        public ProxySettings Proxy { get; set; }
    }

    internal sealed class SiteRoute
    {
        public bool? CatalogProxy { get; set; }
        public string VideoMode { get; set; }
        public string ProfileId { get; set; }
    }

    internal sealed class State
    {
        public long Revision { get; set; }
        public bool Fresh { get; set; }
        public Dictionary<string, Profile> Profiles { get; set; } = new();
        public Dictionary<string, SiteRoute> Sites { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    static string connectionString;
    static volatile State state = new();
    static volatile HashSet<string> configuredSites = new(StringComparer.OrdinalIgnoreCase);
    static readonly object gate = new();

    internal static State Current => state;
    internal static bool Writable { get; private set; }

    internal static void Initialize(string connection, bool fresh)
    {
        connectionString = connection;
        state = new State();
        Writable = false;
        try
        {
            using var db = new SqliteConnection(connection);
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS sisi_route_settings (id INTEGER PRIMARY KEY, value TEXT NOT NULL);
                INSERT OR IGNORE INTO sisi_route_settings VALUES (1, $initial);
                """;
            cmd.Parameters.AddWithValue("$initial", JsonConvert.SerializeObject(new State { Fresh = fresh }));
            cmd.ExecuteNonQuery();
            cmd.CommandText = "SELECT value FROM sisi_route_settings WHERE id=1";
            state = JsonConvert.DeserializeObject<State>((string)cmd.ExecuteScalar()) ?? throw new JsonSerializationException();
            Writable = true;
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or JsonException)
        {
            // A read-only installation can keep serving existing routes or an older database
            // without our optional table. Do not log stored values or identify the instance.
            try
            {
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder(connection)
                    { Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT value FROM sisi_route_settings WHERE id=1";
                if (cmd.ExecuteScalar() is string existing)
                    state = JsonConvert.DeserializeObject<State>(existing) ?? new State();
            }
            catch (Exception readError) when (readError is SqliteException or IOException or UnauthorizedAccessException or JsonException) { }
            Serilog.Log.Warning("SISI shared route settings are read-only.");
        }
        ReadOperatorSettings();
    }

    internal static void ReadOperatorSettings()
    {
        var configured = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            // Existing operator configuration always wins over fresh-install defaults.
            if (File.Exists("init.yaml"))
                configured.Add("*");
            if (File.Exists("init.conf"))
            {
                var text = File.ReadAllText("init.conf").Trim();
                var root = JObject.Parse(text.StartsWith('{') ? text : "{" + text + "}");
                foreach (var p in root.Properties())
                    if (p.Value is JObject site && site.Properties().Any(f =>
                        f.Name is "proxy" or "globalnameproxy" or "useproxy" or "useproxystream" or
                        "streamproxy" or "qualitys_proxy" or "geostreamproxy" or "rchstreamproxy" or "rhub"))
                        configured.Add(p.Name);
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            configured.Add("*");
        }
        configuredSites = configured;
        CatalogHealth.Clear();
    }

    internal static bool FreshDefault(State data, BaseSettings site)
        => data.Fresh && !site.IsKitConf && !configuredSites.Contains("*") && !configuredSites.Contains(site.plugin);

    internal static string Apply(BaseSettings site) => Apply(Current, site);

    internal static string Apply(State data, BaseSettings site)
    {
        if (string.IsNullOrEmpty(site.plugin) || site.IsKitConf)
            return null;
        if (FreshDefault(data, site) && site.plugin is "BongaCams" or "Runetki")
            site.streamproxy = true; // Their catalogs carry a single stream URL per item.
        if (!data.Sites.TryGetValue(site.plugin, out var route))
            return null;
        if (route.ProfileId != null && data.Profiles.TryGetValue(route.ProfileId, out var profile))
            site.proxy = profile.Proxy;
        if (route.CatalogProxy.HasValue)
            site.useproxy = route.CatalogProxy.Value;
        if (route.VideoMode != null)
        {
            site.useproxystream = route.VideoMode == "proxy";
            site.streamproxy = route.VideoMode != "direct";
            site.qualitys_proxy = false;
            site.url_reserve = false;
        }
        return data.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static string RouteId(State data, BaseSettings site)
    {
        if (site.proxy?.name != null && data.Profiles.ContainsKey(site.proxy.name))
            return site.proxy.name;
        return NativeProfile(site) ? "existing" : "";
    }

    static bool NativeProfile(BaseSettings site)
        => site.proxy?.list?.Length > 0 || !string.IsNullOrEmpty(site.proxy?.file) ||
           !string.IsNullOrEmpty(site.proxy?.url) || !string.IsNullOrEmpty(site.globalnameproxy) ||
           site.useproxy || site.useproxystream;

    internal sealed class Change
    {
        public int settings_api { get; set; }
        public string operation { get; set; }
        public string title { get; set; }
        public string address { get; set; }
        public string route { get; set; }
        public string site { get; set; }
        public bool? catalog_proxy { get; set; }
        public string video_mode { get; set; }
    }

    static FormatException Invalid(string message) => new(message);

    internal static async Task Update(Change change, BaseSettings site)
    {
        if (change?.settings_api != 2)
            throw Invalid("Обновите плагин для изменения настроек.");
        Profile profile = null;
        if (change.operation is "add_proxy" or "edit_proxy")
            profile = await ParseProfile(change.title, change.address).ConfigureAwait(false);

        lock (gate)
        {
            using var db = new SqliteConnection(connectionString);
            db.Open();
            if (profile != null) ProtectProfileStorage(db.DataSource);
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT value FROM sisi_route_settings WHERE id=1";
            var next = JsonConvert.DeserializeObject<State>((string)cmd.ExecuteScalar());
            switch (change.operation)
            {
                case "add_proxy":
                    if (next.Profiles.Count >= 20) throw Invalid("Можно добавить до 20 прокси.");
                    var id = "custom-" + Guid.NewGuid().ToString("N");
                    profile.Proxy.name = id;
                    next.Profiles.Add(id, profile);
                    break;
                case "edit_proxy":
                case "delete_proxy":
                    if (change.route == null || !next.Profiles.ContainsKey(change.route))
                        throw Invalid("Профиль прокси не найден.");
                    if (change.operation == "edit_proxy")
                    {
                        profile.Proxy.name = change.route;
                        next.Profiles[change.route] = profile;
                    }
                    else
                    {
                        foreach (var entry in next.Sites.Values.Where(v => v.ProfileId == change.route))
                        {
                            if (entry.CatalogProxy != false || entry.VideoMode is not ("server" or "direct"))
                                throw Invalid("Сначала переключите сайты, использующие этот профиль.");
                            entry.ProfileId = null;
                        }
                        next.Profiles.Remove(change.route);
                    }
                    break;
                case null:
                    if (site == null || (change.catalog_proxy == null && change.video_mode == null && change.route == null))
                        throw Invalid("Выберите доступный сайт и настройку.");
                    if (change.video_mode != null && change.video_mode is not ("direct" or "server" or "proxy"))
                        throw Invalid("Неизвестный маршрут видеопотока.");
                    if (change.video_mode is "server" or "proxy" && !CoreInit.conf.serverproxy.enable)
                        throw Invalid("Видеопрокси отключён в настройках Lampac.");
                    if (change.route != null && !next.Profiles.ContainsKey(change.route))
                        throw Invalid("Профиль прокси не найден.");
                    if (!next.Sites.TryGetValue(site.plugin, out var row))
                        next.Sites[site.plugin] = row = new SiteRoute();
                    if (change.catalog_proxy.HasValue) row.CatalogProxy = change.catalog_proxy;
                    if (change.video_mode != null) row.VideoMode = change.video_mode;
                    if (change.route != null) row.ProfileId = change.route;
                    if ((row.CatalogProxy == true || row.VideoMode == "proxy") && row.ProfileId == null && !NativeProfile(site))
                        throw Invalid("Сначала выберите профиль прокси.");
                    break;
                default:
                    throw Invalid("Неизвестное действие.");
            }
            next.Revision++;
            cmd.CommandText = "UPDATE sisi_route_settings SET value=$data WHERE id=1";
            cmd.Parameters.AddWithValue("$data", JsonConvert.SerializeObject(next));
            cmd.ExecuteNonQuery();
            tx.Commit();
            state = next;
        }
    }

    static void ProtectProfileStorage(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
        {
            try
            {
                string file = path + suffix;
                if (File.GetUnixFileMode(file) != mode) File.SetUnixFileMode(file, mode);
            }
            catch (FileNotFoundException) when (suffix.Length > 0) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw Invalid("Владельцу сервера нужно ограничить доступ к файлу базы SISI перед сохранением прокси.");
            }
        }
    }

    static async Task<Profile> ParseProfile(string title, string address)
    {
        title = title?.Trim();
        if (string.IsNullOrEmpty(title) || title.Length > 32 || title.Any(char.IsControl) ||
            string.IsNullOrEmpty(address) || address.Length > 768 || address.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "socks5") ||
            uri.Port <= 0 || uri.AbsolutePath is not ("" or "/") || uri.Query.Length > 0 || uri.Fragment.Length > 0 ||
            uri.HostNameType == UriHostNameType.Unknown || uri.Host.Contains('%'))
            throw Invalid("Введите имя и адрес HTTP- или SOCKS5-прокси.");
        string host = uri.IdnHost.Trim('[', ']');
        var server = new UriBuilder(uri.Scheme, host, uri.Port).Uri;
        bool local = ModInit.conf.localProxyEndpoints?.Any(s =>
            Uri.TryCreate(s, UriKind.Absolute, out var allowed) && allowed == server) == true;
        IPAddress[] ips;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            ips = await Dns.GetHostAddressesAsync(host, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or OperationCanceledException or ArgumentException)
        {
            throw Invalid("Адрес прокси не удалось разрешить.");
        }
        if (ips.Length == 0 || (!local && ips.Any(ip => !SafeHttpUrl.IsSafe(new UriBuilder("http", ip.ToString()).Uri.ToString()))))
            throw Invalid("Локальный адрес должен быть разрешён в настройках сервера.");
        var pinned = new UriBuilder(uri.Scheme, ips[0].ToString(), uri.Port).Uri;
        var proxy = new ProxySettings { list = [pinned.GetLeftPart(UriPartial.Authority)] };
        if (uri.UserInfo.Length > 0)
        {
            var auth = uri.UserInfo.Split(':', 2).Select(Uri.UnescapeDataString).ToArray();
            if (auth[0].Length == 0 || auth[0].Contains(':') || auth.Any(s => s.Any(char.IsControl)))
                throw Invalid("Проверьте логин и пароль прокси.");
            proxy.useAuth = true;
            proxy.username = auth[0];
            proxy.password = auth.Length > 1 ? auth[1] : "";
        }
        return new Profile { Title = title, Proxy = proxy };
    }
}
