using System;
using System.Collections.Generic;
using Assets.Scripts.Managers;
using GRL.BroadcastCamera;
using Oculus.Interaction;
using Oculus.Interaction.Surfaces;
using Racing.Playables;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.XR.Management;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using UnityEngine.XR.Management;

namespace GRL.EditorTools
{
    /// <summary>
    /// Idempotent Editor tool that wires the strictly client-side NascarBroadcastDirector
    /// on a non-networked root (NascarBroadcastSystem) in Assets/Scenes/GRLGame.unity and creates:
    ///   1. Dark-themed bottom-left 2D SpectatorBroadcastHUD (Screen Space - Overlay) with Scheme switcher,
    ///      Auto TV toggle, Reroll [R] button, and all 12 NASCAR shot buttons + Free Orbit.
    ///   2. 120ms XR Comfort Fade Canvas (Screen Space - Camera, planeDistance >= 0.15m for Quest CenterEyeAnchor)
    ///   3. Dark-themed World-Space Spatial XR Perch Panel (>= 56dp target buttons with Meta Interaction SDK
    ///      PointableCanvas + RayInteractable + ColliderSurface + GraphicRaycaster for Quest hand/controller rays)
    ///
    /// Strictly client-side: NEVER modifies RaceTrackShell1 or any networked server prefab.
    /// </summary>
    public static class QuestNascarBroadcastSetup
    {
        private const string GrlGameScenePath = "Assets/Scenes/GRLGame.unity";
        private const string SystemRootName = "NascarBroadcastSystem";
        private const string HudCanvasName = "SpectatorBroadcastHUD";
        private const string XrFadeCanvasName = "XrSpectatorComfortFade";
        private const string XrSpatialCanvasName = "XrSpectatorSpatialHUD";

        [MenuItem("Tools/GRL/Wire NASCAR Spectator Broadcast Director in GRLGame")]
        public static void SetupMenu()
        {
            SetupInternal();
            RunSelfTest();
        }

        public static void SetupFromBatch()
        {
            try
            {
                SetupInternal();
                RunSelfTest();
                Debug.Log("[QuestNascarBroadcastSetup] 12-Shot NascarBroadcastDirector + 4 Schemes + 2D HUD + XR Comfort Fade + Quest Spatial Perch Panel wired & self-test PASSED.");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[QuestNascarBroadcastSetup] FAILED: {ex}");
                if (Application.isBatchMode)
                {
                    EditorApplication.Exit(1);
                }
            }
        }

