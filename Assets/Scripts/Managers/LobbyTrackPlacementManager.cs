using System;
using System.Collections.Generic;
using System.Linq;
using Meta.XR.MRUtilityKit;
using UnityEngine;

public class LobbyTrackPlacementManager : MonoBehaviour
{
    public event Action OnPlacementSpotSelected;

    public enum PlacementSortMode
    {
        LargestArea,
        ClosestDistance,
        OptimalHybrid
    }

    [Header("MRUK & Preview Setup")]
    public GameObject trackPreviewPrefab;
    public MRUKAnchor.SceneLabels validLabels = MRUKAnchor.SceneLabels.TABLE | MRUKAnchor.SceneLabels.FLOOR;
    [Tooltip("Clearance buffer in meters (0.05 = 5 cm)")]
    public float surfaceClearanceDistance = 0.05f;

    [Tooltip("Candidate scale multipliers tested from largest to smallest per anchor (e.g., 1.0 = 100%, 0.1 = 10%)")]
    public float[] candidateScales = new float[] { 1.0f, 0.75f, 0.5f, 0.35f, 0.25f, 0.15f, 0.10f };

    [Header("Sorting Logic")]
    public PlacementSortMode currentSortMode = PlacementSortMode.OptimalHybrid;

    [Tooltip("Maximum angle (degrees) off-center to be considered 'in view'")]
    public float maxFieldOfViewAngle = 75f;

    [Header("Lobby Camera & UI Layout")]
    public bool autoFrameSpotsInLobby = true;
    public LobbyCameraAndUIPositioner cameraAndUIPositioner;

    private List<GameObject> _spawnedPreviews = new List<GameObject>();
    private List<Transform> _candidateAnchors = new List<Transform>();
    private List<float> _candidateScales = new List<float>();
    private List<string> _spotLabels = new List<string>();
    private int _selectedIndex = -1;

    public int SpotCount => _spawnedPreviews.Count;
    public int SelectedIndex => _selectedIndex;

    private class TrackSpotCandidate
    {
        public MRUKAnchor Anchor;
        public Vector3 SurfacePos;
        public Quaternion SpotRotation;
        public float ChosenScale;
        public float Area;
        public float DistanceToUser;
        public float HybridScore;
    }

    private void OnEnable()
    {
        if (MRUK.Instance != null)
            MRUK.Instance.RoomCreatedEvent.AddListener(PopulateValidTrackSpots);
    }

    private void OnDisable()
    {
        if (MRUK.Instance != null)
            MRUK.Instance.RoomCreatedEvent.RemoveListener(PopulateValidTrackSpots);
    }

    public string[] GetSpotOptionLabels()
    {
        return _spotLabels.ToArray();
    }

    private bool FootprintFitsClearance(
        MRUKRoom room,
        Vector3 basePos,
        Quaternion rotation,
        Vector3 surfaceNormal,
        float halfWidth,
        float halfDepth,
        float centerOffset,
        float clearance)
    {
        // 9 points across the footprint: 4 corners, 4 edge midpoints, and center
        Vector2[] localOffsets2D = new Vector2[]
        {
            new Vector2(-halfWidth, -halfDepth),
            new Vector2( halfWidth, -halfDepth),
            new Vector2(-halfWidth,  halfDepth),
            new Vector2( halfWidth,  halfDepth),
            new Vector2(0f,        -halfDepth),
            new Vector2(0f,         halfDepth),
            new Vector2(-halfWidth, 0f),
            new Vector2( halfWidth, 0f),
            Vector2.zero
        };

        foreach (Vector2 pt2D in localOffsets2D)
        {
            Vector3 worldPoint = basePos + (rotation * new Vector3(pt2D.x, 0f, pt2D.y));
            Vector3 elevatedPoint = worldPoint + surfaceNormal * Mathf.Max(centerOffset, 0.01f);

            if (!room.IsPositionInRoom(worldPoint, testVerticalBounds: true))
                return false;

            // Reject if inside or within `clearance` (5 cm) of any scene volume (furniture/obstacles)
            if (room.IsPositionInSceneVolume(worldPoint, testVerticalBounds: false, distanceBuffer: clearance))
                return false;

            if (room.IsPositionInSceneVolume(elevatedPoint, testVerticalBounds: false, distanceBuffer: clearance))
                return false;

            if (room.Raycast(new Ray(worldPoint + surfaceNormal * 0.01f, surfaceNormal), clearance, out _))
                return false;
        }

        return true;
    }

