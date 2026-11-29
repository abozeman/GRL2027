using UnityEngine;
using UnityEngine.SceneManagement;
using Meta.XR.MRUtilityKit;

public class LocalXRPersistence : MonoBehaviour
{
    public static LocalXRPersistence Instance;

    [Header("Selected Anchor & Target Track")]
    public Transform selectedTrackAnchor;
    public float selectedPreviewScale = 1.0f;
    public string trackGameObjectName = "RaceTrackShell1";

    [Header("Preview Container (Outside MRUK Hierarchy)")]
    [Tooltip("Optional child Transform under this root. Auto-created if left empty.")]
    public Transform previewContainer;

    // Store initial local pose so we can reset if the player returns to the Lobby
    private Vector3 _initialRootPosition;
    private Quaternion _initialRootRotation;

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }

        Instance = this;
        _initialRootPosition = transform.position;
        _initialRootRotation = transform.rotation;

        transform.SetParent(null);
        DontDestroyOnLoad(gameObject);

        GetOrCreatePreviewContainer();
    }

    private void OnEnable()
    {
        SceneManager.sceneLoaded += OnSceneLoaded;
    }

    private void OnDisable()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded;
    }

    public Transform GetOrCreatePreviewContainer()
    {
        if (previewContainer != null)
        {
            if (previewContainer.parent != transform)
            {
                previewContainer.SetParent(transform, true);
            }
            return previewContainer;
        }

        Transform existing = transform.Find("TrackPreviewContainer");
        if (existing != null)
        {
            previewContainer = existing;
            return previewContainer;
        }

        GameObject containerObj = new GameObject("TrackPreviewContainer");
        containerObj.transform.SetParent(transform, false);
        containerObj.transform.localPosition = Vector3.zero;
        containerObj.transform.localRotation = Quaternion.identity;
        containerObj.transform.localScale = Vector3.one;

        previewContainer = containerObj.transform;
        return previewContainer;
    }

    public void SetPreviewsVisible(bool isVisible)
    {
        Transform container = GetOrCreatePreviewContainer();
        if (container != null && container.gameObject.activeSelf != isVisible)
        {
            container.gameObject.SetActive(isVisible);
        }
    }

    public void SetTargetTrackAnchor(Transform anchorTransform, float previewScale = 1.0f)
    {
        selectedTrackAnchor = anchorTransform;
        selectedPreviewScale = Mathf.Max(0.01f, previewScale);
    }

    // Kept for compatibility if called, but avoids reparenting MRUKRoom while MRUKAnchor.Update runs
    public void CorralRoomBeforeTransition()
    {
        if (MRUK.Instance != null && MRUK.Instance.GetCurrentRoom() != null)
        {
            Transform roomTransform = MRUK.Instance.GetCurrentRoom().transform;

            if (roomTransform.parent != this.transform)
            {
                roomTransform.SetParent(this.transform, true);
                Debug.Log("[XR Persistence] Corralled MRUKRoom into LocalXRPersistence.");
            }
        }
        else
        {
            Debug.LogWarning("[XR Persistence] No MRUKRoom found to corral.");
        }
    }

    private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        if (scene.name == "GRLGame")
        {
            // Hide previews by default when entering active race play; show later if needed
            SetPreviewsVisible(false);
            AlignRoomToTrack(scene);
        }
        else if (scene.name == "GRLLobby")
        {
            var framer = GetComponent<TrackCameraFramer>();
            if (framer != null)
            {
                framer.StopCarFollow();
                framer.CancelCameraTransition();
            }

            transform.position = _initialRootPosition;
            transform.rotation = _initialRootRotation;
            SetPreviewsVisible(true);

            var placementManager = FindAnyObjectByType<LobbyTrackPlacementManager>();
            if (placementManager != null && MRUK.Instance != null)
            {
                placementManager.PopulateValidTrackSpots(MRUK.Instance.GetCurrentRoom());
            }
        }
    }

    private void AlignRoomToTrack(Scene loadedScene)
    {
        if (selectedTrackAnchor == null)
        {
            Debug.LogError("[Inverse Snap] No track anchor was selected in the lobby!");
            return;
        }

        GameObject trackObject = FindInRunnerScene(loadedScene, trackGameObjectName);

        if (trackObject == null)
        {
            Debug.LogError($"[Inverse Snap] Could not find '{trackGameObjectName}' in game scene!");
            return;
        }

        Transform networkedTrack = trackObject.transform;
        networkedTrack.localScale = Vector3.one * selectedPreviewScale;

        float rotationOffset = networkedTrack.eulerAngles.y - selectedTrackAnchor.eulerAngles.y;
        transform.RotateAround(selectedTrackAnchor.position, Vector3.up, rotationOffset);

        Vector3 positionOffset = networkedTrack.position - selectedTrackAnchor.position;
        transform.position += positionOffset;

        Debug.Log($"[Inverse Snap] Aligned physical anchor '{selectedTrackAnchor.name}' to '{trackGameObjectName}'.");

        var framer = GetComponent<TrackCameraFramer>();
        if (framer != null)
        {
            framer.trackTarget = networkedTrack;
            framer.FrameTrackView();
        }
    }

    private GameObject FindInRunnerScene(Scene loadedScene, string objectName)
    {
        foreach (var rootObj in loadedScene.GetRootGameObjects())
        {
            Transform[] transforms = rootObj.GetComponentsInChildren<Transform>(true);
            foreach (Transform t in transforms)
            {
                if (t.name == objectName) return t.gameObject;
            }
        }
        return null;
    }
}