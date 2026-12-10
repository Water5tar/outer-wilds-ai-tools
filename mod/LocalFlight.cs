using System;
using System.IO.MemoryMappedFiles;
using HarmonyLib;
using UnityEngine;
using UnityEngine.InputSystem;

namespace LocalOuterWildsControl
{
    internal sealed partial class LocalFlight : MonoBehaviour
    {
        private const string MapName="Local\\CodexOuterWildsFlight";
        private const string HarmonyId="local.codex.outerwilds.flight";
        private const int Idle=0, Ignition=1, Climb=2, Circuit=3, Brake=4, Descent=5, Landed=6, Observe=7, Cancelled=8, Survey=9;
        private static LocalFlight instance;
        private MemoryMappedFile map;
        private MemoryMappedViewAccessor state;
        private Harmony harmony;
        private KnownBodies destinations;
        private Autopilot cruiseAutopilot;
        private OWRigidbody cruiseShip;
        private ThrusterModel cruiseThrusters;
        private ShipResources cruiseResources;
        private LandingPadManager cruiseGear;
        private readonly RaycastHit[] contacts=new RaycastHit[32];
        private OWRigidbody ship, reference;
        private ThrusterModel thruster;
        private LandingPadManager gear;
        private ShipResources resources;
        private ForceDetector forces;
        private Transform hull, local;
        private Vector3 origin, localUp, localNorth, localEast;
        private Vector3 translation, rotation;
        private long command;
        private int phase;
        private bool active;
        private float stageTime, began, clearance, radius, loopSeconds, stableFor;
        private float altitude, lateral, verticalSpeed, horizontalSpeed, bearing, distance;
        private float angleError, landingSpeed;
        private int captureFrame;

        public void Initialize(KnownBodies known)
        {
            instance=this;
            destinations=known;
            map=MemoryMappedFile.CreateOrOpen(MapName,128);
            state=map.CreateViewAccessor();
            command=state.ReadInt64(0);
            harmony=new Harmony(HarmonyId);
            harmony.Patch(AccessTools.Method(typeof(OWInput),"GetValue",new []{typeof(IInputCommands),typeof(InputMode)}),
                postfix:new HarmonyMethod(typeof(LocalFlight),"OverrideTranslation"));
            harmony.Patch(AccessTools.Method(typeof(ShipThrusterController),"ReadRotationalInput"),
                postfix:new HarmonyMethod(typeof(LocalFlight),"OverrideRotation"));
            InitializeAltitudeHold();
            InitRoute();
        }

        private void OnDestroy()
        {
            CloseRoute();
            CloseAltitudeHold();
            if (instance==this) instance=null;
            if (harmony!=null) harmony.UnpatchSelf();
            if (state!=null) state.Dispose();
            if (map!=null) map.Dispose();
        }

        private UnityEngine.InputSystem.Controls.KeyControl cameraKey;
        private float releaseCameraKey, nextCameraTap;
        private ShipCockpitController landingConsole;

        private static void QueueKey(UnityEngine.InputSystem.Controls.KeyControl key,float value)
        {
            UnityEngine.InputSystem.LowLevel.InputEventPtr evt;
            using(UnityEngine.InputSystem.LowLevel.StateEvent.From(key.device,out evt))
            {
                key.WriteValueIntoEvent(value,evt);
                InputSystem.QueueEvent(evt);
            }
        }

        private bool LandingView(bool wanted)
        {
            if(hull==null || !Cockpit()) return false;
            if(landingConsole==null) landingConsole=hull.GetComponentInChildren<ShipCockpitController>();
            if(landingConsole==null) return false;
            bool activeView=landingConsole.UsingLandingCam();
            if(ApproachGeometry.LandingViewMatches(wanted,activeView))
            {
                var activeCam=Locator.GetActiveCamera();
                return activeCam!=null && (activeCam.GetComponent<LandingCamera>()!=null)==wanted;
            }
            if(cameraKey!=null || Time.unscaledTime<nextCameraTap) return false;
            foreach(var action in InputSystem.ListEnabledActions())
            {
                if(!string.Equals(action.name,"landingCamera",StringComparison.OrdinalIgnoreCase)) continue;
                foreach(var control in action.controls)
                {
                    var key=control as UnityEngine.InputSystem.Controls.KeyControl;
                    if(key==null || key.device!=Keyboard.current || key.isPressed) continue;
                    cameraKey=key;releaseCameraKey=Time.unscaledTime+.1f;nextCameraTap=Time.unscaledTime+1.2f;
                    QueueKey(key,1f);
                    Debug.Log("[Local flight] Native landing view "+(wanted?"enter ":"exit ")+key.path);
                    return false;
                }
            }
            return false;
        }

