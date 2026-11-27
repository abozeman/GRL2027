using System;
using System.IO;
using UnityEngine;

namespace Assets.Scripts.Config
{
    /// <summary>
    /// Centralized network configuration for REST API, Orchestrator, and MQTT broker endpoints.
    /// Zero hardcoded IPs or localhost defaults are embedded in code.
    ///
    /// Resolution priority (highest to lowest):
    /// 1. Command-line arguments (-grlServerHost, -grlApiBaseUrl, -grlApiHost, -grlApiPort, -grlApiScheme,
    ///    -grlOrchestratorBaseUrl, -grlOrchestratorStartUrl, -grlOrchestratorStartPath,
    ///    -grlMqttHost / -grlMqttBrokerAddress, -grlMqttPort / -grlMqttBrokerPort, -grlMqttEncrypted)
    /// 2. Environment variables (GRL_SERVER_HOST, GRL_API_BASE_URL, GRL_API_HOST, GRL_API_PORT, GRL_API_SCHEME,
    ///    GRL_API_CREATE_RACE_URL, GRL_API_CREATE_RACE_PATH,
    ///    GRL_API_UPDATE_RACE_STATE_URL, GRL_API_UPDATE_RACE_STATE_PATH,
    ///    GRL_API_DELETE_RACE_URL, GRL_API_DELETE_RACE_PATH,
    ///    GRL_ORCHESTRATOR_BASE_URL, GRL_ORCHESTRATOR_START_URL, GRL_ORCHESTRATOR_START_PATH,
    ///    GRL_ORCHESTRATOR_STOP_URL, GRL_ORCHESTRATOR_STOP_PATH,
    ///    GRL_MQTT_BROKER_ADDRESS / GRL_MQTT_HOST / MQTT_BROKER_ADDRESS,
    ///    GRL_MQTT_BROKER_PORT / GRL_MQTT_PORT / MQTT_BROKER_PORT, GRL_MQTT_ENCRYPTED)
    /// 3. Runtime JSON file (grl_config.json in persistentDataPath, streamingAssetsPath, or working directory)
    /// 4. Optional component-level Inspector override (when non-empty / > 0)
    /// 5. ScriptableObject asset at Assets/Resources/GRLNetworkConfig.asset
    /// </summary>
    [CreateAssetMenu(fileName = "GRLNetworkConfig", menuName = "GRL/Network Configuration")]
    public class GRLNetworkConfig : ScriptableObject
    {
        public const string ResourceName = "GRLNetworkConfig";
        public const string RuntimeConfigFileName = "grl_config.json";

        private const string DefaultApiScheme = "http";
        private const int DefaultApiPort = 8001;
        private const int DefaultMqttPort = 1883;
        private const string DefaultCreateRacePath = "api/races/create";
        private const string DefaultUpdateRaceStatePath = "api/races/update_state";
        private const string DefaultDeleteRacePath = "api/races/delete";
        private const string DefaultOrchestratorStartPath = "api/races/{race_id}/start_orchestrator";
        private const string DefaultOrchestratorStopPath = "api/races/{race_id}/stop_orchestrator";

        [Header("Shared Server Host")]
        [Tooltip("Default IP address or hostname used for REST API, Orchestrator, and MQTT when specific host overrides are left blank.")]
        [SerializeField] private string serverHost = "";

        [Header("REST API Configuration")]
        [Tooltip("URL scheme for the REST API (e.g., http or https).")]
        [SerializeField] private string apiScheme = DefaultApiScheme;

        [Tooltip("Optional REST API-specific host. Leave blank to use Server Host.")]
        [SerializeField] private string apiHostOverride = "";

        [Tooltip("Port for the REST API server. Set to 0 or negative to omit the port from the URL.")]
        [SerializeField] private int apiPort = DefaultApiPort;

        [Tooltip("Optional full REST API base URL override (e.g., https://api.example.com). Leave blank to construct from scheme/host/port.")]
        [SerializeField] private string apiBaseUrlOverride = "";

