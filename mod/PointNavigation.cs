using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using HarmonyLib;
using UnityEngine;
using UnityEngine.InputSystem;

namespace LocalOuterWildsControl
{
    internal sealed partial class PointNavigation : MonoBehaviour
    {
        private const string Channel = "Local\\CodexOuterWildsPoint";
        private const float GridStep = 0.63f;
        private const float Range = 24f;
        private const float ActorRange = 1.65f;
        private const int GridRadius = 40;
        private const string HarmonyId = "local.codex.outerwilds.point";
        private static PointNavigation instance;
        private readonly RaycastHit[] hits = new RaycastHit[24];
        private readonly Collider[] overlaps = new Collider[24];
        private readonly List<Vector3> route = new List<Vector3>();
        private readonly List<CharacterDialogueTree> nearbyDialogue = new List<CharacterDialogueTree>();
        private MemoryMappedFile map;
        private MemoryMappedViewAccessor mailbox;
        private CameraInput bridge;
        private PlayerCharacterController player;
        private Transform baseFrame, targetFrame;
        private Vector3 targetLocal, goalLocal, up, gridRight, gridForward;
        private Camera view;
        private int mask, groundMask, nextStep, phase, goalKind, solvingMs, progressStep;
        private long request;
        private bool plannedDetour, walking, looking, exactActor, retriedPath;
        private bool routeTurnsCorner;
        private Vector2 move;
        private float faceYawSpeed, facePitchSpeed;
        private float lastProgress, bestWaypointDistance, stopAt, talkSince, startedAt, radius, height;
        private Harmony harmony;

        public void Initialize(CameraInput input)
        {
            bridge = input;
            instance = this;
            map = MemoryMappedFile.CreateOrOpen(Channel, 80);
            mailbox = map.CreateViewAccessor();
            request = mailbox.ReadInt64(0);
            harmony = new Harmony(HarmonyId);
            var original = AccessTools.Method(typeof(OWInput), "GetAxisValue",
                new [] {typeof(IInputCommands), typeof(InputMode)});
            harmony.Patch(original, postfix: new HarmonyMethod(typeof(PointNavigation), "OverrideMove"));
            HookJump();
            harmony.Patch(AccessTools.Method(typeof(JetpackThrusterController),"GetRawInput"),
                postfix:new HarmonyMethod(typeof(PointNavigation),"ReadApproachJets"));
            harmony.Patch(AccessTools.Method(typeof(PlayerCharacterController), "CalculateJumpSpeed"),
                postfix: new HarmonyMethod(typeof(PointNavigation), "LimitSelectedLaunch"));
            OpenTrail();
            OpenExplore();
        }

        private void OnDestroy()
        {
            if (instance == this) instance = null;
            if (harmony != null) harmony.UnpatchSelf();
            CloseTrail();
            CloseExplore();
            if (mailbox != null) mailbox.Dispose();
            if (map != null) map.Dispose();
        }

        private static void OverrideMove(IInputCommands __0, ref Vector2 __result)
        {
            var nav = instance;
            if (nav == null || CapturePause.IsFrozen || !Application.isFocused || !OWInput.IsInputMode(InputMode.Character) ||
                Cursor.lockState != CursorLockMode.Locked) return;
            if(nav.turningView && ReferenceEquals(__0,InputLibrary.look))
            {
                if(__result.sqrMagnitude>.001f) {nav.Finish(6,"Manual look");return;}
                __result=nav.ViewMouseAxes();
                return;
            }
            if(!ReferenceEquals(__0,InputLibrary.moveXZ)) return;
            if (__result.sqrMagnitude > 0f)
            {
                if (nav.approaching) nav.ApproachEnd(6,6);
                else if (nav.walking) nav.Finish(6, "Manual input");
                return;
            }
            if(nav.approaching) __result=nav.move;
            else if (nav.walking && nav.move.sqrMagnitude>0.0001f)
                __result = nav.leaping ? nav.move : SurvivalControl.AssistedMove(nav.move);
            else if (nav.walking) __result = SurvivalControl.AssistedMove(Vector2.zero);
        }

        private bool Ready()
        {
            return Application.isFocused && Time.timeScale>0f &&
                Cursor.lockState == CursorLockMode.Locked && OWInput.IsInputMode(InputMode.Character);
        }

