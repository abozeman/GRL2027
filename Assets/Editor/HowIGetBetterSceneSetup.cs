using System;
using System.Collections.Generic;
using Assets.Scripts.Cars;
using Fusion;
using Fusion.Editor;
using GRL.Diagnostics;
using Racing.DSI;
using TMPro;
using UnityEditor;
using UnityEditor.Events;
using UnityEditor.SceneManagement;
using UnityEditor.XR.Management;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using UnityEngine.XR.Management;

namespace GRL.EditorTools
{
    /// <summary>
    /// Idempotent Editor tool to:
    ///   1) Ensure Windows/PC Standalone XR Plug-in Management stays unchecked for headless Dedicated Server builds
    ///      (leaving Android / Meta Quest OpenXR enabled and untouched).
    ///   2) Re-bake Car prefabs (SimCar, LiveCar, GhostCar) and wire + bake NetworkHowIGetBetterRelay on RaceTrackShell.prefab.
    ///   3) Wire active HowIGetBetterSystem + child World Space HowIGetBetterDiagnosticPanel (~0.45m above RaceTrackShell,
    ///      scale 0.00135) in Assets/Scenes/GRLGame.unity and run Photon Fusion Network Scene Bake.
    /// </summary>
    public static class HowIGetBetterSceneSetup
    {
        private const string RaceTrackShellPrefabPath = "Assets/Prefabs/Track/RaceTrackShell.prefab";
        private static readonly string[] CarPrefabPaths =
        {
            "Assets/Prefabs/Cars/SimCar.prefab",
            "Assets/Prefabs/Cars/LiveCar.prefab",
            "Assets/Prefabs/Cars/GhostCar.prefab"
        };

        private const string GrlGameScenePath = "Assets/Scenes/GRLGame.unity";
        private const string SystemRootName = "HowIGetBetterSystem";
        private const string PanelName = "HowIGetBetterDiagnosticPanel";

        [MenuItem("Tools/GRL/Setup & Bake How I Get Better Diagnostics")]
        public static void SetupAndBakeMenu()
        {
            SetupAndBakeInternal();
        }

        public static void SetupAndBakeFromBatch()
        {
            try
            {
                SetupAndBakeInternal();
                RunSelfTest();
                Debug.Log("[HowIGetBetterSceneSetup] Batch setup, Standalone XR verification, Fusion Network Scene Bake, and self-test SUCCEEDED.");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[HowIGetBetterSceneSetup] Batch setup FAILED: {ex}");
                if (Application.isBatchMode)
                {
                    EditorApplication.Exit(1);
                }
            }
        }

