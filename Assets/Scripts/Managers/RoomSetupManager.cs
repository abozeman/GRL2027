using Assets.GRL.Scripts.Managers;
using Assets.Scripts.Config;
using Assets.Scripts.Models;
using Meta.XR.MRUtilityKit;
using Newtonsoft.Json;
using RestClient.Core;
using RestClient.Core.Models;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using static Meta.XR.MRUtilityKit.MRUK;

public class RoomSetupManager : MonoBehaviour
{
    [Tooltip("Optional REST API base URL override. Leave blank to use GRLNetworkConfig / environment variables.")]
    [SerializeField]
    private string baseUrl = "";
    public GameObject raceUIButtonContainer;
    public GameObject raceButtonPrefab;
    public GameObject _targetButton { get; set; }
    public TextAsset WarehouseJSON;
    public LobbyTrackPlacementManager trackPlacementManager;

    private void OnEnable()
    {
        if (trackPlacementManager != null)
        {
            trackPlacementManager.OnPlacementSpotSelected += HandleSpotSelected;
        }
    }

    private void OnDisable()
    {
        if (trackPlacementManager != null)
        {
            trackPlacementManager.OnPlacementSpotSelected -= HandleSpotSelected;
        }
    }

    private void HandleSpotSelected()
    {
        Debug.Log("[RoomSetupManager] Placement spot selected externally.");
    }

    private async void Start()
    {
        if (MRUK.Instance != null)
            MRUK.Instance.RoomCreatedEvent.AddListener(OnRoomReady);

        await InitializeRoom();
    }

    private void OnDestroy()
    {
        if (MRUK.Instance != null)
        {
            MRUK.Instance.RoomCreatedEvent.RemoveListener(OnRoomReady);
        }
    }

    public async Task InitializeRoom()
    {
        Debug.Log("[MRUK] Attempting to load existing room data from headset...");
        bool success = await LoadRoomAsync();

        if (success)
        {
            Debug.Log("[MRUK] Room loaded successfully! Ready for gameplay.");
        }
        else
        {
            Debug.Log("[MRUK] No valid room found. Triggering Meta OS Space Setup...");
            await TriggerRoomScan();
        }
    }

    private async Task<bool> LoadRoomAsync()
    {
        try
        {
            if (WarehouseJSON == null) return false;
            var result = await MRUK.Instance.LoadSceneFromJsonString(WarehouseJSON.text);
            return result == LoadDeviceResult.Success;
        }
        catch (System.Exception e)
        {
            Debug.LogWarning($"[MRUK] Failed to load scene from device: {e.Message}");
            return false;
        }
    }

    private async Task TriggerRoomScan()
    {
        Debug.Log("[MRUK] Triggering Meta OS Space Setup...");
        bool captureRequested = await OVRScene.RequestSpaceSetup();

        if (!captureRequested)
        {
            Debug.LogError("[MRUK] Failed to launch Space Setup. Ensure 'Scene' permission is enabled in Edit > Project Settings > OVRManager.");
        }
    }

    private void OnRoomReady(MRUKRoom room)
    {
        Debug.Log($"[MRUK] Room generated successfully! Found {room.Anchors.Count} anchors.");
        GetComponent<LobbyCameraAndUIPositioner>()?.ApplyPostRoomLoadLayout();
    }

    public void GetRaces()
    {
        Debug.Log("Initiating API call to get races from the database...");
        string apiUrl = GRLNetworkConfig.BuildApiUrl("api/racelist", baseUrl);
        StartCoroutine(RestWebClient.Instance.HttpGet(apiUrl, (r) => OnRequestComplete(r)));
    }

    private async Task OnRequestComplete(Response response)
    {
        Debug.Log($"Status Code: {response.StatusCode}");

        if (!string.IsNullOrEmpty(response.Error))
        {
            Debug.LogError($"API Error: {response.Error}");
            return;
        }

        if (!string.IsNullOrEmpty(response.Data))
        {
            await PopulateUIButtons(response.Data);
        }
    }

    private async Task PopulateUIButtons(string responseData)
    {
        RaceList raceList = JsonConvert.DeserializeObject<RaceList>(responseData);

        if (raceList != null && raceList.result == "success" && raceList.data != null)
        {
            Debug.Log($"Successfully deserialized {raceList.data.Length} races.");

            foreach (Race race in raceList.data)
            {
                Debug.Log($"Lobby: {race.lobby_name} | Room: {race.room_name} | Status: {race.status} | TrackId: {race.track_id}");

                GameObject raceButton = Instantiate(raceButtonPrefab, raceUIButtonContainer.transform);
                var clickHandler = raceButton.GetComponent<GRLRaceButtonClickHandller>();
                if (clickHandler != null)
                {
                    clickHandler._raceInfo = race;
                }

                raceButton.transform.localScale = Vector3.one;

                TMPro.TextMeshProUGUI[] buttonTexts = raceButton.GetComponentsInChildren<TMPro.TextMeshProUGUI>();
                foreach (TMPro.TextMeshProUGUI textItem in buttonTexts)
                {
                    switch (textItem.gameObject.name)
                    {
                        case "Session":
                            textItem.text = race.lobby_name;
                            break;
                        case "Name":
                            textItem.text = race.room_name;
                            break;
                        case "Status":
                            textItem.text = race.status;
                            break;
                    }
                }
            }
        }

        await Task.CompletedTask;
    }

    public List<GRLRaceButtonClickHandller> GetActiveRaceButtons()
    {
        var activeButtons = new List<GRLRaceButtonClickHandller>();
        if (raceUIButtonContainer == null) return activeButtons;

        GRLRaceButtonClickHandller[] buttons =
            raceUIButtonContainer.GetComponentsInChildren<GRLRaceButtonClickHandller>(true);

        foreach (var btn in buttons)
        {
            if (btn != null && btn._raceInfo != null && btn._raceInfo.status != "FINISHED")
            {
                activeButtons.Add(btn);
            }
        }

        return activeButtons;
    }
}