        private void Update()
        {
            if (mailbox == null) return;
            PollTrail();
            RememberCurrentGround();
            long id = mailbox.ReadInt64(0);
            if (id != request && (id & 1) == 0)
            {
                int kind = mailbox.ReadInt32(8);
                float x = mailbox.ReadSingle(12), y = mailbox.ReadSingle(16);
                float footX = mailbox.ReadSingle(20), footY = mailbox.ReadSingle(24);
                if (id == mailbox.ReadInt64(0))
                {
                    request = id;
                    if(kind==18)
                    {
                        var optic=Locator.GetPlayerCamera();var actor=Locator.GetPlayerController();
                        float pitch=optic!=null && actor!=null ? Mathf.Asin(Mathf.Clamp(Vector3.Dot(optic.transform.forward,actor.transform.up),-1f,1f))*Mathf.Rad2Deg : 180f;
                        mailbox.Write(56,pitch);mailbox.Write(48,request);return;
                    }
                    if(kind==11) {PinSurface(x,y,footX,footY);return;}
                    if (kind == 0) Finish(6, "Stopped");
                    else if (kind == 5 && exploring && flow) ChangeExploreBearing(x,y);
                    else
                    {
                        if (kind==6 || kind==7) { leapFlags=0; lastRange=lastRise=0f; LeapReport(3); }
                        StartPath(kind,x,y,footX,footY);
                    }
                }
            }

            if(turningView) {if(!CapturePause.IsFrozen) UpdateViewTurn();return;}
            if(cabinAction!=0) {if(!CapturePause.IsFrozen) UpdateCabin();return;}
            if (leapOnHold && CapturePause.IsFrozen) return;
            if (approachingShip) {UpdateShipPoint();return;}
            if (approaching) {UpdateApproach();return;}
            if (!walking && !looking) return;
            if (!Ready() || player == null || baseFrame == null)
            {
                Finish(6, "Control released");
                return;
            }
            if (leaping) { UpdateLeap(); return; }
            if (flow) { FlowUpdate(); return; }
            if (targetFrame == null)
            {
                Finish(7,"Target left view");
                return;
            }
            if (Time.unscaledTime - startedAt > 16f)
            {
                Finish(7, "Route timed out");
                return;
            }

            up = player.transform.up;
            Vector3 foot = Foot();
            Vector3 goal = baseFrame.TransformPoint(goalLocal);
            Vector3 person = targetFrame.TransformPoint(targetLocal);
            if (looking)
            {
                Face(person - view.transform.position, true);
                if (Vector3.Dot((person-view.transform.position).normalized,view.transform.forward)>0.975f &&
                    bridge.TalkPromptVisible())
                {
                    if (talkSince<0f) talkSince=Time.unscaledTime;
                    if (Time.unscaledTime-talkSince>0.17f) Finish(4, "Talk prompt visible");
                }
                else talkSince=-1f;
                if (looking && Time.unscaledTime > stopAt) Finish(3, "Reached target area");
                return;
            }

            float distance = Vector3.ProjectOnPlane(goal-foot,up).magnitude;
            if (Vector3.Distance(goal,foot)<0.58f ||
                (goalKind==2 && exactActor && CanTalkFrom(foot,person,ActorRange+0.12f)))
            {
                move = Vector2.zero;
                faceYawSpeed = facePitchSpeed = 0f;
                walking = false;
                if (goalKind == 2)
                {
                    looking = true;
                    stopAt = Time.unscaledTime+1.75f;
                    talkSince=-1f;
                    SetPhase(2,"Turning toward person");
                }
                else DoArrive();
                return;
            }
            if (!player.IsGrounded())
            {
                if (Time.unscaledTime - lastProgress > 0.75f) Finish(7, "Lost footing");
                return;
            }

            while (nextStep<route.Count-1 && Vector3.Distance(baseFrame.TransformPoint(route[nextStep]),foot)<0.86f)
                nextStep++;
            Vector3 waypoint=baseFrame.TransformPoint(route[nextStep]);
            float waypointDistance=Vector3.Distance(waypoint,foot);
            if (nextStep!=progressStep || waypointDistance<bestWaypointDistance-0.13f)
            {
                progressStep=nextStep;
                bestWaypointDistance=waypointDistance;
                lastProgress=Time.unscaledTime;
            }
            else if (Time.unscaledTime-lastProgress>1.0f)
            {
                if (retriedPath || !Plan(foot,goalKind==2 && exactActor?person:goal,goalKind==2 && exactActor))
                {
                    Finish(7, "Route blocked");
                    return;
                }
                retriedPath=true;
                move=Vector2.zero;
                faceYawSpeed = facePitchSpeed = 0f;
                return;
            }

            Vector3 desired = Vector3.ProjectOnPlane(waypoint-foot,up).normalized;
            float strength = Mathf.Clamp(distance*0.60f,0.28f,1f);
            var gaze=routeTurnsCorner?desired:Vector3.ProjectOnPlane(goal-foot,up);
            Vector2 axes = WalkingAxes(desired,strength,gaze,!routeTurnsCorner);
            move = Vector2.MoveTowards(move,axes,Time.unscaledDeltaTime*10f);
            Face(gaze,false);
        }

        internal static float SmoothTurnRate(float angleDeg, float currentSpeed, float maxSpeed,
                                             float gain, float accel, float deadzone, float dt)
        {
            float target = Mathf.Abs(angleDeg) < deadzone ? 0f : Mathf.Clamp(angleDeg * gain, -maxSpeed, maxSpeed);
            if(Mathf.Abs(currentSpeed-target)<.05f) return target;
            float eased=Mathf.Lerp(currentSpeed,target,1f-Mathf.Exp(-24f*dt));
            return Mathf.MoveTowards(currentSpeed,eased,accel*dt);
        }

        private void Face(Vector3 direction, bool vertical,float pitchLimit=85f,float bearingRate=0f)
        {
            if (Mouse.current==null || direction.sqrMagnitude<0.001f) return;
            float dt = Mathf.Min(Time.unscaledDeltaTime,0.033f);
            Vector3 forward = Vector3.ProjectOnPlane(view.transform.forward,up).normalized;
            Vector3 heading = Vector3.ProjectOnPlane(direction,up).normalized;
            float yaw = Vector3.SignedAngle(forward,heading,up);
            float pitch = 0f;
            if (vertical)
            {
                float current = Mathf.Asin(Mathf.Clamp(Vector3.Dot(view.transform.forward,up),-1f,1f));
                float desired = Mathf.Asin(Mathf.Clamp(Vector3.Dot(direction.normalized,up),-1f,1f));
                pitch = Mathf.Clamp(desired*Mathf.Rad2Deg,-pitchLimit,pitchLimit)-current*Mathf.Rad2Deg;
            }
            faceYawSpeed = SmoothTurnRate(yaw+bearingRate/4.8f, faceYawSpeed, ApproachGeometry.WalkingTurnLimit(yaw), 4.8f, 580f, 2f, dt);
            facePitchSpeed = vertical ? SmoothTurnRate(pitch, facePitchSpeed, 100f, 5.5f, 540f, 1.4f, dt) : 0f;
            float dx = faceYawSpeed * dt / 0.097f;
            float dy = facePitchSpeed * dt / 0.097f;
            if (dx!=0f || dy!=0f)
                CameraInput.QueueMouseDelta(new Vector2(dx,dy));
        }

