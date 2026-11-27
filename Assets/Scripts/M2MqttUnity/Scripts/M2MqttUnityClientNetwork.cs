using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using uPLibrary.Networking.M2Mqtt;
using uPLibrary.Networking.M2Mqtt.Messages;
using Assets.Scripts.Config;
using Fusion;

namespace M2MqttUnity
{
    public class M2MqttUnityClientNetwork : MonoBehaviour // Stripped from SimulationBehaviour to act as a pure global Singleton
    {
        public static M2MqttUnityClientNetwork Instance { get; private set; }

        // Public event that passes the topic and raw byte array to any subscribers
        public event Action<string, byte[]> OnMessageReceived;
        public event Action ConnectionSucceeded;

        [Header("MQTT broker configuration")]
        [Tooltip("Optional broker host override. Leave blank to use GRLNetworkConfig / environment variables.")]
        public string brokerAddress = "";
        [Tooltip("Optional broker port override. Set to 0 to use GRLNetworkConfig / environment variables.")]
        public int brokerPort = 0;
        public bool isEncrypted = false;

        [Header("Connection parameters")]
        public int connectionDelay = 500;
        public int timeoutOnConnection = MqttSettings.MQTT_CONNECT_TIMEOUT;
        public bool autoConnect = true;
        public string mqttUserName = null;
        public string mqttPassword = null;
        private string clientId = null;

        public MqttClient client;
        private List<MqttMsgPublishEventArgs> messageQueue1 = new List<MqttMsgPublishEventArgs>();
        private List<MqttMsgPublishEventArgs> messageQueue2 = new List<MqttMsgPublishEventArgs>();
        private List<MqttMsgPublishEventArgs> frontMessageQueue = null;
        private List<MqttMsgPublishEventArgs> backMessageQueue = null;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            DontDestroyOnLoad(gameObject); // Ensures the connection survives scene transitions

            frontMessageQueue = messageQueue1;
            backMessageQueue = messageQueue2;
        }

        private void Start()
        {
            if (autoConnect) Connect();
        }

        public void Connect()
        {
            if (client == null || !client.IsConnected) StartCoroutine(DoConnect());
        }

        public void Disconnect()
        {
            if (client != null && client.IsConnected) StartCoroutine(DoDisconnect());
        }

        public void SubscribeToTopic(string topic)
        {
            if (client != null && client.IsConnected)
                client.Subscribe(new string[] { topic }, new byte[] { MqttMsgBase.QOS_LEVEL_EXACTLY_ONCE });
        }

        public void UnsubscribeFromTopic(string topic)
        {
            if (client != null && client.IsConnected)
                client.Unsubscribe(new string[] { topic });
        }

        private void Update()
        {
            if (Instance != this) return;
            SwapMqttMessageQueues();
            ProcessMqttMessageBackgroundQueue();
            SwapMqttMessageQueues();
            ProcessMqttMessageBackgroundQueue();
        }

        private void ProcessMqttMessageBackgroundQueue()
        {
            try
            {
                foreach (MqttMsgPublishEventArgs msg in backMessageQueue)
                {
                    OnMessageReceived?.Invoke(msg.Topic, msg.Message);
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"[MQTT] Message dispatch failed: {e}");
            }
            finally
            {
                // This guarantees the queue is wiped every single time, 
                // preventing the infinite loop!
                backMessageQueue.Clear();
            }
        }

        private void SwapMqttMessageQueues()
        {
            frontMessageQueue = frontMessageQueue == messageQueue1 ? messageQueue2 : messageQueue1;
            backMessageQueue = backMessageQueue == messageQueue1 ? messageQueue2 : messageQueue1;
        }

        private void OnMqttMessageReceived(object sender, MqttMsgPublishEventArgs msg)
        {
            frontMessageQueue.Add(msg);
        }

        public IEnumerator DoConnect()
        {
            yield return new WaitForSecondsRealtime(connectionDelay / 1000f);

            string activeBrokerAddress = GRLNetworkConfig.ResolveMqttBrokerAddress(brokerAddress);
            int activeBrokerPort = GRLNetworkConfig.ResolveMqttBrokerPort(brokerPort);
            bool activeEncrypted = GRLNetworkConfig.ResolveMqttEncrypted(isEncrypted);

            if (string.IsNullOrWhiteSpace(activeBrokerAddress))
            {
                Debug.LogError("[MQTT] Cannot connect: MQTT broker address is not configured. Set GRL_MQTT_BROKER_ADDRESS / GRL_SERVER_HOST, grl_config.json, or Assets/Resources/GRLNetworkConfig.asset.");
                yield break;
            }

            if (client == null)
            {
                client = new MqttClient(activeBrokerAddress, activeBrokerPort, activeEncrypted, null, null, activeEncrypted ? MqttSslProtocols.TLSv1_2 : MqttSslProtocols.None);
            }

            client.Settings.TimeoutOnConnection = timeoutOnConnection;

            // --- NEW LOGIC: Force a unique Client ID ---
            string envType = System.Environment.GetEnvironmentVariable("SERVER_TYPE");
            if (string.IsNullOrEmpty(envType)) envType = "unknown_server";

            // Overwrite any Inspector values with a guaranteed unique string
            clientId = $"GRL_{envType}_{Guid.NewGuid().ToString().Substring(0, 8)}";
            // -------------------------------------------

            try
            {
                client.Connect(clientId, mqttUserName, mqttPassword);
                if (client.IsConnected)
                {
                    client.MqttMsgPublishReceived += OnMqttMessageReceived;
                    Debug.Log($"[MQTT] Global Client Connected to {activeBrokerAddress}:{activeBrokerPort} as {clientId}");
                    ConnectionSucceeded?.Invoke();
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"[MQTT] Connection Failed: {e}");
            }
        }

        private IEnumerator DoDisconnect()
        {
            yield return new WaitForEndOfFrame();
            if (client != null)
            {
                client.Disconnect();
                client.MqttMsgPublishReceived -= OnMqttMessageReceived;
                client = null;
            }
        }
    }
}