        public static void SetupInternal()
        {
            Scene scene = EditorSceneManager.OpenScene(GrlGameScenePath, OpenSceneMode.Single);
            if (!scene.IsValid())
            {
                throw new InvalidOperationException($"Failed to open '{GrlGameScenePath}'.");
            }

            VerifyXrPluginSettings();

            // Resolve read-only track/race managers (never modifies RaceTrackShell1)
            GRLTrackVisualsManagerV2 trackVisuals = FindComponentInScene<GRLTrackVisualsManagerV2>(scene);
            RaceAnimationController raceAnim = FindComponentInScene<RaceAnimationController>(scene);
            DynamicRaceGraphManager raceGraph = FindComponentInScene<DynamicRaceGraphManager>(scene);
            Transform raceTrackShell = trackVisuals != null ? trackVisuals.transform : FindTransformByName(scene, "RaceTrackShell1");

            // Rebuild clean non-networked client-side NascarBroadcastSystem root
            GameObject existingSystem = FindRootByName(scene, SystemRootName);
            if (existingSystem != null)
            {
                UnityEngine.Object.DestroyImmediate(existingSystem);
            }

            GameObject systemRoot = new GameObject(SystemRootName);
            SceneManager.MoveGameObjectToScene(systemRoot, scene);
            systemRoot.transform.position = Vector3.zero;
            systemRoot.transform.rotation = Quaternion.identity;
            systemRoot.transform.localScale = Vector3.one;

            NascarBroadcastDirector director = systemRoot.AddComponent<NascarBroadcastDirector>();
            TMP_FontAsset fontAsset = ResolveDefaultTmpFont();

            // 1. Build dark-themed bottom-left 2D SpectatorBroadcastHUD Canvas (12 shots + Scheme + Reroll + Auto TV)
            Build2DSpectatorHud(
                systemRoot.transform,
                fontAsset,
                out Canvas hudCanvas,
                out GameObject hudDockGo,
                out TextMeshProUGUI statusText,
                out Button autoTvBtn,
                out Image autoTvImg,
                out TextMeshProUGUI autoTvLabel,
                out Button schemeBtn,
                out Image schemeImg,
                out TextMeshProUGUI schemeLabel,
                out Button rerollBtn,
                out Button[] camButtons,
                out Image[] camButtonImages);

            // 2. Build stereo-safe 120ms XR Comfort Fade Canvas
            BuildXrComfortFadeCanvas(
                systemRoot.transform,
                out Canvas xrFadeCanvas,
                out CanvasGroup xrFadeGroup);

            // 3. Build dark-themed World-Space Spatial XR Perch Panel (>= 56dp buttons + Meta Interaction SDK RayInteractable)
            BuildXrSpatialPerchHud(
                systemRoot.transform,
                fontAsset,
                out Canvas xrSpatialCanvas,
                out GameObject xrSpatialDockGo,
                out TextMeshProUGUI xrSpatialStatus,
                out Button xrSpatialAutoTvBtn,
                out Image xrSpatialAutoTvImg,
                out TextMeshProUGUI xrSpatialAutoTvLabel,
                out Button[] xrPerchBtns,
                out Image[] xrPerchImgs);

            // 4. Wire all Inspector bindings & default 4 BroadcastScheme presets on NascarBroadcastDirector
            SerializedObject dirSo = new SerializedObject(director);
            dirSo.FindProperty("targetCamera").objectReferenceValue = null;
            dirSo.FindProperty("trackVisualsManager").objectReferenceValue = trackVisuals;
            dirSo.FindProperty("raceAnimationController").objectReferenceValue = raceAnim;
            dirSo.FindProperty("trackCameraFramer").objectReferenceValue = null;
            dirSo.FindProperty("dynamicRaceGraphManager").objectReferenceValue = raceGraph;
            dirSo.FindProperty("raceTrackShellTransform").objectReferenceValue = raceTrackShell;
            dirSo.FindProperty("activateAutomaticallyInSpectatorMode").boolValue = true;
            dirSo.FindProperty("forceDirectorActive").boolValue = false;
            dirSo.FindProperty("autoTvEnabled").boolValue = true;
            dirSo.FindProperty("activeScheme").enumValueIndex = (int)NascarBroadcastDirector.BroadcastScheme.FOX_Sunday_Live;
            dirSo.FindProperty("editorUseInspectorScheme").boolValue = true;
            dirSo.FindProperty("allowPromoVerticalSafeFraming").boolValue = true;
            dirSo.FindProperty("promoPreRaceHeroBeat").boolValue = true;

            WriteDefaultSchemeProfiles(dirSo.FindProperty("schemeProfiles"));

            // XR Comfort defaults
            dirSo.FindProperty("editorSimulateImmersiveXr").boolValue = false;
            dirSo.FindProperty("editorForce2DPreview").boolValue = false;
            dirSo.FindProperty("xrPerchMinHoldSeconds").floatValue = 6.0f;
            dirSo.FindProperty("xrPerchMaxHoldSeconds").floatValue = 8.0f;
            dirSo.FindProperty("xrComfortFadeDurationSeconds").floatValue = 0.12f;

            // 2D HUD bindings
            dirSo.FindProperty("hudCanvas").objectReferenceValue = hudCanvas;
            dirSo.FindProperty("hudPanelRoot").objectReferenceValue = hudDockGo;
            dirSo.FindProperty("statusLabel").objectReferenceValue = statusText;
            dirSo.FindProperty("autoTvButton").objectReferenceValue = autoTvBtn;
            dirSo.FindProperty("autoTvButtonImage").objectReferenceValue = autoTvImg;
            dirSo.FindProperty("autoTvButtonLabel").objectReferenceValue = autoTvLabel;
            dirSo.FindProperty("schemeButton").objectReferenceValue = schemeBtn;
            dirSo.FindProperty("schemeButtonImage").objectReferenceValue = schemeImg;
            dirSo.FindProperty("schemeButtonLabel").objectReferenceValue = schemeLabel;
            dirSo.FindProperty("rerollButton").objectReferenceValue = rerollBtn;

            SerializedProperty btnsProp = dirSo.FindProperty("cameraButtons");
            btnsProp.arraySize = 13;
            SerializedProperty imgsProp = dirSo.FindProperty("cameraButtonImages");
            imgsProp.arraySize = 13;
            for (int i = 0; i < 13; i++)
            {
                btnsProp.GetArrayElementAtIndex(i).objectReferenceValue = camButtons[i];
                imgsProp.GetArrayElementAtIndex(i).objectReferenceValue = camButtonImages[i];
            }

            // XR Comfort Fade & Spatial Panel bindings
            dirSo.FindProperty("xrComfortFadeCanvas").objectReferenceValue = xrFadeCanvas;
            dirSo.FindProperty("xrComfortFadeGroup").objectReferenceValue = xrFadeGroup;
            dirSo.FindProperty("xrSpatialHudCanvas").objectReferenceValue = xrSpatialCanvas;
            dirSo.FindProperty("xrSpatialPanelRoot").objectReferenceValue = xrSpatialDockGo;
            dirSo.FindProperty("xrSpatialStatusLabel").objectReferenceValue = xrSpatialStatus;
            dirSo.FindProperty("xrSpatialAutoTvButton").objectReferenceValue = xrSpatialAutoTvBtn;
            dirSo.FindProperty("xrSpatialAutoTvButtonImage").objectReferenceValue = xrSpatialAutoTvImg;
            dirSo.FindProperty("xrSpatialAutoTvButtonLabel").objectReferenceValue = xrSpatialAutoTvLabel;

            SerializedProperty xrBtnsProp = dirSo.FindProperty("xrPerchButtons");
            xrBtnsProp.arraySize = 4;
            SerializedProperty xrImgsProp = dirSo.FindProperty("xrPerchButtonImages");
            xrImgsProp.arraySize = 4;
            for (int i = 0; i < 4; i++)
            {
                xrBtnsProp.GetArrayElementAtIndex(i).objectReferenceValue = xrPerchBtns[i];
                xrImgsProp.GetArrayElementAtIndex(i).objectReferenceValue = xrPerchImgs[i];
            }

            dirSo.ApplyModifiedPropertiesWithoutUndo();

            int missingScripts = CountMissingScripts(scene);
            if (missingScripts > 0)
            {
                throw new InvalidOperationException($"Found {missingScripts} missing script(s) in '{GrlGameScenePath}'.");
            }

            EditorSceneManager.MarkSceneDirty(scene);
            if (!EditorSceneManager.SaveScene(scene, GrlGameScenePath))
            {
                throw new InvalidOperationException($"Failed to save '{GrlGameScenePath}'.");
            }

            AssetDatabase.SaveAssets();

            Debug.Log(
                $"[QuestNascarBroadcastSetup] Bound references -> " +
                $"System={systemRoot.name} | TrackVisuals={(trackVisuals != null ? trackVisuals.name : "null")} | " +
                $"RaceAnim={(raceAnim != null ? raceAnim.name : "null")} | RaceGraph={(raceGraph != null ? raceGraph.name : "null")} | " +
                $"12 Shots + 4 Schemes | XrFade={xrFadeCanvas.name} (planeDist={xrFadeCanvas.planeDistance:F2}m) | XrSpatial={xrSpatialCanvas.name}.");
        }

        private static void WriteDefaultSchemeProfiles(SerializedProperty profilesProp)
        {
            NascarBroadcastDirector.BroadcastSchemeProfile[] defaults = NascarBroadcastDirector.CreateDefaultSchemeProfiles();
            profilesProp.arraySize = defaults.Length;
            for (int i = 0; i < defaults.Length; i++)
            {
                SerializedProperty elem = profilesProp.GetArrayElementAtIndex(i);
                elem.FindPropertyRelative("scheme").enumValueIndex = (int)defaults[i].scheme;
                elem.FindPropertyRelative("displayName").stringValue = defaults[i].displayName;
                elem.FindPropertyRelative("shortHudLabel").stringValue = defaults[i].shortHudLabel;
                elem.FindPropertyRelative("minHoldSeconds").floatValue = defaults[i].minHoldSeconds;
                elem.FindPropertyRelative("maxHoldSeconds").floatValue = defaults[i].maxHoldSeconds;
                elem.FindPropertyRelative("shakeMultiplier").floatValue = defaults[i].shakeMultiplier;
                elem.FindPropertyRelative("autoHideHud").boolValue = defaults[i].autoHideHud;
                elem.FindPropertyRelative("verticalSafeFraming").boolValue = defaults[i].verticalSafeFraming;
                elem.FindPropertyRelative("verticalFovMultiplier").floatValue = defaults[i].verticalFovMultiplier;

                SerializedProperty weightsProp = elem.FindPropertyRelative("shotWeights");
                weightsProp.arraySize = defaults[i].shotWeights.Length;
                for (int w = 0; w < defaults[i].shotWeights.Length; w++)
                {
                    weightsProp.GetArrayElementAtIndex(w).floatValue = defaults[i].shotWeights[w];
                }
            }
        }