        private bool Cockpit()
        {
            return Application.isFocused && Time.timeScale>0f && OWInput.IsInputMode(InputMode.ShipCockpit | InputMode.LandingCam);
        }

        private static void OverrideTranslation(IInputCommands __0, ref float __result)
        {
            var pilot=instance;
            if (pilot==null || !pilot.Cockpit()) return;
            bool departing=pilot.routeReason==FlightRules.Departure && pilot.RequestedAlignment;
            if(!pilot.active && !departing)return;
            var axes=pilot.active?pilot.translation:pilot.departureAxes;
            if (ReferenceEquals(__0,InputLibrary.thrustX)) __result=axes.x;
            else if (ReferenceEquals(__0,InputLibrary.thrustZ)) __result=axes.z;
            else if (ReferenceEquals(__0,InputLibrary.thrustUp)) __result=Mathf.Max(0,axes.y);
            else if (ReferenceEquals(__0,InputLibrary.thrustDown)) __result=Mathf.Max(0,-axes.y);
        }

        private static void OverrideRotation(ref Vector3 __result)
        {
            var pilot=instance;
            if (pilot==null || !pilot.Cockpit() || OWInput.IsPressed(InputLibrary.freeLook,0f)) return;
            if (pilot.active)
            {
                if (!pilot.gear.IsLanded() && pilot.resources.AreThrustersUsable()) __result=pilot.rotation;
                return;
            }
            if (pilot.HeightEnabled && OWInput.IsInputMode(InputMode.LandingCam) && pilot.heightPlanet!=null &&
                __result.sqrMagnitude<.004f)
            {
                var vessel=pilot.heightShip;
                var normal=(vessel.GetWorldCenterOfMass()-pilot.heightPlanet.GetWorldCenterOfMass()).normalized;
                var frame=vessel.transform;
                var axis=Vector3.Cross(frame.up,normal);
                if(axis.sqrMagnitude<.0001f) axis=frame.right;
                float angle=Vector3.Angle(frame.up,normal)*Mathf.Deg2Rad;
                var spin=vessel.GetAngularVelocity()-pilot.heightPlanet.GetAngularVelocity();
                var correction=axis.normalized*Mathf.Min(angle*2f,1.2f)-Vector3.ProjectOnPlane(spin,normal);
                __result=Vector3.ClampMagnitude(frame.InverseTransformDirection(correction)*4f/
                    Mathf.Max(.1f,pilot.heightThrusters.GetMaxRotationalThrust()),1f);
                return;
            }
            // The game's autopilot continues to own all translation.
            if (__result.sqrMagnitude>0.004f || !OWInput.IsInputMode(InputMode.ShipCockpit)) return;
            Vector3 tracking;
            if (pilot.TryTrackDestination(out tracking)) __result=tracking;
        }