        private Vector2 WalkingAxes(Vector3 direction,float strength,Vector3 gaze,bool followGoal)
        {
            var heading=Vector3.ProjectOnPlane(direction,up).normalized;
            var forward=player.transform.forward;
            return ApproachGeometry.GroundAxes(Vector3.Dot(heading,player.transform.right),Vector3.Dot(heading,forward),
                Vector3.SignedAngle(forward,heading,up),Vector3.SignedAngle(forward,Vector3.ProjectOnPlane(gaze,up),up),
                strength,followGoal);
        }

        private bool turningView;
        private float lookStarted,lookDuration,lookYaw,lookStartPitch,lookPitch;
        private Vector3 lookStartForward;
        private Transform lookFrame;

        private float EyePitch()
        {
            return Mathf.Asin(Mathf.Clamp(Vector3.Dot(view.transform.forward,player.transform.up),-1f,1f))*Mathf.Rad2Deg;
        }

        private void BeginViewTurn(float yaw,float pitch)
        {
            var optic=Locator.GetPlayerCamera();
            if(player==null || optic==null || !Ready() || PlayerState.IsDead() ||
               !(Mathf.Abs(yaw)<=180f && (Mathf.Abs(pitch)<=80f || pitch==100f)))
            {Finish(5,"View control unavailable");return;}
            view=optic.mainCamera;
            var ground=player.GetGroundBody();
            lookFrame=ground==null?null:ground.transform;
            lookStartForward=player.transform.forward;
            if(lookFrame!=null) lookStartForward=lookFrame.InverseTransformDirection(lookStartForward);
            lookStartPitch=EyePitch();lookPitch=pitch==100f?lookStartPitch:pitch;
            if(ApproachGeometry.AlreadyAligned(yaw,lookPitch,lookStartPitch))
            {Finish(3,"View already aligned");return;}
            lookYaw=yaw;lookStarted=Time.fixedTime;
            lookDuration=Mathf.Clamp(Mathf.Max(Mathf.Abs(yaw),Mathf.Abs(lookPitch-lookStartPitch))/110f,.18f,1.7f);
            turningView=true;SetPhase(2,"Turning view");
        }

        private Vector2 ViewError(float progress)
        {
            var start=lookFrame==null?lookStartForward:lookFrame.TransformDirection(lookStartForward);
            var normal=player.transform.up;
            var desired=Quaternion.AngleAxis(lookYaw*progress,normal)*Vector3.ProjectOnPlane(start,normal);
            return new Vector2(Vector3.SignedAngle(player.transform.forward,desired,normal),
                               Mathf.Lerp(lookStartPitch,lookPitch,progress)-EyePitch());
        }

        private Vector2 ViewMouseAxes()
        {
            // Supply the mouse-look increment when the native character and camera
            // sample the axis in physics time. A slow render can span several ticks.
            float dt=Time.fixedDeltaTime;
            float progress=Mathf.SmoothStep(0f,1f,Mathf.Clamp01((Time.fixedTime+dt-lookStarted)/lookDuration));
            var delta=Vector2.ClampMagnitude(ViewError(progress),165f*dt);
            return new Vector2(delta.x/(PlayerCameraController.LOOK_RATE*dt),
                               delta.y/(PlayerCameraController.LOOK_RATE/60f));
        }

        private void UpdateViewTurn()
        {
            if(player==null || !Ready() || view==null) {Finish(6,"View control released");return;}
            float elapsed=Time.fixedTime-lookStarted;
            if(elapsed>=lookDuration && ViewError(1f).magnitude<.8f) {Finish(3,"View aligned");return;}
            if(elapsed>lookDuration+1f) Finish(7,"View did not align");
        }

        private int cabinAction;
        private float cabinStart,cabinCrossTime;
        private SingleInteractionVolume hatchSwitch;
        private bool askedForExit, askedForHatch, crossedHatch;
        private Vector3 cabinExitDirection;
        private FluidVolume boardingBeam;
        private OWTriggerVolume cabinEntrance;
        private Vector3 boardingJets;
        private float boardStartRange, boardAlignedAt;
        private bool boardedBeam;

        private InteractVolume interaction;
        private bool sawAttachment;
        private float sidestepUntil;
        private int sidestepSign;

        private bool ShortStepClear(Vector3 foot,Vector3 stride)
        {
            RaycastHit floor;
            return WalkingGround.BodyClear(player.transform,foot,up,stride,radius,height,mask) &&
                RayHit(foot+stride+up*.45f,-up,1f,groundMask,QueryTriggerInteraction.Ignore,out floor) &&
                ApproachGeometry.Walkable(floor.normal,up);
        }