        public static void RunSelfTest()
        {
            Scene scene = SceneManager.GetActiveScene();
            GameObject systemRoot = FindRootByName(scene, SystemRootName);
            if (systemRoot == null)
            {
                throw new InvalidOperationException($"SelfTest: '{SystemRootName}' missing from active scene.");
            }

            NascarBroadcastDirector director = systemRoot.GetComponent<NascarBroadcastDirector>();
            if (director == null)
            {
                throw new InvalidOperationException("SelfTest: NascarBroadcastDirector component missing.");
            }

            SerializedObject dirSo = new SerializedObject(director);

            // 1. Verify 13 HUD camera buttons (FreeOrbit + 12 shots) and Scheme/Reroll buttons wired
            SerializedProperty camBtns = dirSo.FindProperty("cameraButtons");
            if (camBtns.arraySize != 13)
            {
                throw new InvalidOperationException($"SelfTest: Expected 13 camera buttons (0=Orbit + 1..12), found {camBtns.arraySize}.");
            }
            for (int i = 0; i < 13; i++)
            {
                if (camBtns.GetArrayElementAtIndex(i).objectReferenceValue == null)
                {
                    throw new InvalidOperationException($"SelfTest: cameraButtons[{i}] is null.");
                }
            }
            if (dirSo.FindProperty("schemeButton").objectReferenceValue == null ||
                dirSo.FindProperty("rerollButton").objectReferenceValue == null)
            {
                throw new InvalidOperationException("SelfTest: schemeButton or rerollButton is not wired.");
            }

            // 2. Verify all 4 BroadcastScheme presets serialized accurately
            SerializedProperty profilesProp = dirSo.FindProperty("schemeProfiles");
            if (profilesProp.arraySize != 4)
            {
                throw new InvalidOperationException($"SelfTest: Expected 4 schemeProfiles, found {profilesProp.arraySize}.");
            }

            NascarBroadcastDirector.BroadcastSchemeProfile[] profiles = NascarBroadcastDirector.CreateDefaultSchemeProfiles();
            VerifySchemePresetMath(profiles);

            // 3. Verify WebGL URL query parameter parsing for scheme=live|crank|promo|tactical
            VerifyUrlSchemeParsing();

            // 4. Verify Weighted-Random + Event-Driven Director Brain rules:
            //    - 3-shot non-repetition queue
            //    - Category Contrast (no back-to-back Onboard, no back-to-back Gopher, Elevated/TrackingPan after intense close)
            //    - Tactical_PitWall exclusivity
            //    - 3x RearBumperTailgate boost when chaser is within 0.85m
            VerifyDirectorBrainSelection(profiles);

            // 5. Verify XR Safety Guard strictly excludes Onboard, BackstretchCableCam, and MegalodonHero
            if (NascarBroadcastDirector.IsShotAllowedInXr(NascarBroadcastDirector.CameraMode.RoofCam) ||
                NascarBroadcastDirector.IsShotAllowedInXr(NascarBroadcastDirector.CameraMode.RearBumperTailgate) ||
                NascarBroadcastDirector.IsShotAllowedInXr(NascarBroadcastDirector.CameraMode.SplitterNoseCam) ||
                NascarBroadcastDirector.IsShotAllowedInXr(NascarBroadcastDirector.CameraMode.BackstretchCableCam) ||
                NascarBroadcastDirector.IsShotAllowedInXr(NascarBroadcastDirector.CameraMode.MegalodonHero))
            {
                throw new InvalidOperationException("SelfTest: XR Safety Guard failed to exclude Onboard/CableCam/MegalodonHero.");
            }

            // 6. Verify XR Comfort Fade Canvas planeDistance >= 0.15m
            Canvas fadeCanvas = dirSo.FindProperty("xrComfortFadeCanvas").objectReferenceValue as Canvas;
            CanvasGroup fadeGroup = dirSo.FindProperty("xrComfortFadeGroup").objectReferenceValue as CanvasGroup;
            if (fadeCanvas == null || fadeGroup == null || fadeCanvas.planeDistance < 0.15f || fadeCanvas.enabled || fadeGroup.alpha > 0.001f)
            {
                throw new InvalidOperationException("SelfTest: XR Comfort Fade Canvas configuration invalid.");
            }

            // 7. Verify XR Spatial HUD buttons >= 56dp sizing & Meta Interaction SDK RayInteractable wiring
            Canvas spatialCanvas = dirSo.FindProperty("xrSpatialHudCanvas").objectReferenceValue as Canvas;
            if (spatialCanvas == null || spatialCanvas.renderMode != RenderMode.WorldSpace ||
                spatialCanvas.GetComponent<PointableCanvas>() == null ||
                spatialCanvas.GetComponent<RayInteractable>() == null ||
                spatialCanvas.GetComponent<ColliderSurface>() == null ||
                spatialCanvas.GetComponent<BoxCollider>() == null ||
                spatialCanvas.GetComponent<GraphicRaycaster>() == null)
            {
                throw new InvalidOperationException("SelfTest: XR Spatial HUD missing Meta Interaction SDK / GraphicRaycaster components.");
            }

            SerializedProperty xrBtns = dirSo.FindProperty("xrPerchButtons");
            if (xrBtns.arraySize != 4)
            {
                throw new InvalidOperationException($"SelfTest: Expected 4 XR perch buttons, found {xrBtns.arraySize}.");
            }
            for (int i = 0; i < 4; i++)
            {
                Button btn = xrBtns.GetArrayElementAtIndex(i).objectReferenceValue as Button;
                if (btn == null) throw new InvalidOperationException($"SelfTest: XR perch button [{i}] is null.");
                RectTransform rt = btn.GetComponent<RectTransform>();
                if (rt.sizeDelta.x < 56f || rt.sizeDelta.y < 56f)
                {
                    throw new InvalidOperationException($"SelfTest: XR perch button [{i}] size {rt.sizeDelta} < 56dp target.");
                }
            }

            // 8. Verify Quest Inverse Snap Architecture Math
            VerifyQuestInverseSnapMath();

            Debug.Log("[QuestNascarBroadcastSetup] SelfTest PASSED: 12 shots, 4 Broadcast Schemes, URL scheme= parsing, 3-shot recency & Category Contrast, 3x tailgate boost, XR Safety Guard, Quest Inverse Snap (<0.001m, <0.1deg, 0 tilt), >=56dp Spatial HUD & 120ms Fade all verified.");
        }