        private bool TryTrackDestination(out Vector3 demand)
        {
            demand=Vector3.zero;
            bool aligning=(routeReason==FlightRules.Align || routeReason==FlightRules.Departure) && RequestedAlignment;
            var locked=Locator.GetReferenceFrame(true);
            var target=aligning || (locked!=null && locked==cruiseLock)?locked:destinations.NamedLock;
            var body=Locator.GetShipBody();
            if (target==null || body==null) return false;
            if (cruiseShip!=body)
            {
                cruiseShip=body;
                var transform=Locator.GetShipTransform();
                if (transform==null) { cruiseShip=null; return false; }
                cruiseAutopilot=transform.GetComponentInChildren<Autopilot>();
                cruiseThrusters=transform.GetComponentInChildren<ThrusterModel>();
                cruiseResources=transform.GetComponentInChildren<ShipResources>();
                cruiseGear=transform.GetComponentInChildren<LandingPadManager>();
            }
            if (cruiseAutopilot==null || cruiseThrusters==null || cruiseResources==null || cruiseGear==null ||
                (!aligning && !cruiseAutopilot.IsFlyingToDestination()) || !cruiseResources.AreThrustersUsable() || cruiseGear.IsLanded())
                return false;

            Transform frame=body.transform;
            Vector3 offset=target.GetPosition()-body.GetWorldCenterOfMass();
            if (offset.sqrMagnitude<16f) return false;
            Vector3 aim=frame.InverseTransformDirection(offset.normalized);
            Vector3 axis=Vector3.Cross(Vector3.forward,aim);
            float degrees=Vector3.Angle(Vector3.forward,aim);
            if (axis.sqrMagnitude<0.0001f && degrees>90f) axis=Vector3.up;
            Vector3 spin=frame.InverseTransformDirection(body.GetAngularVelocity());
            Vector3 desired=axis.normalized*Mathf.Min(degrees*Mathf.Deg2Rad*3.6f,1.05f);
            float thrust=Mathf.Max(0.1f,cruiseThrusters.GetMaxRotationalThrust());
            demand=Vector3.ClampMagnitude((desired-spin)*5.2f/thrust,1f);
            return true;
        }

        private void Update()
        {
            if(cameraKey!=null && Time.unscaledTime>=releaseCameraKey)
            {QueueKey(cameraKey,0f);cameraKey=null;}
            if (state==null) return;
            UpdateAltitudeRequest();
            PublishRoute();
            state.Write(16,Cockpit()?1:0);
            long id=state.ReadInt64(0);
            if (id!=command && (id&1)==0)
            {
                int kind=state.ReadInt32(8);
                float alt=state.ReadSingle(12), size=state.ReadSingle(20);
                if (id==state.ReadInt64(0))
                {
                    command=id;
                    if (HeightEnabled) SetHeightState(HeightOff);
                    if (kind==0) Stop(Cancelled);
                    else if (kind==2)
                    {
                        int length=state.ReadInt32(84);
                        if (length<1 || length>40) Stop(Observe);
                        else
                        {
                            byte[] name=new byte[length];
                            state.ReadArray(88,name,0,length);
                            StartPlanetLanding(System.Text.Encoding.UTF8.GetString(name));
                        }
                    }
                    else StartFlight(alt,size);
                }
            }

            if (!active) return;
            var key=Keyboard.current;
            bool manual=key!=null && (key.wKey.wasPressedThisFrame || key.sKey.wasPressedThisFrame ||
                key.aKey.wasPressedThisFrame || key.dKey.wasPressedThisFrame || key.leftShiftKey.wasPressedThisFrame ||
                key.leftCtrlKey.wasPressedThisFrame || key.qKey.wasPressedThisFrame);
            if (!Cockpit() || manual)
                Stop(Cancelled);
            else if (resources==null || !resources.AreThrustersUsable())
                Stop(Observe);
            else if (Time.unscaledTime-began>76f)
                Stop(Observe);
        }

        private bool Anchor(Vector3 center, out RaycastHit pad)
        {
            pad=new RaycastHit();
            float best=float.PositiveInfinity;
            int count=Physics.RaycastNonAlloc(center,-hull.up,contacts,13f,OWLayerMask.physicalMask,QueryTriggerInteraction.Ignore);
            for (int i=0;i<count;i++)
            {
                var hit=contacts[i];
                if (hit.collider==null || hit.collider.transform.IsChildOf(hull) || hit.distance>=best ||
                    Vector3.Dot(hit.normal,hull.up)<0.65f) continue;
                var body=hit.collider.GetComponentInParent<OWRigidbody>();
                if (body==null || body==ship) continue;
                best=hit.distance;
                pad=hit;
                reference=body;
            }
            return pad.collider!=null;
        }