        private Vector3 ClearApproachStep(Vector3 forward)
        {
            var foot=Foot();
            var side=Vector3.Cross(up,forward).normalized;
            if(Time.time<sidestepUntil && ShortStepClear(foot,side*sidestepSign*.42f))
                return side*sidestepSign;
            if(ShortStepClear(foot,forward*.9f)) return forward;
            bool right=ShortStepClear(foot,side*.52f), left=ShortStepClear(foot,-side*.52f);
            if(!right && !left) return Vector3.zero;
            if(right && left)
                right=ShortStepClear(foot+side*.4f,forward*.85f) || !ShortStepClear(foot-side*.4f,forward*.85f);
            sidestepSign=right?1:-1;
            sidestepUntil=Time.time+.16f;
            return side*sidestepSign;
        }
        private float pressedAt;
        private void BeginInteraction(int kind)
        {
            if(player==null || PlayerState.IsDead() || PlayerState.AtFlightConsole())
            {Finish(5,"Player unavailable");return;}
            interaction=null;
            if(kind==15)
            {
                var hull=Locator.GetShipTransform();
                var suit=hull==null?null:hull.GetComponentInChildren<SuitPickupVolume>(true);
                if(!PlayerState.IsInsideShip() || suit==null) {Finish(5,"Start in cabin");return;}
                if(PlayerState.IsWearingSuit()) {Finish(3,"Already wearing suit");return;}
                interaction=Traverse.Create(suit).Field("_interactVolume").GetValue<MultipleInteractionVolume>();
                mask=OWLayerMask.physicalMask;groundMask=OWLayerMask.groundMask;
                WalkingGround.Dimensions(player,out radius,out height);
            }
            if(kind==16)
            {
                var lift=UnityEngine.Object.FindObjectOfType<LaunchElevatorController>();
                var platform=lift==null?null:Traverse.Create(lift).Field("_launchElevator").GetValue<Elevator>();
                if(platform!=null) interaction=Traverse.Create(platform).Field("_interactVolume").GetValue<SingleInteractionVolume>();
            }
            if(kind!=17 && (interaction==null || Vector3.Distance(interaction.transform.position,player.transform.position)>6f))
            {Finish(5,"Approach the interaction first");return;}
            cabinAction=kind;cabinStart=Time.time;pressedAt=-1f;sawAttachment=false;sidestepUntil=0f;
            view=Locator.GetPlayerCamera().mainCamera;walking=true;mailbox.Write(72,0);SetPhase(2,"Native interaction");
        }

        private void UpdateInteraction()
        {
            if(!Application.isFocused || PlayerState.IsDead() || Time.time-cabinStart>13f)
            {Finish(7,"Interaction interrupted");return;}
            if(cabinAction==17)
            {
                if(Ready() && !PlayerState.IsAttached()) {Finish(3,"Ready to walk");return;}
                // The native wake prompt can appear before the input listener is ready.
                // Retry only while the character still has no controls.
                if(pressedAt<0f || (Time.unscaledTime-pressedAt>1.5f && OWInput.IsInputMode(InputMode.None)))
                {
                    mailbox.Write(72,mailbox.ReadInt32(72)==2?4:2);
                    pressedAt=Time.unscaledTime;
                }
                return;
            }
            if(cabinAction==15 && PlayerState.IsWearingSuit()) {Finish(3,"Suit equipped");return;}
            if(cabinAction==16 && PlayerState.IsAttached()) {sawAttachment=true;move=Vector2.zero;return;}
            if(cabinAction==16 && ApproachGeometry.LiftFinished(sawAttachment,PlayerState.IsAttached(),Ready())) {Finish(3,"Lift released player");return;}
            if(!Ready()) return;
            if(pressedAt>=0f)
            {
                if(Time.time-pressedAt>1f) Finish(7,"Interaction did not engage");
                return;
            }
            up=player.transform.up;
            var direction=interaction.transform.position-view.transform.position;
            if(interaction.IsFocused())
            {move=Vector2.zero;mailbox.Write(72,2);pressedAt=Time.time;return;}
            Face(direction,true,45f);
            float angle=Vector3.Angle(player.transform.forward,Vector3.ProjectOnPlane(direction,up));
            if(cabinAction==15)
            {
                var forward=Vector3.ProjectOnPlane(direction,up).normalized;
                var stride=angle<38f && player.IsGrounded()?ClearApproachStep(forward):forward;
                move=WalkingAxes(stride,.68f,direction,true);
            }
            else move=angle<24f ? Vector2.up*.60f : Vector2.zero;
            if(Time.time-cabinStart>4.5f) Finish(7,"Interaction out of reach");
        }

        private void BeginCabin(int kind)
        {
            var ship=Locator.GetShipTransform();
            if(ship==null || player==null || PlayerState.IsDead() ||
                (kind==12)!=PlayerState.IsInsideShip() || (kind==12 && Vector3.Distance(ship.position,player.transform.position)>12f))
            {Finish(5,"Start beside the ship hatch");return;}
            if(PlayerState.AtFlightConsole() && !ship.GetComponentInChildren<LandingPadManager>().IsLanded())
            {Finish(5,"Land before leaving the pilot seat");return;}
            var hatch=ship.GetComponentInChildren<HatchController>(true);
            hatchSwitch=hatch==null ? null : Traverse.Create(hatch).Field("_interactVolume").GetValue<SingleInteractionVolume>();
            if(hatchSwitch==null) {Finish(5,"Hatch unavailable");return;}
            if(kind==13)
            {
                var control=ship.GetComponentInChildren<ShipTractorBeamSwitch>(true);
                boardingBeam=control==null?null:Traverse.Create(control).Field("_beamFluid").GetValue<FluidVolume>();
                cabinEntrance=Traverse.Create(hatch).Field("_triggerVolume").GetValue<OWTriggerVolume>();
                if(boardingBeam==null || Vector3.Distance(hatchSwitch.transform.position,player.transform.position)>16f)
                {Finish(5,"Start beside the ship entrance");return;}
                booster=player.GetComponent<JetpackThrusterModel>();pack=player.GetComponent<PlayerResources>();
                boardStartRange=Vector3.Distance(Locator.GetPlayerBody().GetWorldCenterOfMass(),hatchSwitch.transform.position);
                boardedBeam=false;boardAlignedAt=-1f;
            }
            cabinAction=kind;cabinStart=Time.time;
            askedForExit=askedForHatch=crossedHatch=false;
            cabinExitDirection=Vector3.zero;
            view=Locator.GetPlayerCamera().mainCamera;
            mailbox.Write(72,0);walking=true;SetPhase(2,"Moving through hatch");
        }