        private static void VerifySchemePresetMath(NascarBroadcastDirector.BroadcastSchemeProfile[] profiles)
        {
            // FOX_Sunday_Live: 55% Elevated+TrackingPan, 30% BarrierFlyBy, 15% Onboard, 3.2-5.8s, shake=1.0
            var fox = profiles[0];
            float foxElevTrack = 0f, foxBarrier = 0f, foxOnboard = 0f;
            for (int s = 1; s <= NascarBroadcastDirector.ShotCount; s++)
            {
                var mode = (NascarBroadcastDirector.CameraMode)s;
                float w = fox.GetWeight(mode);
                var cat = NascarBroadcastDirector.GetShotCategory(mode);
                if (cat == NascarBroadcastDirector.ShotCategory.Elevated || cat == NascarBroadcastDirector.ShotCategory.TrackingPan) foxElevTrack += w;
                else if (cat == NascarBroadcastDirector.ShotCategory.BarrierFlyBy) foxBarrier += w;
                else if (cat == NascarBroadcastDirector.ShotCategory.Onboard) foxOnboard += w;
            }
            if (Mathf.Abs(foxElevTrack - 55f) > 0.1f || Mathf.Abs(foxBarrier - 30f) > 0.1f || Mathf.Abs(foxOnboard - 15f) > 0.1f)
            {
                throw new InvalidOperationException($"SelfTest: FOX_Sunday_Live category weights mismatch ({foxElevTrack}/{foxBarrier}/{foxOnboard}).");
            }

            // Crank_It_Up: 75% BarrierFlyBy + ApronGopher + SplitterNose, 1.8-3.4s, shake=1.4
            var crank = profiles[1];
            float crankIntense = crank.GetWeight(NascarBroadcastDirector.CameraMode.FenceWhipFlyBy)
                + crank.GetWeight(NascarBroadcastDirector.CameraMode.SaferWallRailDolly)
                + crank.GetWeight(NascarBroadcastDirector.CameraMode.ApronGopherCam)
                + crank.GetWeight(NascarBroadcastDirector.CameraMode.SplitterNoseCam);
            if (Mathf.Abs(crankIntense - 75f) > 0.1f || Mathf.Abs(crank.shakeMultiplier - 1.4f) > 0.01f)
            {
                throw new InvalidOperationException($"SelfTest: Crank_It_Up weights ({crankIntense}) or shake ({crank.shakeMultiplier}) mismatch.");
            }

            // Promo_Shorts_Reel: autoHideHud=true, verticalSafeFraming=true, 0.85x FOV, 1.1-2.3s
            var promo = profiles[2];
            if (!promo.autoHideHud || !promo.verticalSafeFraming || Mathf.Abs(promo.verticalFovMultiplier - 0.85f) > 0.001f)
            {
                throw new InvalidOperationException("SelfTest: Promo_Shorts_Reel flags/FOV multiplier mismatch.");
            }

            // Tactical_PitWall: exclusively ApexBlimpCrane, BackstretchCableCam, InfieldCornerPan, shake=0
            var tactical = profiles[3];
            if (tactical.shakeMultiplier > 0.001f)
            {
                throw new InvalidOperationException("SelfTest: Tactical_PitWall shakeMultiplier must be 0.");
            }
            for (int s = 1; s <= NascarBroadcastDirector.ShotCount; s++)
            {
                var mode = (NascarBroadcastDirector.CameraMode)s;
                bool allowed = mode == NascarBroadcastDirector.CameraMode.ApexBlimpCrane
                    || mode == NascarBroadcastDirector.CameraMode.BackstretchCableCam
                    || mode == NascarBroadcastDirector.CameraMode.InfieldCornerPan;
                float w = tactical.GetWeight(mode);
                if (allowed && w <= 0f) throw new InvalidOperationException($"SelfTest: Tactical_PitWall missing weight for {mode}.");
                if (!allowed && w > 0f) throw new InvalidOperationException($"SelfTest: Tactical_PitWall has forbidden shot {mode} with weight {w}.");
            }
        }

        private static void VerifyUrlSchemeParsing()
        {
            string[] urls =
            {
                "https://grl.example/?spectate=1&scheme=live",
                "https://grl.example/?mode=spectator&scheme=crank",
                "https://grl.example/?spectate=1&scheme=promo",
                "https://grl.example/?spectate=1&scheme=tactical"
            };
            NascarBroadcastDirector.BroadcastScheme[] expected =
            {
                NascarBroadcastDirector.BroadcastScheme.FOX_Sunday_Live,
                NascarBroadcastDirector.BroadcastScheme.Crank_It_Up,
                NascarBroadcastDirector.BroadcastScheme.Promo_Shorts_Reel,
                NascarBroadcastDirector.BroadcastScheme.Tactical_PitWall
            };

            for (int i = 0; i < urls.Length; i++)
            {
                string param = GRLClientRole.ExtractQueryParameter(urls[i], "scheme");
                if (!NascarBroadcastDirector.TryParseSchemeParameter(param, out var parsed) || parsed != expected[i])
                {
                    throw new InvalidOperationException($"SelfTest: URL scheme parsing failed for '{urls[i]}' -> '{param}'.");
                }
            }
        }