        private void StartFlight(float height,float size)
        {
            if (active) { Stop(Cancelled); return; }
            planetLanding=false;
            ship=Locator.GetShipBody();
            hull=Locator.GetShipTransform();
            if (!Cockpit() || ship==null || hull==null)
            {
                Stop(Observe);
                return;
            }
            gear=hull.GetComponentInChildren<LandingPadManager>();
            thruster=hull.GetComponentInChildren<ThrusterModel>();
            resources=hull.GetComponentInChildren<ShipResources>();
            forces=ship.GetAttachedForceDetector();
            RaycastHit pad;
            if (gear==null || thruster==null || resources==null || !gear.IsLanded() ||
                !resources.AreThrustersUsable() || !Anchor(ship.GetWorldCenterOfMass(),out pad))
            {
                Stop(Observe);
                return;
            }

            local=reference.transform;
            origin=local.InverseTransformPoint(ship.GetWorldCenterOfMass());
            localUp=local.InverseTransformDirection(hull.up).normalized;
            localNorth=local.InverseTransformDirection(Vector3.ProjectOnPlane(hull.forward,hull.up).normalized);
            localEast=Vector3.Cross(localUp,localNorth).normalized;
            clearance=Mathf.Clamp(height,48f,140f);
            radius=Mathf.Clamp(size,12f,36f);
            loopSeconds=Mathf.Max(12f,2f*Mathf.PI*radius/13f);
            began=Time.unscaledTime;
            translation=Vector3.up;
            rotation=Vector3.zero;
            altitude=lateral=verticalSpeed=horizontalSpeed=bearing=distance=0f;
            landingSpeed=0f;
            active=true;
            Change(Ignition);
            Publish();
        }

        private static float Blend(float x)
        {
            x=Mathf.Clamp01(x);
            return x*x*x*(10f+x*(-15f+6f*x));
        }

        private static float BlendSlope(float x)
        {
            x=Mathf.Clamp01(x);
            return 30f*x*x*(1f-x)*(1f-x);
        }

        private void FixedUpdate()
        {
            if (!active || !Cockpit() || reference==null || hull==null) return;
            if(selectedFlight) {FlyToSelection();return;}
            if (planetLanding) { PlanetTick(); return; }
            Vector3 pos=ship.GetWorldCenterOfMass();
            Vector3 up=local.TransformDirection(localUp);
            Vector3 north=local.TransformDirection(localNorth);
            Vector3 east=local.TransformDirection(localEast);
            Vector3 displacement=pos-local.TransformPoint(origin);
            Vector3 velocity=ship.GetVelocity()-reference.GetPointVelocity(pos);
            altitude=Vector3.Dot(displacement,up);
            lateral=Vector3.ProjectOnPlane(displacement,up).magnitude;
            verticalSpeed=Vector3.Dot(velocity,up);
            horizontalSpeed=Vector3.ProjectOnPlane(velocity,up).magnitude;
            distance+=velocity.magnitude*Time.fixedDeltaTime;
            float now=Time.unscaledTime;
            float elapsed=now-stageTime;

            if (phase==Ignition)
            {
                translation=Vector3.up;
                if (!gear.IsLanded() && altitude>0.55f) Change(Climb);
                else if (elapsed>5f) Stop(Observe);
                Publish();
                return;
            }

            if (phase==Climb && altitude>clearance-7f && Mathf.Abs(verticalSpeed)<13f)
                Change(Circuit);
            if (phase==Circuit && now-stageTime>=loopSeconds)
                Change(Brake);
            if (phase==Brake)
            {
                bool centered=lateral<0.9f && horizontalSpeed<0.55f &&
                    Mathf.Abs(altitude-clearance)<1.15f && Mathf.Abs(verticalSpeed)<0.75f;
                stableFor=centered?stableFor+Time.fixedDeltaTime:0f;
                if (stableFor>0.40f) Change(Descent);
                else if (now-stageTime>8f) Stop(Observe);
            }
            if (!active) return;

            if (phase==Descent && gear.IsLanded() && now-stageTime>0.35f)
            {
                landingSpeed=Mathf.Abs(verticalSpeed);
                Stop(Landed);
                return;
            }

            Vector3 goal=local.TransformPoint(origin)+up*clearance;
            Vector3 feed=Vector3.zero;
            float yaw=0f;
            if (phase==Circuit)
            {
                float u=Mathf.Clamp01((now-stageTime)/loopSeconds);
                float theta=2f*Mathf.PI*Blend(u);
                float rate=2f*Mathf.PI*BlendSlope(u)/loopSeconds;
                goal+=radius*(east*(1f-Mathf.Cos(theta))+north*Mathf.Sin(theta));
                feed=radius*rate*(east*Mathf.Sin(theta)+north*Mathf.Cos(theta));
                yaw=theta*Mathf.Rad2Deg;
            }
            if (phase==Descent) goal=local.TransformPoint(origin)-up*0.31f;

            Vector3 error=goal-pos;
            Vector3 desiredHorizontal=Vector3.ClampMagnitude(
                Vector3.ProjectOnPlane(error,up)*0.82f+feed,16f);
            float vertLimit=phase==Climb ? 24f : (phase==Descent ?
                Mathf.Clamp(altitude*0.31f,0.58f,14f) : 10f);
            float speedUp=Mathf.Clamp(Vector3.Dot(error,up)*0.83f,-vertLimit,vertLimit);
            Vector3 desiredVelocity=desiredHorizontal+up*speedUp;
            Vector3 gravity=forces!=null?forces.GetForceAcceleration():-up*10f;
            Vector3 desiredAcceleration=(desiredVelocity-velocity)*2.15f-gravity;

            ApplyFlightAxes(desiredAcceleration,Quaternion.LookRotation(Quaternion.AngleAxis(yaw,up)*north,up));
            bearing=Vector3.SignedAngle(north,Vector3.ProjectOnPlane(hull.forward,up),up);

            if (phase==Circuit && altitude<clearance-16f)
                Stop(Observe);
            else if (phase==Descent && altitude<3.6f && lateral>2.8f)
                Stop(Observe);
            Publish();
        }

