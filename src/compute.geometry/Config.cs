using Serilog;
using Serilog.Events;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace compute.geometry
{
    static class Config
    {
        /// <summary>
        /// RHINO_COMPUTE_URLS: the list of URLs that compute will listen on.
        /// </summary>
        public static string[] Urls { get; set; }

        /// <summary>
        /// Localhost port to use. This is only used on localhost when Urls is empty
        /// </summary>
        public static int LocalhostPort { get; set; }

        /// <summary>
        /// RHINO_COMPUTE_KEY: the API key required to make POST requests.
        /// Leave empty to disable.
        /// </summary>
        public static string ApiKey { get; set; }

        /// <summary>
        /// RHINO_COMPUTE_TIMEOUT: time in seconds for outbound HTTP fetches performed by this
        /// process (e.g. downloading a Grasshopper definition from a URL via UrlGuard /
        /// HttpClientHelper). Defaults to 100 seconds — matches the .NET HttpClient default
        /// and rhino.compute's reverse-proxy timeout, so the same env var configures both
        /// processes via a single knob. Spawned compute.geometry children automatically
        /// inherit the value rhino.compute sets when launched with --timeout.
        /// </summary>
        public static int RequestTimeout { get; private set; }

        /// <summary>
        /// RHINO_COMPUTE_MAX_REQUEST_SIZE: maximum allowed size of any request body in bytes.
        /// Defaults to 50 MB. Matches the rhino.compute env-var pattern so child processes
        /// inherit the same limit when launched under the proxy. Also used as the cap for
        /// server-side URL fetches in UrlGuard.
        /// </summary>
        public static long MaxRequestSize { get; private set; }

        /// <summary>
        /// RHINO_COMPUTE_CACHE_PHYSICAL_LIMIT_PERCENT: percentage of the host's physical
        /// memory at which the solve-results cache (and URL-fetched data cache) begins
        /// LRU-evicting entries. Defaults to 70. Definitions are cached in a separate
        /// instance with no eviction so pointer-based clients (the /io → pointer →
        /// /grasshopper flow) don't break when memory pressure rises.
        /// </summary>
        public static int CachePhysicalLimitPercent { get; private set; }

        /// <summary>
        /// RHINO_COMPUTE_BLOCK_PRIVATE_URLS: when true, refuses server-side URL fetches
        /// whose hostname DNS-resolves to a private, loopback, or link-local IP. Defaults
        /// to false to preserve backward compatibility for deployments that legitimately
        /// fetch from internal hosts (intranet file servers, VPC endpoints, etc.).
        ///
        /// Recommended for any deployment that has a public IP — especially cloud VMs,
        /// where this protects against SSRF attacks targeting the cloud metadata endpoint
        /// at 169.254.169.254 (which exposes IAM credentials on AWS/Azure/GCP).
        ///
        /// rhino.compute exposes this via --block-private-urls in its CLI; setting the
        /// flag on the parent propagates the env var to spawned compute.geometry children.
        /// </summary>
        public static bool BlockPrivateUrls { get; private set; }

        /// <summary>
        /// RHINO_COMPUTE_LOG_PATH: the directory in which to write logs.
        /// </summary>
        public static string LogPath { get; private set; }

        /// <summary>
        /// RHINO_COMPUTE_LOG_RETAIN_DAYS: the number of days worth of logs to retain.
        /// Files are rotated daily.
        /// </summary>
        public static int LogRetainDays { get; private set; }

        /// <summary>
        /// RHINO_COMPUTE_CREATE_HEADLESS_DOC: create a headless Rhino document for each request.
        /// </summary>
        public static bool CreateHeadlessDoc { get; private set; }

        /// <summary>
        /// RHINO_COMPUTE_LOAD_GRASSHOPPER: load Grasshopper plugin at startup (defaults to true).
        /// Set to false to skip Grasshopper loading for faster startup when only using geometry endpoints.
        /// </summary>
        public static bool LoadGrasshopper { get; set; }

        /// <summary>
        /// RHINO_COMPUTE_ENABLE_SCRIPTING: expose the /script/* endpoints that run Python 3, Python 2
        /// and C# source sent in the request body (defaults to false). These execute arbitrary code on
        /// the server with no sandbox beyond the API key, which is required on every POST whenever
        /// RHINO_COMPUTE_KEY is set (same rule as /grasshopper). Set a key and isolate the process
        /// (dedicated user, systemd hardening or a container) when enabling this on a server.
        /// </summary>
        public static bool EnableScripting { get; private set; }

        /// <summary>
        /// The usage log's folder, or null while it's off. It's on when Rhino's usage meter meters this process: Rhino
        /// then names its log's folder in RHINO_USAGE_LOG_FOLDER as it starts (see <see cref="LoadUsageLog"/>), and the
        /// usage records go beside Rhino's: one JSON line per billable request plus startup, overhead and shutdown
        /// records, in a file per process per day (UTC). While it's off, none of the usage-logging code runs.
        /// </summary>
        public static string UsageLogPath { get; private set; }

        /// <summary>
        /// Free space to keep on the usage log's drive: RHINO_USAGE_METER_MIN_FREE_MB, the setting Rhino's own log
        /// reads, and 1 GB without it. Below it, the oldest usage files are deleted to make room for new records.
        /// </summary>
        public static long UsageLogMinFreeBytes { get; private set; } = UsageLogDefaultMinFreeBytes;

        public const long UsageLogDefaultMinFreeBytes = 1024L * 1024 * 1024;

        /// <summary>
        /// The core-hour billing group (team) in RHINO_TOKEN, recorded with every usage record; null without a token
        /// or for a token of one user's own. Read only when the usage log is on.
        /// </summary>
        public static string GroupId { get; private set; }

        /// <summary>
        /// The "sub" claim of RHINO_TOKEN's OpenID token: the user who created the token, which is who's billed when
        /// there's no <see cref="GroupId"/>. Recorded with every usage record. Read only when the usage log is on.
        /// </summary>
        public static string TokenSubject { get; private set; }

        /// <summary>
        /// RHINO_COMPUTE_COMPRESSION: accept gzip request bodies and gzip answers for clients
        /// that ask (Accept-Encoding: gzip). On by default; false turns it off.
        /// </summary>
        public static bool Compression { get; private set; }

        public static string[] GetDeprecationWarnings() => warnings.ToArray();

        /// <summary>
        /// RHINO_COMPUTE_DEBUG: enables debug logging (defaults to true in DEBUG).
        /// </summary>
        public static bool Debug { get; private set; }

        /// <summary>
        /// RHINO_COMPUTE_LOG_LEVEL: the lowest level the logs record (Verbose, Debug, Information,
        /// Warning, Error or Fatal). Unlike RHINO_COMPUTE_DEBUG, it doesn't change what callers get
        /// back. Defaults to Debug when RHINO_COMPUTE_DEBUG is on, otherwise Information.
        /// </summary>
        public static LogEventLevel LogLevel { get; private set; }

        /// <summary>
        /// Loads config from environment variables (or uses defaults).
        /// </summary>
        public static void Load()
        {
            Urls = GetEnvironmentVariable(RHINO_COMPUTE_URLS, "http://localhost:8081", COMPUTE_BIND_URLS).Split(';');
            ApiKey = GetEnvironmentVariable<string>(RHINO_COMPUTE_KEY, null);
            RequestTimeout = GetEnvironmentVariable<int>(RHINO_COMPUTE_TIMEOUT, 100);
            MaxRequestSize = GetEnvironmentVariable<long>(RHINO_COMPUTE_MAX_REQUEST_SIZE, 52428800);
            BlockPrivateUrls = GetEnvironmentVariable<bool>(RHINO_COMPUTE_BLOCK_PRIVATE_URLS, false);
            CachePhysicalLimitPercent = GetEnvironmentVariable<int>(RHINO_COMPUTE_CACHE_PHYSICAL_LIMIT_PERCENT, 70);
            LogPath = GetEnvironmentVariable(RHINO_COMPUTE_LOG_PATH, Path.Combine(Path.GetTempPath(), "Compute", "Logs"), COMPUTE_LOG_PATH);
            LogRetainDays = GetEnvironmentVariable(RHINO_COMPUTE_LOG_RETAIN_DAYS, 10, COMPUTE_LOG_RETAIN_DAYS);
            CreateHeadlessDoc = GetEnvironmentVariable<bool>(RHINO_COMPUTE_CREATE_HEADLESS_DOC, false);
            LoadGrasshopper = GetEnvironmentVariable<bool>(RHINO_COMPUTE_LOAD_GRASSHOPPER, true);
            EnableScripting = GetEnvironmentVariable<bool>(RHINO_COMPUTE_ENABLE_SCRIPTING, false);
            // Set already when a metered Rhino started this process, which then counts this one's CPU too.
            startedByMeteredRhino = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(RHINO_USAGE_LOG_FOLDER));
            // Kept for LoadUsageLog, since RHINO_TOKEN is cleared once Rhino has started.
            token = Environment.GetEnvironmentVariable(RHINO_TOKEN);
            Compression = GetEnvironmentVariable<bool>(RHINO_COMPUTE_COMPRESSION, true);

#if DEBUG
            Debug = true;
#elif RELEASE
            Debug = false;
#endif
            Debug = GetEnvironmentVariable(RHINO_COMPUTE_DEBUG, Debug);
            LogLevel = GetLogLevel(RHINO_COMPUTE_LOG_LEVEL, Debug ? LogEventLevel.Debug : LogEventLevel.Information);

            foreach (var name in ignored)
            {
                if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)))
                    warnings.Add($"Ignoring deprecated {name} environment variable");
            }
        }

        #region private

        // environment variables
        const string RHINO_COMPUTE_URLS = "RHINO_COMPUTE_URLS";
        const string RHINO_COMPUTE_KEY = "RHINO_COMPUTE_KEY";
        const string RHINO_COMPUTE_TIMEOUT = "RHINO_COMPUTE_TIMEOUT";
        const string RHINO_COMPUTE_MAX_REQUEST_SIZE = "RHINO_COMPUTE_MAX_REQUEST_SIZE";
        const string RHINO_COMPUTE_BLOCK_PRIVATE_URLS = "RHINO_COMPUTE_BLOCK_PRIVATE_URLS";
        const string RHINO_COMPUTE_CACHE_PHYSICAL_LIMIT_PERCENT = "RHINO_COMPUTE_CACHE_PHYSICAL_LIMIT_PERCENT";
        const string RHINO_COMPUTE_LOG_PATH = "RHINO_COMPUTE_LOG_PATH";
        const string RHINO_COMPUTE_LOG_RETAIN_DAYS = "RHINO_COMPUTE_LOG_RETAIN_DAYS";
        const string RHINO_COMPUTE_DEBUG = "RHINO_COMPUTE_DEBUG";
        const string RHINO_COMPUTE_LOG_LEVEL = "RHINO_COMPUTE_LOG_LEVEL";
        const string RHINO_COMPUTE_CREATE_HEADLESS_DOC = "RHINO_COMPUTE_CREATE_HEADLESS_DOC";
        const string RHINO_COMPUTE_LOAD_GRASSHOPPER = "RHINO_COMPUTE_LOAD_GRASSHOPPER";
        const string RHINO_COMPUTE_ENABLE_SCRIPTING = "RHINO_COMPUTE_ENABLE_SCRIPTING";
        // Set by Rhino's usage meter, when it meters, to its log's folder.
        const string RHINO_USAGE_LOG_FOLDER = "RHINO_USAGE_LOG_FOLDER";
        // One of the usage meter's own settings, which this log follows.
        const string RHINO_USAGE_METER_MIN_FREE_MB = "RHINO_USAGE_METER_MIN_FREE_MB";
        const string RHINO_COMPUTE_COMPRESSION = "RHINO_COMPUTE_COMPRESSION";
        const string RHINO_TOKEN = "RHINO_TOKEN";

        // deprecated
        const string COMPUTE_BIND_URLS = "COMPUTE_BIND_URLS";
        const string COMPUTE_LOG_PATH = "COMPUTE_LOG_PATH";
        const string COMPUTE_LOG_RETAIN_DAYS = "COMPUTE_LOG_RETAIN_DAYS";

        readonly static string[] ignored = new string[] { "COMPUTE_BACKEND_PORT" };

        readonly static List<string> warnings = new List<string>();
        static bool startedByMeteredRhino;
        static string token;

        /// <summary>
        /// Called once Rhino has started: turns the usage log on when Rhino's usage meter meters this process.
        /// </summary>
        public static void LoadUsageLog()
        {
            string folder = Environment.GetEnvironmentVariable(RHINO_USAGE_LOG_FOLDER);
            if (!startedByMeteredRhino && !string.IsNullOrEmpty(folder))
            {
                UsageLogPath = folder;
                // As Rhino reads it: a whole number of megabytes, and nothing larger than any drive holds.
                string minFree = Environment.GetEnvironmentVariable(RHINO_USAGE_METER_MIN_FREE_MB)?.Trim();
                if (!string.IsNullOrEmpty(minFree) && minFree.Length <= 15 && minFree.All(char.IsAsciiDigit) && long.Parse(minFree) <= 1L << 40)
                    UsageLogMinFreeBytes = 1024L * 1024 * long.Parse(minFree);
                int logged = warnings.Count;
                ReadToken(token);
                foreach (string warning in warnings.Skip(logged))
                    Log.Warning(warning);
            }
            token = null;
        }

        // RHINO_TOKEN is base64 JSON: { "RawOpenIdToken", "RawOAuth2Token", "Scope", "GroupId" }. Only GroupId and the
        // OpenID token's sub claim are read (its signature isn't checked), and the token is let go once Rhino has started,
        // which clears the variable from this process.
        static void ReadToken(string raw)
        {
            GroupId = null;
            TokenSubject = null;
            if (string.IsNullOrWhiteSpace(raw))
                return;
            try
            {
                using var token = System.Text.Json.JsonDocument.Parse(FromBase64(raw));
                var root = token.RootElement;
                if (root.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    GroupId = JsonText(root, "GroupId");
                    string openId = JsonText(root, "RawOpenIdToken");
                    string[] parts = openId?.Split('.');
                    if (parts?.Length >= 2)
                    {
                        using var claims = System.Text.Json.JsonDocument.Parse(FromBase64(parts[1]));
                        if (claims.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object)
                            TokenSubject = JsonText(claims.RootElement, "sub");
                    }
                }
                if (GroupId == null && TokenSubject == null)
                    warnings.Add($"{RHINO_TOKEN} has neither a GroupId nor a user (sub); usage records won't say who they bill to");
            }
            catch (Exception ex) when (ex is FormatException || ex is System.Text.Json.JsonException)
            {
                warnings.Add($"{RHINO_TOKEN} couldn't be read ({ex.GetType().Name}); usage records may not say who they bill to");
            }
        }

        // Base64 or base64url, with or without padding.
        static byte[] FromBase64(string text)
        {
            text = text.Trim().Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(text.PadRight(text.Length + (4 - text.Length % 4) % 4, '='));
        }

        static string JsonText(System.Text.Json.JsonElement element, string name)
        {
            if (!element.TryGetProperty(name, out var value))
                return null;
            if (value.ValueKind == System.Text.Json.JsonValueKind.String)
                return string.IsNullOrWhiteSpace(value.GetString()) ? null : value.GetString();
            return value.ValueKind == System.Text.Json.JsonValueKind.Number ? value.GetRawText() : null;
        }

        static LogEventLevel GetLogLevel(string name, LogEventLevel defaultValue)
        {
            string value = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(value))
                return defaultValue;
            if (Enum.TryParse(value.Trim(), true, out LogEventLevel level) && Enum.IsDefined(typeof(LogEventLevel), level))
                return level;
            warnings.Add($"{name} set to '{value}'; use Verbose, Debug, Information, Warning, Error or Fatal. Using {defaultValue}.");
            return defaultValue;
        }

        static T GetEnvironmentVariable<T>(string name, T defaultValue, string deprecatedName = null)
        {
            string value = Environment.GetEnvironmentVariable(name);
            
            if (string.IsNullOrWhiteSpace(value) && deprecatedName != null)
            {
                value = Environment.GetEnvironmentVariable(deprecatedName);
                if (!string.IsNullOrWhiteSpace(value))
                    warnings.Add($"{deprecatedName} is deprecated; use {name} instead");
            }

            if (string.IsNullOrWhiteSpace(value))
                return defaultValue;

            if (typeof(T) == typeof(bool))
            {
                if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase))
                    return (T)(object)true;
                return (T)(object)false;
            }
            
            if (typeof(T) == typeof(int))
            {
                if (int.TryParse(value, out int result))
                    return (T)(object)result;

                warnings.Add($"{name} set to '{value}'; unable to parse as integer");
                return defaultValue;
            }

            if (typeof(T) == typeof(long))
            {
                if (long.TryParse(value, out long result))
                    return (T)(object)result;

                warnings.Add($"{name} set to '{value}'; unable to parse as long");
                return defaultValue;
            }

            return (T)(object)value;
        }

        #endregion
    }
}

