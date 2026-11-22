using System;
using System.Text;
using System.Threading.Tasks;
using Fusion;
using Fusion.Sockets;
using M2MqttUnity;
using Newtonsoft.Json;
using UnityEngine;

public class SingleSceneMultiPeerTester : MonoBehaviour
{
    [Header("1. Existing Fusion Runner Prefabs")]
    [Tooltip("Your existing Server Runner prefab (contains GameManager / server setup).")]
    public NetworkRunner ServerRunnerPrefab;

    [Tooltip("Your existing Client Runner prefab.")]
    public NetworkRunner ClientRunnerPrefab;

    [Header("2. Session / Room Config")]
    public string TestSessionName = "GRL_SingleScene_Test";
    public string CustomLobbyName = "TestLobby";
    public int PlayerCount = 4;
    public bool AutoStartServerAndClient = true;
    public bool UseDynamicServerPort = true;
    public ushort FixedServerPort = 27015;

    [Header("3. Race State MQTT Publisher")]
    [Tooltip("Optional override. If blank, publishes to race/{SessionName}/state (or active runner session).")]
    public string OverrideMqttTopic = "";

    [Tooltip("PRE_RACE, COUNTDOWN, FINAL_COUNTDOWN, IN_PROGRESS, FINISHED")]
    public string TargetRaceState = "COUNTDOWN";

    [Tooltip("Optional started_at epoch seconds. If <= 0, uses current UTC epoch seconds.")]
    public double StartedAtEpoch = 0;

    [Header("Active Runner References (Runtime)")]
    [SerializeField] private NetworkRunner _activeServerRunner;
    [SerializeField] private NetworkRunner _activeClientRunner;

    public NetworkRunner ActiveServerRunner => _activeServerRunner;
    public NetworkRunner ActiveClientRunner => _activeClientRunner;

    private struct RaceStatePayload
    {
        [JsonProperty("state")]
        public string state;

        [JsonProperty("started_at")]
        public double started_at;
    }

    private async void Start()
    {
        if (AutoStartServerAndClient)
        {
            await StartServerAndClientAsync();
        }
    }

    [ContextMenu("1. Start Server + Client")]
    public async void StartServerAndClientMenu()
    {
        await StartServerAndClientAsync();
    }

    [ContextMenu("2. Start Client Only")]
    public async void StartClientOnlyMenu()
    {
        await StartClientAsync();
    }

    [ContextMenu("3. Publish Race State Over MQTT")]
    public void PublishRaceStateMenu()
    {
        PublishRaceStateToMqtt();
    }

    public async Task StartServerAndClientAsync()
    {
        bool serverReady = await StartServerAsync();
        if (!serverReady) return;

        // Brief pause so the server session is up before the client joins
        await Task.Delay(250);

        await StartClientAsync();
    }

    public async Task<bool> StartServerAsync()
    {
        if (_activeServerRunner != null && _activeServerRunner.IsRunning)
        {
            return true;
        }

        if (ServerRunnerPrefab == null)
        {
            Debug.LogError("[MultiPeerTester] ServerRunnerPrefab is not assigned.");
            return false;
        }

        NetworkRunner runner = Instantiate(ServerRunnerPrefab);
        runner.name = "Test_Server_Runner";
        runner.ProvideInput = false;

        var sceneManager = runner.gameObject.GetComponent<NetworkSceneManagerDefault>();
        if (sceneManager == null)
        {
            sceneManager = runner.gameObject.AddComponent<NetworkSceneManagerDefault>();
        }

        var args = new StartGameArgs
        {
            GameMode = GameMode.Server,
            SessionName = TestSessionName,
            CustomLobbyName = CustomLobbyName,
            PlayerCount = PlayerCount,
            SceneManager = sceneManager
        };

        if (UseDynamicServerPort)
        {
            args.Address = NetAddress.Any(0);
        }
        else
        {
            args.Address = NetAddress.Any(FixedServerPort);
        }

        Debug.Log($"[MultiPeerTester] Starting SERVER runner in session '{TestSessionName}'...");
        StartGameResult result = await runner.StartGame(args);

        if (!result.Ok)
        {
            Debug.LogError($"[MultiPeerTester] Server failed to start: {result.ShutdownReason} ({result.ErrorMessage})");
            Destroy(runner.gameObject);
            return false;
        }

        _activeServerRunner = runner;
        Debug.Log($"[MultiPeerTester] SERVER runner active in session '{_activeServerRunner.SessionInfo.Name}'.");
        return true;
    }

