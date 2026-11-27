using Assets.GRL.Scripts.Managers;
using Assets.GRL.Scripts.Player;
using Assets.Scripts.Cars;
using Assets.Scripts.Managers;
using cryptokartz.Scripts.Player;
using Fusion;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.UIElements;
using static Unity.Collections.Unicode;

public class SimulatedCarSpawnManager : NetworkBehaviour
{
    public int _levelId;
    public int _colorId;
    public string _vid;
    GameObject _trackPlatform;
    GameObject _masterTelemetrySubsciber;


    public override void Spawned()
    {

        if (Object.Runner.IsServer)
        {
            GetComponent<CarInputManagerLive>().enabled = true;
            GetComponent<CarInputManagerLive>().IsSimulated = true;
            //GetComponent<CarControlDataLivePublisher>().enabled = false;
            GetComponent<PlayerInputProvider>().enabled = false;

            _levelId = Object.GetComponent<CarDataNetwork>().LevelId;
            _colorId = Object.GetComponent<CarDataNetwork>().ColorId;
            _vid = Object.GetComponent<CarDataNetwork>().Vid;
            // Telemetry registration now happens in GameManager when CarState is activated.
        }
        else
        {
            GetComponent<CarInputManagerLive>().enabled = false;
            GetComponent<PlayerInputProvider>().enabled = true;
        }
    }

    private GameObject FindInRunnerScene(string objectName)
    {
        foreach (var rootObj in gameObject.scene.GetRootGameObjects())
        {
            Transform[] transforms = rootObj.GetComponentsInChildren<Transform>(true);
            foreach (Transform t in transforms)
            {
                if (t.name == objectName) return t.gameObject;
            }
        }
        return null;
    }
}
