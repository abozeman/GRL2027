using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build.Profile;
using UnityEditor.Build.Reporting;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace GRL.EditorTools
{
    /// <summary>
    /// Automates the GRL2027 dedicated server build using Unity 6 Build Profiles:
    ///   1) Activates "GRLServerProfile" (StandaloneWindows64 Dedicated Server)
    ///   2) Builds GlobalRemoteLive2027.exe into C:\Users\antho\GRLDemo\GRL2027ServerContainer\GameServerBuild
    ///   3) Always restores "GRLClientProfile" (Android / Quest) in a finally block even if the build fails.
    ///
    /// Invoke via Unity Editor menu:
    ///   GRL -> Build -> Build Server (GRLServerProfile -> Restore GRLClientProfile)
    /// or CLI batchmode (once the Editor is closed):
    ///   Unity.exe -batchmode -quit -projectPath C:\Users\antho\GRLDemo\GRL2027 -executeMethod GRL.EditorTools.GRLServerBuildRunner.BuildServerAndRestoreClient
    /// </summary>
    public static class GRLServerBuildRunner
    {
        private const string ServerProfilePath = "Assets/Settings/Build Profiles/GRLServerProfile.asset";
        private const string ClientProfilePath = "Assets/Settings/Build Profiles/GRLClientProfile.asset";
        private const string DefaultOutputDirectory = @"C:\Users\antho\GRLDemo\GRL2027ServerContainer\GameServerBuild";
        private const string ServerExecutableName = "GlobalRemoteLive2027.exe";

        [MenuItem("GRL/Build/Build Server (GRLServerProfile -> Restore GRLClientProfile)")]
        public static void BuildServerAndRestoreClient()
        {
            BuildProfile serverProfile = LoadBuildProfile("GRLServerProfile", ServerProfilePath);
            BuildProfile clientProfile = LoadBuildProfile("GRLClientProfile", ClientProfilePath);

            if (serverProfile == null)
            {
                Debug.LogError($"[GRLServerBuildRunner] Could not locate Build Profile 'GRLServerProfile' (expected at '{ServerProfilePath}'). Aborting build.");
                if (Application.isBatchMode) EditorApplication.Exit(1);
                return;
            }

            if (clientProfile == null)
            {
                Debug.LogWarning($"[GRLServerBuildRunner] Could not locate Build Profile 'GRLClientProfile' (expected at '{ClientProfilePath}'). Will restore previous active profile instead.");
                clientProfile = BuildProfile.GetActiveBuildProfile();
            }

            bool buildSucceeded = false;
            Stopwatch sw = Stopwatch.StartNew();

            try
            {
                // 1. Activate GRLServerProfile
                Debug.Log($"[GRLServerBuildRunner] Switching active Build Profile -> '{serverProfile.name}'...");
                BuildProfile.SetActiveBuildProfile(serverProfile);

                BuildProfile activeNow = BuildProfile.GetActiveBuildProfile();
                string[] scenes = serverProfile.scenes != null
                    ? serverProfile.scenes.Where(s => s != null && s.enabled).Select(s => s.path).ToArray()
                    : Array.Empty<string>();

                Debug.Log(
                    $"[GRLServerBuildRunner] Active Build Profile: '{(activeNow != null ? activeNow.name : "(none)")}' | " +
                    $"Target: {EditorUserBuildSettings.activeBuildTarget} (Subtarget: {EditorUserBuildSettings.standaloneBuildSubtarget}) | " +
                    $"Scenes ({scenes.Length}): {string.Join(", ", scenes)}");

                // 2. Ensure target output directory exists
                if (!Directory.Exists(DefaultOutputDirectory))
                {
                    Directory.CreateDirectory(DefaultOutputDirectory);
                }

                string executablePath = Path.Combine(DefaultOutputDirectory, ServerExecutableName);
                Debug.Log($"[GRLServerBuildRunner] Starting dedicated server build -> '{executablePath}'...");

                var buildOptions = new BuildPlayerWithProfileOptions
                {
                    buildProfile = serverProfile,
                    locationPathName = executablePath,
                    options = BuildOptions.None
                };

                BuildReport report = BuildPipeline.BuildPlayer(buildOptions);
                sw.Stop();

                if (report != null && report.summary.result == BuildResult.Succeeded)
                {
                    buildSucceeded = true;
                    Debug.Log(
                        $"[GRLServerBuildRunner] SERVER BUILD SUCCEEDED in {sw.Elapsed.TotalSeconds:F1}s | " +
                        $"Output: '{report.summary.outputPath}' | Size: {report.summary.totalSize / (1024f * 1024f):F2} MB | " +
                        $"Warnings: {report.summary.totalWarnings} | Errors: {report.summary.totalErrors}");
                }
                else
                {
                    string resultStr = report != null ? report.summary.result.ToString() : "NullReport";
                    int errors = report != null ? report.summary.totalErrors : -1;
                    int warnings = report != null ? report.summary.totalWarnings : -1;
                    Debug.LogError(
                        $"[GRLServerBuildRunner] SERVER BUILD FAILED ({resultStr}) after {sw.Elapsed.TotalSeconds:F1}s | " +
                        $"Errors: {errors} | Warnings: {warnings}");
                }
            }
            catch (Exception ex)
            {
                sw.Stop();
                Debug.LogException(ex);
            }
            finally
            {
                // 3. Always switch back to GRLClientProfile so the Editor is never left on the server profile.
                // Re-load the asset because BuildPipeline.BuildPlayer triggers UnloadUnusedAssets(), which can
                // unload the previously cached BuildProfile reference.
                BuildProfile restoredProfileAsset = LoadBuildProfile("GRLClientProfile", ClientProfilePath) ?? clientProfile;
                if (restoredProfileAsset != null)
                {
                    Debug.Log($"[GRLServerBuildRunner] Restoring active Build Profile -> '{restoredProfileAsset.name}'...");
                    BuildProfile.SetActiveBuildProfile(restoredProfileAsset);

                    BuildProfile restored = BuildProfile.GetActiveBuildProfile();
                    string restoredName = restored != null ? restored.name : "(none)";
                    Debug.Log(
                        $"[GRLServerBuildRunner] Confirmed active Build Profile restored to '{restoredName}' " +
                        $"(Target: {EditorUserBuildSettings.activeBuildTarget}).");
                }
                else
                {
                    Debug.LogError("[GRLServerBuildRunner] Failed to re-load 'GRLClientProfile' in finally block!");
                }
            }

            if (Application.isBatchMode)
            {
                EditorApplication.Exit(buildSucceeded ? 0 : 1);
            }
        }

        public static void RestoreClientProfile()
        {
            BuildProfile clientProfile = LoadBuildProfile("GRLClientProfile", ClientProfilePath);
            if (clientProfile == null)
            {
                Debug.LogError($"[GRLServerBuildRunner] Could not locate Build Profile 'GRLClientProfile' at '{ClientProfilePath}'.");
                if (Application.isBatchMode) EditorApplication.Exit(1);
                return;
            }

            BuildProfile.SetActiveBuildProfile(clientProfile);
            BuildProfile activeNow = BuildProfile.GetActiveBuildProfile();
            string activeName = activeNow != null ? activeNow.name : "(none)";
            Debug.Log($"[GRLServerBuildRunner] Confirmed active Build Profile restored to '{activeName}' (Target: {EditorUserBuildSettings.activeBuildTarget}).");

            if (Application.isBatchMode)
            {
                EditorApplication.Exit(string.Equals(activeName, "GRLClientProfile", StringComparison.OrdinalIgnoreCase) ? 0 : 1);
            }
        }

        private static BuildProfile LoadBuildProfile(string profileName, string expectedAssetPath)
        {
            BuildProfile direct = AssetDatabase.LoadAssetAtPath<BuildProfile>(expectedAssetPath);
            if (direct != null) return direct;

            string[] guids = AssetDatabase.FindAssets($"t:BuildProfile {profileName}");
            for (int i = 0; i < guids.Length; i++)
            {
                string path = AssetDatabase.GUIDToAssetPath(guids[i]);
                BuildProfile candidate = AssetDatabase.LoadAssetAtPath<BuildProfile>(path);
                if (candidate != null && string.Equals(candidate.name, profileName, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }

            return null;
        }
    }
}
