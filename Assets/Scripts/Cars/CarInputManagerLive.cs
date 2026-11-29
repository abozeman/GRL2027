using Assets.GRL.Scripts.Player;
using Fusion;
using UnityEngine;

namespace Assets.Scripts.Cars
{
    public class CarInputManagerLive : NetworkBehaviour
    {
        private float steeringInput;
        private float throttleInput;

        [SerializeField] public CarControlDataLivePublisher _carControlPublisher;

        // THE MOTION GATE: Flag to detach MQTT and use Unity physics for WebXR
        [Networked] public NetworkBool IsSimulated { get; set; }

        // Adjust these to make the simulated car feel right in the browser
        public float MoveSpeed = 15f;
        public float TurnSpeed = 100f;

        private CarState _carState;

        public override void Spawned()
        {
            _carState = GetComponent<CarState>();
        }

        public override void FixedUpdateNetwork()
        {
            // Ignore input while pooled / inactive or held at start-line staging prior to IN_PROGRESS
            if (_carState != null && (!_carState.IsActive || _carState.IsHoldingAtStartLine)) return;

            // Both physical and simulated cars read input from the driver's client
            if (GetInput<PlayerInputProvider.CarInput>(out var input) == false) return;

            throttleInput = input.carControlValue.y;
            steeringInput = input.carControlValue.x;

            if (IsSimulated)
            {
                // WEBXR SIMULATOR LOGIC: Server moves the NetworkTransform directly
                if (Runner.IsServer)
                {
                    var nTransform = GetComponent<NetworkTransform>();
                    if (nTransform != null)
                    {
                        // Basic arcade physics for the browser simulator
                        Vector3 moveVector = nTransform.transform.forward * throttleInput * MoveSpeed * Runner.DeltaTime;
                        nTransform.transform.position += moveVector;
                        nTransform.transform.Rotate(0, steeringInput * TurnSpeed * Runner.DeltaTime, 0);
                    }
                }
            }
            else
            {
                // PHYSICAL CAR LOGIC: Route directly to MQTT
                if (_carControlPublisher != null)
                {
                    _carControlPublisher.setControl(steeringInput, throttleInput);
                }
            }
        }
    }
}