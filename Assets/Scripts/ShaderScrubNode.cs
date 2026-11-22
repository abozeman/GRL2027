using UnityEngine;
using UnityEngine.Playables;

// 1. Define the behavior
public class ShaderScrubNode : PlayableBehaviour
{
    public Material targetMaterial;
    public string propertyName;
    public float startVal;
    public float endVal;

    public override void ProcessFrame(Playable playable, FrameData info, object playerData)
    {
        if (targetMaterial == null || playable.GetDuration() <= 0) return;

        float t = Mathf.Clamp01((float)(playable.GetTime() / playable.GetDuration()));
        targetMaterial.SetFloat(propertyName, Mathf.Lerp(startVal, endVal, t));
    }
}

// 2. Instantiate and run it in your Graph
public class TrackDrawController : MonoBehaviour
{
    public Renderer trackRenderer;
    private PlayableGraph _graph;

    public void StartTrackDraw(float dynamicDuration, float elapsedNetworkTime)
    {
        _graph = PlayableGraph.Create("TrackDrawGraph");

        // Create a ScriptPlayable node
        var scriptPlayable = ScriptPlayable<ShaderScrubNode>.Create(_graph);
        ShaderScrubNode node = scriptPlayable.GetBehaviour();

        // Configure it dynamically at runtime
        node.targetMaterial = trackRenderer.material;
        node.propertyName = "_Draw_Amount";
        node.startVal = 0f;
        node.endVal = 1f;

        // Set dynamic duration and fast-forward for late joiners
        scriptPlayable.SetDuration(dynamicDuration);
        scriptPlayable.SetTime(elapsedNetworkTime);

        // Connect to a ScriptPlayableOutput so Unity evaluates it every frame
        var output = ScriptPlayableOutput.Create(_graph, "ShaderOutput");
        output.SetSourcePlayable(scriptPlayable);

        _graph.Play();
    }

    void OnDestroy()
    {
        if (_graph.IsValid()) _graph.Destroy();
    }
}