        private static void SetupAndBakeInternal()
        {
            // 1. Ensure Windows/PC Standalone XR Plug-in Management stays unchecked for Dedicated Server builds
            EnsureStandaloneXrDisabled();

            // 2. Re-bake Car prefabs so BakedVehiclePool instances stay synchronized
            for (int i = 0; i < CarPrefabPaths.Length; i++)
            {
                RebakeNetworkPrefab(CarPrefabPaths[i]);
            }

            // 3. Wire & bake NetworkHowIGetBetterRelay on RaceTrackShell.prefab
            WireRelayOnRaceTrackShellPrefab();

            // 4. Open GRLGame.unity and wire active HowIGetBetterSystem + World Space Diagnostic Panel
            Scene scene = EditorSceneManager.OpenScene(GrlGameScenePath, OpenSceneMode.Single);
            if (!scene.IsValid())
            {
                throw new InvalidOperationException($"Failed to open scene '{GrlGameScenePath}'.");
            }

            GameObject trackShell = FindSceneObjectByName(scene, "RaceTrackShell1");
            if (trackShell == null)
            {
                throw new InvalidOperationException("Could not find 'RaceTrackShell1' in GRLGame.unity.");
            }

            NetworkHowIGetBetterRelay relay = trackShell.GetComponent<NetworkHowIGetBetterRelay>();
            if (relay == null)
            {
                throw new InvalidOperationException("RaceTrackShell1 is missing NetworkHowIGetBetterRelay after prefab update.");
            }

            RacerLapDsiTracker dsiTracker = FindSceneComponent<RacerLapDsiTracker>(scene);

            GameObject existingRoot = FindSceneObjectByName(scene, SystemRootName);
            if (existingRoot != null)
            {
                UnityEngine.Object.DestroyImmediate(existingRoot);
            }

            // Controller sits on an ACTIVE root GameObject so it always receives NetworkHowIGetBetterRelay events
            GameObject systemRoot = new GameObject(SystemRootName);
            SceneManager.MoveGameObjectToScene(systemRoot, scene);
            systemRoot.transform.position = Vector3.zero;
            systemRoot.transform.rotation = Quaternion.identity;
            systemRoot.transform.localScale = Vector3.one;
            systemRoot.SetActive(true);

            HowIGetBetterController controller = systemRoot.AddComponent<HowIGetBetterController>();
            TMP_FontAsset fontAsset = ResolveDefaultTmpFont();
            PanelRefs ui = BuildDiagnosticPanel(systemRoot.transform, trackShell.transform, fontAsset, controller);

            SerializedObject so = new SerializedObject(controller);
            so.FindProperty("diagnosticRelay").objectReferenceValue = relay;
            so.FindProperty("trackRoot").objectReferenceValue = trackShell.transform;
            so.FindProperty("dsiTracker").objectReferenceValue = dsiTracker;
            so.FindProperty("diagnosticPanelRoot").objectReferenceValue = ui.PanelRoot;
            so.FindProperty("diagnosticCanvas").objectReferenceValue = ui.Canvas;
            so.FindProperty("dsiScoreText").objectReferenceValue = ui.DsiScoreText;
            so.FindProperty("dsiTierLabelText").objectReferenceValue = ui.DsiTierLabelText;
            so.FindProperty("lapDeltaBadgeText").objectReferenceValue = ui.LapDeltaBadgeText;
            so.FindProperty("lapDeltaBadgeBackground").objectReferenceValue = ui.LapDeltaBadgeBg;
            so.FindProperty("perLapBreakdownText").objectReferenceValue = ui.PerLapBreakdownText;
            so.FindProperty("mistakeTitleText").objectReferenceValue = ui.MistakeTitleText;
            so.FindProperty("mistakeDetailText").objectReferenceValue = ui.MistakeDetailText;
            so.FindProperty("metricsBreakdownText").objectReferenceValue = ui.MetricsBreakdownText;
            so.FindProperty("replayStatusText").objectReferenceValue = ui.ReplayStatusText;
            so.FindProperty("mistakeAccentBar").objectReferenceValue = ui.MistakeAccentBar;
            so.FindProperty("replayWorstCornerButton").objectReferenceValue = ui.ReplayButton;
            so.FindProperty("dismissButton").objectReferenceValue = ui.DismissButton;
            so.ApplyModifiedPropertiesWithoutUndo();

            // Child World Space panel starts hidden until RPC_TriggerHowIGetBetter fires on a client
            ui.Canvas.enabled = false;
            ui.PanelRoot.SetActive(false);

            // Verify zero broken/missing scripts across the entire scene
            int missingInScene = CountMissingScriptsInScene(scene);
            if (missingInScene > 0)
            {
                throw new InvalidOperationException($"Detected {missingInScene} missing MonoBehaviour reference(s) in '{GrlGameScenePath}'.");
            }

            EditorSceneManager.MarkSceneDirty(scene);

            // 5. Re-run Photon Fusion Network Scene Bake on GRLGame.unity
            NetworkObjectPostprocessor.BakeScene(scene);

            NetworkObject trackNetObj = trackShell.GetComponent<NetworkObject>();
            if (trackNetObj == null)
            {
                throw new InvalidOperationException("RaceTrackShell1 is missing Fusion NetworkObject.");
            }

            bool foundRelayInBaked = false;
            if (trackNetObj.NetworkedBehaviours != null)
            {
                for (int i = 0; i < trackNetObj.NetworkedBehaviours.Length; i++)
                {
                    if (trackNetObj.NetworkedBehaviours[i] is NetworkHowIGetBetterRelay)
                    {
                        foundRelayInBaked = true;
                        break;
                    }
                }
            }

            if (!foundRelayInBaked)
            {
                throw new InvalidOperationException("Fusion Bake did not register NetworkHowIGetBetterRelay in RaceTrackShell1.NetworkObject.NetworkedBehaviours!");
            }

            if (!EditorSceneManager.SaveScene(scene, GrlGameScenePath))
            {
                throw new InvalidOperationException($"Failed to save scene '{GrlGameScenePath}'.");
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            Debug.Log(
                $"[HowIGetBetterSceneSetup] Wired active '{SystemRootName}' -> World Space '{PanelName}' (scale={ui.PanelRoot.transform.localScale.x:F5}, renderMode={ui.Canvas.renderMode}) " +
                $"in '{GrlGameScenePath}' and verified Fusion Bake (RaceTrackShell1 NetworkedBehaviours count={trackNetObj.NetworkedBehaviours.Length}, NetworkHowIGetBetterRelay baked={foundRelayInBaked}).");
        }

        private static void EnsureStandaloneXrDisabled()
        {
            XRGeneralSettingsPerBuildTarget perBuildTarget = XRGeneralSettingsPerBuildTarget.XRGeneralSettingsForBuildTarget(BuildTargetGroup.Standalone) != null
                ? AssetDatabase.LoadAssetAtPath<XRGeneralSettingsPerBuildTarget>("Assets/XR/XRGeneralSettingsPerBuildTarget.asset")
                : null;

            XRGeneralSettings standaloneSettings = XRGeneralSettingsPerBuildTarget.XRGeneralSettingsForBuildTarget(BuildTargetGroup.Standalone);
            if (standaloneSettings != null)
            {
                standaloneSettings.InitManagerOnStart = false;
                XRManagerSettings manager = standaloneSettings.Manager;
                if (manager != null)
                {
                    var loadersCopy = new List<XRLoader>(manager.activeLoaders);
                    int removedCount = 0;
                    for (int i = 0; i < loadersCopy.Count; i++)
                    {
                        if (loadersCopy[i] != null && manager.TryRemoveLoader(loadersCopy[i]))
                        {
                            removedCount++;
                        }
                    }

                    EditorUtility.SetDirty(manager);
                    EditorUtility.SetDirty(standaloneSettings);
                    if (perBuildTarget != null) EditorUtility.SetDirty(perBuildTarget);

                    Debug.Log(
                        $"[HowIGetBetterSceneSetup] Standalone XR Plug-in Management verified disabled " +
                        $"(InitManagerOnStart={standaloneSettings.InitManagerOnStart}, ActiveLoaders={manager.activeLoaders.Count}, Removed={removedCount}).");
                }
            }

            // Confirm Android (Meta Quest) OpenXR remains intact
            XRGeneralSettings androidSettings = XRGeneralSettingsPerBuildTarget.XRGeneralSettingsForBuildTarget(BuildTargetGroup.Android);
            if (androidSettings != null && androidSettings.Manager != null)
            {
                Debug.Log(
                    $"[HowIGetBetterSceneSetup] Android/Quest XR Plug-in Management preserved " +
                    $"(InitManagerOnStart={androidSettings.InitManagerOnStart}, ActiveLoaders={androidSettings.Manager.activeLoaders.Count}).");
            }
        }

        private static void RebakeNetworkPrefab(string prefabPath)
        {
            GameObject prefabRoot = PrefabUtility.LoadPrefabContents(prefabPath);
            if (prefabRoot == null) return;
            try
            {
                var baker = new NetworkObjectBakerEditTime();
                baker.Bake(prefabRoot);
                PrefabUtility.SaveAsPrefabAsset(prefabRoot, prefabPath);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(prefabRoot);
            }
        }

        private static void WireRelayOnRaceTrackShellPrefab()
        {
            GameObject prefabRoot = PrefabUtility.LoadPrefabContents(RaceTrackShellPrefabPath);
            if (prefabRoot == null)
            {
                throw new InvalidOperationException($"Failed to load prefab '{RaceTrackShellPrefabPath}'.");
            }

            try
            {
                int removed = GameObjectUtility.RemoveMonoBehavioursWithMissingScript(prefabRoot);
                if (removed > 0)
                {
                    Debug.Log($"[HowIGetBetterSceneSetup] Removed {removed} missing MonoBehaviour(s) from '{RaceTrackShellPrefabPath}'.");
                }

                NetworkHowIGetBetterRelay relay = prefabRoot.GetComponent<NetworkHowIGetBetterRelay>();
                if (relay == null)
                {
                    relay = prefabRoot.AddComponent<NetworkHowIGetBetterRelay>();
                    Debug.Log($"[HowIGetBetterSceneSetup] Added NetworkHowIGetBetterRelay to '{RaceTrackShellPrefabPath}'.");
                }

                var baker = new NetworkObjectBakerEditTime();
                baker.Bake(prefabRoot);

                PrefabUtility.SaveAsPrefabAsset(prefabRoot, RaceTrackShellPrefabPath);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(prefabRoot);
            }

            AssetDatabase.ImportAsset(RaceTrackShellPrefabPath, ImportAssetOptions.ForceUpdate);
        }

        private struct PanelRefs
        {
            public GameObject PanelRoot;
            public Canvas Canvas;
            public TMP_Text DsiScoreText;
            public TMP_Text DsiTierLabelText;
            public TMP_Text LapDeltaBadgeText;
            public Image LapDeltaBadgeBg;
            public TMP_Text PerLapBreakdownText;
            public TMP_Text MistakeTitleText;
            public TMP_Text MistakeDetailText;
            public TMP_Text MetricsBreakdownText;
            public TMP_Text ReplayStatusText;
            public Image MistakeAccentBar;
            public Button ReplayButton;
            public Button DismissButton;
        }

        private static PanelRefs BuildDiagnosticPanel(
            Transform parent,
            Transform trackShellTransform,
            TMP_FontAsset fontAsset,
            HowIGetBetterController controller)
        {
            var refs = new PanelRefs();

            GameObject canvasGo = new GameObject(PanelName);
            canvasGo.transform.SetParent(parent, false);
            refs.PanelRoot = canvasGo;

            RectTransform canvasRt = canvasGo.AddComponent<RectTransform>();
            canvasRt.sizeDelta = new Vector2(980f, 520f);
            // Default position ~0.45m above RaceTrackShell; runtime dynamically faces the headset user horizontally
            Vector3 trackBase = trackShellTransform != null ? trackShellTransform.position : Vector3.zero;
            canvasRt.position = trackBase + new Vector3(0f, 0.45f, 0f);
            canvasRt.localRotation = Quaternion.identity;
            canvasRt.localScale = Vector3.one * 0.00135f; // ~1.32m x 0.70m Mixed Reality card

            // CRITICAL QUEST FIX: World Space Canvas (Screen Space - Overlay is invisible on Meta Quest)
            Canvas canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 25;
            refs.Canvas = canvas;

            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.dynamicPixelsPerUnit = 10f;
            canvasGo.AddComponent<GraphicRaycaster>();

            Image backdrop = canvasGo.AddComponent<Image>();
            backdrop.color = new Color(0.06f, 0.09f, 0.14f, 0.94f);
            backdrop.raycastTarget = true;

            GameObject accentGo = CreateUiChild("MistakeAccentBar", canvasRt);
            RectTransform accentRt = accentGo.GetComponent<RectTransform>();
            SetAnchoredRect(accentRt, new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(0.5f, 1f), Vector2.zero, new Vector2(0f, 8f));
            Image accentImg = accentGo.AddComponent<Image>();
            accentImg.color = new Color(1.0f, 0.18f, 0.23f, 1f);
            accentImg.raycastTarget = false;
            refs.MistakeAccentBar = accentImg;

            TMP_Text headerTitle = CreateText(
                "HeaderTitleText",
                canvasRt,
                fontAsset,
                "HOW I GET BETTER  •  SIMCAR COACHING",
                22f,
                FontStyles.Bold,
                new Color(0.76f, 0.85f, 0.96f, 1f),
                TextAlignmentOptions.Left);
            SetAnchoredRect(headerTitle.rectTransform, new Vector2(0f, 1f), new Vector2(0.54f, 1f), new Vector2(0f, 1f), new Vector2(28f, -20f), new Vector2(-12f, 34f));

            refs.ReplayStatusText = CreateText(
                "ReplayStatusText",
                canvasRt,
                fontAsset,
                "SLOW-MO REPLAY (0.4x)",
                18f,
                FontStyles.Bold,
                new Color(1.0f, 0.88f, 0.20f, 1f),
                TextAlignmentOptions.Right);
            SetAnchoredRect(refs.ReplayStatusText.rectTransform, new Vector2(0.50f, 1f), new Vector2(1f, 1f), new Vector2(1f, 1f), new Vector2(-28f, -20f), new Vector2(-12f, 34f));

            GameObject scorePanel = CreateUiChild("DsiScorePanel", canvasRt);
            RectTransform scoreRt = scorePanel.GetComponent<RectTransform>();
            SetAnchoredRect(scoreRt, new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -64f), new Vector2(-56f, 138f));
            Image scoreBg = scorePanel.AddComponent<Image>();
            scoreBg.color = new Color(0.10f, 0.14f, 0.21f, 0.96f);
            scoreBg.raycastTarget = false;

            refs.DsiScoreText = CreateText("DsiScoreText", scoreRt, fontAsset, "78.4", 74f, FontStyles.Bold, new Color(0.24f, 0.78f, 0.98f, 1f), TextAlignmentOptions.MidlineLeft);
            SetAnchoredRect(refs.DsiScoreText.rectTransform, new Vector2(0f, 0.18f), new Vector2(0.26f, 0.95f), new Vector2(0f, 0.5f), new Vector2(24f, 0f), Vector2.zero);

            refs.DsiTierLabelText = CreateText("DsiTierLabelText", scoreRt, fontAsset, "DSI  •  STRONG  •  LAP 3/3", 22f, FontStyles.Bold, new Color(0.24f, 0.78f, 0.98f, 1f), TextAlignmentOptions.Left);
            SetAnchoredRect(refs.DsiTierLabelText.rectTransform, new Vector2(0.26f, 0.58f), new Vector2(0.70f, 0.90f), new Vector2(0f, 0.5f), new Vector2(10f, 0f), Vector2.zero);

            GameObject deltaPill = CreateUiChild("LapDeltaBadge", scoreRt);
            RectTransform deltaRt = deltaPill.GetComponent<RectTransform>();
            SetAnchoredRect(deltaRt, new Vector2(0.71f, 0.54f), new Vector2(0.98f, 0.90f), new Vector2(1f, 0.5f), new Vector2(-14f, 0f), Vector2.zero);
            refs.LapDeltaBadgeBg = deltaPill.AddComponent<Image>();
            refs.LapDeltaBadgeBg.color = new Color(0.08f, 0.24f, 0.16f, 0.95f);
            refs.LapDeltaBadgeBg.raycastTarget = false;

            refs.LapDeltaBadgeText = CreateText("LapDeltaBadgeText", deltaRt, fontAsset, "+5.4 vs Lap 2", 22f, FontStyles.Bold, new Color(0.22f, 0.90f, 0.55f, 1f), TextAlignmentOptions.Center);
            StretchFill(refs.LapDeltaBadgeText.rectTransform, 8f, 4f);

            refs.PerLapBreakdownText = CreateText("PerLapBreakdownText", scoreRt, fontAsset, "Lap 1: 68.2 | Lap 2: 73.0 (+4.8) | Lap 3: 78.4 (+5.4)", 20f, FontStyles.Normal, new Color(0.86f, 0.91f, 0.97f, 1f), TextAlignmentOptions.MidlineLeft);
            SetAnchoredRect(refs.PerLapBreakdownText.rectTransform, new Vector2(0.26f, 0.12f), new Vector2(0.98f, 0.48f), new Vector2(0f, 0.5f), new Vector2(10f, 0f), new Vector2(-14f, 0f));

            GameObject calloutPanel = CreateUiChild("MistakeCalloutPanel", canvasRt);
            RectTransform calloutRt = calloutPanel.GetComponent<RectTransform>();
            SetAnchoredRect(calloutRt, new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -216f), new Vector2(-56f, 200f));
            Image calloutBg = calloutPanel.AddComponent<Image>();
            calloutBg.color = new Color(0.11f, 0.13f, 0.19f, 0.96f);
            calloutBg.raycastTarget = false;