        private void UpdateCabin()
        {
            if(cabinAction>=15) {UpdateInteraction();return;}
            if(cabinAction==13) {UpdateBoarding();return;}
            bool leaving=cabinAction==12;
            if(!Application.isFocused || hatchSwitch==null || PlayerState.IsDead() || Time.time-cabinStart>8f)
            {Finish(7,"Hatch route interrupted");return;}
            if(leaving && !PlayerState.IsInsideShip() && !crossedHatch)
            {crossedHatch=true;cabinCrossTime=Time.time;}
            if(PlayerState.AtFlightConsole())
            {
                if(!askedForExit) {askedForExit=true;mailbox.Write(72,1);}
                return;
            }
            if(!Ready()) {move=Vector2.zero;return;}
            var ship=Locator.GetShipTransform();
            up=player.transform.up;
            var foot=player.transform.position;
            var center=ship.TransformPoint(Vector3.zero);
            var flat=Vector3.ProjectOnPlane(center-foot,up);
            if(crossedHatch)
            {
                if(!player.IsGrounded()) {move=Vector2.zero;Face(view.transform.forward,true,12f);return;}
                if(flat.magnitude>2.4f || Time.time-cabinCrossTime>2.2f)
                {Finish(3,"Outside hatch on solid footing");return;}
                if(cabinExitDirection==Vector3.zero)
                {
                    foreach(float turn in new[]{0f,45f,-45f,90f,-90f,180f})
                    {
                        var dir=Quaternion.AngleAxis(turn,up)*Vector3.ProjectOnPlane(ship.forward,up).normalized;
                        RaycastHit floor;
                        if(Physics.Raycast(player.GetGroundContactPoint()+dir*2.7f+up*.6f,-up,out floor,1.4f,
                            OWLayerMask.groundMask,QueryTriggerInteraction.Ignore) && Vector3.Dot(floor.normal,up)>.65f)
                        {cabinExitDirection=ship.InverseTransformDirection(dir);break;}
                    }
                    if(cabinExitDirection==Vector3.zero) {Finish(3,"Outside hatch on narrow footing");return;}
                }
                var outward=ship.TransformDirection(cabinExitDirection);
                Face(outward,true,12f);
                move=new Vector2(Vector3.Dot(outward,player.transform.right),Vector3.Dot(outward,player.transform.forward));
                return;
            }
            var hatch=center-ship.up*.8f;
            var eye=view.transform.position;
            bool close=flat.magnitude<2f;
            var gaze=close ? hatch-eye : flat;
            Face(gaze,true,close ? 88f : 18f);
            move=Vector2.ClampMagnitude(new Vector2(Vector3.Dot(flat,player.transform.right),
                Vector3.Dot(flat,player.transform.forward))*1.9f,1f);
            if(!askedForHatch && hatchSwitch.isActiveAndEnabled && hatchSwitch.IsFocused())
            {askedForHatch=true;mailbox.Write(72,2);}
        }

        private void UpdateBoarding()
        {
            boardingJets=Vector3.zero;move=Vector2.zero;
            if(!Application.isFocused || PlayerState.IsDead() || hatchSwitch==null || boardingBeam==null)
            {Finish(7,"Boarding interrupted");return;}
            var body=Locator.GetPlayerBody();
            var ship=Locator.GetShipBody();
            var pos=body.GetWorldCenterOfMass();
            var opening=cabinEntrance==null?null:cabinEntrance.GetShape();
            var entrance=opening==null?hatchSwitch.transform.position:opening.GetWorldSpaceCenter();
            var toHatch=entrance-pos;
            var velocity=body.GetVelocity()-ship.GetPointVelocity(pos);
            var shipUp=ship.transform.up;
            var across=Vector3.ProjectOnPlane(boardingBeam.transform.position-pos,shipUp);
            float range=toHatch.magnitude, outward=-Vector3.Dot(velocity,toHatch.normalized);
            var fluid=body.GetAttachedFluidDetector();
            var trigger=boardingBeam.GetOWTriggerVolume();
            bool beamActive=boardingBeam.IsVolumeActive();
            bool inBeam=beamActive && fluid!=null && trigger!=null && trigger.IsTrackingObject(fluid.gameObject);
            boardedBeam|=inBeam;
            bool inside=PlayerState.IsInsideShip();
            bool lost=ApproachGeometry.BoardingOutOfReach(boardStartRange,range,outward);
            int stage=inside?4:lost?5:inBeam?3:across.magnitude<1.3f?2:1;
            mailbox.Write(56,range);mailbox.Write(60,across.magnitude);mailbox.Write(64,outward);
            mailbox.Write(68,0x42440000 | stage | (boardedBeam?256:0) | (beamActive?512:0) | 1024);
            if(inside) {Finish(3,"Entered cabin");return;}
            if(lost || Time.time-cabinStart>8f) {Finish(7,"Boarding out of reach or timed out");return;}
            if(!Ready()) {faceYawSpeed=facePitchSpeed=0f;return;}
            up=player.transform.up;
            Face(hatchSwitch.transform.position-view.transform.position,true,85f);
            if(!askedForHatch && hatchSwitch.isActiveAndEnabled && hatchSwitch.IsFocused())
            {askedForHatch=true;mailbox.Write(72,2);}
            if(inBeam) return;
            // Approach below the opening first. Let the actual beam lift the player.
            if(across.magnitude<1.3f && boardAlignedAt<0f) boardAlignedAt=Time.time;
            bool seekHatch=boardAlignedAt>=0f && Time.time-boardAlignedAt>.55f;
            if(seekHatch) across=Vector3.ProjectOnPlane(toHatch,shipUp);
            float lift=Vector3.Dot(toHatch,shipUp)-(seekHatch?.65f:2.2f);
            bool canJet=PlayerState.IsWearingSuit() && booster!=null && pack!=null && pack.IsJetpackUsable();
            if(canJet && (!player.IsGrounded() || (lift>1f && across.magnitude<2.5f)))
            {
                var detector=body.GetAttachedForceDetector();
                var gravity=detector==null?Vector3.zero:detector.GetForceAcceleration()-ship.GetPointAcceleration(pos);
                var demand=ApproachGeometry.BoardingAcceleration(across,lift,shipUp,velocity,gravity);
                boardingJets=PackInput(demand,booster.GetMaxTranslationalThrust());
            }
            else
            {
                var stride=Vector3.ClampMagnitude(Vector3.ProjectOnPlane(across*2f-velocity*.55f,up),1f);
                move=new Vector2(Vector3.Dot(stride,player.transform.right),Vector3.Dot(stride,player.transform.forward));
            }
        }