    public void PopulateValidTrackSpots(MRUKRoom room)
    {
        ClearPreviews();

        if (room == null && MRUK.Instance != null)
            room = MRUK.Instance.GetCurrentRoom();
        if (room == null || trackPreviewPrefab == null) return;

        Transform container = LocalXRPersistence.Instance != null
            ? LocalXRPersistence.Instance.GetOrCreatePreviewContainer()
            : null;

        if (container != null && !container.gameObject.activeSelf)
        {
            container.gameObject.SetActive(true);
        }

        float[] scalesToTry = (candidateScales != null && candidateScales.Length > 0)
            ? candidateScales.OrderByDescending(s => s).ToArray()
            : new float[] { 1.0f, 0.75f, 0.5f, 0.35f, 0.25f, 0.15f, 0.10f };

        var prefabBounds = Utilities.GetPrefabBounds(trackPreviewPrefab);
        float rawMinY = prefabBounds?.min.y ?? 0.0f;
        float rawCenterY = prefabBounds?.center.y ?? 0.0f;
        float rawWidth = prefabBounds?.size.x ?? 3.67f;
        float rawDepth = prefabBounds?.size.z ?? 4.27f;

        LabelFilter filter = LabelFilter.FromEnum(validLabels);
        Transform headset = Camera.main != null ? Camera.main.transform : transform;
        List<TrackSpotCandidate> validCandidates = new List<TrackSpotCandidate>();

        foreach (MRUKAnchor anchor in room.Anchors)
        {
            if (!filter.PassesFilter(anchor.Label)) continue;

            Vector3 anchorSurfacePos = anchor.GetAnchorCenter();
            Vector3 surfaceNormal = anchor.transform.up;

            if (anchor.VolumeBounds.HasValue)
            {
                anchorSurfacePos += surfaceNormal * (anchor.VolumeBounds.Value.size.y * 0.5f);
            }

            Vector3 directionToSurface = (anchorSurfacePos - headset.position).normalized;
            if (Vector3.Angle(headset.forward, directionToSurface) > maxFieldOfViewAngle)
            {
                continue;
            }

            Vector3 flatForward = Vector3.ProjectOnPlane(anchor.transform.forward, Vector3.up);
            if (flatForward.sqrMagnitude < 0.0001f)
                flatForward = Vector3.forward;
            Quaternion spotRotation = Quaternion.LookRotation(flatForward.normalized, Vector3.up);

            float distance = Vector3.Distance(headset.position, anchorSurfacePos);

            foreach (float scale in scalesToTry)
            {
                float scaledBaseOffset = -rawMinY * scale;
                float scaledCenterOffset = Mathf.Abs(rawCenterY * scale);
                float halfWidth = (rawWidth * scale) * 0.5f;
                float halfDepth = (rawDepth * scale) * 0.5f;

                Vector3 spawnPosition = anchorSurfacePos + surfaceNormal * scaledBaseOffset;

                if (!FootprintFitsClearance(
                    room,
                    spawnPosition,
                    spotRotation,
                    surfaceNormal,
                    halfWidth,
                    halfDepth,
                    scaledCenterOffset,
                    surfaceClearanceDistance))
                {
                    continue;
                }

                float fittedArea = (rawWidth * scale) * (rawDepth * scale);

                validCandidates.Add(new TrackSpotCandidate
                {
                    Anchor = anchor,
                    SurfacePos = spawnPosition,
                    SpotRotation = spotRotation,
                    ChosenScale = scale,
                    Area = fittedArea,
                    DistanceToUser = distance
                });

                // First (largest) scale that clears the anchor's footprint and 5 cm buffer wins for this anchor
                break;
            }
        }

        if (validCandidates.Count == 0) return;

        validCandidates = SortCandidates(validCandidates);

        for (int i = 0; i < validCandidates.Count; i++)
        {
            var candidate = validCandidates[i];

            GameObject anchorTarget = new GameObject($"TrackAnchorSpot_{candidate.Anchor.Label}_{i}_{candidate.ChosenScale:0.##}x");
            anchorTarget.transform.position = candidate.SurfacePos;
            anchorTarget.transform.rotation = candidate.SpotRotation;
            if (container != null)
            {
                anchorTarget.transform.SetParent(container, true);
            }

            GameObject previewObj = Instantiate(trackPreviewPrefab, candidate.SurfacePos, candidate.SpotRotation);
            previewObj.transform.localScale = Vector3.one * candidate.ChosenScale;
            if (container != null)
            {
                previewObj.transform.SetParent(container, true);
            }

            string shortLabel = $"Spot {i + 1} ({candidate.Anchor.Label} {candidate.ChosenScale:0.##}x)";
            string displayLabel = $"SPOT {i + 1}\n{candidate.Anchor.Label} ({candidate.ChosenScale:0.##}x)";

            var selector = previewObj.GetComponent<TrackSpotPreviewItem>();
            if (selector == null)
                selector = previewObj.AddComponent<TrackSpotPreviewItem>();
            selector.Initialize(i, this, displayLabel, candidate.ChosenScale);

            _candidateAnchors.Add(anchorTarget.transform);
            _spawnedPreviews.Add(previewObj);
            _candidateScales.Add(candidate.ChosenScale);
            _spotLabels.Add(shortLabel);
        }

        SelectPlacementSpot(0);

        if (autoFrameSpotsInLobby)
        {
            if (cameraAndUIPositioner != null)
                cameraAndUIPositioner.ApplyPostRoomLoadLayout();
            else
                FrameAllSpotsInLobby();
        }
    }

