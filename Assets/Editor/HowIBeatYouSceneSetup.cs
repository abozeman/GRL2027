using System;
using Fusion;
using Fusion.Editor;
using GRL.Diagnostics;
using Racing.DSI;
using TMPro;
using UnityEditor;
using UnityEditor.Events;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace GRL.EditorTools
{
    /// <summary>
    /// Idempotent Editor utility to wire NetworkHowIBeatYouRelay onto RaceTrackShell.prefab,
    /// build & bind the Quest/XR-safe World-Space HowIBeatYouDiagnosticPanel + HowIBeatYouController
    /// in Assets/Scenes/GRLGame.unity, and re-run Photon Fusion Network Scene Bake.
    /// </summary>
    public static class HowIBeatYouSceneSetup
    {
        private const string RaceTrackShellPrefabPath = "Assets/Prefabs/Track/RaceTrackShell.prefab";
        private const string GrlGameScenePath = "Assets/Scenes/GRLGame.unity";
        private const string SystemRootName = "HowIBeatYouSystem";
        private const string PanelName = "HowIBeatYouDiagnosticPanel";

        [MenuItem("Tools/GRL/Setup & Bake How I Beat You Diagnostics")]
        public static void SetupAndBakeMenu()
        {
            SetupAndBakeInternal();
        }

        public static void SetupAndBakeFromBatch()
        {
            try
            {
                SetupAndBakeInternal();
                RunDiagnosticLogicSelfTest();
                Debug.Log("[HowIBeatYouSceneSetup] Batch setup, Fusion Network Scene Bake, and logic verification SUCCEEDED.");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[HowIBeatYouSceneSetup] Batch setup FAILED: {ex}");
                if (Application.isBatchMode)
                {
                    EditorApplication.Exit(1);
                }
            }
        }

        private static void SetupAndBakeInternal()
        {
            // 1. Add and bake NetworkHowIBeatYouRelay on RaceTrackShell.prefab (alongside NetworkAnnouncerRelay)
            WireRelayOnRaceTrackShellPrefab();

            // 2. Open GRLGame.unity and wire HowIBeatYouSystem + World-Space Diagnostic Panel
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

            NetworkHowIBeatYouRelay relay = trackShell.GetComponent<NetworkHowIBeatYouRelay>();
            if (relay == null)
            {
                throw new InvalidOperationException("RaceTrackShell1 is missing NetworkHowIBeatYouRelay after prefab update.");
            }

            RacerLapDsiTracker dsiTracker = FindSceneComponent<RacerLapDsiTracker>(scene);

            // Create or rebuild HowIBeatYouSystem cleanly
            GameObject existingRoot = FindSceneObjectByName(scene, SystemRootName);
            if (existingRoot != null)
            {
                UnityEngine.Object.DestroyImmediate(existingRoot);
            }

            GameObject systemRoot = new GameObject(SystemRootName);
            SceneManager.MoveGameObjectToScene(systemRoot, scene);
            systemRoot.transform.position = Vector3.zero;
            systemRoot.transform.rotation = Quaternion.identity;
            systemRoot.transform.localScale = Vector3.one;

            HowIBeatYouController controller = systemRoot.AddComponent<HowIBeatYouController>();

            // Build World-Space / HUD Diagnostic Panel
            TMP_FontAsset fontAsset = ResolveDefaultTmpFont();
            PanelRefs ui = BuildDiagnosticPanel(systemRoot.transform, fontAsset, controller);

            // Wire serialized fields on HowIBeatYouController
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

            // Panel starts inactive in scene (stays hidden on server/batchmode and until triggered on client)
            ui.Canvas.enabled = false;
            ui.PanelRoot.SetActive(false);

            EditorSceneManager.MarkSceneDirty(scene);

            // 3. Re-run Photon Fusion Network Scene Bake on GRLGame.unity
            NetworkObjectPostprocessor.BakeScene(scene);

            // Verify RaceTrackShell1 NetworkObject includes NetworkHowIBeatYouRelay in baked NetworkedBehaviours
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
                    if (trackNetObj.NetworkedBehaviours[i] is NetworkHowIBeatYouRelay)
                    {
                        foundRelayInBaked = true;
                        break;
                    }
                }
            }

            if (!foundRelayInBaked)
            {
                throw new InvalidOperationException("Fusion Bake did not register NetworkHowIBeatYouRelay in RaceTrackShell1.NetworkObject.NetworkedBehaviours!");
            }

            bool saved = EditorSceneManager.SaveScene(scene, GrlGameScenePath);
            if (!saved)
            {
                throw new InvalidOperationException($"Failed to save scene '{GrlGameScenePath}'.");
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            Debug.Log(
                $"[HowIBeatYouSceneSetup] Wired '{SystemRootName}' -> '{PanelName}' in '{GrlGameScenePath}' and verified Fusion Bake " +
                $"(RaceTrackShell1 NetworkedBehaviours count={trackNetObj.NetworkedBehaviours.Length}, NetworkHowIBeatYouRelay baked={foundRelayInBaked}).");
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
                NetworkHowIBeatYouRelay relay = prefabRoot.GetComponent<NetworkHowIBeatYouRelay>();
                if (relay == null)
                {
                    relay = prefabRoot.AddComponent<NetworkHowIBeatYouRelay>();
                    Debug.Log($"[HowIBeatYouSceneSetup] Added NetworkHowIBeatYouRelay to '{RaceTrackShellPrefabPath}'.");
                }

                // Bake Fusion NetworkObject metadata inside the prefab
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
            TMP_FontAsset fontAsset,
            HowIBeatYouController controller)
        {
            var refs = new PanelRefs();

            GameObject canvasGo = new GameObject(PanelName);
            canvasGo.transform.SetParent(parent, false);
            refs.PanelRoot = canvasGo;

            RectTransform canvasRt = canvasGo.AddComponent<RectTransform>();
            canvasRt.sizeDelta = new Vector2(960f, 520f);
            canvasRt.localPosition = new Vector3(0f, 1.35f, 1.65f);
            canvasRt.localRotation = Quaternion.identity;
            canvasRt.localScale = Vector3.one * 0.0012f; // ~1.15m x 0.62m comfortable VR card

            Canvas canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 25;
            refs.Canvas = canvas;

            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.dynamicPixelsPerUnit = 10f;
            canvasGo.AddComponent<GraphicRaycaster>();

            // Card Backdrop
            Image backdrop = canvasGo.AddComponent<Image>();
            backdrop.color = new Color(0.06f, 0.09f, 0.14f, 0.94f);
            backdrop.raycastTarget = true;

            // Top Mistake Accent Bar
            GameObject accentGo = CreateUiChild("MistakeAccentBar", canvasRt);
            RectTransform accentRt = accentGo.GetComponent<RectTransform>();
            accentRt.anchorMin = new Vector2(0f, 1f);
            accentRt.anchorMax = new Vector2(1f, 1f);
            accentRt.pivot = new Vector2(0.5f, 1f);
            accentRt.anchoredPosition = Vector2.zero;
            accentRt.sizeDelta = new Vector2(0f, 8f);
            Image accentImg = accentGo.AddComponent<Image>();
            accentImg.color = new Color(1.0f, 0.25f, 0.38f, 1f);
            accentImg.raycastTarget = false;
            refs.MistakeAccentBar = accentImg;

            // Header Bar
            TMP_Text headerTitle = CreateText(
                "HeaderTitleText",
                canvasRt,
                fontAsset,
                "HOW I BEAT YOU  •  DRIVER DIAGNOSTIC",
                22f,
                FontStyles.Bold,
                new Color(0.76f, 0.85f, 0.96f, 1f),
                TextAlignmentOptions.Left);
            SetAnchoredRect(headerTitle.rectTransform, new Vector2(0f, 1f), new Vector2(0.56f, 1f), new Vector2(0f, 1f), new Vector2(28f, -20f), new Vector2(-12f, 34f));

            refs.ReplayStatusText = CreateText(
                "ReplayStatusText",
                canvasRt,
                fontAsset,
                "SLOW-MO REPLAY  (0.4x)",
                18f,
                FontStyles.Bold,
                new Color(0.24f, 0.84f, 0.98f, 1f),
                TextAlignmentOptions.Right);
            SetAnchoredRect(refs.ReplayStatusText.rectTransform, new Vector2(0.52f, 1f), new Vector2(1f, 1f), new Vector2(1f, 1f), new Vector2(-28f, -20f), new Vector2(-12f, 34f));

            // Score Card Container (DSI + Delta Badge + Per-Lap Breakdown)
            GameObject scorePanel = CreateUiChild("DsiScorePanel", canvasRt);
            RectTransform scoreRt = scorePanel.GetComponent<RectTransform>();
            SetAnchoredRect(scoreRt, new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -64f), new Vector2(-56f, 138f));
            Image scoreBg = scorePanel.AddComponent<Image>();
            scoreBg.color = new Color(0.10f, 0.14f, 0.21f, 0.96f);
            scoreBg.raycastTarget = false;

            refs.DsiScoreText = CreateText(
                "DsiScoreText",
                scoreRt,
                fontAsset,
                "79.0",
                74f,
                FontStyles.Bold,
                new Color(0.24f, 0.78f, 0.98f, 1f),
                TextAlignmentOptions.MidlineLeft);
            SetAnchoredRect(refs.DsiScoreText.rectTransform, new Vector2(0f, 0.18f), new Vector2(0.28f, 0.95f), new Vector2(0f, 0.5f), new Vector2(24f, 0f), new Vector2(0f, 0f));

            refs.DsiTierLabelText = CreateText(
                "DsiTierLabelText",
                scoreRt,
                fontAsset,
                "DSI  •  STRONG  •  LAP 2",
                22f,
                FontStyles.Bold,
                new Color(0.24f, 0.78f, 0.98f, 1f),
                TextAlignmentOptions.Left);
            SetAnchoredRect(refs.DsiTierLabelText.rectTransform, new Vector2(0.27f, 0.58f), new Vector2(0.70f, 0.90f), new Vector2(0f, 0.5f), new Vector2(10f, 0f), new Vector2(0f, 0f));

            // Delta Badge Pill
            GameObject deltaPill = CreateUiChild("LapDeltaBadge", scoreRt);
            RectTransform deltaRt = deltaPill.GetComponent<RectTransform>();
            SetAnchoredRect(deltaRt, new Vector2(0.71f, 0.54f), new Vector2(0.98f, 0.90f), new Vector2(1f, 0.5f), new Vector2(-14f, 0f), new Vector2(0f, 0f));
            refs.LapDeltaBadgeBg = deltaPill.AddComponent<Image>();
            refs.LapDeltaBadgeBg.color = new Color(0.08f, 0.24f, 0.16f, 0.95f);
            refs.LapDeltaBadgeBg.raycastTarget = false;

            refs.LapDeltaBadgeText = CreateText(
                "LapDeltaBadgeText",
                deltaRt,
                fontAsset,
                "+4.8 vs Lap 1",
                23f,
                FontStyles.Bold,
                new Color(0.22f, 0.90f, 0.55f, 1f),
                TextAlignmentOptions.Center);
            StretchFill(refs.LapDeltaBadgeText.rectTransform, 8f, 4f);

            // Per-Lap Breakdown Row
            refs.PerLapBreakdownText = CreateText(
                "PerLapBreakdownText",
                scoreRt,
                fontAsset,
                "L1: 74.2   •   L2: 79.0 (+4.8)",
                21f,
                FontStyles.Normal,
                new Color(0.86f, 0.91f, 0.97f, 1f),
                TextAlignmentOptions.MidlineLeft);
            SetAnchoredRect(refs.PerLapBreakdownText.rectTransform, new Vector2(0.27f, 0.12f), new Vector2(0.98f, 0.48f), new Vector2(0f, 0.5f), new Vector2(10f, 0f), new Vector2(-14f, 0f));

            // Mistake Callout Container
            GameObject calloutPanel = CreateUiChild("MistakeCalloutPanel", canvasRt);
            RectTransform calloutRt = calloutPanel.GetComponent<RectTransform>();
            SetAnchoredRect(calloutRt, new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -216f), new Vector2(-56f, 200f));
            Image calloutBg = calloutPanel.AddComponent<Image>();
            calloutBg.color = new Color(0.11f, 0.13f, 0.19f, 0.96f);
            calloutBg.raycastTarget = false;

            refs.MistakeTitleText = CreateText(
                "MistakeTitleText",
                calloutRt,
                fontAsset,
                "LATE TURN-IN",
                32f,
                FontStyles.Bold,
                new Color(1.0f, 0.48f, 0.36f, 1f),
                TextAlignmentOptions.Left);
            SetAnchoredRect(refs.MistakeTitleText.rectTransform, new Vector2(0f, 0.66f), new Vector2(1f, 0.94f), new Vector2(0.5f, 0.5f), new Vector2(0f, 0f), new Vector2(-44f, 0f));

            refs.MistakeDetailText = CreateText(
                "MistakeDetailText",
                calloutRt,
                fontAsset,
                "You turned in late relative to the ghost's entry cue, forcing a compromised arc through the corner.",
                23f,
                FontStyles.Normal,
                new Color(0.94f, 0.96f, 0.99f, 1f),
                TextAlignmentOptions.TopLeft);
            refs.MistakeDetailText.textWrappingMode = TextWrappingModes.Normal;
            SetAnchoredRect(refs.MistakeDetailText.rectTransform, new Vector2(0f, 0.24f), new Vector2(1f, 0.64f), new Vector2(0.5f, 0.5f), new Vector2(0f, 0f), new Vector2(-44f, 0f));

            refs.MetricsBreakdownText = CreateText(
                "MetricsBreakdownText",
                calloutRt,
                fontAsset,
                "LINE ERR: 14.5 cm   |   JERK: 2.40   |   LAG: 215 ms   |   APEX dV: -0.35 m/s",
                17.5f,
                FontStyles.Normal,
                new Color(0.68f, 0.77f, 0.89f, 1f),
                TextAlignmentOptions.MidlineLeft);
            SetAnchoredRect(refs.MetricsBreakdownText.rectTransform, new Vector2(0f, 0.04f), new Vector2(1f, 0.22f), new Vector2(0.5f, 0.5f), new Vector2(0f, 0f), new Vector2(-44f, 0f));

            // Footer Action Buttons
            refs.ReplayButton = CreateActionButton(
                "ReplayWorstCornerButton",
                canvasRt,
                fontAsset,
                "REPLAY WORST CORNER (0.4x)",
                new Color(0.14f, 0.56f, 0.88f, 1f),
                new Vector2(0f, 0f),
                new Vector2(0.60f, 0f),
                new Vector2(28f, 22f),
                new Vector2(-40f, 64f));

            refs.DismissButton = CreateActionButton(
                "DismissButton",
                canvasRt,
                fontAsset,
                "NEXT RUN / DISMISS",
                new Color(0.22f, 0.27f, 0.36f, 1f),
                new Vector2(0.62f, 0f),
                new Vector2(1f, 0f),
                new Vector2(10f, 22f),
                new Vector2(-38f, 64f));

            // Persistent Inspector UnityEvents on buttons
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
            string name,
            Transform parent,
            TMP_FontAsset fontAsset,
            string initialText,
            float fontSize,
            FontStyles style,
            Color color,
            TextAlignmentOptions alignment)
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
            string name,
            Transform parent,
            TMP_FontAsset fontAsset,
            string label,
            Color backgroundColor,
            Vector2 anchorMin,
            Vector2 anchorMax,
            Vector2 anchoredPos,
            Vector2 sizeDelta)
        {
            GameObject go = CreateUiChild(name, parent);
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.anchorMin = anchorMin;
            rt.anchorMax = anchorMax;
            rt.pivot = new Vector2(0f, 0f);
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = sizeDelta;

            Image img = go.AddComponent<Image>();
            img.color = backgroundColor;

            Button btn = go.AddComponent<Button>();
            btn.targetGraphic = img;

            TMP_Text txt = CreateText(
                "Label",
                rt,
                fontAsset,
                label,
                21f,
                FontStyles.Bold,
                Color.white,
                TextAlignmentOptions.Center);
            StretchFill(txt.rectTransform, 10f, 4f);

            return btn;
        }

        private static void SetAnchoredRect(
            RectTransform rt,
            Vector2 anchorMin,
            Vector2 anchorMax,
            Vector2 pivot,
            Vector2 anchoredPosition,
            Vector2 sizeDelta)
        {
            rt.anchorMin = anchorMin;
            rt.anchorMax = anchorMax;
            rt.pivot = pivot;
            rt.anchoredPosition = anchoredPosition;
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
            if (TMP_Settings.defaultFontAsset != null)
            {
                return TMP_Settings.defaultFontAsset;
            }

            string[] guids = AssetDatabase.FindAssets("t:TMP_FontAsset");
            if (guids != null && guids.Length > 0)
            {
                string path = AssetDatabase.GUIDToAssetPath(guids[0]);
                return AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(path);
            }

            return null;
        }

        private static GameObject FindSceneObjectByName(Scene scene, string targetName)
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                Transform[] all = root.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i].name == targetName)
                    {
                        return all[i].gameObject;
                    }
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

        private static void RunDiagnosticLogicSelfTest()
        {
            GameObject temp = new GameObject("TempDiagnosticSelfTest");
            try
            {
                var ctrl = temp.AddComponent<HowIBeatYouController>();

                // 1. Auto-compute worstFrameIdx from spatial divergence
                var p = new DiagnosticPayload
                {
                    dsi = 79.0f,
                    lapNumber = 2,
                    perLapDsi = new[] { 74.2f, 79.0f },
                    spatialErrorCm = 12f,
                    meanJerk = 2.0f,
                    reactionLagMs = 240f,
                    apexDeltaMps = -0.2f,
                    worstFrameIdx = -1,
                    ghostPoints = new[] { Vector3.zero, new Vector3(1, 0, 0), new Vector3(2, 0, 0) },
                    playerPoints = new[] { Vector3.zero, new Vector3(1, 0, 0.35f), new Vector3(2, 0, 0.05f) }
                };

                int worstIdx = p.ResolveWorstFrameIndex(out float maxDiv);
                if (worstIdx != 1 || Mathf.Abs(maxDiv - 0.35f) > 0.001f)
                {
                    throw new Exception($"worstFrameIdx auto-compute mismatch: idx={worstIdx}, div={maxDiv}");
                }

                // 2. Prior-lap DSI delta (+4.8 vs Lap 1)
                if (!p.TryGetPriorLapDelta(out float delta, out int priorLap)
                    || priorLap != 1
                    || Mathf.Abs(delta - 4.8f) > 0.01f)
                {
                    throw new Exception($"Prior-lap delta mismatch: delta={delta}, priorLap={priorLap}");
                }

                // 3. Error factor ranking across all 4 categories
                if (ctrl.EvaluateMistakeCallout(p).Category != MistakeCategory.LateTurnIn)
                    throw new Exception("Expected LateTurnIn.");

                p.reactionLagMs = 50f;
                p.meanJerk = 8.0f;
                if (ctrl.EvaluateMistakeCallout(p).Category != MistakeCategory.PanicSteering)
                    throw new Exception("Expected PanicSteering.");

                p.meanJerk = 1.0f;
                p.spatialErrorCm = 42.0f;
                if (ctrl.EvaluateMistakeCallout(p).Category != MistakeCategory.MissedApexWideLine)
                    throw new Exception("Expected MissedApexWideLine.");

                p.spatialErrorCm = 5.0f;
                p.apexDeltaMps = 2.1f;
                if (ctrl.EvaluateMistakeCallout(p).Category != MistakeCategory.SpeedMismatch)
                    throw new Exception("Expected SpeedMismatch.");

                Debug.Log("[HowIBeatYouSceneSetup] Logic self-test PASSED (worstFrameIdx auto-compute, +4.8 vs Lap 1 delta, and all 4 mistake callout rankings verified).");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(temp);
            }
        }
    }
}
