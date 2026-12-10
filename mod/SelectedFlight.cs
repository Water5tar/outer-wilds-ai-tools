using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed partial class LocalFlight
    {
        private bool selectedFlight, landingRequested, padFits, descending;
        private Transform flightMark;
        private Vector3 markLocal, normalLocal, northLocal;
        private Vector3 landingOffsetLocal;
        private Vector3 landingNormalLocal;
        private float unsettledTime;
        private LandingPadSensor[] feet;
        private Collider[] hullShapes;
        private readonly Vector3[] supports=new Vector3[3];
        private bool movedLandingSite, liftingClear;
        private float pointRange, pointSpeed, pointStart, flightTime, steadyTime;
        private float markRange, stalledTime, escapeUntil;
        private Vector3 escapeLocal;
        private bool triedEscape;
        private RulesetDetector flightRules;
        private Vector3 velocityTrim;
        private bool takingOff,selectedPlanet;
        private GravityVolume selectedGravity;
        private Vector3 avoidanceLocal;
        private float avoidUntil;
        private int pointResult;
        internal bool SelectedLanding { get { return landingRequested; } }
        internal bool GearIsLanded { get { return gear!=null && gear.IsLanded(); } }
        internal float ParkingRange { get { return pointRange; } }

        internal bool SelectVisible(RaycastHit mark,bool land,bool again)
        {
            pointResult=1;
            ship=Locator.GetShipBody(); hull=Locator.GetShipTransform();
            var camera=Locator.GetActiveCamera();
            if(!Cockpit() || camera==null || ship==null || hull==null) return false;
            gear=hull.GetComponentInChildren<LandingPadManager>();
            feet=hull.GetComponentsInChildren<LandingPadSensor>();
            hullShapes=hull.GetComponentsInChildren<Collider>();
            thruster=hull.GetComponentInChildren<ThrusterModel>();
            resources=hull.GetComponentInChildren<ShipResources>();
            forces=ship.GetAttachedForceDetector();
            flightRules=forces==null?null:forces.GetComponent<RulesetDetector>();
            if(gear==null || thruster==null || resources==null || !resources.AreThrustersUsable() || forces==null) return false;
            if(!again)
            {
                flightMark=null;
                if(mark.collider==null) {pointResult=2;return false;}
                reference=mark.collider.GetComponentInParent<OWRigidbody>();
                if(reference==null || reference==ship) {pointResult=2;return false;}
                var planet=reference.GetComponent<AstroObject>();
                selectedPlanet=planet!=null;
                selectedGravity=planet==null?null:planet.GetGravityVolume();
                flightMark=mark.collider.transform;
                markLocal=flightMark.InverseTransformPoint(mark.point);
                normalLocal=flightMark.InverseTransformDirection(mark.normal);
                var up=UpAt(ship.GetWorldCenterOfMass(),mark.normal);
                var facing=Vector3.ProjectOnPlane(hull.forward,up);
                if(facing.sqrMagnitude<.02f) facing=Vector3.ProjectOnPlane(hull.up,up);
                northLocal=flightMark.InverseTransformDirection(facing.normalized);
                landingRequested=land;
            }
            if(flightMark!=null && again) reference=flightMark.GetComponentInParent<OWRigidbody>();
            if(flightMark==null || reference==null) {pointResult=2;return false;}
            var loc=flightMark.TransformPoint(markLocal);
            var normal=flightMark.TransformDirection(normalLocal);
            var vertical=UpAt(loc,normal);
            landingOffsetLocal=Vector3.zero;
            unsettledTime=0f;
            movedLandingSite=liftingClear=false;
            Vector3 padNormal=vertical;
            padFits=Vector3.Dot(normal,vertical)>.80f && FitsGear(loc,vertical,out padNormal);
            landingNormalLocal=flightMark.InverseTransformDirection(padNormal);
            if(landingRequested && !padFits)
                padFits=FindAdjacentPad(loc,vertical,loc,0f);
            takingOff=gear.IsLanded() && (!landingRequested || Vector3.Distance(ship.GetWorldCenterOfMass(),loc)>8f);
            var stockPilot=hull.GetComponentInChildren<Autopilot>();
            if(stockPilot!=null && stockPilot.IsFlyingToDestination()) stockPilot.Abort();
            if(stockPilot!=null && stockPilot.IsMatchingVelocity()) stockPilot.StopMatchVelocity();
            if(HeightEnabled) SetHeightState(HeightOff);
            planetLanding=false;active=selectedFlight=true;descending=false;
            pointResult=0; markRange=pointRange=pointStart=Vector3.Distance(ship.GetWorldCenterOfMass(),loc);
            pointSpeed=(ship.GetVelocity()-reference.GetPointVelocity(ship.GetWorldCenterOfMass())).magnitude;
            stalledTime=escapeUntil=0f;triedEscape=false;
            approachPlanner=null;planAt=0f;havePlan=false;
            began=Time.unscaledTime; flightTime=steadyTime=avoidUntil=0;velocityTrim=Vector3.zero;
            translation=rotation=Vector3.zero;Change(Brake);return true;
        }

        private Vector3 UpAt(Vector3 p,Vector3 fallback)
        {
            if(selectedGravity!=null)
            {
                var localPull=selectedGravity.CalculateForceAccelerationAtPoint(p);
                if(localPull.sqrMagnitude>.01f) return -localPull.normalized;
            }
            var pull=forces.GetForceAcceleration()-reference.GetPointAcceleration(p);
            if(pull.sqrMagnitude<=1.2f) return fallback;
            var up=-pull.normalized;
            // A distant patch on a small moon can have a different local vertical
            // from the cockpit. Floating islands and constructed frames retain theirs.
            if(selectedPlanet)
            {
                var center=reference.GetWorldCenterOfMass();
                var above=(ship.GetWorldCenterOfMass()-center).normalized;
                if(Vector3.Dot(above,up)>.85f) return Quaternion.FromToRotation(above,(p-center).normalized)*up;
            }
            return up;
        }

        private readonly Vector3[] padSamples=new Vector3[8];
        private readonly Collider[] padObstacles=new Collider[48];
        private bool FitsGear(Vector3 site,Vector3 up,out Vector3 padNormal,Vector3? heading=null)
        {
            padNormal=up;
            Vector3 east=Vector3.Cross(up,hull.forward);
            if(east.sqrMagnitude<.06f) east=Vector3.Cross(up,hull.right);
            east.Normalize();var north=Vector3.Cross(east,up);
            float eastSlope=0f,northSlope=0f;
            for(int i=0;i<8;i++)
            {
                var offset=Quaternion.AngleAxis(45f*i,up)*east;
                RaycastHit h;
                if(!TerrainHit(site+offset*4.3f+up*6,-up,13,out h)) return false;
                float elevation=Vector3.Dot(h.point-site,up);
                if(Mathf.Abs(elevation)>2.8f || Vector3.Dot(h.normal,up)<.75f) return false;
                padSamples[i]=h.point;
                eastSlope+=elevation*Vector3.Dot(offset,east);
                northSlope+=elevation*Vector3.Dot(offset,north);
            }
            padNormal=(up-(east*eastSlope+north*northSlope)/(4f*4.3f)).normalized;
            if(Vector3.Dot(padNormal,up)<.82f) return false;
            for(int i=0;i<padSamples.Length;i++)
                if(Mathf.Abs(Vector3.Dot(padSamples[i]-site,padNormal))>.80f) return false;
            int count=Physics.OverlapCapsuleNonAlloc(site+padNormal*4.65f,site+padNormal*9f,
                4.25f,padObstacles,OWLayerMask.physicalMask,QueryTriggerInteraction.Ignore);
            if(count==padObstacles.Length) return false;
            for(int i=0;i<count;i++)
                if(!padObstacles[i].transform.IsChildOf(hull) &&
                   !padObstacles[i].transform.IsChildOf(Locator.GetPlayerTransform())) return false;
            return ActualFootprint(site,ref padNormal,heading ?? flightMark.TransformDirection(northLocal));
        }

        private bool ActualFootprint(Vector3 site,ref Vector3 normal,Vector3 facing)
        {
            if(feet.Length!=3) return false;
            var center=ship.GetWorldCenterOfMass();
            float standHeight=0f;
            for(int pass=0;pass<2;pass++)
            {
                var orientation=Quaternion.LookRotation(Vector3.ProjectOnPlane(facing,normal),normal);
                var delta=orientation*Quaternion.Inverse(hull.rotation);
                standHeight=0f;
                for(int i=0;i<feet.Length;i++)
                {
                    var sensor=feet[i].GetComponent<Collider>();
                    var offset=delta*((sensor!=null?sensor.bounds.center:feet[i].transform.position)-center);
                    var start=site+Vector3.ProjectOnPlane(offset,normal)+normal*5f;
                    RaycastHit hit;
                    if(!TerrainHit(start,-normal,10f,out hit) || Vector3.Dot(hit.normal,normal)<.76f) return false;
                    supports[i]=hit.point;
                    standHeight+=Vector3.Dot(hit.point-site-offset,normal)/3f;
                }
                var plane=Vector3.Cross(supports[1]-supports[0],supports[2]-supports[0]).normalized;
                if(Vector3.Dot(plane,normal)<0f) plane=-plane;
                if(Vector3.Dot(plane,normal)<.96f) return false;
                normal=plane;
            }
            var rotationDelta=Quaternion.LookRotation(Vector3.ProjectOnPlane(facing,normal),normal)*Quaternion.Inverse(hull.rotation);
            var rest=site+normal*standHeight;
            int count=Physics.OverlapSphereNonAlloc(rest,10f,padObstacles,OWLayerMask.physicalMask,QueryTriggerInteraction.Ignore);
            if(count==padObstacles.Length) return false;
            var shipRigid=ship.GetComponent<Rigidbody>();
            foreach(var shape in hullShapes)
            {
                if(shape.isTrigger || !shape.enabled || shape.attachedRigidbody!=shipRigid) continue;
                var mesh=shape as MeshCollider;
                if(mesh!=null && !mesh.convex) continue;
                var at=rest+normal*.6f+rotationDelta*(shape.transform.position-center);
                var pose=rotationDelta*shape.transform.rotation;
                for(int i=0;i<count;i++)
                {
                    var other=padObstacles[i];
                    if(other.transform.IsChildOf(hull) || other.transform.IsChildOf(Locator.GetPlayerTransform())) continue;
                    Vector3 axis;float depth;
                    if(Physics.ComputePenetration(shape,at,pose,other,other.transform.position,other.transform.rotation,out axis,out depth) && depth>.05f) return false;
                }
            }
            return true;
        }

        private bool FindAdjacentPad(Vector3 mark,Vector3 up,Vector3 previous,float clearance)
        {
            // Keep the pilot's destination within one ship length. Start the
            // search on the approach side so a cliff face doesn't hide the pad.
            var towardShip=Vector3.ProjectOnPlane(ship.GetWorldCenterOfMass()-mark,up);
            if(towardShip.sqrMagnitude<.1f)
                towardShip=Vector3.ProjectOnPlane(flightMark.TransformDirection(northLocal),up);
            towardShip.Normalize();
            for(int radius=1;radius<=16;radius++)
                for(int turn=0;turn<16;turn++)
                {
                    var side=Quaternion.AngleAxis(turn*22.5f,up)*towardShip;
                    RaycastHit hit;
                    if(!TerrainHit(mark+side*radius+up*2,-up,20,out hit)) continue;
                    var localUp=UpAt(hit.point,up);
                    Vector3 padNormal;
                    if(Vector3.Distance(hit.point,previous)<clearance || Vector3.Dot(hit.point-mark,up)>1.5f ||
                       Vector3.Dot(hit.normal,localUp)<.83f || !FitsGear(hit.point,localUp,out padNormal)) continue;
                    landingOffsetLocal=flightMark.InverseTransformPoint(hit.point)-markLocal;
                    landingNormalLocal=flightMark.InverseTransformDirection(padNormal);
                    return true;
                }
            return false;
        }

        internal void SelectedReading(out float remaining,out float speed,out float initial,out int result,out bool running)
        {
            remaining=markRange;speed=pointSpeed;initial=pointStart;
            running=active && selectedFlight;
            result=pointResult==0 && !running && phase!=Landed ? 6 : pointResult;
        }
        internal void CancelSelected()
        {
            if(active && selectedFlight) Stop(Cancelled);
            selectedFlight=false;
        }

        private float HullClearance(Vector3 pos,Vector3 direction,float lookAhead)
        {
            float closest=lookAhead;
            int n=Physics.SphereCastNonAlloc(pos,3.3f,direction,contacts,lookAhead,OWLayerMask.physicalMask,QueryTriggerInteraction.Ignore);
            for(int i=0;i<n;i++)
            {
                var h=contacts[i];
                if(h.distance<.05f || h.collider.transform.IsChildOf(hull) || h.collider.transform.IsChildOf(Locator.GetPlayerTransform())) continue;
                closest=Mathf.Min(closest,h.distance);
            }
            return closest;
        }

        private Vector3 ClearFlightPath(Vector3 pos,Vector3 desired,Vector3 velocity,Vector3 up,float budget,float flat)
        {
            if(descending || flat<7f) return desired;
            var forward=Vector3.ProjectOnPlane(desired,up).normalized;
            if(forward.sqrMagnitude<.3f) return desired;
            var closing=Mathf.Max(0,Vector3.Dot(velocity,forward));
            float lookAhead=Mathf.Min(flat,Mathf.Clamp(5f+closing*.4f+closing*closing/(2f*budget),8f,85f));
            float clear=HullClearance(pos,forward,lookAhead);
            if(clear<lookAhead-.05f)
            {
                var side=Vector3.Cross(up,forward);
                var escape=up;
                if(HullClearance(pos,up,10f)<6f)
                    escape=HullClearance(pos,side,12f)>HullClearance(pos,-side,12f)?side:-side;
                avoidanceLocal=reference.transform.InverseTransformDirection(escape);avoidUntil=flightTime+.65f;
                float maxClosing=Mathf.Sqrt(2f*budget*Mathf.Max(0,clear-4.5f))*.6f;
                desired-=forward*Mathf.Max(0,Vector3.Dot(desired,forward)-maxClosing);
            }
            if(flightTime<avoidUntil)
            {
                var escape=reference.transform.TransformDirection(avoidanceLocal);
                desired+=escape*Mathf.Max(0,5.5f-Vector3.Dot(desired,escape));
            }
            return desired;
        }

        private void FlyToSelection()
        {
            if(flightMark==null || reference==null) {pointResult=2;Stop(Observe);return;}
            float dt=Time.fixedDeltaTime;flightTime+=dt;
            var pos=ship.GetWorldCenterOfMass();
            markRange=Vector3.Distance(pos,flightMark.TransformPoint(markLocal));
            var aim=flightMark.TransformPoint(markLocal+landingOffsetLocal);
            var normal=flightMark.TransformDirection(normalLocal);
            var up=UpAt(pos,normal);
            var north=Vector3.ProjectOnPlane(flightMark.TransformDirection(northLocal),up).normalized;
            if(north.sqrMagnitude<.01f) north=Vector3.ProjectOnPlane(hull.right,up).normalized;
            var velocity=ship.GetVelocity()-reference.GetPointVelocity(pos);
            pointSpeed=velocity.magnitude;
            float flat=Vector3.ProjectOnPlane(pos-aim,up).magnitude;
            float altitudeNow=Vector3.Dot(pos-aim,up);
            if(landingRequested && !takingOff && !gear.IsLanded() && Vector3.Distance(pos,aim)<150f)
                LandingView(true);
            if(liftingClear && altitudeNow>6f) liftingClear=false;
            if(takingOff)
            {
                if(gear.IsLanded() && flightTime<4f)
                {translation=Vector3.up;rotation=Vector3.zero;return;}
                if(gear.IsLanded()) {pointResult=4;Stop(Observe);return;}
                takingOff=false;
            }
            if(landingRequested && padFits && !liftingClear && flat<1.5f && angleError<9f &&
                Vector3.ProjectOnPlane(velocity,up).magnitude<2.2f) descending=true;
            if(flat>2.3f) descending=false;
            Vector3 standOff=(landingRequested && padFits) || Vector3.Dot(normal,up)>.55f ? up : (normal+up*.45f).normalized;
            Vector3 destination=aim+standOff*(descending?-2f:15f);
            var delta=destination-pos;
            pointRange=delta.magnitude;
            var tangent=Vector3.ProjectOnPlane(delta,up);
            float dy=Vector3.Dot(delta,up);
            float available=thruster.GetMaxTranslationalThrust();
            if(flightRules!=null) available=Mathf.Min(available,flightRules.GetThrustLimit());
            float budget=Mathf.Max(1f,available*.4f);
            var desired=Vector3.ClampMagnitude(tangent*.88f,Mathf.Min(35f,Mathf.Sqrt(2f*budget*tangent.magnitude)*.78f));
            if(liftingClear) desired=Vector3.zero;
            float approachLimit=Mathf.Sqrt(2f*budget*Mathf.Abs(dy));
            var vertical=descending ? -ApproachGeometry.LandingSink(altitudeNow) :
                Mathf.Clamp(dy*.85f,-Mathf.Min(18f,approachLimit*.76f),Mathf.Min(26f,approachLimit));
            desired+=up*vertical;
            float requestedSpeed=desired.magnitude;
            desired=PlannedApproach(pos,delta,velocity,desired,up,budget);
            desired=ClearFlightPath(pos,desired,velocity,up,budget,flat);
            // A ship held against rock can request thrust indefinitely without moving.
            // Measure speed in the target body's frame, including its rotation.
            if(landingRequested && !descending && !liftingClear && !gear.IsLanded() && pointRange>5f)
            {
                if(flightTime<escapeUntil)
                {
                    var side=reference.transform.TransformDirection(escapeLocal);
                    desired=HullClearance(pos,side,5f)>=3f ? side*4f : Vector3.zero;
                }
                else
                {
                    if(FlightRules.StalledApproach(pointSpeed,requestedSpeed,dt,ref stalledTime))
                    {
                        var right=Vector3.Cross(up,delta).normalized;
                        if(right.sqrMagnitude<.5f) right=Vector3.ProjectOnPlane(hull.right,up).normalized;
                        float leftRoom=HullClearance(pos,-right,12f), rightRoom=HullClearance(pos,right,12f);
                        if(triedEscape || Mathf.Max(leftRoom,rightRoom)<5f)
                        {
                            pointResult=19;Stop(Observe);BeginAltitudeHold();return;
                        }
                        var side=rightRoom>=leftRoom ? right : -right;
                        escapeLocal=reference.transform.InverseTransformDirection(side);
                        triedEscape=true;escapeUntil=flightTime+1.5f;stalledTime=0f;
                        desired=side*4f;
                    }
                }
            }
            else stalledTime=0f;
            var gravity=forces.GetForceAcceleration()-reference.GetPointAcceleration(pos)-2f*Vector3.Cross(reference.GetAngularVelocity(),velocity);
            // Stock input is scaled by the local ruleset. Use that available thrust
            // for braking too, and trim sustained drift near the selected patch.
            var error=desired-velocity;
            if(pointRange<22f && error.magnitude<9f)
                velocityTrim=Vector3.ClampMagnitude(velocityTrim+error*(.75f*dt),available*.32f);
            else velocityTrim=Vector3.MoveTowards(velocityTrim,Vector3.zero,dt*3f);
            var attitudeUp=descending ? flightMark.TransformDirection(landingNormalLocal) : up;
            ApplyFlightAxes(error*2.2f-gravity+velocityTrim,
                Quaternion.LookRotation(Vector3.ProjectOnPlane(north,attitudeUp),attitudeUp),available);
            if(descending && gear.GetContactCount()>0 && altitudeNow<4f)
            {
                // Let the legs settle independently on a sloping patch.
                translation=rotation=Vector3.zero;velocityTrim=Vector3.zero;
            }
            if(gear.IsLanded() && !liftingClear)
            {
                if(landingRequested && padFits && flat<5f)
                {
                    translation=rotation=Vector3.zero;
                    if(pointSpeed<2.2f)
                    {
                        if(landingOffsetLocal.sqrMagnitude>.01f) pointResult=12;
                        pointRange=flat;
                        if(LandingView(false)) Stop(Landed);
                        return;
                    }
                }
                else {pointResult=9;Stop(Observe);}
                if(!active || flightTime<18f) return;
            }
            // A rock between the feet can support the hull while the game still
            // reports an incomplete landing. Lift clear before moving sideways.
            if(descending && altitudeNow<6f && pointSpeed<.30f && !gear.IsLanded())
                unsettledTime+=dt;
            else unsettledTime=0f;
            if(unsettledTime>2.3f && !movedLandingSite)
            {
                var original=flightMark.TransformPoint(markLocal);
                padFits=FindAdjacentPad(original,UpAt(original,normal),aim,5f);
                if(!padFits) landingOffsetLocal=Vector3.zero;
                movedLandingSite=liftingClear=true;
                descending=false;unsettledTime=0f;velocityTrim=Vector3.zero;
                return;
            }
            if(unsettledTime>2.5f && movedLandingSite)
            {
                // The second support is still incomplete. Return to a hover
                // beside the same mark and let the pilot pick a different site.
                padFits=descending=false;liftingClear=true;landingOffsetLocal=Vector3.zero;
                velocityTrim=Vector3.zero;return;
            }
            if(!descending && pointRange<.95f && pointSpeed<.72f && angleError<8f) steadyTime+=dt; else steadyTime=0;
            if(steadyTime>.32f && (!landingRequested || !padFits))
            {
                if(landingRequested) pointResult=8;
                Stop(Landed);
                if(landingRequested && !gear.IsLanded()) BeginAltitudeHold();
            }
            else if(flightTime>((movedLandingSite || (landingRequested && pointRange<12f))?36f:20f))
            {
                bool unsettled=landingRequested && !gear.IsLanded() && pointSpeed<.85f &&
                    (movedLandingSite || Vector3.Distance(pos,aim)<22f);
                pointResult=unsettled?13:5;
                Stop(Observe);
                if(landingRequested && !gear.IsLanded()) BeginAltitudeHold();
            }
        }
    }
}
