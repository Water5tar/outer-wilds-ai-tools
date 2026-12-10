using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed partial class PointNavigation
    {
        private bool approaching, approachBoost, approachRouted, approachFree, approachLanding;
        private Vector3 selectedLocal, approachGoalLocal, approachJets;
        private OWRigidbody selectedBody;
        private Transform selectedFrame;
        private float pinnedPitchLimit, approachPitchLimit, focusSince;
        private float approachBegan, bestRange, lastAdvance, floorOffset;
        private float currentRange, currentSpeed, approachInitial, nextPlan, nextApproachJump;
        private float boostSince,entrySpeed;
        private float lastGroundContact,lastAirbornePack;
        private int approachMode;
        private LocalFlight pointPilot;
        private bool approachingShip;
        private bool hasDestination,destinationIsShip;
        private Vector3 shoreBearing;
        private float shoreReview;
        private long pinnedId;
        private bool pinnedShip,usePinned;
        private RaycastHit pinnedHit;
        private Vector3 pinnedLocal,pinnedNormal,pinnedDirection;
        private Transform pinnedFocus,approachFocus;
        private Vector3 lastVisibleBearing;
        private float lastFocusTime;
        private Vector3 pinnedFocusLocal,focusLocal;
        private bool groundSelection,slippery,startedInsideShip,pinnedDetailRequested,detailRequested;
        private int approachModes;
        private int selectionReason, pinnedReason;
        private bool crystalLanding;
        private bool outdoorArc,arcAirborne,arcClimbing,arcClimbBoost;
        private Vector3 arcForward;
        private float arcCooldown,arcLiftOff,arcDuration,arcTravelSpeed,arcRunoutUntil;
        private Vector3 goalUpLocal;

        private bool VisibleHit(Ray ray,bool inShip,out RaycastHit hit)
        {
            var person=Locator.GetPlayerTransform();
            var hull=inShip?Locator.GetShipTransform():null;
            var range=inShip?1600f:180f;
            var count=Physics.RaycastNonAlloc(ray,hits,range,OWLayerMask.physicalMask,QueryTriggerInteraction.Ignore);
            var results=count==hits.Length?Physics.RaycastAll(ray,range,OWLayerMask.physicalMask,QueryTriggerInteraction.Ignore):hits;
            if(results!=hits) count=results.Length;
            hit=new RaycastHit();
            float closest=float.PositiveInfinity;
            for(int i=0;i<count;i++)
            {
                var h=results[i];var surface=h.collider.transform;
                if(h.distance>=closest || surface.IsChildOf(person) || (hull!=null && surface.IsChildOf(hull))) continue;
                hit=h;closest=h.distance;
            }
            return hit.collider!=null;
        }

        private bool AcrossEdge(Camera camera,float x,float y,RaycastHit center)
        {
            var actor=Locator.GetPlayerController();
            float depth=center.collider==null?180f:center.distance;
            if(actor==null || depth<24f) return false;
            // Confirm a nearby foreground silhouette twice along the same spoke.
            // Distant buildings with consistent depth are still selectable.
            for(int i=0;i<8;i++)
            {
                float angle=i*Mathf.PI/4f;
                var step=new Vector3(Mathf.Cos(angle),Mathf.Sin(angle),0);
                var pixel=new Vector3(x,1-y,0);
                RaycastHit rim,inner;
                if(!VisibleHit(camera.ViewportPointToRay(pixel+step*.019f),false,out rim) ||
                   !ApproachGeometry.ForegroundBreak(depth,rim.distance)) continue;
                if(VisibleHit(camera.ViewportPointToRay(pixel+step*.009f),false,out inner) &&
                   ApproachGeometry.ForegroundBreak(depth,inner.distance) &&
                   Mathf.Abs(inner.distance-rim.distance)<Mathf.Max(2f,.15f*rim.distance)) return true;
            }
            // Looking down at a sheer face below one's footing can miss every
            // foreground pixel. Only apply this extra test from solid ground.
            if(center.collider==null || !actor.IsGrounded()) return false;
            var localUp=actor.transform.up;
            var drop=center.point-actor.transform.position;
            bool steepDrop=Vector3.Dot(drop,localUp)<-24f && Vector3.Dot(drop.normalized,localUp)<-.55f;
            if(!steepDrop || ApproachGeometry.Walkable(center.normal,localUp)) return false;
            Vector3 crystalUp;
            if(SurfaceUp(center,out crystalUp) && ApproachGeometry.Walkable(center.normal,crystalUp)) return false;
            RaycastHit landing;
            var beside=new Ray(center.point+center.normal*.9f+localUp*.45f,-localUp);
            return !VisibleHit(beside,false,out landing) || landing.distance>4.5f || !ApproachGeometry.Walkable(landing.normal,localUp);
        }

        private bool SelectSurface(float x,float y,bool inShip,out RaycastHit hit,out Vector3 facing,bool checkEdge=true)
        {
            selectionReason=2;
            facing=Vector3.forward;hit=new RaycastHit();
            if(usePinned)
            {
                if(request!=pinnedId+2 || inShip!=pinnedShip) return false;
                if(pinnedReason!=0) {selectionReason=pinnedReason;return false;}
                if(pinnedHit.collider==null) return false;
                hit=pinnedHit;
                var surface=hit.collider.transform;
                hit.point=surface.TransformPoint(pinnedLocal);hit.normal=surface.TransformDirection(pinnedNormal);
                facing=surface.TransformDirection(pinnedDirection);return true;
            }
            var camera=inShip?Locator.GetActiveCamera():Locator.GetPlayerCamera();
            var pixel=new Vector3(x,1-y,0f);
            if(camera==null || camera.mainCamera==null) return false;
            if(inShip && OWInput.IsInputMode(InputMode.LandingCam))
            {
                var landing=camera.GetComponent<LandingCamera>();
                if(landing==null || landing.owCamera!=camera || !LandingScreen.TryMap(landing,ref pixel)) return false;
            }
            var ray=camera.mainCamera.ViewportPointToRay(pixel);
            facing=ray.direction;
            bool found=VisibleHit(ray,inShip,out hit);
            if(found && !inShip && checkEdge) CollectFields(hit);
            if(!inShip && checkEdge && AcrossEdge(camera.mainCamera,x,y,hit))
            {selectionReason=14;return false;}
            return found;
        }

        private void PinSurface(float x,float y,float lookX,float lookY)
        {
            usePinned=false;pinnedId=request;pinnedShip=PlayerState.AtFlightConsole();
            pinnedFocus=null;pinnedPitchLimit=12f;
            pinnedDetailRequested=!pinnedShip && lookX>0f && lookY>0f;
            pinnedReason=0;
            Vector3 facing;
            if(SelectSurface(x,y,pinnedShip,out pinnedHit,out facing))
            {
                var surface=pinnedHit.collider.transform;
                pinnedLocal=surface.InverseTransformPoint(pinnedHit.point);
                pinnedNormal=surface.InverseTransformDirection(pinnedHit.normal);
                pinnedDirection=surface.InverseTransformDirection(facing);
                if(!pinnedShip && lookX>0 && lookX<1 && lookY>0 && lookY<1)
                {
                    RaycastHit detail;Vector3 ignored;
                    if(SelectSurface(lookX,lookY,false,out detail,out ignored,false))
                    {
                        var eye=Locator.GetPlayerCamera().transform;
                        float elevation=Mathf.Asin(Mathf.Clamp(Vector3.Dot((detail.point-eye.position).normalized,
                            Locator.GetPlayerController().transform.up),-1f,1f))*Mathf.Rad2Deg;
                        pinnedPitchLimit=Mathf.Clamp(Mathf.Abs(elevation)+7f,42f,60f);
                        pinnedFocus=detail.collider.transform;pinnedFocusLocal=pinnedFocus.InverseTransformPoint(detail.point);
                    }

                }
            }
            else {pinnedReason=selectionReason;pinnedHit=new RaycastHit();}
            mailbox.Write(48,request);
        }

        private void BeginShipPoint(float x,float y,bool land,bool again)
        {
            pointPilot=GetComponent<LocalFlight>();
            // A refused pick must still identify the requested maneuver.
            approachMode=(land || (again && pointPilot!=null && pointPilot.SelectedLanding))?5:4;
            if(pointPilot==null) {ApproachEnd(5,1);return;}
            RaycastHit hit=new RaycastHit();Vector3 facing;
            if(!again && !SelectSurface(x,y,true,out hit,out facing)) {ApproachEnd(5,2);return;}
            bool accepted=pointPilot.SelectVisible(hit,land,again);
            int reason;bool running;
            pointPilot.SelectedReading(out currentRange,out currentSpeed,out approachInitial,out reason,out running);
            if(!accepted)
            {
                // SelectVisible can reject before initializing this attempt's readings.
                currentRange=currentSpeed=approachInitial=0f;
                ApproachEnd(5,reason);return;
            }
            hasDestination=destinationIsShip=true;
            approachingShip=true;SetPhase(2,"Approaching pilot selection");
        }

        private void UpdateShipPoint()
        {
            int reason;bool running;
            pointPilot.SelectedReading(out currentRange,out currentSpeed,out approachInitial,out reason,out running);
            if(!running) {ApproachEnd(reason==0 || reason==12?3:7,reason);return;}
            ApproachReport(0);
        }

        private void BeginApproach(float x, float y, bool again)
        {
            var optic = Locator.GetPlayerCamera();
            if (player == null || optic == null || !Ready() || PlayerState.IsDead() || PlayerState.IsAttached())
            { ApproachEnd(5,1); return; }
            view = optic.mainCamera;
            up = player.transform.up;
            mask = OWLayerMask.physicalMask;
            groundMask = OWLayerMask.groundMask;
            WalkingGround.Dimensions(player,out radius,out height);
            var rb = Locator.GetPlayerBody();
            var center = rb.GetWorldCenterOfMass();
            floorOffset = player.IsGrounded() ? Mathf.Clamp(Vector3.Dot(center-player.GetGroundContactPoint(),up),.55f,1.4f) : .92f;
            if (!again)
            {
                RaycastHit hit;Vector3 facing;
                selectedFrame=null;
                if (!SelectSurface(x,y,false,out hit,out facing))
                { ApproachEnd(5,selectionReason); return; }
                selectedBody=hit.collider.GetComponentInParent<OWRigidbody>();
                if(selectedBody==null || selectedBody==rb) { ApproachEnd(5,2); return; }
                selectedFrame=hit.collider.transform;
                selectedLocal=selectedFrame.InverseTransformPoint(hit.point);
                detailRequested=usePinned && pinnedDetailRequested;
                approachPitchLimit=pinnedPitchLimit;approachFocus=usePinned?pinnedFocus:null;focusLocal=pinnedFocusLocal;
                Vector3 targetUp;
                  crystalLanding=SurfaceUp(hit,out targetUp);
                  if(!crystalLanding) targetUp=OrdinaryUp(hit.point,up);
                groundSelection=ApproachGeometry.Walkable(hit.normal,targetUp);
                var gravity=rb.GetAttachedForceDetector();
                var acceleration=gravity==null ? Vector3.zero : gravity.GetForceAcceleration()-selectedBody.GetPointAcceleration(center);
                approachFree=!crystalLanding && acceleration.magnitude<1.4f && !player.IsGrounded();
                var away=Vector3.ProjectOnPlane(center-hit.point,targetUp).normalized;
                Vector3 goal;
                approachLanding=false;
                if (approachFree)
                    goal=hit.point-facing*1.65f;
                else
                {
                    // Stand on the near side of the selected object. Take the actual floor
                    // there, so a click on a prop does not put the suit inside its collider.
                    Vector3 floor;
                    bool clearGround=groundSelection && ClearFeet(hit.point,targetUp);
                    bool separateMark=approachFocus!=null &&
                        Vector3.Distance(approachFocus.TransformPoint(focusLocal),hit.point)>1.5f;
                    if(ApproachGeometry.ExactFooting(clearGround,approachFocus!=null && !separateMark,crystalLanding))
                    { goal=hit.point+targetUp*floorOffset;approachLanding=true; }
                    else if((!groundSelection || approachFocus!=null) &&
                            SelectStandingPlace(hit,away,targetUp,out floor,out targetUp))
                    {
                        goal=floor+targetUp*floorOffset;
                        approachLanding=true;
                    }
                    else if(clearGround)
                    { goal=hit.point+targetUp*floorOffset;approachLanding=true; }
                    else if(groundSelection || player.IsGrounded()) {ApproachEnd(7,11);return;}
                    else goal=hit.point+hit.normal*1.6f;
                }
                goalUpLocal=selectedFrame.InverseTransformDirection(targetUp);
                approachGoalLocal=selectedFrame.InverseTransformPoint(goal);
            }
            if(selectedFrame==null || selectedBody==null) { ApproachEnd(5,2); return; }
            focusSince=-1f;lastFocusTime=float.NegativeInfinity;
            hasDestination=true;destinationIsShip=false;
            baseFrame=selectedBody.transform;
            // The selected collider and its rigidbody can have different transforms.
            pack=player.GetComponent<PlayerResources>();
            booster=player.GetComponent<JetpackThrusterModel>();
            outdoorArc=arcAirborne=false;arcCooldown=arcRunoutUntil=0f;
            approachBegan=lastAdvance=Time.time;
            startedInsideShip=PlayerState.IsInsideShip();
            lastGroundContact=player.IsGrounded()?Time.time:-10f;
            lastAirbornePack=float.NegativeInfinity;
            bestRange=currentRange=approachInitial=Vector3.Distance(center,selectedFrame.TransformPoint(approachGoalLocal));
            entrySpeed=(rb.GetVelocity()-selectedBody.GetPointVelocity(center)).magnitude;
            climbSteps.Clear();climbIndex=0;climbChecked=false;routeTurnsCorner=false;
            dodgeSide=0;blockedSince=-1;
            slippery=player.IsGrounded() && player.GetGroundSurface()==SurfaceType.Ice;
            nextPlan=nextApproachJump=shoreReview=Time.time;shoreBearing=Vector3.zero;
            jumpHeld=false;jumpPressedFrame=jumpReleasedFrame=-100;
            approachRouted=false;approachBoost=false;approachJets=Vector3.zero;
            approaching=walking=true;
            SetPhase(2,"Approaching selected point");
            ApproachReport(0);
        }

        private void ApproachReport(int reason)
        {
            if(approachMode>=1 && approachMode<=7) approachModes|=1<<approachMode;
            mailbox.Write(56,currentRange);
            mailbox.Write(60,currentSpeed);
            mailbox.Write(64,approachInitial);
            mailbox.Write(68,approachMode);
            mailbox.Write(72,reason);
            int flags=approachModes;
            if(approachingShip && pointPilot!=null)
            {
                mailbox.Write(44,pointPilot.ParkingRange);
                flags|=256 | (pointPilot.GearIsLanded?512:0);
            }
            mailbox.Write(76,flags);
        }

        private void ReleaseApproach()
        {
            if(approachingShip && pointPilot!=null) pointPilot.CancelSelected();
            approachingShip=false;
            if(approachBoost && booster!=null && booster.IsBoosterFiring()) booster.DeactivateBoost();
            if(approaching) jumpHeld=false;
            approachBoost=false;approaching=false;approachJets=Vector3.zero;
        }

        private void ApproachEnd(int phaseCode,int reason)
        {
            ApproachReport(reason);
            Finish(phaseCode,"Selected point "+reason);
        }

        private static void ReadApproachJets(ref Vector3 __result)
        {
            var nav=instance;
            if(nav!=null && nav.cabinAction==13 && nav.walking && nav.Ready() && !CapturePause.IsFrozen)
            {
                if(__result.sqrMagnitude<.001f) __result=nav.boardingJets;
                return;
            }
            if(nav!=null && nav.approaching && nav.Ready() && !CapturePause.IsFrozen)
            {
                if(__result.sqrMagnitude>.001f) {nav.ApproachEnd(6,6);return;}
                __result=nav.approachJets;
            }
        }

        private bool CanInspectFocus(Vector3 eye,Vector3 localUp)
        {
            var sight=approachFocus.TransformPoint(focusLocal)-eye;
            if(sight.sqrMagnitude<.16f) return false;
            float elevation=Mathf.Asin(Mathf.Clamp(Vector3.Dot(sight.normalized,localUp),-1f,1f))*Mathf.Rad2Deg;
            // A ground-level note can start on the horizon and finish below the eye.
            if(!ApproachGeometry.FocusElevationAllowed(elevation,FocusPitch(eye))) return false;
            RaycastHit first;
            if(!VisibleHit(new Ray(eye,sight.normalized),false,out first)) return false;
            return first.collider.transform==approachFocus && Mathf.Abs(first.distance-sight.magnitude)<.8f;
        }

        private Vector3 RememberFocus(Vector3 direction,bool visible,float now)
        {
            if(visible)
            {
                lastVisibleBearing=selectedBody.transform.InverseTransformDirection(direction.normalized);
                lastFocusTime=now;
            }
            if(!visible && now-lastFocusTime<1.4f)
                return selectedBody.transform.TransformDirection(lastVisibleBearing);
            return direction;
        }

        private float FocusPitch(Vector3 eye)
        {
            float distance=Vector3.Distance(approachFocus.TransformPoint(focusLocal),eye);
            return Mathf.Lerp(68f,approachPitchLimit,Mathf.InverseLerp(2f,9f,distance));
        }

        private void UpdateApproach()
        {
            if(!Ready() || selectedFrame==null || selectedBody==null || PlayerState.IsDead())
            { ApproachEnd(6,6);return; }
            var rb=Locator.GetPlayerBody();
            var center=rb.GetWorldCenterOfMass();
            var goal=selectedFrame.TransformPoint(approachGoalLocal);
            var target=selectedFrame.TransformPoint(selectedLocal);
            var delta=goal-center;
            var velocity=rb.GetVelocity()-selectedBody.GetPointVelocity(center);
            var detector=rb.GetAttachedForceDetector();
            var gravity=detector==null ? Vector3.zero : detector.GetForceAcceleration()-selectedBody.GetPointAcceleration(center)
                -2f*Vector3.Cross(selectedBody.GetAngularVelocity(),velocity);
            var fluid=rb.GetAttachedFluidDetector();
            bool wet=fluid!=null && fluid.InFluidType(FluidVolume.Type.WATER);
            if(wet) gravity+=fluid.GetLinearFluidAcceleration();
            up=player.transform.up;
            bool grounded=player.IsGrounded();
            if(grounded) lastGroundContact=Time.time;
            if(grounded) slippery=player.GetGroundSurface()==SurfaceType.Ice;
            bool canJet=PlayerState.IsWearingSuit() && booster!=null && pack!=null && pack.IsJetpackUsable();
            float now=Time.time;
            var flat=Vector3.ProjectOnPlane(delta,up);
            float horizontal=flat.magnitude,dy=Vector3.Dot(delta,up);
            currentRange=delta.magnitude;currentSpeed=velocity.magnitude;
            if(!startedInsideShip && PlayerState.IsInsideShip())
            {ApproachEnd(3,17);return;}
            if(blockedSince>=0)
            {
                if(!wet && !slippery && !approachFree) {ApproachEnd(7,18);return;}
                move=Vector2.zero;jumpHeld=false;
                if(approachBoost && booster!=null && booster.IsBoosterFiring()) booster.DeactivateBoost();
                approachBoost=false;
                if(currentSpeed<.45f) {ApproachEnd(7,15);return;}
                if(now-blockedSince>2f) {ApproachEnd(7,16);return;}
                approachJets=grounded || !canJet?Vector3.zero:PackInput(-velocity*3.5f-gravity,booster.GetMaxTranslationalThrust());
                ApproachReport(0);return;
            }
            var focusPoint=approachFocus!=null ? approachFocus.TransformPoint(focusLocal) :
                target+(groundSelection && !approachFree?up*.65f:Vector3.zero);
            var sight=focusPoint-view.transform.position;
            var goalUp=selectedFrame.TransformDirection(goalUpLocal);
            bool touchdown=now-lastAirbornePack<.15f && !crystalLanding;
            bool planted=grounded && !slippery && !wet && approachLanding;
            float stopRadius=planted && !touchdown ? .35f : .64f;
            bool near=approachLanding ? horizontal<stopRadius && Mathf.Abs(dy)<.85f &&
                (!crystalLanding || Vector3.Dot(goalUp,up)>.8f) : currentRange<.52f;
            if(near && ApproachGeometry.Stopped(currentSpeed,planted && touchdown) && (!approachLanding || grounded || wet))
            {
                if(!detailRequested) {ApproachEnd(3,0);return;}
                if(approachFocus==null || !CanInspectFocus(view.transform.position,up))
                {ApproachEnd(3,10);return;}
                if(Vector3.Angle(view.transform.forward,sight)<8f) {ApproachEnd(3,0);return;}
                if(focusSince<0f) focusSince=now;
                if(now-focusSince>2.4f) {ApproachEnd(3,10);return;}
                move=Vector2.zero;approachJets=Vector3.zero;
                Face(sight,true,FocusPitch(view.transform.position));
                ApproachReport(0);return;
            }

            if(currentRange<bestRange-.35f) {bestRange=currentRange; lastAdvance=now;}
            float stallLimit=entrySpeed>6f?9f:5.8f;
            if(now-approachBegan>22f || (!near && now-lastAdvance>stallLimit))
            {ApproachEnd(7,now-lastAdvance>stallLimit?4:5);return;}
            bool needAir= !grounded || !approachLanding;
            Vector3 travel=flat;
            Vector3 field;
            bool onCrystal=!wet && (FieldUp(center,out field) ||
                FieldUp(center-up*floorOffset*.8f+flat.normalized*1.15f,out field));
            bool crystalTurn=onCrystal || crystalLanding;
            if(!outdoorArc && grounded && now>=arcCooldown && canJet && !wet && !crystalTurn && approachLanding &&
                !startedInsideShip && !slippery && OutdoorLaunchAllowed(center,flat,dy,gravity.magnitude,Vector3.ProjectOnPlane(velocity,up).magnitude))
            {
                outdoorArc=true;arcAirborne=false;arcClimbing=arcClimbBoost=true;
                arcForward=selectedBody.transform.InverseTransformDirection(flat.normalized);
                float g=Mathf.Max(gravity.magnitude,player.GetNormalAccelerationScalar());
                arcDuration=OutdoorLeapRules.ClimbSeconds(g,booster.GetBoostMaxThrust(),horizontal);
                // With a running start, a charged jump alone can cover a nearby point.
                arcClimbBoost=horizontal>Mathf.Max(9f,Vector3.Dot(velocity,flat.normalized)*2.2f);
                arcTravelSpeed=OutdoorLeapRules.TravelSpeed(horizontal,g,arcDuration);
                jumpBegan=now;jumpHeld=true;jumpPressedFrame=Time.frameCount;jumpReleasedFrame=-1;
            }
            if(outdoorArc && RunOutdoorArc(center,velocity,grounded,now,horizontal,flat)) return;
            if(grounded && !wet && approachLanding && !near && !climbChecked && currentRange<Range)
            {
                climbChecked=true;
                var foot=Foot();var end=goal-goalUp*floorOffset;
                bool aligned=!crystalTurn || Vector3.Dot(goalUp,up)>.95f;
                // On stairs and around pillars a flat grid can make a detour to
                // the wrong level. Test connected walking surfaces first.
                bool direct=!crystalTurn && DirectWalkingFloor(foot,end);
                bool solidRoute=!direct && !crystalTurn && !Straight(foot,end) && PlanClimb(foot,end,false);
                if(direct)
                {
                    StoreRoute(new System.Collections.Generic.List<Vector3>{end},end,false);
                    approachRouted=true;
                }
                else if(!solidRoute && aligned && Plan(foot,end,false)) approachRouted=true;
                else if(!solidRoute && !PlanClimb(foot,end,canJet || !crystalTurn,!canJet) && (crystalTurn || !canJet || (gravity.magnitude>17 && dy>3.3f)))
                {ApproachEnd(7,11);return;}
                if(climbSteps.Count>0)
                {
                    routeTurnsCorner=false;
                    foreach(var step in climbSteps)
                        if(!ApproachGeometry.LocalWaypoint(foot,end,selectedBody.transform.TransformPoint(step.foot),up))
                        {routeTurnsCorner=true;break;}
                }
            }
            bool onWalkRoute=approachRouted || climbIndex<climbSteps.Count;
            bool supported=grounded || (onWalkRoute && now-lastGroundContact<.26f && Vector3.Dot(velocity,up)>-1.8f);
            Vector3 via;bool hop;
            bool usingClimb=NextClimb(center,grounded,out via,out hop);
            if(usingClimb)
            {
                delta=via-center;travel=flat=Vector3.ProjectOnPlane(delta,up);
                horizontal=flat.magnitude;dy=Vector3.Dot(delta,up);needAir=hop || !supported;
            }
            if(supported && approachLanding && !near && !usingClimb)
            {
                if(!climbChecked && !approachRouted && now>=nextPlan)
                {
                    nextPlan=now+2;
                    if(horizontal<Range-1 && Mathf.Abs(dy)<14 && Plan(Foot(),goal-up*floorOffset,false))
                    {approachRouted=true;nextStep=0;}
                }
                if(approachRouted && nextStep<route.Count)
                {
                    var routeFoot=grounded?Foot():center-up*floorOffset;
                    needAir=false;
                    while(nextStep<route.Count-1 && Vector3.Distance(baseFrame.TransformPoint(route[nextStep]),routeFoot)<.8f)
                    {nextStep++;lastAdvance=now;}
                    travel=Vector3.ProjectOnPlane(baseFrame.TransformPoint(route[nextStep])-routeFoot,up);
                    if(nextStep==route.Count-1) travel=flat;
                }
                else
                {
                    var advance=Vector3.ClampMagnitude(flat,Mathf.Min(horizontal,2.5f));
                    RaycastHit probe;
                    var foot=Foot();
                    bool floor=RayHit(foot+advance+up*.52f,-up,1.35f,groundMask,QueryTriggerInteraction.Ignore,out probe);
                    needAir=canJet && (!floor || Vector3.Dot(probe.normal,up)<.60f ||
                             !WalkingGround.BodyClear(player.transform,foot,up,Vector3.ClampMagnitude(advance,1.6f),radius,height,mask) ||
                             (dy>1.8f && horizontal<Mathf.Max(3,dy*2)));
                }
            }

            if(grounded && !near && !usingClimb && !approachRouted && gravity.magnitude>17f && horizontal>1.3f)
            {
                if(now>=shoreReview)
                {
                    shoreReview=now+.32f;
                    shoreBearing=StrongGroundBearing(Foot(),flat);
                }
                if(shoreBearing.sqrMagnitude>.1f)
                {travel=selectedBody.transform.TransformDirection(shoreBearing)*Mathf.Min(horizontal,4f);needAir=false;}
                else if(!ShortGapAhead(Foot(),flat.normalized) && dy<1.5f)
                {ApproachEnd(7,4);return;}
            }
            // Look along the next walkable strip. Inspect the selected detail after arrival.
            bool inspect=near && approachFocus!=null && CanInspectFocus(view.transform.position,up);
            Vector3 course=travel.sqrMagnitude>.06f ? travel : view.transform.forward;
            var gaze=inspect?sight:course;
            float bearingRate=0f;
            if (!near || inspect) Face(gaze,true,inspect ? FocusPitch(view.transform.position) : 15f,bearingRate);
            else {faceYawSpeed=facePitchSpeed=0f;move=Vector2.zero;}
            if(slippery && canJet && !wet) needAir=true;
            if(!onCrystal && !wet && travel.sqrMagnitude>.01f)
                onCrystal=FieldUp(center-up*floorOffset*.8f+travel.normalized*1.15f,out field);
            if(onCrystal || (crystalLanding && !hop && grounded))
            {
                needAir=false;jumpHeld=false;
                if(approachBoost && booster!=null && booster.IsBoosterFiring()) booster.DeactivateBoost();
                approachBoost=false;
            }
            // Lift off with the normal press / release sequence. A charged jump
            // gives the pack a running start on a ledge or in strong gravity.
            if(jumpHeld && (now-jumpBegan>=(usingClimb?.32f:.19f) || !grounded))
            {
                jumpHeld=false;jumpReleasedFrame=Time.frameCount;
            }
            // On a slope the landing capsule may bounce briefly. Let the native
            // walking controller take the last steps before considering another hop.
            if(now<arcRunoutUntil && !wet && !slippery && now-lastGroundContact<.25f)
            {
                needAir=false;
                jumpHeld=false;
            }
            // A precise foot placement never drives a dry gravity-bound suit through the air.
            // Preserve momentum on a short drop. Only cushion a fast, imminent impact.
            if(needAir && !wet && !slippery && !approachFree && !crystalTurn && !usingClimb)
            {
                if(grounded || dy>1f || horizontal>4f) {ApproachEnd(7,18);return;}
                move=Vector2.zero;jumpHeld=false;approachMode=2;
                float sink=Vector3.Dot(velocity,up);
                RaycastHit floor;
                bool cushion=canJet && sink< -5.6f &&
                    RayHit(center,-up,floorOffset+3f,groundMask,QueryTriggerInteraction.Ignore,out floor) &&
                    OutdoorLeapRules.Cushion(sink,Mathf.Max(0f,floor.distance-floorOffset),
                        Mathf.Max(.5f,-Vector3.Dot(gravity,up)),booster.GetMaxTranslationalThrust());
                approachJets=cushion?Vector3.up:Vector3.zero;
                lastAirbornePack=now;ApproachReport(0);return;
            }
            bool mayLift=canJet || (usingClimb && hop && !crystalTurn);
            float flightRoom=needAir && mayLift && !wet && !slippery?FlightRoom(center,delta):18f;
            if(grounded && needAir && mayLift && !near && !approachFree && !slippery && flightRoom>1.25f && now>=nextApproachJump)
            {
                jumpBegan=now;nextApproachJump=now+1.45f;
                jumpHeld=true;jumpPressedFrame=Time.frameCount;
            }
            if(needAir && canJet)
            {
                if(!slippery) approachRouted=false;
                approachMode=wet?6:approachFree?3:slippery?7:2;
                if(!grounded && approachMode==2) lastAirbornePack=now;
                var thrust=Mathf.Max(.5f,booster.GetMaxTranslationalThrust());
                var desired=Vector3.zero;
                Vector3 iceNormal=up;RaycastHit iceFloor;
                if(grounded && slippery && RayHit(center,-up,3f,groundMask,QueryTriggerInteraction.Ignore,out iceFloor)) iceNormal=iceFloor.normal;
                if(grounded && slippery)
                    desired=ApproachVelocity(Vector3.ProjectOnPlane(travel,iceNormal),4.5f,thrust*.65f);
                else if(approachFree || wet)
                    desired=ApproachVelocity(delta,wet?4f:5.2f,thrust*.60f);
                else
                {
                    var flatSpeed=ApproachVelocity(flat,6.4f,thrust*.55f);
                    // Only an upward step can request lift. Gravity owns the descending arc.
                    desired=flatSpeed+up*Mathf.Clamp(dy*1.5f,0f,5f);
                }
                if(!slippery && !wet && !near)
                {
                    desired=ClearPackPath(center,desired,velocity,thrust,goal,now);
                    if(blockedSince>=0 && currentSpeed<.45f)
                    {ApproachEnd(7,15);return;}
                }
                var requested=(desired-velocity)*2.7f-gravity;
                if(!grounded && !wet && !slippery && !approachFree && dy<=0f)
                    requested=Vector3.ProjectOnPlane(requested,up);
                if(!wet && !slippery && !approachFree && flightRoom<3f)
                {
                    float vertical=Vector3.Dot(requested,up);
                    requested+=up*(ApproachGeometry.CeilingThrust(vertical,Vector3.Dot(velocity,up),flightRoom,
                        thrust,Vector3.Dot(gravity,up),Time.fixedDeltaTime)-vertical);
                }
                if(grounded && slippery && !wet && dy<1.2f)
                    requested=Vector3.ProjectOnPlane(requested,iceNormal);
                bool needBoost=!wet && !approachFree && flightRoom>1.65f && blockedSince<0 && Vector3.Dot(requested,up)>thrust+2 && Vector3.Dot(desired-velocity,up)>1.2f
                    && (dy>.3f || Vector3.Dot(velocity,up)<-3.5f);
                if(needBoost && !grounded && !approachBoost && pack.IsBoosterAllowed() && booster.IsBoosterReadyToFire())
                {booster.ActivateBoost();approachBoost=booster.IsBoosterFiring();boostSince=now;}
                if(approachBoost && ((!needBoost && now-boostSince>.28f) || !booster.IsBoosterFiring()))
                {if(booster.IsBoosterFiring()) booster.DeactivateBoost();approachBoost=false;}
                approachJets=PackInput(requested,thrust);
                move=grounded && jumpHeld ? new Vector2(Vector3.Dot(flat.normalized,player.transform.right),
                    Vector3.Dot(flat.normalized,player.transform.forward))*.65f : Vector2.zero;
            }
            else
            {
                approachMode=1;
                approachJets=Vector3.zero;
                // The native gravity field rotates around the crystal's lip.
                // Give it time to keep the capsule planted while crossing the seam.
                float gap=Vector3.ProjectOnPlane(goal-center,up).magnitude;
                float speed=crystalTurn ? ApproachVelocity(travel,2.5f,6f).magnitude :
                    ApproachGeometry.WalkSpeed(gap);
                move=near ? Vector2.zero : WalkingAxes(travel,speed/5.6f,gaze,false);
            }
            ApproachReport(0);
        }

        private bool OutdoorLaunchAllowed(Vector3 center,Vector3 flat,float rise,float gravityMagnitude,float groundSpeed)
        {
            if(PlayerState.InGiantsDeep() || PlayerState.IsInsideShip() || PlayerState.IsInsideShuttle() || flat.magnitude<3.5f) return false;
            float gravity=Mathf.Max(gravityMagnitude,player.GetNormalAccelerationScalar());
            bool shortRoute=flat.magnitude<5.5f;
            if(!OutdoorLeapRules.CanLaunch(gravity,pack.GetFuelFraction(),flat.magnitude,rise,true,groundSpeed)) return false;
            var ground=player.GetGroundSurface();
            if(ground==SurfaceType.Wood || ground==SurfaceType.Planks || ground==SurfaceType.Metal ||
               ground==SurfaceType.MetalNomai || ground==SurfaceType.Crystal) return false;
            var ahead=flat.normalized;
            if(Vector3.Dot(player.transform.forward,ahead)<.72f) return false;
            // A tall room can clear a jump arc while still being indoors.
            // Check the open sky over the launch point and the first landing corridor.
            RaycastHit ceiling;
            if(RayHit(center+up*.8f,up,180f,mask,QueryTriggerInteraction.Ignore,out ceiling)) return false;
            float span=Mathf.Min(8f,flat.magnitude);
            Vector3 side=Vector3.Cross(up,ahead);
            Vector3 previousFloor=Vector3.zero;
            float low=float.PositiveInfinity,high=float.NegativeInfinity;
            for(int i=0;i<=2;i++)
            {
                float along=span*i*.5f;
                var station=center+ahead*along+up*(Mathf.Clamp(rise/flat.magnitude,-.55f,.55f)*along);
                RaycastHit floor;
                for(int j=-1;j<=1;j++)
                {
                    if(!RayHit(station+side*j*1.25f+up*2f,-up,7f,groundMask,QueryTriggerInteraction.Ignore,out floor) ||
                       Vector3.Dot(floor.normal,up)<.60f) return false;
                    float height=Vector3.Dot(floor.point-center,up);
                    low=Mathf.Min(low,height);high=Mathf.Max(high,height);
                    if(j==0)
                    {
                        if(i>0)
                        {
                            var lane=floor.point-previousFloor;
                            var launch=previousFloor+up*(floorOffset+1.45f);
                            if(PackLane(launch,lane.normalized,lane.magnitude,center+flat)<lane.magnitude-.05f) return false;
                        }
                        previousFloor=floor.point;
                    }
                }
                if(Headroom(station)<7f) return false;
                if(i==2 && RayHit(station+up*.8f,up,180f,mask,QueryTriggerInteraction.Ignore,out ceiling)) return false;
                Vector3 fieldUp;
                if(FieldUp(station,out fieldUp)) return false;
            }
            return !shortRoute || high-low>.40f;
        }

        private bool RunOutdoorArc(Vector3 center,Vector3 velocity,bool grounded,float now,float remaining,Vector3 flat)
        {
            float elapsed=now-jumpBegan;
            if(!arcAirborne && !grounded) {arcAirborne=true;arcLiftOff=now;}
            if((arcAirborne && grounded) || (!arcAirborne && elapsed>.85f))
            {
                outdoorArc=false;jumpHeld=false;
                float aheadAtContact=Vector3.Dot(flat,selectedBody.transform.TransformDirection(arcForward));
                arcCooldown=arcAirborne && aheadAtContact<14f?float.PositiveInfinity:now+.45f;
                arcRunoutUntil=arcAirborne?now+Mathf.Clamp(remaining/3f+1f,1f,3.8f):0f;
                if(approachBoost) booster.DeactivateBoost();
                approachBoost=false;
                approachJets=Vector3.zero;climbChecked=approachRouted=false;
                route.Clear();climbSteps.Clear();climbIndex=0;
                return false;
            }
            if(jumpHeld && elapsed>=.18f) {jumpHeld=false;jumpReleasedFrame=Time.frameCount;}
            var forward=Vector3.ProjectOnPlane(selectedBody.transform.TransformDirection(arcForward),up).normalized;
            var eye=view.transform.position;
            bool tracking=approachFocus!=null && CanInspectFocus(eye,up);
            var sight=tracking?approachFocus.TransformPoint(focusLocal)-eye:forward-up*.24f;
            Face(detailRequested?RememberFocus(sight,tracking,now):sight,true,tracking?FocusPitch(eye):16f);
            var foot=center-up*floorOffset;
            RaycastHit floor;
            bool found=RayHit(foot+up*.20f,-up,64f,groundMask,QueryTriggerInteraction.Ignore,out floor);
            float heightAbove=found?Mathf.Max(0f,floor.distance-.20f):64f;
            float vertical=Vector3.Dot(velocity,up);
            float acceleration=Mathf.Max(.5f,booster.GetMaxTranslationalThrust());
            var detector=Locator.GetPlayerBody().GetAttachedForceDetector();
            float g=Mathf.Max(.5f,-Vector3.Dot(detector.GetForceAcceleration()-selectedBody.GetPointAcceleration(center),up));
            float along=Vector3.Dot(velocity,forward);
            float ahead=Vector3.Dot(flat,forward);
            bool usable=pack.IsJetpackUsable();
            if(arcAirborne)
                arcClimbing &= usable && OutdoorLeapRules.ContinueClimb(now-arcLiftOff,arcDuration,pack.GetFuelFraction(),
                    vertical,g,heightAbove,Headroom(center),ahead,along);
            // Ordinary upward thrust can be weaker than local gravity. Use the stock
            // booster for the first part of the ascent and keep charge for touchdown.
            arcClimbBoost &= arcClimbing && booster.GetBoostChargeFraction()>.54f &&
                vertical<Mathf.Sqrt(2f*g*5.6f);
            bool boostAvailable=usable && pack.IsBoosterAllowed() && (booster.IsBoosterFiring() || booster.IsBoosterReadyToFire());
            float brakeThrust=boostAvailable?booster.GetBoostMaxThrust():acceleration;
            bool cushion=arcAirborne && usable && OutdoorLeapRules.Cushion(vertical,heightAbove,g,brakeThrust);
            bool needBoost=arcAirborne && boostAvailable && ((arcClimbBoost && acceleration<g) || (cushion && acceleration<g+4f));
            if(needBoost && !approachBoost)
            {
                booster.ActivateBoost();
                approachBoost=booster.IsBoosterFiring();
            }
            if(approachBoost && (!needBoost || !booster.IsBoosterFiring()))
            {
                booster.DeactivateBoost();
                approachBoost=false;
            }
            float lift=(arcClimbing || cushion)?1f:0f;
            bool push=usable && !cushion && ahead>1.6f && along<arcTravelSpeed && (vertical>=0f || remaining>6f);
            float runUp=Mathf.Clamp01(arcTravelSpeed/10f);
            move=grounded?new Vector2(Vector3.Dot(forward,player.transform.right),Vector3.Dot(forward,player.transform.forward))*runUp:Vector2.zero;
            approachJets=grounded?Vector3.zero:player.transform.InverseTransformDirection((push?forward:Vector3.zero)+up*lift);
            approachMode=2;
            if(!grounded) lastAdvance=lastAirbornePack=now;
            ApproachReport(0);
            return true;
        }

        private Vector3 PackInput(Vector3 requested,float thrust)
        {
            var axes=player.transform.InverseTransformDirection(requested)/Mathf.Max(.5f,thrust);
            var lateral=Vector2.ClampMagnitude(new Vector2(axes.x,axes.z),1f);
            return new Vector3(lateral.x,Mathf.Clamp(axes.y,-1f,1f),lateral.y);
        }

        private bool DirectWalkingFloor(Vector3 start,Vector3 end)
        {
            var line=Vector3.ProjectOnPlane(end-start,up);
            var sole=Vector3.Cross(up,line.normalized)*Mathf.Min(.16f,radius*.45f);
            int steps=Mathf.Max(1,Mathf.CeilToInt(line.magnitude/.22f));
            var last=start;
            for(int i=1;i<=steps;i++)
            {
                // Probe from the preceding tread, not from above the cabin roof.
                var ahead=start+line*((float)i/steps);
                var step=Vector3.ProjectOnPlane(ahead-last,up);
                RaycastHit floor;
                var origin=last+step+up*.44f;
                Vector3 tread;
                if(RayHit(origin,-up,.82f,groundMask,QueryTriggerInteraction.Ignore,out floor) &&
                   ApproachGeometry.Walkable(floor.normal,up)) tread=floor.point;
                else
                {
                    // A seam under the centre of a boot still has to support both edges.
                    RaycastHit left,right;
                    if(RayHit(origin-sole,-up,.82f,groundMask,QueryTriggerInteraction.Ignore,out left) &&
                       RayHit(origin+sole,-up,.82f,groundMask,QueryTriggerInteraction.Ignore,out right) &&
                       ApproachGeometry.Walkable(left.normal,up) && ApproachGeometry.Walkable(right.normal,up) &&
                       Mathf.Abs(left.distance-right.distance)<=.16f) tread=(left.point+right.point)*.5f;
                    else
                    {
                        // The moving deck and the fixed threshold can have a narrow
                        // recessed sill. Confirm its bottom and the far lip within
                        // one boot span before treating the two treads as continuous.
                        int beyond=Mathf.Min(i+2,steps);
                        var across=Vector3.ProjectOnPlane(start+line*((float)beyond/steps)-last,up);
                        RaycastHit bottom,lip;
                        if(beyond==i || across.magnitude>Mathf.Min(.70f,2f*radius) ||
                           !RayHit(origin,-up,1.30f,groundMask,QueryTriggerInteraction.Ignore,out bottom) ||
                           !ApproachGeometry.Walkable(bottom.normal,up) ||
                           !RayHit(last+across+up*.42f,-up,.75f,groundMask,QueryTriggerInteraction.Ignore,out lip) ||
                           !ApproachGeometry.Walkable(lip.normal,up)) return false;
                        i=beyond;step=across;tread=lip.point;
                    }
                }
                float rise=Vector3.Dot(tread-last,up);
                // Sweep horizontally above each confirmed riser at its real new
                // height. Posts, rails and low ceilings still block the capsule.
                var lifted=last+up*Mathf.Max(0f,rise);
                if(!WalkingGround.BodyClear(player.transform,last,up,lifted-last,radius,height,mask) ||
                   !WalkingGround.BodyClear(player.transform,lifted,up,step,radius,height,mask)) return false;
                last=tread;
            }
            return Vector3.Distance(last,end)<.26f;
        }

        private bool ConnectedToSelection(RaycastHit selection,Vector3 floor,Vector3 localUp)
        {
            var along=Vector3.ProjectOnPlane(selection.point-floor,localUp);
            if(along.sqrMagnitude<.01f) return true;
            // Inspect the strip between the proposed stance and the object.
            // Stop just outside its footprint; a rail or a missing tread splits the strip.
            var last=floor;
            int steps=Mathf.CeilToInt(along.magnitude/.25f);
            for(int i=1;i<=steps;i++)
            {
                float distance=Mathf.Min(i*.25f,Mathf.Max(0f,along.magnitude-radius));
                var advance=floor+along.normalized*distance-last;
                var offset=Vector3.ProjectOnPlane(advance,localUp);
                RaycastHit tread,barrier;
                if(RayHit(last+localUp*.75f,along.normalized,offset.magnitude+.02f,mask,
                    QueryTriggerInteraction.Ignore,out barrier) && barrier.collider!=selection.collider) return false;
                if(!RayHit(last+offset+localUp*.43f,-localUp,.78f,mask,QueryTriggerInteraction.Ignore,out tread) ||
                    !ApproachGeometry.Walkable(tread.normal,localUp)) return false;
                if(!WalkingGround.BodyClear(player.transform,last,localUp,tread.point-last,radius,height,mask)) return false;
                last=tread.point;
                if(distance>=along.magnitude-radius) break;
            }
            return true;
        }

        private bool SelectStandingPlace(RaycastHit selection,Vector3 towardPlayer,Vector3 targetUp,out Vector3 place,out Vector3 placeUp)
        {
            var point=selection.point;
            place=Vector3.zero;placeUp=targetUp;
            foreach(float reach in new[]{1.25f,.6f,1.9f})
            foreach(int angle in new[]{0,35,-35,70,-70})
            {
                var foot=point+Quaternion.AngleAxis(angle,targetUp)*towardPlayer*reach;
                RaycastHit h;
                if(!RayHit(foot+targetUp*.95f,-targetUp,4.1f,mask,QueryTriggerInteraction.Ignore,out h)) continue;
                Vector3 localUp;
                  if(!SurfaceUp(h,out localUp)) localUp=OrdinaryUp(h.point,targetUp);
                if(ApproachGeometry.Walkable(h.normal,localUp) && ClearFeet(h.point,localUp) &&
                    ConnectedToSelection(selection,h.point,localUp) &&
                    (approachFocus==null || CanInspectFocus(h.point+localUp*1.6f,localUp)))
                {place=h.point;placeUp=localUp;return true;}
            }
            return false;
        }

        private Vector3 StrongGroundBearing(Vector3 foot,Vector3 flat)
        {
            float best=0;Vector3 bearing=Vector3.zero;
            foreach(int angle in ProbeAngles)
            {
                var dir=Quaternion.AngleAxis(angle,up)*flat.normalized;
                var previous=foot;float length=0;
                for(int i=1;i<=7;i++)
                {
                    float dist=Mathf.Min(flat.magnitude,i*.72f);RaycastHit floor;
                    var probe=foot+dir*dist+up*Vector3.Dot(previous-foot,up);
                    if(!RayHit(probe+up*.76f,-up,1.6f,groundMask,QueryTriggerInteraction.Ignore,out floor)
                        || Vector3.Dot(floor.normal,up)<.62f ||
                        !WalkingGround.BodyClear(player.transform,previous,up,floor.point-previous,radius,height,mask)) break;
                    length=dist;previous=floor.point;
                    if(dist>=flat.magnitude) break;
                }
                if(length<Mathf.Min(1.4f,flat.magnitude)) continue;
                float score=length*(.45f+.55f*Vector3.Dot(dir,flat.normalized));
                if(score>best) {best=score;bearing=selectedBody.transform.InverseTransformDirection(dir);}
                if(angle==0 && length>=Mathf.Min(4.3f,flat.magnitude)) break;
            }
            return bearing;
        }

        private bool ShortGapAhead(Vector3 from,Vector3 heading)
        {
            for(float meters=2.3f;meters<=4.6f;meters+=.7f)
            {
                RaycastHit floor;
                if(RayHit(from+heading*meters+up*1.35f,-up,2.55f,groundMask,QueryTriggerInteraction.Ignore,out floor)
                    && Vector3.Dot(floor.normal,up)>.67f && ClearFeet(floor.point)) return true;
            }
            return false;
        }

        private static Vector3 ApproachVelocity(Vector3 delta,float maxSpeed,float accel)
        {
            return delta.normalized*ApproachSpeed(delta.magnitude,maxSpeed,accel);
        }
        private static float ApproachSpeed(float distance,float limit,float acceleration)
        {
            float d=Mathf.Abs(distance);
            return Mathf.Sign(distance)*Mathf.Min(limit,Mathf.Min(d*1.9f,Mathf.Sqrt(2f*acceleration*d)));
        }
    }
}