        private void StartPath(int kind, float x, float y, float footX, float footY)
        {
            turningView=false;
            cabinAction=0;
            boardingJets=Vector3.zero;
            if(kind==13) {mailbox.Write(68,0);mailbox.Write(72,0);}
            usePinned=footX==-1f;
            approachModes=approachMode=0;currentRange=currentSpeed=approachInitial=0;
            ReleaseApproach();
            EndLeap();
            walking = looking = false;
            move = Vector2.zero;
            faceYawSpeed = facePitchSpeed = 0f;
            flow = jumpHeld = false;
            trailPlaying=false;
            exploring=false;
            targetFrame = null;
            plannedDetour = false;
            exactActor = false;
            retriedPath = false;
            route.Clear();
            solvingMs = 0;
            player = Locator.GetPlayerController();
            if(kind==14) {BeginViewTurn(x,y);return;}
            if(kind>=15 && kind<=17) {BeginInteraction(kind);return;}
            if(kind==12 || kind==13) {BeginCabin(kind);return;}
            if(kind==8 || kind==10) hasDestination=false;
            if(kind==9 && (!hasDestination || destinationIsShip!=PlayerState.AtFlightConsole()))
            {ApproachEnd(5,2);return;}
            if(kind==10 || ((kind==8 || kind==9) && PlayerState.AtFlightConsole()))
            {BeginShipPoint(x,y,kind==10,kind==9);return;}
            if(kind==8 || kind==9) {BeginApproach(x,y,kind==9);return;}
            var camera = Locator.GetPlayerCamera();
            if (player==null || camera==null || !Ready() || !player.IsGrounded() || !(x>0.015f && x<0.985f && y>0.02f && y<0.98f))
            {
                Finish(5,"Select visible ground while walking");
                return;
            }

            view = camera.mainCamera;
            var ground = player.GetGroundBody();
            if (ground==null || view==null) { Finish(5,"No ground reference"); return; }
            baseFrame = ground.transform;
            up = player.transform.up;
            mask = OWLayerMask.physicalMask;
            groundMask = OWLayerMask.groundMask;
            WalkingGround.Dimensions(player,out radius,out height);
            if (kind>=3 && kind<=5)
            {
                exploring=kind!=3;
                if (!BeginFlow(x,y,footX)) Finish(5,"Select a direction");
                else if (exploring) StartExplore(kind==5);
                return;
            }
            Ray ray = view.ViewportPointToRay(new Vector3(x,1f-y,0));
            RaycastHit surface;
            bool hitSurface = RayHit(ray.origin,ray.direction,Range,mask,QueryTriggerInteraction.Ignore,out surface);
            Vector3 foot = Foot();
            Vector3 goal;
            if (kind==6 || kind==7) { BeginLeap(kind==7,hitSurface,surface,foot,ray.direction); return; }
            if (kind==2)
            {
                RaycastHit person;
                exactActor = FindActor(ray,hitSurface?surface.distance:Range,out person);
                if (exactActor)
                {
                    targetFrame = person.collider.transform;
                    targetLocal = targetFrame.InverseTransformPoint(person.collider.bounds.center);
                    goal = person.point;
                }
                else
                {
                    // Use the ground beside the visually selected feet when the
                    // rendered character and interact volume do not coincide.
                    if (!(footX>0.02f && footX<0.98f && footY>y && footY<0.98f &&
                        Mathf.Abs(footX-x)<0.20f && footY-y<0.48f))
                    {
                        Finish(5,"Select the visible approach beside the character");
                        return;
                    }
                    Ray approach=view.ViewportPointToRay(new Vector3(footX,1f-footY,0f));
                    RaycastHit floor;
                    if (!RayHit(approach.origin,approach.direction,Range,mask,QueryTriggerInteraction.Ignore,out floor) ||
                        Vector3.Dot(floor.normal,up)<0.59f)
                    {
                        Finish(5,"No clear ground beside the person");
                        return;
                    }
                    float along=Vector3.Dot(Vector3.ProjectOnPlane(floor.point-ray.origin,up),
                        Vector3.ProjectOnPlane(ray.direction,up).normalized);
                    float length=along/Mathf.Max(0.1f,Vector3.ProjectOnPlane(ray.direction,up).magnitude);
                    targetFrame=baseFrame;
                    targetLocal=baseFrame.InverseTransformPoint(ray.GetPoint(length));
                    goal=floor.point;
                }
            }
            else
            {
                float vertical = Vector3.Dot(surface.point - foot, up);
                if (!hitSurface || Vector3.Dot(surface.normal, up) < 0.68f || vertical > 3.2f || vertical < -2.0f)
                {
                    Finish(5,"Point is not walkable ground");
                    return;
                }
                targetFrame = baseFrame;
                targetLocal = baseFrame.InverseTransformPoint(surface.point);
                goal = surface.point;
            }
            goalKind = kind;
            var sw = Stopwatch.StartNew();
            if (!Plan(foot,goal,kind==2 && exactActor))
            {
                solvingMs = (int)sw.Elapsed.TotalMilliseconds;
                Finish(5,"No walkable route to the selected point");
                return;
            }
            solvingMs = (int)sw.Elapsed.TotalMilliseconds;
            startedAt = Time.unscaledTime;
            walking = true;
            SetPhase(2,plannedDetour ? "Auto-walk / detour" : "Auto-walk");
        }

