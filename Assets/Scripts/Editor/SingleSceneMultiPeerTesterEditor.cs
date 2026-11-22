#if UNITY_EDITOR
using UnityEditor;
using UnityEngine;

[CustomEditor(typeof(SingleSceneMultiPeerTester))]
public class SingleSceneMultiPeerTesterEditor : Editor
{
    public override void OnInspectorGUI()
    {
        DrawDefaultInspector();

        var tester = (SingleSceneMultiPeerTester)target;

        EditorGUILayout.Space(8);
        EditorGUILayout.LabelField("Quick Test Controls", EditorStyles.boldLabel);

        using (new EditorGUI.DisabledScope(!Application.isPlaying))
        {
            if (GUILayout.Button("Start Server + Client"))
            {
                tester.StartServerAndClientMenu();
            }

            if (GUILayout.Button("Start Client Only"))
            {
                tester.StartClientOnlyMenu();
            }

            EditorGUILayout.Space(4);
            GUI.backgroundColor = Color.cyan;
            if (GUILayout.Button($"Publish Race State ({tester.TargetRaceState})"))
            {
                tester.PublishRaceStateMenu();
            }
            GUI.backgroundColor = Color.white;
        }

        if (!Application.isPlaying)
        {
            EditorGUILayout.HelpBox("Enter Play Mode to start runners and publish MQTT race states.", MessageType.Info);
        }
    }
}
#endif