            refs.MistakeTitleText = CreateText("MistakeTitleText", calloutRt, fontAsset, "LATE TURN-IN", 32f, FontStyles.Bold, new Color(1.0f, 0.42f, 0.36f, 1f), TextAlignmentOptions.Left);
            SetAnchoredRect(refs.MistakeTitleText.rectTransform, new Vector2(0f, 0.66f), new Vector2(1f, 0.94f), new Vector2(0.5f, 0.5f), Vector2.zero, new Vector2(-44f, 0f));

            refs.MistakeDetailText = CreateText("MistakeDetailText", calloutRt, fontAsset, "You turned in late relative to the ghost's entry cue, forcing a tighter recovery arc.", 22.5f, FontStyles.Normal, new Color(0.94f, 0.96f, 0.99f, 1f), TextAlignmentOptions.TopLeft);
            refs.MistakeDetailText.textWrappingMode = TextWrappingModes.Normal;
            SetAnchoredRect(refs.MistakeDetailText.rectTransform, new Vector2(0f, 0.26f), new Vector2(1f, 0.64f), new Vector2(0.5f, 0.5f), Vector2.zero, new Vector2(-44f, 0f));

            refs.MetricsBreakdownText = CreateText("MetricsBreakdownText", calloutRt, fontAsset, "Spatial Error: 24.0 cm  |  Steering Jerk: 3.10  |  Turn-In Lag: 198 ms  |  Apex Speed Delta: -0.42 m/s", 16.5f, FontStyles.Normal, new Color(0.68f, 0.77f, 0.89f, 1f), TextAlignmentOptions.MidlineLeft);
            SetAnchoredRect(refs.MetricsBreakdownText.rectTransform, new Vector2(0f, 0.04f), new Vector2(1f, 0.24f), new Vector2(0.5f, 0.5f), Vector2.zero, new Vector2(-44f, 0f));

