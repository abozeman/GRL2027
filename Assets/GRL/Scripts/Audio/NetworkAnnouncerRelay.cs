using System;
using System.Collections.Concurrent;
using Fusion;
using UnityEngine;

namespace GRL.Audio
{
    /// <summary>
    /// 100% pure Photon Fusion NetworkBehaviour relay for live race announcer broadcasts.
    /// Zero MQTT dependencies and zero Meta/MRUK/OpenXR dependencies so this script can be
    /// copied byte-for-byte into GRL2027WebXR with an identical Photon Fusion Network Contract.
    ///
    /// Server-side callers (e.g., ServerAnnouncerMqttSubscriber / GameManager on Runner.IsServer)
    /// call BroadcastAnnouncement(...), which dispatches RPC_BroadcastAnnouncement to all clients.
    /// Headless/Server instances never download or play audio; only clients (!Runner.IsServer) receive events.
    /// </summary>
    public class NetworkAnnouncerRelay : NetworkBehaviour
    {
        private const int MaxRpcTextLength = 512;
        private const int MaxRpcUrlLength = 512;

        /// <summary>
        /// Local client-only event invoked when an announcement RPC arrives on a client (!Runner.IsServer).
        /// Signature: (lang, eventType, audioUrl, subtitleText, unixTimestamp).
        /// </summary>
        public event Action<string, string, string, string, double> OnAnnouncementReceived;

        /// <summary>
        /// Static client-only convenience event for listeners not directly bound to a specific relay instance.
        /// Signature: (sourceRelay, lang, eventType, audioUrl, subtitleText, unixTimestamp).
        /// </summary>
        public static event Action<NetworkAnnouncerRelay, string, string, string, string, double> OnAnyAnnouncementReceived;

        private struct QueuedBroadcast
        {
            public string Lang;
            public string EventType;
            public string AudioUrl;
            public string SubtitleText;
            public double UnixTimestamp;
        }

        private readonly ConcurrentQueue<QueuedBroadcast> _serverOutboundQueue = new ConcurrentQueue<QueuedBroadcast>();

        public override void Despawned(NetworkRunner runner, bool hasState)
        {
            while (_serverOutboundQueue.TryDequeue(out _)) { }
        }

        /// <summary>
        /// Server-side entry point called by ServerAnnouncerMqttSubscriber when a scoped room
        /// MQTT announcement arrives on race/{sessionName}/audio/#. Thread-safe; flushes via
        /// Fusion Reliable RPC on the next FixedUpdateNetwork tick.
        /// </summary>
        public void BroadcastAnnouncement(
            string lang,
            string eventType,
            string audioUrl,
            string subtitleText,
            double unixTimestamp)
        {
            if (Runner == null || !Runner.IsServer)
            {
                return;
            }

            _serverOutboundQueue.Enqueue(new QueuedBroadcast
            {
                Lang = Clamp(lang, 32),
                EventType = Clamp(eventType, 128),
                AudioUrl = Clamp(audioUrl, MaxRpcUrlLength),
                SubtitleText = Clamp(subtitleText, MaxRpcTextLength),
                UnixTimestamp = unixTimestamp
            });
        }

        public override void FixedUpdateNetwork()
        {
            if (Runner == null || !Runner.IsServer || Object == null || !Object.IsValid || !HasStateAuthority)
            {
                return;
            }

            while (_serverOutboundQueue.TryDequeue(out QueuedBroadcast msg))
            {
                RPC_BroadcastAnnouncement(
                    msg.Lang,
                    msg.EventType,
                    msg.AudioUrl,
                    msg.SubtitleText,
                    msg.UnixTimestamp);
            }
        }

        /// <summary>
        /// Shared Photon Fusion RPC contract (identical across GRL2027 Quest/Server and GRL2027WebXR).
        /// Server / headless batch-mode instances immediately exit and never download or play audio.
        /// </summary>
        [Rpc(RpcSources.StateAuthority, RpcTargets.All)]
        public void RPC_BroadcastAnnouncement(
            string lang,
            string eventType,
            string audioUrl,
            string subtitleText,
            double unixTimestamp)
        {
            if (Runner == null || Runner.IsServer || Application.isBatchMode)
            {
                return;
            }

            Debug.Log($"[NetworkAnnouncerRelay] Client received RPC_BroadcastAnnouncement | lang={lang} | event={eventType} | url={audioUrl}");

            OnAnnouncementReceived?.Invoke(lang, eventType, audioUrl, subtitleText, unixTimestamp);
            OnAnyAnnouncementReceived?.Invoke(this, lang, eventType, audioUrl, subtitleText, unixTimestamp);
        }

        private static string Clamp(string value, int maxLen)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Length <= maxLen ? value : value.Substring(0, maxLen);
        }
    }
}