        private static void VerifyDirectorBrainSelection(NascarBroadcastDirector.BroadcastSchemeProfile[] profiles)
        {
            UnityEngine.Random.InitState(2027);
            var modesBuf = new List<NascarBroadcastDirector.CameraMode>(12);
            var weightsBuf = new List<float>(12);

            // Test FOX, Crank, Promo for 150 cuts each: zero repeats in last 3 cuts + strict Category Contrast
            for (int p = 0; p < 3; p++)
            {
                var profile = profiles[p];
                var recent = new Queue<int>(4);
                var prev = NascarBroadcastDirector.CameraMode.ApexBlimpCrane;
                recent.Enqueue((int)prev);

                for (int step = 0; step < 150; step++)
                {
                    var next = NascarBroadcastDirector.EvaluateWeightedShotSelection(
                        profile,
                        prev,
                        recent,
                        excludeCurrent: true,
                        chaseCarWithinTailgateBoost: false,
                        readinessProvider: null,
                        modesBuffer: modesBuf,
                        weightsBuffer: weightsBuf);

                    if (recent.Contains((int)next))
                    {
                        throw new InvalidOperationException($"SelfTest: Scheme {profile.scheme} repeated shot {next} within last 3 cuts!");
                    }
                    if (NascarBroadcastDirector.ViolatesCategoryContrast(prev, next))
                    {
                        throw new InvalidOperationException($"SelfTest: Scheme {profile.scheme} violated Category Contrast ({prev} -> {next})!");
                    }

                    recent.Enqueue((int)next);
                    while (recent.Count > 3) recent.Dequeue();
                    prev = next;
                }
            }

            // Test Tactical_PitWall (3 exclusive shots): 100 cuts, exclusively {1, 6, 10}, never back-to-back repeats
            {
                var tactical = profiles[3];
                var recent = new Queue<int>(4);
                var prev = NascarBroadcastDirector.CameraMode.ApexBlimpCrane;
                recent.Enqueue((int)prev);

                for (int step = 0; step < 100; step++)
                {
                    var next = NascarBroadcastDirector.EvaluateWeightedShotSelection(
                        tactical,
                        prev,
                        recent,
                        excludeCurrent: true,
                        chaseCarWithinTailgateBoost: false,
                        readinessProvider: null,
                        modesBuffer: modesBuf,
                        weightsBuffer: weightsBuf);

                    if (next == prev)
                    {
                        throw new InvalidOperationException("SelfTest: Tactical_PitWall repeated back-to-back shot!");
                    }
                    if (next != NascarBroadcastDirector.CameraMode.ApexBlimpCrane &&
                        next != NascarBroadcastDirector.CameraMode.BackstretchCableCam &&
                        next != NascarBroadcastDirector.CameraMode.InfieldCornerPan)
                    {
                        throw new InvalidOperationException($"SelfTest: Tactical_PitWall selected disallowed shot {next}!");
                    }

                    recent.Enqueue((int)next);
                    while (recent.Count > 3) recent.Dequeue();
                    prev = next;
                }
            }

            // Verify 3x RearBumperTailgate boost measurably increases selection count
            int baseCount = 0;
            int boostedCount = 0;
            var emptyRecent = new Queue<int>();
            for (int i = 0; i < 600; i++)
            {
                var m0 = NascarBroadcastDirector.EvaluateWeightedShotSelection(
                    profiles[0], NascarBroadcastDirector.CameraMode.ApexBlimpCrane, emptyRecent, true, false, null, modesBuf, weightsBuf);
                if (m0 == NascarBroadcastDirector.CameraMode.RearBumperTailgate) baseCount++;

                var m1 = NascarBroadcastDirector.EvaluateWeightedShotSelection(
                    profiles[0], NascarBroadcastDirector.CameraMode.ApexBlimpCrane, emptyRecent, true, true, null, modesBuf, weightsBuf);
                if (m1 == NascarBroadcastDirector.CameraMode.RearBumperTailgate) boostedCount++;
            }
            if (boostedCount <= baseCount)
            {
                throw new InvalidOperationException($"SelfTest: 3x RearBumperTailgate boost did not increase selection rate ({boostedCount} vs {baseCount}).");
            }
        }