            refs.ReplayButton = CreateActionButton(
                "ReplayWorstCornerButton", canvasRt, fontAsset, "REPLAY WORST CORNER (0.4x)",
                new Color(0.14f, 0.56f, 0.88f, 1f),
                new Vector2(0f, 0f), new Vector2(0.60f, 0f), new Vector2(28f, 22f), new Vector2(-40f, 64f));

            refs.DismissButton = CreateActionButton(
                "DismissButton", canvasRt, fontAsset, "NEXT RUN / DISMISS",
                new Color(0.22f, 0.27f, 0.36f, 1f),
                new Vector2(0.62f, 0f), new Vector2(1f, 0f), new Vector2(10f, 22f), new Vector2(-38f, 64f));

            UnityEventTools.AddPersistentListener(refs.ReplayButton.onClick, controller.ReplayWorstCorner);
            UnityEventTools.AddPersistentListener(refs.DismissButton.onClick, controller.ResetForNextRun);

            return refs;
        }

        private static GameObject CreateUiChild(string name, Transform parent)
        {
            GameObject go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            return go;
        }

        private static TMP_Text CreateText(
            string name, Transform parent, TMP_FontAsset fontAsset, string initialText,
            float fontSize, FontStyles style, Color color, TextAlignmentOptions alignment)
        {
            GameObject go = CreateUiChild(name, parent);
            var tmp = go.AddComponent<TextMeshProUGUI>();
            if (fontAsset != null) tmp.font = fontAsset;
            tmp.text = initialText;
            tmp.fontSize = fontSize;
            tmp.fontStyle = style;
            tmp.color = color;
            tmp.alignment = alignment;
            tmp.raycastTarget = false;
            return tmp;
        }