        private void ApplyFlightAxes(Vector3 desiredAcceleration,Quaternion target,float usableThrust=0f)
        {
            // Accelerate with the original thrusters and retain the original collision model.
            float thrust=Mathf.Max(.5f,usableThrust>0f?usableThrust:thruster.GetMaxTranslationalThrust());
            Vector3 demand=hull.InverseTransformDirection(desiredAcceleration/thrust);
            var lateralAxes=Vector2.ClampMagnitude(new Vector2(demand.x,demand.z),0.72f);
            translation=Vector3.MoveTowards(translation,
                new Vector3(lateralAxes.x,Mathf.Clamp(demand.y,-0.66f,1f),lateralAxes.y),
                Time.fixedDeltaTime*4.6f);


            Quaternion err=Quaternion.Inverse(hull.rotation)*target;
            if (err.w<0f) err=new Quaternion(-err.x,-err.y,-err.z,-err.w);
            float degrees;
            Vector3 axis;
            err.ToAngleAxis(out degrees,out axis);
            if (degrees>180f) degrees-=360f;
            Vector3 spin=hull.InverseTransformDirection(ship.GetAngularVelocity()-reference.GetAngularVelocity());
            float maxRot=Mathf.Max(0.1f,thruster.GetMaxRotationalThrust());
            Vector3 targetSpin=Vector3.ClampMagnitude(axis*(degrees*Mathf.Deg2Rad*3.3f),0.95f);
            rotation=Vector3.ClampMagnitude((targetSpin-spin)*6.0f/maxRot,1.15f);
            angleError=Mathf.Abs(degrees);
        }

        private void Change(int next)
        {
            phase=next;
            stageTime=Time.unscaledTime;
            stableFor=0f;
        }

        private void Stop(int next)
        {
            selectedFlight=false;
            active=false;
            translation=rotation=Vector3.zero;
            Change(next);
            Publish();
        }

        private void Publish()
        {
            if (state==null) return;
            state.Write(24,++captureFrame);
            state.Write(28,phase);
            state.Write(32,altitude);
            state.Write(36,verticalSpeed);
            state.Write(40,horizontalSpeed);
            state.Write(44,lateral);
            state.Write(48,bearing);
            state.Write(52,distance);
            state.Write(56,angleError);
            state.Write(60,gear!=null && gear.IsLanded()?1:0);
            state.Write(64,landingSpeed);
            state.Write(72,command);
            state.Write(80,++captureFrame);
        }

    }
}


