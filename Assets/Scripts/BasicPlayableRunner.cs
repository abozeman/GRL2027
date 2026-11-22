using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Animations;

[RequireComponent(typeof(Animator))]
public class BasicPlayableRunner : MonoBehaviour
{
    public AnimationClip liftClip;
    private PlayableGraph _graph;

    void Start()
    {
        // 1. Create the master graph
        _graph = PlayableGraph.Create("RaceLightsGraph");
        _graph.SetTimeUpdateMode(DirectorUpdateMode.GameTime);

        // 2. Create an Output targeting this GameObject's Animator
        var animOutput = AnimationPlayableOutput.Create(_graph, "Animation", GetComponent<Animator>());

        // 3. Wrap your AnimationClip in a Playable node
        var clipPlayable = AnimationClipPlayable.Create(_graph, liftClip);

        // 4. Connect the node to the output
        animOutput.SetSourcePlayable(clipPlayable);

        // 5. Start evaluation
        _graph.Play();
    }

    // CRITICAL: Always destroy manual graphs when the object is destroyed
    void OnDestroy()
    {
        if (_graph.IsValid())
        {
            _graph.Destroy();
        }
    }
}