        private bool FindActor(Ray ray, float opaqueDistance, out RaycastHit result)
        {
            result = new RaycastHit();
            int count = Physics.RaycastNonAlloc(ray,hits,Mathf.Min(Range,opaqueDistance+0.28f),OWLayerMask.blockableInteractMask,QueryTriggerInteraction.Collide);
            float best = float.PositiveInfinity;
            for (int i=0;i<count;i++)
            {
                var hit = hits[i];
                if (hit.distance>=best || Own(hit.collider)) continue;
                var volume=hit.collider.GetComponentInParent<SingleInteractionVolume>();
                if (volume==null || !HasDialogue(volume)) continue;
                best = hit.distance;
                result = hit;
            }
            return result.collider!=null;
        }

        internal bool HasDialogue(SingleInteractionVolume volume)
        {
            Transform parent=volume.transform;
            // Examine only the visible hit's local hierarchy and require its exact volume.
            for (int level=0;level<3 && parent!=null;level++,parent=parent.parent)
            {
                nearbyDialogue.Clear();
                parent.GetComponentsInChildren<CharacterDialogueTree>(false,nearbyDialogue);
                foreach (var dialogue in nearbyDialogue)
                    if (dialogue.gameObject.activeInHierarchy && dialogue.GetInteractVolume()==volume) return true;
            }
            return false;
        }

        private bool Own(Collider c)
        {
            return c==null || c.transform.IsChildOf(player.transform);
        }

        private bool RayHit(Vector3 origin, Vector3 direction, float length, int layers, QueryTriggerInteraction triggers, out RaycastHit result)
        {
            result = new RaycastHit();
            float best = float.PositiveInfinity;
            int count = Physics.RaycastNonAlloc(origin,direction,hits,length,layers,triggers);
            for (int i=0;i<count;i++)
            {
                var hit=hits[i];
                if (hit.distance>=best || Own(hit.collider)) continue;
                best=hit.distance;
                result=hit;
            }
            return result.collider!=null;
        }

        private Vector3 Foot()
        {
            Vector3 center = player.transform.position;
            return center + up*Vector3.Dot(player.GetGroundContactPoint()-center,up);
        }

        private bool ClearFeet(Vector3 foot)
        {
            return ClearFeet(foot,up);
        }

        private bool ClearFeet(Vector3 foot,Vector3 bodyUp)
        {
            Vector3 lower, upper;
            WalkingGround.BodyEnds(foot,bodyUp,radius,height,out lower,out upper);
            int count = Physics.OverlapCapsuleNonAlloc(lower,upper,radius,overlaps,mask,QueryTriggerInteraction.Ignore);
            for (int i=0;i<count;i++) if (!Own(overlaps[i])) return false;
            return count<overlaps.Length;
        }

        private bool Surface(Vector3 approximate, out Vector3 foot)
        {
            foot = Vector3.zero;
            RaycastHit ground;
            if (!RayHit(approximate+up*2.2f,-up,4.35f,groundMask,QueryTriggerInteraction.Ignore,out ground) ||
                Vector3.Dot(ground.normal,up)<0.68f)
                return false;
            foot = ground.point;
            return ClearFeet(foot);
        }

        private bool StepAllowed(Vector3 a, Vector3 b)
        {
            Vector3 delta = b-a;
            float rise = Vector3.Dot(delta, up);
            if (rise > 0.44f || rise < -0.34f) return false;
            if (delta.sqrMagnitude<0.0001f) return true;
            return WalkingGround.BodyClear(player.transform,a,up,delta,radius,height,mask);
        }

        private bool Straight(Vector3 a, Vector3 b)
        {
            int divisions = Mathf.Max(1,Mathf.CeilToInt(Vector3.ProjectOnPlane(b-a,up).magnitude/0.47f));
            Vector3 last = a;
            for (int i=1;i<=divisions;i++)
            {
                Vector3 foot;
                if (!Surface(Vector3.Lerp(a,b,(float)i/divisions),out foot) || !StepAllowed(last,foot))
                    return false;
                last = foot;
            }
            return Vector3.Distance(last,b)<0.65f;
        }

        private bool CanTalkFrom(Vector3 foot,Vector3 person,float range)
        {
            Vector3 delta=person-foot;
            if (Vector3.ProjectOnPlane(delta,up).sqrMagnitude>range*range ||
                Mathf.Abs(Vector3.Dot(delta,up))>2.15f) return false;
            Vector3 sight=person-(foot+up*(height-0.15f));
            RaycastHit block;
            return !RayHit(person-sight,sight.normalized,Mathf.Max(0f,sight.magnitude-0.16f),mask,
                QueryTriggerInteraction.Ignore,out block);
        }

        private sealed class Cell
        {
            internal Vector2Int Index;
            internal Vector3 Foot;
            internal float Cost, Rank;
            internal Cell Parent;
        }

