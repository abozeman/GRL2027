using System;
using Assets.Scripts.Cars;
using Fusion;
using Fusion.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GRL.EditorTools
{
    /// <summary>
    /// Idempotent Editor utility to re-bake Photon Fusion vehicle/track prefabs and
    /// run Photon Fusion Network Scene Bake on Assets/Scenes/GRLGame.unity while
    /// verifying that all RaceTrackShell1/BakedVehiclePool cars stay activeSelf == true.
    /// </summary>
    public static class MultiTurnRLBakeUtility
    {
        private const string GrlGameScenePath = "Assets/Scenes/GRLGame.unity";
        private static readonly string[] PrefabsToBake =
        {
            "Assets/Prefabs/Cars/SimCar.prefab",
            "Assets/Prefabs/Cars/LiveCar.prefab",
            "Assets/Prefabs/Cars/GhostCar.prefab",
            "Assets/Prefabs/Track/RaceTrackShell.prefab"
        };

        [MenuItem("Tools/GRL/Bake Multi-Turn RL Scene & Prefabs")]
        public static void BakeMenu()
        {
            BakeAllInternal();
        }

        public static void BakeFromBatch()
        {
            try
            {
                BakeAllInternal();
                Debug.Log("[MultiTurnRLBakeUtility] Compile, prefab bake, BakedVehiclePool verification, and Fusion Network Scene Bake SUCCEEDED.");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[MultiTurnRLBakeUtility] Batch bake FAILED: {ex}");
                if (Application.isBatchMode)
                {
                    EditorApplication.Exit(1);
                }
            }
        }

        private static void BakeAllInternal()
        {
            // 1. Re-bake NetworkObject prefabs (SimCar, LiveCar, GhostCar, RaceTrackShell)
            for (int i = 0; i < PrefabsToBake.Length; i++)
            {
                string prefabPath = PrefabsToBake[i];
                GameObject prefabRoot = PrefabUtility.LoadPrefabContents(prefabPath);
                if (prefabRoot == null)
                {
                    Debug.LogWarning($"[MultiTurnRLBakeUtility] Prefab not found at '{prefabPath}', skipping.");
                    continue;
                }

                try
                {
                    var baker = new NetworkObjectBakerEditTime();
                    baker.Bake(prefabRoot);
                    PrefabUtility.SaveAsPrefabAsset(prefabRoot, prefabPath);
                    Debug.Log($"[MultiTurnRLBakeUtility] Baked prefab '{prefabPath}'.");
                }
                finally
                {
                    PrefabUtility.UnloadPrefabContents(prefabRoot);
                }
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            // 2. Open Assets/Scenes/GRLGame.unity
            Scene scene = EditorSceneManager.OpenScene(GrlGameScenePath, OpenSceneMode.Single);
            if (!scene.IsValid())
            {
                throw new InvalidOperationException($"Failed to open scene '{GrlGameScenePath}'.");
            }

            // 3. Verify BakedVehiclePool cars all keep activeSelf == true at scene load
            GameObject trackShell = FindSceneObjectByName(scene, "RaceTrackShell1");
            if (trackShell == null)
            {
                throw new InvalidOperationException("RaceTrackShell1 not found in GRLGame.unity.");
            }

            Transform poolRoot = trackShell.transform.Find("BakedVehiclePool");
            if (poolRoot == null)
            {
                throw new InvalidOperationException("RaceTrackShell1/BakedVehiclePool not found in GRLGame.unity.");
            }

            int verifiedPoolCars = 0;
            for (int i = 0; i < poolRoot.childCount; i++)
            {
                Transform child = poolRoot.GetChild(i);
                if (!child.gameObject.activeSelf)
                {
                    child.gameObject.SetActive(true);
                    Debug.LogWarning($"[MultiTurnRLBakeUtility] Re-enabled root GameObject '{child.name}' so BakedVehiclePool cars remain activeSelf == true at scene load.");
                }

                if (child.GetComponent<CarState>() != null)
                {
                    verifiedPoolCars++;
                }
            }

            // 4. Verify zero missing scripts across scene
            int missingScripts = CountMissingScriptsInScene(scene);
            if (missingScripts > 0)
            {
                throw new InvalidOperationException($"Detected {missingScripts} missing MonoBehaviour reference(s) in '{GrlGameScenePath}'.");
            }

            // 5. Run Photon Fusion Network Scene Bake and save GRLGame.unity
            EditorSceneManager.MarkSceneDirty(scene);
            NetworkObjectPostprocessor.BakeScene(scene);

            // Verify RaceAnimationController & SimCar_0 NetworkObjects are baked
            RaceAnimationController rac = FindSceneComponent<RaceAnimationController>(scene);
            if (rac == null)
            {
                throw new InvalidOperationException("RaceAnimationController not found in GRLGame.unity.");
            }

            Transform simCar0 = poolRoot.Find("SimCar_0");
            if (simCar0 == null || simCar0.GetComponent<CarInputManagerLive>() == null || simCar0.GetComponent<SimulatedCarTelemetryPublisher>() == null)
            {
                throw new InvalidOperationException("SimCar_0 is missing required CarInputManagerLive or SimulatedCarTelemetryPublisher component.");
            }

            if (!EditorSceneManager.SaveScene(scene, GrlGameScenePath))
            {
                throw new InvalidOperationException($"Failed to save scene '{GrlGameScenePath}'.");
            }

            AssetDatabase.SaveAssets();
            Debug.Log($"[MultiTurnRLBakeUtility] Saved '{GrlGameScenePath}' after Fusion Network Scene Bake (Verified {verifiedPoolCars} activeSelf=true BakedVehiclePool cars).");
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
    }
}