        private static Button CreateActionButton(
            string name, Transform parent, TMP_FontAsset fontAsset, string label, Color bgColor,
            Vector2 anchorMin, Vector2 anchorMax, Vector2 anchoredPos, Vector2 sizeDelta)
        {
            GameObject go = CreateUiChild(name, parent);
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.anchorMin = anchorMin;
            rt.anchorMax = anchorMax;
            rt.pivot = Vector2.zero;
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = sizeDelta;

            Image img = go.AddComponent<Image>();
            img.color = bgColor;

            Button btn = go.AddComponent<Button>();
            btn.targetGraphic = img;

            TMP_Text txt = CreateText("Label", rt, fontAsset, label, 21f, FontStyles.Bold, Color.white, TextAlignmentOptions.Center);
            StretchFill(txt.rectTransform, 10f, 4f);
            return btn;
        }

        private static void SetAnchoredRect(
            RectTransform rt, Vector2 anchorMin, Vector2 anchorMax, Vector2 pivot, Vector2 anchoredPos, Vector2 sizeDelta)
        {
            rt.anchorMin = anchorMin;
            rt.anchorMax = anchorMax;
            rt.pivot = pivot;
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = sizeDelta;
        }

        private static void StretchFill(RectTransform rt, float padX, float padY)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(padX, padY);
            rt.offsetMax = new Vector2(-padX, -padY);
        }

        private static TMP_FontAsset ResolveDefaultTmpFont()
        {
            if (TMP_Settings.defaultFontAsset != null) return TMP_Settings.defaultFontAsset;
            string[] guids = AssetDatabase.FindAssets("t:TMP_FontAsset");
            if (guids != null && guids.Length > 0)
            {
                return AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(AssetDatabase.GUIDToAssetPath(guids[0]));
            }
            return null;
        }

        private static int CountMissingScriptsInScene(Scene scene)
        {
            int missing = 0;
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                Transform[] all = root.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    missing += GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(all[i].gameObject);
                }
            }
            return missing;
        }

        private static GameObject FindSceneObjectByName(Scene scene, string targetName)
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                Transform[] all = root.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i].name == targetName) return all[i].gameObject;
                }
            }
            return null;
        }

        private static T FindSceneComponent<T>(Scene scene) where T : Component
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                T found = root.GetComponentInChildren<T>(true);
                if (found != null) return found;
            }
            return null;
        }

        private static void RunSelfTest()
        {
            // 1. Verify SimCar vs Ghost filter rules
            if (!CarState.IsGhostVehicle("ghost_01", 1)) throw new Exception("Expected ghost_01 to be filtered.");
            if (!CarState.IsGhostVehicle("my_EchoGhost", 1)) throw new Exception("Expected EchoGhost to be filtered.");
            if (!CarState.IsGhostVehicle("sim_player_1", 2)) throw new Exception("Expected type=2 to be filtered.");
            if (CarState.IsGhostVehicle("sim_player_1", 1)) throw new Exception("Expected sim_player_1 (type=1) to be accepted.");

            // 2. Verify 3-lap progression string formatting: "Lap 1: 68.2 | Lap 2: 73.0 (+4.8) | Lap 3: 78.4 (+5.4)"
            var p = new HowIGetBetterPayload
            {
                vid = "sim_player_1",
                dsi = 78.4f,
                lapNumber = 3,
                targetLaps = 3,
                isRunComplete = true,
                perLapDsi = new[] { 68.2f, 73.0f, 78.4f },
                spatialErrorCm = 14f,
                meanJerk = 2.1f,
                reactionLagMs = 210f,
                apexDeltaMps = -0.3f
            };

            string plainProgression = HowIGetBetterController.FormatPerLapProgressionText(p, useRichColorTags: false);
            const string expected = "Lap 1: 68.2 | Lap 2: 73.0 (+4.8) | Lap 3: 78.4 (+5.4)";
            if (!string.Equals(plainProgression, expected, StringComparison.Ordinal))
            {
                throw new Exception($"Per-lap progression mismatch. Expected '{expected}', got '{plainProgression}'.");
            }

            // 3. Verify Standalone XR is disabled for Dedicated Server builds
            XRGeneralSettings standalone = XRGeneralSettingsPerBuildTarget.XRGeneralSettingsForBuildTarget(BuildTargetGroup.Standalone);
            if (standalone != null && standalone.Manager != null && (standalone.InitManagerOnStart || standalone.Manager.activeLoaders.Count > 0))
            {
                throw new Exception($"Standalone XR still enabled! InitOnStart={standalone.InitManagerOnStart}, Loaders={standalone.Manager.activeLoaders.Count}");
            }

            // 4. Verify all 4 mistake callout rankings
            GameObject temp = new GameObject("TempHowIGetBetterSelfTest");
            try
            {
                var ctrl = temp.AddComponent<HowIGetBetterController>();
                if (ctrl.EvaluateMistakeCallout(p).Category != MistakeCategory.LateTurnIn)
                    throw new Exception("Expected LateTurnIn.");
                p.reactionLagMs = 40f; p.meanJerk = 7.5f;
                if (ctrl.EvaluateMistakeCallout(p).Category != MistakeCategory.PanicSteering)
                    throw new Exception("Expected PanicSteering.");
                p.meanJerk = 1.0f; p.spatialErrorCm = 35f;
                if (ctrl.EvaluateMistakeCallout(p).Category != MistakeCategory.MissedApexWideLine)
                    throw new Exception("Expected MissedApexWideLine.");
                p.spatialErrorCm = 5f; p.apexDeltaMps = 1.8f;
                if (ctrl.EvaluateMistakeCallout(p).Category != MistakeCategory.SpeedMismatch)
                    throw new Exception("Expected SpeedMismatch.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(temp);
            }

            Debug.Log("[HowIGetBetterSceneSetup] Self-test PASSED (3-lap progression, Standalone XR unchecked, Ghost filters, and 4 callout rankings verified).");
        }
    }
}
