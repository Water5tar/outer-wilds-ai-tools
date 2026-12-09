using System;
using System.IO.MemoryMappedFiles;
using HarmonyLib;
using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed partial class LocalFlight
    {
        private const int HeightOff=0, HoldingHeight=1, AdjustingHeight=2, LimitedLift=3, NoPlanet=4, NoPilot=5;
        private MemoryMappedFile heightMap;
        private MemoryMappedViewAccessor heightBox;
        private int heightState;
        private long heightRequest;
        private float targetRadius;
        private OWRigidbody heightShip, heightPlanet;
        private RulesetDetector heightRules;
        private LandingPadManager heightGear;
        private ThrusterModel heightThrusters;
        private ShipResources heightResources;
        private Autopilot heightAutopilot;
        private ForceDetector heightForces;
        private bool HeightEnabled { get { return heightState>=HoldingHeight && heightState<=LimitedLift; } }

        private void InitializeAltitudeHold()
        {
            heightMap=MemoryMappedFile.CreateOrOpen("Local\\CodexOuterWildsAltitude",48);
            heightBox=heightMap.CreateViewAccessor();
            heightRequest=heightBox.ReadInt64(8);
            heightBox.Write(4,System.Diagnostics.Process.GetCurrentProcess().Id);
            heightBox.Write(20,HeightOff);
            heightBox.Write(24,heightRequest);
            harmony.Patch(AccessTools.Method(typeof(ShipThrusterController),"ReadTranslationalInput"),
                postfix:new HarmonyMethod(typeof(LocalFlight),"ApplyAltitudeInput"));
            heightBox.Write(0,0x414C5401);
        }

        private void CloseAltitudeHold()
        {
            if (heightBox!=null) { heightBox.Write(0,0); heightBox.Dispose(); }
            if (heightMap!=null) heightMap.Dispose();
        }

        private void SetHeightState(int next)
        {
            if (heightState==next) return;
            heightState=next;
            heightBox.Write(20,next);
        }

        private OWRigidbody LocalPlanet()
        {
            var rules=heightRules==null ? null : heightRules.GetPlanetoidRuleset();
            return rules==null ? null : rules.GetAttachedOWRigidbody();
        }

        private bool CanHoldHeight()
        {
            return !active && Cockpit() && heightShip!=null && heightResources!=null && heightResources.AreThrustersUsable()
                && heightGear!=null && !heightGear.IsLanded() && heightThrusters!=null && heightForces!=null
                && heightAutopilot!=null && !heightAutopilot.IsFlyingToDestination() && !heightAutopilot.IsMatchingVelocity();
        }

        private void BeginAltitudeHold()
        {
            if (HeightEnabled) return;
            heightShip=Locator.GetShipBody();
            var detector=Locator.GetShipDetector();
            heightRules=detector==null ? null : detector.GetComponent<RulesetDetector>();
            if (heightShip==null || !Cockpit()) { SetHeightState(NoPilot); return; }
            heightResources=heightShip.GetComponent<ShipResources>();
            heightThrusters=heightShip.GetComponentInChildren<ThrusterModel>();
            heightGear=heightShip.GetComponentInChildren<LandingPadManager>();
            heightAutopilot=heightShip.GetComponent<Autopilot>();
            heightForces=heightShip.GetAttachedForceDetector();
            if (!CanHoldHeight()) { SetHeightState(NoPilot); return; }
            heightPlanet=LocalPlanet();
            if (heightPlanet==null || heightPlanet==heightShip) { SetHeightState(NoPlanet); return; }
            targetRadius=(heightShip.GetWorldCenterOfMass()-heightPlanet.GetWorldCenterOfMass()).magnitude;
            SetHeightState(targetRadius>1f ? HoldingHeight : NoPlanet);
        }

        private void UpdateAltitudeRequest()
        {
            if (heightBox==null) return;
            if (HeightEnabled && !CapturePause.IsFrozen && !CanHoldHeight()) SetHeightState(NoPilot);
            long id=heightBox.ReadInt64(8);
            if (id==heightRequest || (id&1)!=0) return;
            int on=heightBox.ReadInt32(16);
            long deadline=heightBox.ReadInt64(32);
            if (id!=heightBox.ReadInt64(8)) return;
            if(on==2)
            {
                hull=Locator.GetShipTransform();
                bool valid=Cockpit() && hull!=null && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()<=deadline;
                if(valid && !LandingView(true)) return;
                heightBox.Write(40,valid?1:0);
            }
            heightRequest=id;
            if (on==0) SetHeightState(HeightOff);
            else if (on==1 && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()<=deadline) BeginAltitudeHold();
            heightBox.Write(24,id);
        }

        // Only the radial acceleration is controlled. The game keeps all steering and tangential input.
        internal static float AltitudeThrust(float heightError,float radialSpeed,float environmentalAcceleration,
                                             float tangentSpeedSquared,float radius,float thrust)
        {
            float desiredSpeed=Mathf.Clamp(heightError*0.9f,-8f,8f);
            return ((desiredSpeed-radialSpeed)*2f-environmentalAcceleration-tangentSpeedSquared/radius)/thrust;
        }

        internal static Vector3 WithAltitudeThrust(Vector3 manual, Vector3 localUp, float lift, float limit)
        {
            float applied=Mathf.Clamp(lift,-limit,limit);
            Vector3 sideways=Vector3.ProjectOnPlane(manual,localUp);
            float remaining=Mathf.Sqrt(Mathf.Max(0f,limit*limit-applied*applied));
            return localUp*applied+Vector3.ClampMagnitude(sideways,remaining);
        }

        private bool UpdateManualHeight(bool verticalInput, float radius)
        {
            if (verticalInput || heightState==AdjustingHeight) targetRadius=radius;
            if (verticalInput) SetHeightState(AdjustingHeight);
            return verticalInput;
        }

        private static void ApplyAltitudeInput(ShipThrusterController __instance,ref Vector3 __result)
        {
            var pilot=instance;
            if (pilot!=null && pilot.HeightEnabled && !CapturePause.IsFrozen && pilot.heightShip!=null
                && __instance.gameObject==pilot.heightShip.gameObject)
                pilot.CorrectHeight(ref __result);
        }

        private void CorrectHeight(ref Vector3 input)
        {
            if (!CanHoldHeight()) { SetHeightState(NoPilot); return; }
            if (heightPlanet==null || LocalPlanet()!=heightPlanet) { SetHeightState(NoPlanet); return; }
            Vector3 offset=heightShip.GetWorldCenterOfMass()-heightPlanet.GetWorldCenterOfMass();
            float radius=offset.magnitude;
            if (radius<=1f) { SetHeightState(NoPlanet); return; }
            bool manual=OWInput.GetValue(InputLibrary.thrustUp,InputMode.All)>0.01f ||
                        OWInput.GetValue(InputLibrary.thrustDown,InputMode.All)>0.01f;
            if (UpdateManualHeight(manual,radius)) return;
            Vector3 up=offset/radius;
            Vector3 velocity=heightShip.GetVelocity()-heightPlanet.GetVelocity();
            Vector3 environment=heightForces.GetForceAcceleration()-heightPlanet.GetAcceleration();
            float thrust=heightThrusters.GetMaxTranslationalThrust();
            if (!(thrust>0f)) { SetHeightState(NoPilot); return; }
            float limit=Mathf.Clamp01(heightRules.GetThrustLimit()/thrust);
            float lift=AltitudeThrust(targetRadius-radius,Vector3.Dot(velocity,up),Vector3.Dot(environment,up),
                                      Vector3.ProjectOnPlane(velocity,up).sqrMagnitude,radius,thrust);
            if (float.IsNaN(lift) || float.IsInfinity(lift)) { SetHeightState(NoPlanet); return; }
            Vector3 localUp=heightShip.transform.InverseTransformDirection(up);
            if(OWInput.IsInputMode(InputMode.LandingCam) && Vector3.ProjectOnPlane(input,localUp).sqrMagnitude<.001f)
            {
                var drift=heightShip.GetVelocity()-heightPlanet.GetPointVelocity(heightShip.GetWorldCenterOfMass());
                input+=heightShip.transform.InverseTransformDirection(-Vector3.ProjectOnPlane(drift,up))*
                    (1.6f/thrust);
            }
            input=WithAltitudeThrust(input,localUp,lift,limit);
            SetHeightState(Mathf.Abs(lift)>limit ? LimitedLift : HoldingHeight);
        }
    }
}