    public void FrameAllSpotsInLobby()
    {
        if (_spawnedPreviews.Count == 0) return;

        Camera cam = Camera.main;
        if (cam == null) return;

        Bounds combinedBounds = new Bounds(_spawnedPreviews[0].transform.position, Vector3.one * 0.5f);
        for (int i = 1; i < _spawnedPreviews.Count; i++)
        {
            if (_spawnedPreviews[i] != null)
                combinedBounds.Encapsulate(_spawnedPreviews[i].transform.position);
        }

        Vector3 targetCenter = combinedBounds.center + Vector3.up * 0.4f;

        if (UnityEngine.XR.XRSettings.enabled && LocalXRPersistence.Instance != null)
        {
            Vector3 toCenter = targetCenter - cam.transform.position;
            toCenter.y = 0f;
            Vector3 gaze = cam.transform.forward;
            gaze.y = 0f;

            if (toCenter.sqrMagnitude > 0.001f && gaze.sqrMagnitude > 0.001f)
            {
                float angle = Vector3.SignedAngle(gaze, toCenter, Vector3.up);
                LocalXRPersistence.Instance.transform.RotateAround(cam.transform.position, Vector3.up, angle);
            }
        }
        else
        {
            float radius = Mathf.Max(combinedBounds.extents.magnitude, 1.5f);
            Vector3 offset = new Vector3(0f, radius * 1.1f + 1.2f, -(radius * 1.6f + 1.5f));
            cam.transform.position = targetCenter + offset;
            cam.transform.LookAt(targetCenter);
        }
    }

    private List<TrackSpotCandidate> SortCandidates(List<TrackSpotCandidate> candidates)
    {
        switch (currentSortMode)
        {
            case PlacementSortMode.LargestArea:
                return candidates.OrderByDescending(c => c.Area).ToList();

            case PlacementSortMode.ClosestDistance:
                return candidates.OrderBy(c => c.DistanceToUser).ToList();

            case PlacementSortMode.OptimalHybrid:
                float maxArea = candidates.Max(c => c.Area);
                float maxDist = candidates.Max(c => c.DistanceToUser);

                if (maxArea == 0) maxArea = 1;
                if (maxDist == 0) maxDist = 1;

                foreach (var c in candidates)
                {
                    float normalizedArea = c.Area / maxArea;
                    float normalizedDist = 1.0f - (c.DistanceToUser / maxDist);
                    c.HybridScore = (normalizedArea * 0.5f) + (normalizedDist * 0.5f);
                }

                return candidates.OrderByDescending(c => c.HybridScore).ToList();

            default:
                return candidates;
        }
    }

    public void SelectPlacementSpot(int index)
    {
        if (index < 0 || index >= _candidateAnchors.Count) return;
        _selectedIndex = index;

        for (int i = 0; i < _spawnedPreviews.Count; i++)
        {
            var item = _spawnedPreviews[i].GetComponent<TrackSpotPreviewItem>();
            if (item != null)
            {
                item.SetSelectedState(i == _selectedIndex);
            }
            else
            {
                var highlight = _spawnedPreviews[i].GetComponent<PreviewHighlight>();
                if (highlight != null) highlight.ToggleHighlight(i == _selectedIndex);
            }
        }

        if (LocalXRPersistence.Instance != null)
        {
            float chosenScale = (index >= 0 && index < _candidateScales.Count) ? _candidateScales[index] : 1f;
            LocalXRPersistence.Instance.SetTargetTrackAnchor(_candidateAnchors[_selectedIndex], chosenScale);
        }

        OnPlacementSpotSelected?.Invoke();
    }

    public void HidePreviewsForGameTransition()
    {
        if (LocalXRPersistence.Instance != null)
        {
            LocalXRPersistence.Instance.SetPreviewsVisible(false);
        }

        foreach (var preview in _spawnedPreviews)
        {
            if (preview != null) preview.SetActive(false);
        }
    }

    public void ShowPreviewsInGame()
    {
        if (LocalXRPersistence.Instance != null)
        {
            LocalXRPersistence.Instance.SetPreviewsVisible(true);
        }

        foreach (var preview in _spawnedPreviews)
        {
            if (preview != null) preview.SetActive(true);
        }
    }

    private void ClearPreviews()
    {
        foreach (var preview in _spawnedPreviews)
            if (preview != null) Destroy(preview);

        foreach (var spot in _candidateAnchors)
            if (spot != null) Destroy(spot.gameObject);

        _spawnedPreviews.Clear();
        _candidateAnchors.Clear();
        _candidateScales.Clear();
        _spotLabels.Clear();
        _selectedIndex = -1;
    }
}