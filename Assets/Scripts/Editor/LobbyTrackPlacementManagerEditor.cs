using System.Collections.Generic;
using Meta.XR.MRUtilityKit;
using UnityEditor;
using UnityEngine;

[CustomEditor(typeof(LobbyTrackPlacementManager))]
public class LobbyTrackPlacementManagerEditor : Editor
{
    private int _manualSpotIndex = 0;
    private int _selectedRaceIndex = 0;

    public override void OnInspectorGUI()
    {
        DrawDefaultInspector();

        LobbyTrackPlacementManager placementManager = (LobbyTrackPlacementManager)target;
        RoomSetupManager roomSetupManager = FindAnyObjectByType<RoomSetupManager>();
        LobbyCameraAndUIPositioner layoutPositioner = placementManager.cameraAndUIPositioner != null
            ? placementManager.cameraAndUIPositioner
            : FindAnyObjectByType<LobbyCameraAndUIPositioner>();

        EditorGUILayout.Space(10);
        EditorGUILayout.LabelField("Manual Placement, Camera & UI Controls", EditorStyles.boldLabel);

        using (new EditorGUI.DisabledScope(!Application.isPlaying))
        {
            if (GUILayout.Button("Snap Camera & UI Panel"))
            {
                if (layoutPositioner != null)
                    layoutPositioner.ApplyPostRoomLoadLayout();
                else
                    placementManager.FrameAllSpotsInLobby();
            }

            if (GUILayout.Button("Populate Track Spots (From Current MRUK Room)"))
            {
                MRUKRoom room = MRUK.Instance != null ? MRUK.Instance.GetCurrentRoom() : null;
                placementManager.PopulateValidTrackSpots(room);
                _manualSpotIndex = 0;
                EditorUtility.SetDirty(placementManager);
            }

            string[] spotOptions = placementManager.GetSpotOptionLabels();
            if (spotOptions.Length > 0)
            {
                if (_manualSpotIndex >= spotOptions.Length)
                    _manualSpotIndex = 0;

                EditorGUILayout.BeginHorizontal();
                _manualSpotIndex = EditorGUILayout.Popup("Detected Spot", _manualSpotIndex, spotOptions);
                if (GUILayout.Button("Select Spot", GUILayout.Width(100)))
                {
                    placementManager.SelectPlacementSpot(_manualSpotIndex);
                }
                EditorGUILayout.EndHorizontal();
            }
            else
            {
                EditorGUILayout.BeginHorizontal();
                _manualSpotIndex = EditorGUILayout.IntField("Spot Index", _manualSpotIndex);
                if (GUILayout.Button("Select Spot", GUILayout.Width(100)))
                {
                    placementManager.SelectPlacementSpot(_manualSpotIndex);
                }
                EditorGUILayout.EndHorizontal();
            }

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Hide Previews"))
            {
                placementManager.HidePreviewsForGameTransition();
            }
            if (GUILayout.Button("Show Previews"))
            {
                placementManager.ShowPreviewsInGame();
            }
            EditorGUILayout.EndHorizontal();

            if (roomSetupManager != null)
            {
                EditorGUILayout.Space(8);
                EditorGUILayout.LabelField("Manual Race Selection (Non-FINISHED)", EditorStyles.boldLabel);

                if (GUILayout.Button("Fetch Races (GetRaces)"))
                {
                    roomSetupManager.GetRaces();
                    _selectedRaceIndex = 0;
                }

                List<GRLRaceButtonClickHandller> activeButtons = roomSetupManager.GetActiveRaceButtons();

                if (activeButtons.Count > 0)
                {
                    string[] options = new string[activeButtons.Count];
                    for (int i = 0; i < activeButtons.Count; i++)
                    {
                        var info = activeButtons[i]._raceInfo;
                        options[i] = $"[{i}] {info.lobby_name} / {info.room_name} ({info.status})";
                    }

                    if (_selectedRaceIndex >= options.Length)
                        _selectedRaceIndex = 0;

                    _selectedRaceIndex = EditorGUILayout.Popup("Available Race", _selectedRaceIndex, options);

                    if (GUILayout.Button("Click Selected Race Button"))
                    {
                        GRLRaceButtonClickHandller chosen = activeButtons[_selectedRaceIndex];
                        roomSetupManager._targetButton = chosen.gameObject;
                        Debug.Log($"[Editor Manual] Clicking race: {options[_selectedRaceIndex]}");
                        chosen.HandleClick();
                    }
                }
                else
                {
                    EditorGUILayout.HelpBox("No non-FINISHED race buttons found yet. Click 'Fetch Races' first.", MessageType.None);
                }
            }
        }

        if (!Application.isPlaying)
        {
            EditorGUILayout.HelpBox("Enter Play Mode to snap camera/UI, populate MRUK spots, select spots, and trigger race buttons manually.", MessageType.Info);
        }
    }
}