        [Header("Race & Orchestrator Endpoints")]
        [Tooltip("Relative path for creating a race in the database (POST).")]
        [SerializeField] private string createRacePath = DefaultCreateRacePath;

        [Tooltip("Relative path for updating a race's state in the database (PUT, e.g., CLOSED during rollback).")]
        [SerializeField] private string updateRaceStatePath = DefaultUpdateRaceStatePath;

        [Tooltip("Relative path for archiving/soft-deleting a race in the database during rollback (POST).")]
        [SerializeField] private string deleteRacePath = DefaultDeleteRacePath;

        [Tooltip("Optional separate base URL for the Orchestrator API. Leave blank to reuse the REST API base URL.")]
        [SerializeField] private string orchestratorBaseUrlOverride = "";

        [Tooltip("Relative path template for starting the Race Orchestrator (POST). Use {race_id} placeholder.")]
        [SerializeField] private string orchestratorStartPath = DefaultOrchestratorStartPath;

        [Tooltip("Relative path template for stopping the Race Orchestrator (POST). Use {race_id} placeholder.")]
        [SerializeField] private string orchestratorStopPath = DefaultOrchestratorStopPath;

        [Header("MQTT Broker Configuration")]
        [Tooltip("Optional MQTT-specific broker host. Leave blank to use Server Host.")]
        [SerializeField] private string mqttHostOverride = "";

        [Tooltip("Port for the MQTT broker.")]
        [SerializeField] private int mqttPort = DefaultMqttPort;

        [Tooltip("Whether MQTT connections use TLS encryption by default.")]
        [SerializeField] private bool mqttEncrypted = false;

        [Serializable]
        private class RuntimeJsonConfig
        {
            public string serverHost = "";
            public string apiBaseUrl = "";
            public string apiScheme = "";
            public string apiHost = "";
            public int apiPort = -1;
            public string createRacePath = "";
            public string updateRaceStatePath = "";
            public string deleteRacePath = "";
            public string orchestratorBaseUrl = "";
            public string orchestratorStartUrl = "";
            public string orchestratorStartPath = "";
            public string orchestratorStopPath = "";
            public string mqttHost = "";
            public string mqttBrokerAddress = "";
            public int mqttPort = -1;
            public int mqttBrokerPort = -1;
            public string mqttEncrypted = "";
        }

        private static GRLNetworkConfig _instance;
        private static bool _runtimeJsonLoaded;
        private static RuntimeJsonConfig _runtimeJson;
        private static bool _missingAssetWarned;
        private static bool _missingApiHostLogged;
        private static bool _missingMqttHostLogged;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticState()
        {
            _instance = null;
            _runtimeJsonLoaded = false;
            _runtimeJson = null;
            _missingAssetWarned = false;
            _missingApiHostLogged = false;
            _missingMqttHostLogged = false;
        }

        public static GRLNetworkConfig Instance
        {
            get
            {
                if (_instance == null)
                {
                    _instance = Resources.Load<GRLNetworkConfig>(ResourceName);
                    if (_instance == null)
                    {
                        _instance = CreateInstance<GRLNetworkConfig>();
                        if (!_missingAssetWarned)
                        {
                            _missingAssetWarned = true;
                            Debug.LogWarning(
                                $"[GRLNetworkConfig] Asset 'Assets/Resources/{ResourceName}.asset' not found. " +
                                "Relying on environment variables, command-line arguments, or runtime grl_config.json. " +
                                "Create the asset via menu: GRL > Network Configuration.");
                        }
                    }
                }
                return _instance;
            }
        }

        /// <summary>
        /// Forces reloading both the Resources asset and any runtime grl_config.json file.
        /// </summary>
        public static void Reload()
        {
            ResetStaticState();
        }

