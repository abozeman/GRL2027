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
            var carState = GetComponent<CarState>();
            var inputManager = GetComponent<CarInputManagerLive>();
            if (inputManager != null)
            {
                inputManager.enabled = true;
                // Only mark active Simulation Cars (SimCar) as simulated; pooled inactive cars stay disabled
                // until GameManager activates them via CarState.ConfigureAndActivate(...).
                inputManager.IsSimulated = carState == null || carState.IsActive;
            }
            //GetComponent<CarControlDataLivePublisher>().enabled = false;
            var inputProvider = GetComponent<PlayerInputProvider>();
            if (inputProvider != null) inputProvider.enabled = false;

            var carData = Object.GetComponent<CarDataNetwork>();
            if (carData != null)
            {
                _levelId = carData.LevelId;
                _colorId = carData.ColorId;
                _vid = carData.Vid;
            }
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