        private bool Plan(Vector3 start, Vector3 aim, bool actor)
        {
            Vector3 aimFlat = Vector3.ProjectOnPlane(aim-start,up);
            if (aimFlat.magnitude>Range-0.3f || aimFlat.magnitude<0.05f) return false;
            gridForward = aimFlat.normalized;
            gridRight = Vector3.Cross(up,gridForward).normalized;
            if (actor)
            {
                if (CanTalkFrom(start,aim,ActorRange))
                {
                    StoreRoute(new List<Vector3>{start},start,false);
                    return true;
                }
                Vector3 approach=start+gridForward*Mathf.Max(0f,aimFlat.magnitude-ActorRange+0.18f);
                Vector3 goal;
                if (Surface(approach,out goal) && CanTalkFrom(goal,aim,ActorRange) && Straight(start,goal))
                {
                    StoreRoute(new List<Vector3>{goal},goal,false);
                    return true;
                }
            }
            if (!actor)
            {
                Vector3 goal;
                if (Surface(aim,out goal) && (!approaching || Vector3.Distance(goal,aim)<.65f) && Straight(start,goal))
                {
                    StoreRoute(new List<Vector3>{goal},goal,false);
                    return true;
                }
            }

            var startCell = new Cell{Index=Vector2Int.zero,Foot=start};
            var cells = new Dictionary<Vector2Int,Cell>{{Vector2Int.zero,startCell}};
            var rejected = new HashSet<Vector2Int>();
            var done = new HashSet<Vector2Int>();
            var open = new List<Cell>{startCell};
            Cell finish = null;
            int expanded=0;
            float targetGap = actor ? ActorRange+0.37f : 0.67f;
            while (open.Count>0 && expanded++<530)
            {
                int pick = 0;
                for (int i=1;i<open.Count;i++) if (open[i].Rank<open[pick].Rank) pick=i;
                var c=open[pick];
                open.RemoveAt(pick);
                if (!done.Add(c.Index)) continue;
                if (actor ? CanTalkFrom(c.Foot,aim,targetGap) :
                    Vector3.ProjectOnPlane(c.Foot-aim,up).magnitude<targetGap &&
                    Mathf.Abs(Vector3.Dot(c.Foot-aim,up))<0.65f)
                {
                    finish=c;
                    break;
                }
                for (int ix=-1;ix<=1;ix++)
                for (int iy=-1;iy<=1;iy++)
                {
                    if (ix==0 && iy==0) continue;
                    var at=c.Index+new Vector2Int(ix,iy);
                    if (Mathf.Abs(at.x)>GridRadius || Mathf.Abs(at.y)>GridRadius || done.Contains(at) || rejected.Contains(at)) continue;
                    Cell n;
                    if (!cells.TryGetValue(at,out n))
                    {
                        Vector3 foot;
                        Vector3 approx=start+GridStep*(at.x*gridRight+at.y*gridForward);
                        if(approaching) approx+=up*Vector3.Dot(c.Foot-start,up);
                        if (!Surface(approx,out foot))
                        {
                            // Approaching a ledge from a neighboring height can expose
                            // a different floor at the same horizontal coordinates.
                            if(!approaching) rejected.Add(at);
                            continue;
                        }
                        n=new Cell{Index=at,Foot=foot,Cost=float.PositiveInfinity};
                        cells.Add(at,n);
                    }
                    float g=c.Cost+Vector3.Distance(c.Foot,n.Foot);
                    if (g>=n.Cost || !StepAllowed(c.Foot,n.Foot)) continue;
                    n.Cost=g;
                    n.Rank=g+Vector3.ProjectOnPlane(n.Foot-aim,up).magnitude*1.01f;
                    n.Parent=c;
                    if (!open.Contains(n)) open.Add(n);
                }
            }
            if (finish==null) return false;
            var points=new List<Vector3>();
            for (Cell p=finish;p!=null && p!=startCell;p=p.Parent) points.Add(p.Foot);
            points.Reverse();
            if (points.Count==0) points.Add(start);
            var reduced=new List<Vector3>();
            Vector3 from=start;
            for (int i=0;i<points.Count;)
            {
                int to=points.Count-1;
                while (to>i && !Straight(from,points[to])) to--;
                from=points[to];
                reduced.Add(from);
                i=to+1;
            }
            StoreRoute(reduced,finish.Foot,reduced.Count>1);
            return true;
        }

        private void StoreRoute(List<Vector3> waypoints, Vector3 goal, bool detour)
        {
            route.Clear();
            routeTurnsCorner=false;
            var start=Foot();
            foreach(var point in waypoints)
                if(!ApproachGeometry.LocalWaypoint(start,goal,point,up)) {routeTurnsCorner=true;break;}
            foreach (Vector3 point in waypoints) route.Add(baseFrame.InverseTransformPoint(point));
            goalLocal=baseFrame.InverseTransformPoint(goal);
            plannedDetour |= detour;
            nextStep=0;
            progressStep=-1;
            lastProgress=Time.unscaledTime;
        }

        private void DoArrive()
        {
            Finish(3,"Arrived");
        }

        private void Finish(int result,string text)
        {
            turningView=false;
            cabinAction=0;
            ReleaseApproach();
            EndLeap();
            if (flow) Measure(3);
            trailPlaying=false;
            if (exploring) PublishExplore(result);
            exploring=false;
            flow=jumpHeld=false;
            walking=looking=false;
            move=Vector2.zero;
            faceYawSpeed = facePitchSpeed = 0f;
            SetPhase(result,text);
        }

        private void SetPhase(int result,string text)
        {
            phase=result;
            if (result >= 3) UnityEngine.Debug.Log("[Local navigation] " + text);
            mailbox.Write(28,phase);
            mailbox.Write(32,plannedDetour?1:0);
            mailbox.Write(36,solvingMs);
            mailbox.Write(40,route.Count);

            mailbox.Write(48,request);
        }

    }
}