        public string ServerHost => serverHost;
        public string ApiScheme => apiScheme;
        public string ApiHostOverride => apiHostOverride;
        public int ApiPort => apiPort;
        public string ApiBaseUrlOverride => apiBaseUrlOverride;
        public string CreateRacePath => createRacePath;
        public string UpdateRaceStatePath => updateRaceStatePath;
        public string DeleteRacePath => deleteRacePath;
        public string OrchestratorBaseUrlOverride => orchestratorBaseUrlOverride;
        public string OrchestratorStartPath => orchestratorStartPath;
        public string OrchestratorStopPath => orchestratorStopPath;
        public string MqttHostOverride => mqttHostOverride;
        public int MqttPort => mqttPort;
        public bool MqttEncrypted => mqttEncrypted;

        /// <summary>
        /// Validates that a resolved URL is a well-formed absolute HTTP or HTTPS URL with a non-empty host.
        /// </summary>
        public static bool TryValidateHttpUrl(string url, out string error)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                error = "Resolved URL is empty. Configure GRL_API_BASE_URL / GRL_SERVER_HOST, grl_config.json, or Assets/Resources/GRLNetworkConfig.asset.";
                return false;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri parsed))
            {
                error = $"Resolved URL '{url}' is not a valid absolute URI.";
                return false;
            }

            if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                error = $"Resolved URL '{url}' must use http or https scheme.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(parsed.Host))
            {
                error = $"Resolved URL '{url}' does not contain a valid host.";
                return false;
            }

            error = null;
            return true;
        }

        /// <summary>
        /// Resolves the REST API base URL without a trailing slash (e.g., "http://host:8001").
        /// Returns empty string if no host/URL is configured.
        /// </summary>
        public static string ResolveApiBaseUrl(string componentOverride = null)
        {
            GRLNetworkConfig cfg = Instance;
            RuntimeJsonConfig json = GetRuntimeJsonConfig();

            // 1. Explicit full URL override from CLI or Environment
            string fullUrlOverride = FirstNonEmpty(
                GetCommandLineArg("-grlApiBaseUrl", "--grl-api-base-url"),
                GetEnvVar("GRL_API_BASE_URL"));
            if (!string.IsNullOrEmpty(fullUrlOverride))
            {
                return TrimTrailingSlash(fullUrlOverride);
            }

            // 2. Host/scheme/port overrides from CLI or Environment
            string cliOrEnvHost = FirstNonEmpty(
                GetCommandLineArg("-grlApiHost", "--grl-api-host"),
                GetEnvVar("GRL_API_HOST"),
                GetCommandLineArg("-grlServerHost", "--grl-server-host"),
                GetEnvVar("GRL_SERVER_HOST"));
            string cliOrEnvScheme = FirstNonEmpty(
                GetCommandLineArg("-grlApiScheme", "--grl-api-scheme"),
                GetEnvVar("GRL_API_SCHEME"));
            int? cliOrEnvPort = TryParseOptionalInt(FirstNonEmpty(
                GetCommandLineArg("-grlApiPort", "--grl-api-port"),
                GetEnvVar("GRL_API_PORT")));

            if (!string.IsNullOrEmpty(cliOrEnvHost) || !string.IsNullOrEmpty(cliOrEnvScheme) || cliOrEnvPort.HasValue)
            {
                string scheme = FirstNonEmpty(cliOrEnvScheme, json?.apiScheme, cfg.apiScheme, DefaultApiScheme);
                string host = FirstNonEmpty(cliOrEnvHost, json?.apiHost, json?.serverHost, cfg.apiHostOverride, cfg.serverHost);
                int port = cliOrEnvPort ?? (json != null && json.apiPort >= 0 ? json.apiPort : cfg.apiPort);
                return ComposeBaseUrl(scheme, host, port);
            }

            // 3. Runtime JSON file overrides
            if (json != null)
            {
                if (!string.IsNullOrWhiteSpace(json.apiBaseUrl))
                {
                    return TrimTrailingSlash(json.apiBaseUrl);
                }

                string jsonHost = FirstNonEmpty(json.apiHost, json.serverHost);
                if (!string.IsNullOrEmpty(jsonHost) || !string.IsNullOrWhiteSpace(json.apiScheme) || json.apiPort >= 0)
                {
                    string scheme = FirstNonEmpty(json.apiScheme, cfg.apiScheme, DefaultApiScheme);
                    string host = FirstNonEmpty(jsonHost, cfg.apiHostOverride, cfg.serverHost);
                    int port = json.apiPort >= 0 ? json.apiPort : cfg.apiPort;
                    return ComposeBaseUrl(scheme, host, port);
                }
            }

            // 4. Optional component-level Inspector override
            if (!string.IsNullOrWhiteSpace(componentOverride))
            {
                return TrimTrailingSlash(componentOverride);
            }

            // 5. ScriptableObject asset configuration
            if (!string.IsNullOrWhiteSpace(cfg.apiBaseUrlOverride))
            {
                return TrimTrailingSlash(cfg.apiBaseUrlOverride);
            }

            string assetScheme = FirstNonEmpty(cfg.apiScheme, DefaultApiScheme);
            string assetHost = FirstNonEmpty(cfg.apiHostOverride, cfg.serverHost);
            string resolved = ComposeBaseUrl(assetScheme, assetHost, cfg.apiPort);

            if (string.IsNullOrEmpty(resolved) && !_missingApiHostLogged)
            {
                _missingApiHostLogged = true;
                Debug.LogError(
                    "[GRLNetworkConfig] REST API host/base URL is not configured. " +
                    "Set GRL_API_BASE_URL or GRL_SERVER_HOST (env/CLI), grl_config.json, or Assets/Resources/GRLNetworkConfig.asset.");
            }

            return resolved;
        }

        /// <summary>
        /// Resolves the "/api" root URL (e.g., "http://host:8001/api").
        /// Returns empty string if no API base URL is configured.
        /// </summary>
        public static string ResolveApiRootUrl(string componentOverride = null)
        {
            return BuildApiUrl("api", componentOverride);
        }

        /// <summary>
        /// Combines the resolved REST API base URL with a relative endpoint path.
        /// Prevents duplicate slashes or accidental duplicate path suffixes.
        /// Returns empty string if no API base URL is configured.
        /// </summary>
        public static string BuildApiUrl(string relativePath, string componentOverride = null)
        {
            string baseUrl = ResolveApiBaseUrl(componentOverride);
            return CombineUrl(baseUrl, relativePath);
        }

        /// <summary>
        /// Resolves the full URL for creating a race in the database (Step 2).
        /// </summary>
        public static string ResolveCreateRaceUrl(string apiOverride = null, string pathOverride = null)
        {
            string fullUrlOverride = FirstNonEmpty(
                GetCommandLineArg("-grlCreateRaceUrl", "--grl-create-race-url"),
                GetEnvVar("GRL_API_CREATE_RACE_URL"));
            if (!string.IsNullOrEmpty(fullUrlOverride))
            {
                return TrimTrailingSlash(fullUrlOverride);
            }

            GRLNetworkConfig cfg = Instance;
            RuntimeJsonConfig json = GetRuntimeJsonConfig();
            string path = FirstNonEmpty(
                GetCommandLineArg("-grlCreateRacePath", "--grl-create-race-path"),
                GetEnvVar("GRL_API_CREATE_RACE_PATH"),
                json?.createRacePath,
                pathOverride,
                cfg.createRacePath,
                DefaultCreateRacePath);

            return BuildApiUrl(path, apiOverride);
        }

        /// <summary>
        /// Resolves the full URL for updating a DB race's state (PUT /api/races/update_state).
        /// </summary>
        public static string ResolveUpdateRaceStateUrl(string apiOverride = null, string pathOverride = null)
        {
            string fullUrlOverride = FirstNonEmpty(
                GetCommandLineArg("-grlUpdateRaceStateUrl", "--grl-update-race-state-url"),
                GetEnvVar("GRL_API_UPDATE_RACE_STATE_URL"));
            if (!string.IsNullOrEmpty(fullUrlOverride))
            {
                return TrimTrailingSlash(fullUrlOverride);
            }

            GRLNetworkConfig cfg = Instance;
            RuntimeJsonConfig json = GetRuntimeJsonConfig();
            string path = FirstNonEmpty(
                GetCommandLineArg("-grlUpdateRaceStatePath", "--grl-update-race-state-path"),
                GetEnvVar("GRL_API_UPDATE_RACE_STATE_PATH"),
                json?.updateRaceStatePath,
                pathOverride,
                cfg.updateRaceStatePath,
                DefaultUpdateRaceStatePath);

            return BuildApiUrl(path, apiOverride);
        }

        /// <summary>
        /// Resolves the full URL for archiving/soft-deleting a DB race record during rollback (POST /api/races/delete).
        /// </summary>
        public static string ResolveDeleteRaceUrl(string apiOverride = null, string pathOverride = null)
        {
            string fullUrlOverride = FirstNonEmpty(
                GetCommandLineArg("-grlDeleteRaceUrl", "--grl-delete-race-url"),
                GetEnvVar("GRL_API_DELETE_RACE_URL"));
            if (!string.IsNullOrEmpty(fullUrlOverride))
            {
                return TrimTrailingSlash(fullUrlOverride);
            }

            GRLNetworkConfig cfg = Instance;
            RuntimeJsonConfig json = GetRuntimeJsonConfig();
            string path = FirstNonEmpty(
                GetCommandLineArg("-grlDeleteRacePath", "--grl-delete-race-path"),
                GetEnvVar("GRL_API_DELETE_RACE_PATH"),
                json?.deleteRacePath,
                pathOverride,
                cfg.deleteRacePath,
                DefaultDeleteRacePath);

            return BuildApiUrl(path, apiOverride);
        }

        /// <summary>
        /// Resolves the full URL for stopping the Race Orchestrator (POST /api/races/{race_id}/stop_orchestrator).
        /// </summary>
        public static string ResolveOrchestratorStopUrl(string raceId, string orchestratorOverride = null, string apiOverride = null, string pathOverride = null)
        {
            string escapedRaceId = Uri.EscapeDataString(raceId ?? string.Empty);
            GRLNetworkConfig cfg = Instance;
            RuntimeJsonConfig json = GetRuntimeJsonConfig();

            string fullUrlOverride = FirstNonEmpty(
                GetCommandLineArg("-grlOrchestratorStopUrl", "--grl-orchestrator-stop-url"),
                GetEnvVar("GRL_ORCHESTRATOR_STOP_URL"));
            if (!string.IsNullOrEmpty(fullUrlOverride))
            {
                return TrimTrailingSlash(ApplyRaceIdTemplate(fullUrlOverride, escapedRaceId, appendIfMissing: false));
            }

            string baseUrl = ResolveOrchestratorBaseUrl(orchestratorOverride, apiOverride);
            string stopPath = FirstNonEmpty(
                GetCommandLineArg("-grlOrchestratorStopPath", "--grl-orchestrator-stop-path"),
                GetEnvVar("GRL_ORCHESTRATOR_STOP_PATH"),
                json?.orchestratorStopPath,
                pathOverride,
                cfg.orchestratorStopPath,
                DefaultOrchestratorStopPath);

            string resolvedPath = ApplyRaceIdTemplate(stopPath, escapedRaceId, appendIfMissing: false);
            return CombineUrl(baseUrl, resolvedPath);
        }

        /// <summary>
        /// Resolves the base URL for the Orchestrator API (falls back to the REST API base URL if no separate Orchestrator base URL is set).
        /// </summary>
        public static string ResolveOrchestratorBaseUrl(string orchestratorOverride = null, string apiOverride = null)
        {
            GRLNetworkConfig cfg = Instance;
            RuntimeJsonConfig json = GetRuntimeJsonConfig();

            string explicitBase = FirstNonEmpty(
                GetCommandLineArg("-grlOrchestratorBaseUrl", "--grl-orchestrator-base-url"),
                GetEnvVar("GRL_ORCHESTRATOR_BASE_URL"),
                json?.orchestratorBaseUrl,
                orchestratorOverride,
                cfg.orchestratorBaseUrlOverride);

            if (!string.IsNullOrEmpty(explicitBase))
            {
                return TrimTrailingSlash(explicitBase);
            }

            return ResolveApiBaseUrl(apiOverride);
        }

        /// <summary>
        /// Resolves the full URL for starting the Race Orchestrator (Step 3).
        /// Supports {race_id}, {raceId}, or &lt;race_id&gt; placeholders (default: api/races/{race_id}/start_orchestrator).
        /// </summary>
        public static string ResolveOrchestratorStartUrl(string raceId, string orchestratorOverride = null, string apiOverride = null, string pathOverride = null)
        {
            string escapedRaceId = Uri.EscapeDataString(raceId ?? string.Empty);
            GRLNetworkConfig cfg = Instance;
            RuntimeJsonConfig json = GetRuntimeJsonConfig();

            string fullUrlOverride = FirstNonEmpty(
                GetCommandLineArg("-grlOrchestratorStartUrl", "--grl-orchestrator-start-url"),
                GetEnvVar("GRL_ORCHESTRATOR_START_URL"),
                json?.orchestratorStartUrl);
            if (!string.IsNullOrEmpty(fullUrlOverride))
            {
                return TrimTrailingSlash(ApplyRaceIdTemplate(fullUrlOverride, escapedRaceId, appendIfMissing: false));
            }

            string baseUrl = ResolveOrchestratorBaseUrl(orchestratorOverride, apiOverride);
            string startPath = FirstNonEmpty(
                GetCommandLineArg("-grlOrchestratorStartPath", "--grl-orchestrator-start-path"),
                GetEnvVar("GRL_ORCHESTRATOR_START_PATH"),
                json?.orchestratorStartPath,
                pathOverride,
                cfg.orchestratorStartPath,
                DefaultOrchestratorStartPath);

            string resolvedPath = ApplyRaceIdTemplate(startPath, escapedRaceId, appendIfMissing: false);
            return CombineUrl(baseUrl, resolvedPath);
        }

        /// <summary>
        /// Resolves the MQTT broker hostname or IP address.
        /// Returns empty string if no broker host is configured.
        /// </summary>
        public static string ResolveMqttBrokerAddress(string componentOverride = null)
        {
            GRLNetworkConfig cfg = Instance;
            RuntimeJsonConfig json = GetRuntimeJsonConfig();

            string resolved = FirstNonEmpty(
                GetCommandLineArg("-grlMqttHost", "--grl-mqtt-host", "-grlMqttBrokerAddress", "--grl-mqtt-broker-address"),
                GetEnvVar("GRL_MQTT_BROKER_ADDRESS"),
                GetEnvVar("GRL_MQTT_HOST"),
                GetEnvVar("MQTT_BROKER_ADDRESS"),
                GetCommandLineArg("-grlServerHost", "--grl-server-host"),
                GetEnvVar("GRL_SERVER_HOST"),
                json?.mqttBrokerAddress,
                json?.mqttHost,
                json?.serverHost,
                componentOverride,
                cfg.mqttHostOverride,
                cfg.serverHost);

            string host = ExtractHostName(resolved);
            if (string.IsNullOrEmpty(host) && !_missingMqttHostLogged)
            {
                _missingMqttHostLogged = true;
                Debug.LogError(
                    "[GRLNetworkConfig] MQTT broker address is not configured. " +
                    "Set GRL_MQTT_BROKER_ADDRESS / GRL_SERVER_HOST (env/CLI), grl_config.json, or Assets/Resources/GRLNetworkConfig.asset.");
            }

            return host;
        }

        /// <summary>
        /// Resolves the MQTT broker port. Pass 0 (or negative) for componentOverride to inherit from config.
        /// </summary>
        public static int ResolveMqttBrokerPort(int componentOverride = 0)
        {
            GRLNetworkConfig cfg = Instance;
            RuntimeJsonConfig json = GetRuntimeJsonConfig();

            int? cliOrEnvPort = TryParseOptionalInt(FirstNonEmpty(
                GetCommandLineArg("-grlMqttPort", "--grl-mqtt-port", "-grlMqttBrokerPort", "--grl-mqtt-broker-port"),
                GetEnvVar("GRL_MQTT_BROKER_PORT"),
                GetEnvVar("GRL_MQTT_PORT"),
                GetEnvVar("MQTT_BROKER_PORT")));
            if (cliOrEnvPort.HasValue && cliOrEnvPort.Value > 0)
            {
                return cliOrEnvPort.Value;
            }

            if (json != null)
            {
                if (json.mqttBrokerPort > 0) return json.mqttBrokerPort;
                if (json.mqttPort > 0) return json.mqttPort;
            }

            if (componentOverride > 0)
            {
                return componentOverride;
            }

            return cfg.mqttPort > 0 ? cfg.mqttPort : DefaultMqttPort;
        }

        /// <summary>
        /// Resolves whether MQTT should use TLS encryption.
        /// </summary>
        public static bool ResolveMqttEncrypted(bool componentValue)
        {
            GRLNetworkConfig cfg = Instance;
            RuntimeJsonConfig json = GetRuntimeJsonConfig();

            bool? cliOrEnv = TryParseOptionalBool(FirstNonEmpty(
                GetCommandLineArg("-grlMqttEncrypted", "--grl-mqtt-encrypted"),
                GetEnvVar("GRL_MQTT_ENCRYPTED")));
            if (cliOrEnv.HasValue)
            {
                return cliOrEnv.Value;
            }

            bool? jsonEncrypted = TryParseOptionalBool(json?.mqttEncrypted);
            if (jsonEncrypted.HasValue)
            {
                return jsonEncrypted.Value;
            }

            return componentValue || cfg.mqttEncrypted;
        }

        private static string CombineUrl(string baseUrl, string relativePath)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                return string.Empty;
            }

            string cleanBase = TrimTrailingSlash(baseUrl);
            if (string.IsNullOrWhiteSpace(relativePath))
            {
                return cleanBase;
            }

            string trimmedPath = relativePath.Trim();
            if (trimmedPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmedPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return TrimTrailingSlash(trimmedPath);
            }

            string cleanPath = trimmedPath.TrimStart('/');
            if (cleanBase.EndsWith("/" + cleanPath, StringComparison.OrdinalIgnoreCase))
            {
                return cleanBase;
            }

            if (cleanBase.EndsWith("/api", StringComparison.OrdinalIgnoreCase) &&
                cleanPath.StartsWith("api/", StringComparison.OrdinalIgnoreCase))
            {
                cleanPath = cleanPath.Substring(4);
            }

            return $"{cleanBase}/{cleanPath}";
        }

        private static string ApplyRaceIdTemplate(string template, string escapedRaceId, bool appendIfMissing = true)
        {
            if (string.IsNullOrWhiteSpace(template)) return string.Empty;
            if (template.Contains("{race_id}"))
            {
                return template.Replace("{race_id}", escapedRaceId);
            }
            if (template.Contains("{raceId}"))
            {
                return template.Replace("{raceId}", escapedRaceId);
            }
            if (template.Contains("<race_id>"))
            {
                return template.Replace("<race_id>", escapedRaceId);
            }
            return appendIfMissing ? $"{TrimTrailingSlash(template)}/{escapedRaceId}" : template;
        }

        private static string ComposeBaseUrl(string scheme, string host, int port)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                return string.Empty;
            }

            string trimmedHost = host.Trim().TrimEnd('/');
            if (trimmedHost.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmedHost.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return trimmedHost;
            }

            string cleanScheme = string.IsNullOrWhiteSpace(scheme) ? DefaultApiScheme : scheme.Trim().TrimEnd(':', '/');
            if (trimmedHost.Contains(":"))
            {
                return $"{cleanScheme}://{trimmedHost}";
            }

            return port > 0 ? $"{cleanScheme}://{trimmedHost}:{port}" : $"{cleanScheme}://{trimmedHost}";
        }

        private static string ExtractHostName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

            string trimmed = raw.Trim();
            if (trimmed.Contains("://") && Uri.TryCreate(trimmed, UriKind.Absolute, out Uri parsed))
            {
                return parsed.Host;
            }

            int slashIdx = trimmed.IndexOf('/');
            if (slashIdx > 0)
            {
                trimmed = trimmed.Substring(0, slashIdx);
            }

            int colonIdx = trimmed.LastIndexOf(':');
            if (colonIdx > 0 && !trimmed.Contains("]"))
            {
                trimmed = trimmed.Substring(0, colonIdx);
            }

            return string.IsNullOrWhiteSpace(trimmed) ? string.Empty : trimmed;
        }

        private static string TrimTrailingSlash(string value)
        {
            return value.Trim().TrimEnd('/');
        }

        private static string FirstNonEmpty(params string[] candidates)
        {
            if (candidates == null) return null;
            for (int i = 0; i < candidates.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(candidates[i]))
                {
                    return candidates[i].Trim();
                }
            }
            return null;
        }

        private static string GetEnvVar(string name)
        {
            try
            {
                string value = Environment.GetEnvironmentVariable(name);
                return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            }
            catch
            {
                return null;
            }
        }

        private static string GetCommandLineArg(params string[] argNames)
        {
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                if (args == null || args.Length == 0) return null;

                for (int i = 0; i < args.Length; i++)
                {
                    string current = args[i];
                    if (string.IsNullOrEmpty(current)) continue;

                    for (int n = 0; n < argNames.Length; n++)
                    {
                        string key = argNames[n];
                        if (string.Equals(current, key, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                        {
                            string nextVal = args[i + 1];
                            if (!string.IsNullOrWhiteSpace(nextVal))
                            {
                                return nextVal.Trim();
                            }
                        }

                        string prefix = key + "=";
                        if (current.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            string inlineVal = current.Substring(prefix.Length);
                            if (!string.IsNullOrWhiteSpace(inlineVal))
                            {
                                return inlineVal.Trim();
                            }
                        }
                    }
                }
            }
            catch
            {
                // Ignore command line access errors on restricted platforms
            }

            return null;
        }

        private static int? TryParseOptionalInt(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            return int.TryParse(raw.Trim(), out int parsed) ? parsed : (int?)null;
        }

        private static bool? TryParseOptionalBool(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string normalized = raw.Trim();
            if (bool.TryParse(normalized, out bool parsed)) return parsed;
            if (normalized == "1") return true;
            if (normalized == "0") return false;
            return null;
        }

        private static RuntimeJsonConfig GetRuntimeJsonConfig()
        {
            if (_runtimeJsonLoaded) return _runtimeJson;
            _runtimeJsonLoaded = true;

            string[] candidatePaths =
            {
                TryCombinePath(Application.persistentDataPath, RuntimeConfigFileName),
                TryCombinePath(Application.streamingAssetsPath, RuntimeConfigFileName),
                TryCombinePath(Directory.GetCurrentDirectory(), RuntimeConfigFileName)
            };

            for (int i = 0; i < candidatePaths.Length; i++)
            {
                string path = candidatePaths[i];
                if (string.IsNullOrEmpty(path)) continue;

                try
                {
                    if (!File.Exists(path)) continue;

                    string content = File.ReadAllText(path);
                    if (string.IsNullOrWhiteSpace(content)) continue;

                    _runtimeJson = JsonUtility.FromJson<RuntimeJsonConfig>(content);
                    if (_runtimeJson != null)
                    {
                        Debug.Log($"[GRLNetworkConfig] Loaded runtime config override from: {path}");
                        return _runtimeJson;
                    }
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[GRLNetworkConfig] Failed to read runtime config at '{path}': {e.Message}");
                }
            }

            return null;
        }

        private static string TryCombinePath(string folder, string fileName)
        {
            if (string.IsNullOrWhiteSpace(folder)) return null;
            if (folder.Contains("://")) return null;
            try
            {
                return Path.Combine(folder, fileName);
            }
            catch
            {
                return null;
            }
        }
    }
}
