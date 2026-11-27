using System.IO;
using Assets.Scripts.Config;
using UnityEditor;
using UnityEngine;

namespace Assets.Scripts.Editor
{
    public static class GRLNetworkConfigEditor
    {
        private const string ResourcesFolder = "Assets/Resources";
        private const string AssetPath = "Assets/Resources/" + GRLNetworkConfig.ResourceName + ".asset";

        [MenuItem("GRL/Network Configuration")]
        public static void SelectOrCreateNetworkConfig()
        {
            GRLNetworkConfig config = AssetDatabase.LoadAssetAtPath<GRLNetworkConfig>(AssetPath);
            if (config == null)
            {
                if (!Directory.Exists(ResourcesFolder))
                {
                    Directory.CreateDirectory(ResourcesFolder);
                }

                config = ScriptableObject.CreateInstance<GRLNetworkConfig>();
                AssetDatabase.CreateAsset(config, AssetPath);
                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();
                Debug.Log($"[GRLNetworkConfig] Created network configuration asset at {AssetPath}");
            }

            EditorUtility.FocusProjectWindow();
            Selection.activeObject = config;
            EditorGUIUtility.PingObject(config);
        }
    }
}