    public async Task<bool> StartClientAsync()
    {
        if (_activeClientRunner != null && _activeClientRunner.IsRunning)
        {
            return true;
        }

        if (ClientRunnerPrefab == null)
        {
            Debug.LogError("[MultiPeerTester] ClientRunnerPrefab is not assigned.");
            return false;
        }

        string targetSession = TestSessionName;
        if (_activeServerRunner != null && _activeServerRunner.SessionInfo != null && _activeServerRunner.SessionInfo.IsValid)
        {
            targetSession = _activeServerRunner.SessionInfo.Name;
        }

        NetworkRunner clientRunner = Instantiate(ClientRunnerPrefab);
        clientRunner.name = "Test_Client_Runner";
        clientRunner.ProvideInput = true;

        var sceneManager = clientRunner.gameObject.GetComponent<NetworkSceneManagerDefault>();
        if (sceneManager == null)
        {
            sceneManager = clientRunner.gameObject.AddComponent<NetworkSceneManagerDefault>();
        }

        var clientArgs = new StartGameArgs
        {
            GameMode = GameMode.Client,
            SessionName = targetSession,
            CustomLobbyName = CustomLobbyName,
            SceneManager = sceneManager
        };

        Debug.Log($"[MultiPeerTester] Starting CLIENT runner joining session '{targetSession}'...");
        StartGameResult result = await clientRunner.StartGame(clientArgs);

        if (!result.Ok)
        {
            Debug.LogError($"[MultiPeerTester] Client failed to join: {result.ShutdownReason} ({result.ErrorMessage})");
            Destroy(clientRunner.gameObject);
            return false;
        }

        _activeClientRunner = clientRunner;
        Debug.Log($"[MultiPeerTester] CLIENT runner joined session '{targetSession}'.");
        return true;
    }

    public void PublishRaceStateToMqtt()
    {
        var mqtt = M2MqttUnityClientNetwork.Instance;
        if (mqtt == null || mqtt.client == null)
        {
            Debug.LogError("[MultiPeerTester] M2MqttUnityClientNetwork.Instance or mqtt.client is null.");
            return;
        }

        string sessionForTopic = TestSessionName;
        if (_activeServerRunner != null && _activeServerRunner.SessionInfo != null && _activeServerRunner.SessionInfo.IsValid)
        {
            sessionForTopic = _activeServerRunner.SessionInfo.Name;
        }

        string topic = string.IsNullOrWhiteSpace(OverrideMqttTopic)
            ? $"race/{sessionForTopic}/state"
            : OverrideMqttTopic.Trim();

        double timestamp = StartedAtEpoch > 0
            ? StartedAtEpoch
            : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

        var payload = new RaceStatePayload
        {
            state = TargetRaceState.Trim(),
            started_at = timestamp
        };

        string json = JsonConvert.SerializeObject(payload);
        byte[] bytes = Encoding.UTF8.GetBytes(json);

        mqtt.client.Publish(topic, bytes);
        Debug.Log($"[MultiPeerTester] Published MQTT to '{topic}': {json}");
    }

    private async void OnDestroy()
    {
        if (_activeClientRunner != null)
        {
            await _activeClientRunner.Shutdown();
        }

        if (_activeServerRunner != null)
        {
            await _activeServerRunner.Shutdown();
        }
    }
}