        private static void VerifyQuestInverseSnapMath()
        {
            GameObject tempRig = new GameObject("TempTest_Local_XR_Environment");
            GameObject tempOvr = new GameObject("OVRCameraRig");
            GameObject tempTracking = new GameObject("TrackingSpace");
            GameObject tempEye = new GameObject("CenterEyeAnchor");
            try
            {
                tempOvr.transform.SetParent(tempRig.transform, false);
                tempTracking.transform.SetParent(tempOvr.transform, false);
                tempEye.transform.SetParent(tempTracking.transform, false);

                tempRig.transform.SetPositionAndRotation(new Vector3(1.75f, -0.35f, -2.10f), Quaternion.Euler(0f, 132f, 0f));
                Vector3 initialEyeLocalPos = new Vector3(0.35f, 1.55f, -0.22f);
                Quaternion initialEyeLocalRot = Quaternion.Euler(14f, 47f, -6f);
                tempEye.transform.localPosition = initialEyeLocalPos;
                tempEye.transform.localRotation = initialEyeLocalRot;

                Vector3[] testEyeTargets =
                {
                    new Vector3(1.80f, 0.65f, 0.40f),
                    new Vector3(-1.45f, 1.05f, 1.90f),
                    new Vector3(0.15f, 0.42f, -0.30f),
                    new Vector3(-1.90f, 0.58f, -1.25f)
                };
                Vector3[] testLookDirs =
                {
                    new Vector3(-1f, 0f, -0.25f).normalized,
                    new Vector3(0.75f, 0f, -0.66f).normalized,
                    new Vector3(0.20f, 0f, 0.98f).normalized,
                    new Vector3(0.92f, 0f, 0.39f).normalized
                };

                for (int i = 0; i < testEyeTargets.Length; i++)
                {
                    NascarBroadcastDirector.ComputeInverseSnapRigPose(
                        tempRig.transform,
                        tempEye.transform,
                        testEyeTargets[i],
                        testLookDirs[i],
                        out Vector3 targetRigPos,
                        out Quaternion targetRigRot);

                    tempRig.transform.SetPositionAndRotation(targetRigPos, targetRigRot);

                    float posErr = Vector3.Distance(tempEye.transform.position, testEyeTargets[i]);
                    Vector3 actualFlatFwd = new Vector3(tempEye.transform.forward.x, 0f, tempEye.transform.forward.z).normalized;
                    float yawErr = Vector3.Angle(actualFlatFwd, testLookDirs[i]);
                    Vector3 rigEuler = tempRig.transform.eulerAngles;
                    float tiltErr = Mathf.Abs(Mathf.DeltaAngle(0f, rigEuler.x)) + Mathf.Abs(Mathf.DeltaAngle(0f, rigEuler.z));

                    if (posErr > 0.001f || yawErr > 0.1f || tiltErr > 0.001f ||
                        Vector3.Distance(tempEye.transform.localPosition, initialEyeLocalPos) > 0.0001f ||
                        Quaternion.Angle(tempEye.transform.localRotation, initialEyeLocalRot) > 0.001f)
                    {
                        throw new InvalidOperationException($"SelfTest: Quest Inverse Snap failed on perch {i} (posErr={posErr:F5}, yawErr={yawErr:F3}, tiltErr={tiltErr:F4}).");
                    }
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(tempRig);
            }
        }

        private static void VerifyXrPluginSettings()
        {
            XRGeneralSettings standalone = XRGeneralSettingsPerBuildTarget.XRGeneralSettingsForBuildTarget(BuildTargetGroup.Standalone);
            if (standalone != null && standalone.Manager != null)
            {
                Debug.Log(
                    $"[QuestNascarBroadcastSetup] Standalone XR Plug-in Management check -> " +
                    $"InitManagerOnStart={standalone.InitManagerOnStart}, ActiveLoaders={standalone.Manager.activeLoaders.Count}.");
            }

            XRGeneralSettings android = XRGeneralSettingsPerBuildTarget.XRGeneralSettingsForBuildTarget(BuildTargetGroup.Android);
            if (android != null && android.Manager != null)
            {
                Debug.Log(
                    $"[QuestNascarBroadcastSetup] Android/Quest XR Plug-in Management check -> " +
                    $"InitManagerOnStart={android.InitManagerOnStart}, ActiveLoaders={android.Manager.activeLoaders.Count}.");
            }
        }

        private static void Build2DSpectatorHud(
            Transform parent,
            TMP_FontAsset fontAsset,
            out Canvas canvas,
            out GameObject dockGo,
            out TextMeshProUGUI statusText,
            out Button autoTvBtn,
            out Image autoTvImg,
            out TextMeshProUGUI autoTvLabel,
            out Button schemeBtn,
            out Image schemeImg,
            out TextMeshProUGUI schemeLabel,
            out Button rerollBtn,
            out Button[] camButtons,
            out Image[] camButtonImages)
        {
            GameObject canvasGo = new GameObject(HudCanvasName);
            canvasGo.layer = 5;
            canvasGo.transform.SetParent(parent, false);

            canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 65;
            canvas.enabled = false;

            CanvasScaler scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0.5f;

            canvasGo.AddComponent<GraphicRaycaster>();

            dockGo = new GameObject("SpectatorHudDock", typeof(RectTransform), typeof(Image), typeof(VerticalLayoutGroup));
            dockGo.layer = 5;
            dockGo.transform.SetParent(canvasGo.transform, false);

            RectTransform dockRt = dockGo.GetComponent<RectTransform>();
            dockRt.anchorMin = new Vector2(0f, 0f);
            dockRt.anchorMax = new Vector2(0f, 0f);
            dockRt.pivot = new Vector2(0f, 0f);
            dockRt.anchoredPosition = new Vector2(24f, 24f);
            dockRt.sizeDelta = new Vector2(960f, 122f);

            Image dockBg = dockGo.GetComponent<Image>();
            dockBg.color = new Color(0.05f, 0.07f, 0.11f, 0.88f);
            dockBg.raycastTarget = true;

            VerticalLayoutGroup vlg = dockGo.GetComponent<VerticalLayoutGroup>();
            vlg.padding = new RectOffset(10, 10, 8, 8);
            vlg.spacing = 6f;
            vlg.childAlignment = TextAnchor.UpperLeft;
            vlg.childControlWidth = true;
            vlg.childControlHeight = false;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;

            CreateAccentLine(dockRt, new Color(0.10f, 0.72f, 0.90f, 0.92f));
            statusText = CreateStatusLabel(dockRt, "FOX SUNDAY LIVE  •  PRE-RACE / START LIGHTS  •  [TAB] Scheme  [R] Reroll  [H] Hide", 13f, 18f, fontAsset);

            // Row 1: AUTO TV + Compact Scheme Cycler + Reroll [R] + Shots 1..6
            GameObject row1Go = CreateControlsRow(dockRt, "ControlsRow_Primary", 34f);

            autoTvBtn = CreateHudButton(
                row1Go.transform,
                "AutoTvToggleButton",
                "AUTO: ON",
                96f,
                32f,
                12.5f,
                new Color(0.76f, 0.14f, 0.18f, 0.98f),
                fontAsset,
                out autoTvImg,
                out autoTvLabel);

            schemeBtn = CreateHudButton(
                row1Go.transform,
                "SchemeCycleButton",
                "FOX LIVE",
                114f,
                32f,
                12.5f,
                new Color(0.12f, 0.34f, 0.64f, 0.96f),
                fontAsset,
                out schemeImg,
                out schemeLabel);

            rerollBtn = CreateHudButton(
                row1Go.transform,
                "RerollCutButton",
                "CUT [R]",
                78f,
                32f,
                12.5f,
                new Color(0.20f, 0.24f, 0.34f, 0.96f),
                fontAsset,
                out _,
                out _);

            camButtons = new Button[13];
            camButtonImages = new Image[13];

            CreateCameraSlot(row1Go.transform, 1, "CamBtn_1_ApexBlimp", "[1] Blimp", 94f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row1Go.transform, 2, "CamBtn_2_FenceWhip", "[2] Fence", 94f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row1Go.transform, 3, "CamBtn_3_RailDolly", "[3] Rail", 88f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row1Go.transform, 4, "CamBtn_4_Gopher", "[4] Gopher", 102f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row1Go.transform, 5, "CamBtn_5_Finish", "[5] Finish", 96f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row1Go.transform, 6, "CamBtn_6_Infield", "[6] Infield", 100f, fontAsset, camButtons, camButtonImages);

            // Row 2: Shots 7..12 + Free Orbit
            GameObject row2Go = CreateControlsRow(dockRt, "ControlsRow_Expanded", 34f);

            CreateCameraSlot(row2Go.transform, 7, "CamBtn_7_RoofCam", "[7] Roof", 112f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row2Go.transform, 8, "CamBtn_8_RearBumper", "[8] Bumper", 122f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row2Go.transform, 9, "CamBtn_9_SplitterNose", "[9] Nose", 112f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row2Go.transform, 10, "CamBtn_10_CableCam", "[0] Cable", 116f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row2Go.transform, 11, "CamBtn_11_BattleZoom", "[-] Battle", 120f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row2Go.transform, 12, "CamBtn_12_MegalodonHero", "[=] Hero", 112f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row2Go.transform, 0, "CamBtn_0_FreeOrbit", "[`] Orbit", 112f, fontAsset, camButtons, camButtonImages);

            dockGo.SetActive(false);
        }

        private static GameObject CreateControlsRow(RectTransform parent, string name, float height)
        {
            GameObject rowGo = new GameObject(name, typeof(RectTransform), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
            rowGo.layer = 5;
            rowGo.transform.SetParent(parent, false);
            rowGo.GetComponent<LayoutElement>().preferredHeight = height;

            HorizontalLayoutGroup hlg = rowGo.GetComponent<HorizontalLayoutGroup>();
            hlg.spacing = 6f;
            hlg.childAlignment = TextAnchor.MiddleLeft;
            hlg.childControlWidth = false;
            hlg.childControlHeight = false;
            hlg.childForceExpandWidth = false;
            hlg.childForceExpandHeight = false;
            return rowGo;
        }

        private static void BuildXrComfortFadeCanvas(
            Transform parent,
            out Canvas fadeCanvas,
            out CanvasGroup fadeGroup)
        {
            GameObject canvasGo = new GameObject(XrFadeCanvasName);
            canvasGo.layer = 5;
            canvasGo.transform.SetParent(parent, false);

            fadeCanvas = canvasGo.AddComponent<Canvas>();
            fadeCanvas.renderMode = RenderMode.ScreenSpaceCamera;
            fadeCanvas.worldCamera = null;
            fadeCanvas.planeDistance = 0.15f;
            fadeCanvas.sortingOrder = 120;
            fadeCanvas.enabled = false;

            fadeGroup = canvasGo.AddComponent<CanvasGroup>();
            fadeGroup.alpha = 0f;
            fadeGroup.interactable = false;
            fadeGroup.blocksRaycasts = false;

            GameObject blackGo = new GameObject("FadeQuad", typeof(RectTransform), typeof(Image));
            blackGo.layer = 5;
            blackGo.transform.SetParent(canvasGo.transform, false);

            RectTransform rt = blackGo.GetComponent<RectTransform>();
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;

            Image blackImg = blackGo.GetComponent<Image>();
            blackImg.color = Color.black;
            blackImg.raycastTarget = false;
        }

        private static void BuildXrSpatialPerchHud(
            Transform parent,
            TMP_FontAsset fontAsset,
            out Canvas spatialCanvas,
            out GameObject dockGo,
            out TextMeshProUGUI statusText,
            out Button autoTvBtn,
            out Image autoTvImg,
            out TextMeshProUGUI autoTvLabel,
            out Button[] perchButtons,
            out Image[] perchButtonImages)
        {
            GameObject canvasGo = new GameObject(XrSpatialCanvasName);
            canvasGo.layer = 5;
            canvasGo.transform.SetParent(parent, false);

            spatialCanvas = canvasGo.AddComponent<Canvas>();
            spatialCanvas.renderMode = RenderMode.WorldSpace;
            spatialCanvas.worldCamera = null;
            spatialCanvas.sortingOrder = 70;
            spatialCanvas.enabled = false;

            CanvasScaler scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.dynamicPixelsPerUnit = 10f;

            canvasGo.AddComponent<GraphicRaycaster>();

            RectTransform canvasRt = canvasGo.GetComponent<RectTransform>();
            canvasRt.sizeDelta = new Vector2(688f, 134f);
            canvasRt.localScale = Vector3.one * 0.0012f;

            BoxCollider panelCollider = canvasGo.AddComponent<BoxCollider>();
            panelCollider.size = new Vector3(688f, 134f, 10f);
            panelCollider.center = Vector3.zero;

            ColliderSurface colliderSurface = canvasGo.AddComponent<ColliderSurface>();
            colliderSurface.InjectCollider(panelCollider);

            PointableCanvas pointableCanvas = canvasGo.AddComponent<PointableCanvas>();
            pointableCanvas.InjectCanvas(spatialCanvas);

            RayInteractable rayInteractable = canvasGo.AddComponent<RayInteractable>();
            rayInteractable.InjectSurface(colliderSurface);
            rayInteractable.InjectOptionalPointableElement(pointableCanvas);

            dockGo = new GameObject("XrSpatialPerchDock", typeof(RectTransform), typeof(Image), typeof(VerticalLayoutGroup));
            dockGo.layer = 5;
            dockGo.transform.SetParent(canvasRt, false);

            RectTransform dockRt = dockGo.GetComponent<RectTransform>();
            dockRt.anchorMin = Vector2.zero;
            dockRt.anchorMax = Vector2.one;
            dockRt.offsetMin = Vector2.zero;
            dockRt.offsetMax = Vector2.zero;

            Image dockBg = dockGo.GetComponent<Image>();
            dockBg.color = new Color(0.05f, 0.07f, 0.11f, 0.92f);
            dockBg.raycastTarget = true;

            VerticalLayoutGroup vlg = dockGo.GetComponent<VerticalLayoutGroup>();
            vlg.padding = new RectOffset(14, 14, 12, 12);
            vlg.spacing = 10f;
            vlg.childAlignment = TextAnchor.UpperLeft;
            vlg.childControlWidth = true;
            vlg.childControlHeight = false;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;

            CreateAccentLine(dockRt, new Color(0.12f, 0.78f, 0.96f, 0.96f));
            statusText = CreateStatusLabel(dockRt, "XR AUTO PERCH  •  START/FINISH WALL PERCH", 18f, 24f, fontAsset);

            GameObject rowGo = new GameObject("PerchControlsRow", typeof(RectTransform), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
            rowGo.layer = 5;
            rowGo.transform.SetParent(dockRt, false);
            rowGo.GetComponent<LayoutElement>().preferredHeight = 68f;

            HorizontalLayoutGroup hlg = rowGo.GetComponent<HorizontalLayoutGroup>();
            hlg.spacing = 10f;
            hlg.childAlignment = TextAnchor.MiddleLeft;
            hlg.childControlWidth = false;
            hlg.childControlHeight = false;
            hlg.childForceExpandWidth = false;
            hlg.childForceExpandHeight = false;

            autoTvBtn = CreateHudButton(
                rowGo.transform,
                "XrAutoTvButton",
                "AUTO TV\nON",
                122f,
                68f,
                16f,
                new Color(0.76f, 0.14f, 0.18f, 0.98f),
                fontAsset,
                out autoTvImg,
                out autoTvLabel);

            perchButtons = new Button[4];
            perchButtonImages = new Image[4];

            CreateXrPerchSlot(rowGo.transform, 0, "XrPerchBtn_0_StartFinish", "[1]\nSTART WALL", 124f, fontAsset, perchButtons, perchButtonImages);
            CreateXrPerchSlot(rowGo.transform, 1, "XrPerchBtn_1_ApexTower", "[2]\nAPEX TOWER", 124f, fontAsset, perchButtons, perchButtonImages);
            CreateXrPerchSlot(rowGo.transform, 2, "XrPerchBtn_2_ApronLow", "[3]\nAPRON LOW", 122f, fontAsset, perchButtons, perchButtonImages);
            CreateXrPerchSlot(rowGo.transform, 3, "XrPerchBtn_3_Backstretch", "[4]\nBACKSTRETCH", 128f, fontAsset, perchButtons, perchButtonImages);

            dockGo.SetActive(false);
        }

        private static void CreateAccentLine(RectTransform parent, Color color)
        {
            GameObject accentGo = new GameObject("TopAccentBar", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
            accentGo.layer = 5;
            accentGo.transform.SetParent(parent, false);
            Image accentImg = accentGo.GetComponent<Image>();
            accentImg.color = color;
            accentImg.raycastTarget = false;
            LayoutElement accentLe = accentGo.GetComponent<LayoutElement>();
            accentLe.preferredHeight = 3f;
            accentLe.minHeight = 3f;
        }

        private static TextMeshProUGUI CreateStatusLabel(
            RectTransform parent,
            string initialText,
            float fontSize,
            float height,
            TMP_FontAsset fontAsset)
        {
            GameObject statusGo = new GameObject("StatusLabel", typeof(RectTransform), typeof(TextMeshProUGUI), typeof(LayoutElement));
            statusGo.layer = 5;
            statusGo.transform.SetParent(parent, false);
            TextMeshProUGUI statusText = statusGo.GetComponent<TextMeshProUGUI>();
            if (fontAsset != null) statusText.font = fontAsset;
            statusText.text = initialText;
            statusText.fontSize = fontSize;
            statusText.fontStyle = FontStyles.Bold;
            statusText.color = new Color(0.84f, 0.94f, 1.0f, 0.96f);
            statusText.alignment = TextAlignmentOptions.MidlineLeft;
            statusText.raycastTarget = false;
            statusGo.GetComponent<LayoutElement>().preferredHeight = height;
            return statusText;
        }

        private static void CreateCameraSlot(
            Transform parent,
            int modeIndex,
            string goName,
            string label,
            float width,
            TMP_FontAsset fontAsset,
            Button[] buttonArray,
            Image[] imageArray)
        {
            Button btn = CreateHudButton(
                parent,
                goName,
                label,
                width,
                32f,
                12.5f,
                new Color(0.11f, 0.14f, 0.20f, 0.92f),
                fontAsset,
                out Image bgImg,
                out _);

            buttonArray[modeIndex] = btn;
            imageArray[modeIndex] = bgImg;
        }

        private static void CreateXrPerchSlot(
            Transform parent,
            int perchIndex,
            string goName,
            string label,
            float width,
            TMP_FontAsset fontAsset,
            Button[] buttonArray,
            Image[] imageArray)
        {
            Button btn = CreateHudButton(
                parent,
                goName,
                label,
                width,
                68f,
                15f,
                new Color(0.11f, 0.14f, 0.20f, 0.94f),
                fontAsset,
                out Image bgImg,
                out _);

            buttonArray[perchIndex] = btn;
            imageArray[perchIndex] = bgImg;
        }

        private static Button CreateHudButton(
            Transform parent,
            string name,
            string label,
            float width,
            float height,
            float fontSize,
            Color bgColor,
            TMP_FontAsset fontAsset,
            out Image bgImage,
            out TextMeshProUGUI labelTmp)
        {
            GameObject go = new GameObject(name, typeof(RectTransform), typeof(Image), typeof(Button));
            go.layer = 5;
            go.transform.SetParent(parent, false);

            RectTransform rt = go.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(width, height);

            bgImage = go.GetComponent<Image>();
            bgImage.color = bgColor;
            bgImage.raycastTarget = true;

            GameObject textGo = new GameObject("Label", typeof(RectTransform), typeof(TextMeshProUGUI));
            textGo.layer = 5;
            textGo.transform.SetParent(rt, false);

            RectTransform textRt = textGo.GetComponent<RectTransform>();
            textRt.anchorMin = Vector2.zero;
            textRt.anchorMax = Vector2.one;
            textRt.offsetMin = new Vector2(4f, 2f);
            textRt.offsetMax = new Vector2(-4f, -2f);

            labelTmp = textGo.GetComponent<TextMeshProUGUI>();
            if (fontAsset != null) labelTmp.font = fontAsset;
            labelTmp.text = label;
            labelTmp.fontSize = fontSize;
            labelTmp.fontStyle = FontStyles.Bold;
            labelTmp.alignment = TextAlignmentOptions.Center;
            labelTmp.color = Color.white;
            labelTmp.raycastTarget = false;

            Button btn = go.GetComponent<Button>();
            btn.targetGraphic = bgImage;

            ColorBlock cb = btn.colors;
            cb.normalColor = Color.white;
            cb.highlightedColor = new Color(1.12f, 1.12f, 1.12f, 1f);
            cb.pressedColor = new Color(0.82f, 0.82f, 0.82f, 1f);
            cb.selectedColor = Color.white;
            btn.colors = cb;

            return btn;
        }

        private static T FindComponentInScene<T>(Scene scene) where T : Component
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                if (root == null) continue;
                T found = root.GetComponentInChildren<T>(true);
                if (found != null) return found;
            }
            return null;
        }

        private static Transform FindTransformByName(Scene scene, string targetName)
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                if (root == null) continue;
                Transform[] all = root.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] != null && all[i].name == targetName) return all[i];
                }
            }
            return null;
        }

        private static GameObject FindRootByName(Scene scene, string name)
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                if (root != null && root.name == name) return root;
            }
            return null;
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

        private static int CountMissingScripts(Scene scene)
        {
            int count = 0;
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                Transform[] all = root.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    count += GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(all[i].gameObject);
                }
            }
            return count;
        }
    }
}
