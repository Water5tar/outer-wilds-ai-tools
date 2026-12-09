using System.Collections.Generic;
using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed partial class PointNavigation
    {
        private sealed class LocalField
        {
            internal ForceVolume volume;
            internal Shape shape;
            internal Collider trigger;
        }
        private readonly List<LocalField> nearbyFields=new List<LocalField>();
        private readonly HashSet<ForceVolume> sampledFields=new HashSet<ForceVolume>();
        private OWRigidbody fieldPlayer;
        private GravityVolume planetField;

        private static bool SurfaceField(ForceVolume v)
        {
            return v!=null && (v is DirectionalForceVolume || v is CylindricalForceVolume || v.GetPlayGravityCrystalAudio());
        }

        private void CollectFields(RaycastHit hit)
        {
            nearbyFields.Clear();
            fieldPlayer=Locator.GetPlayerBody();
            if(fieldPlayer==null) return;
            var start=fieldPlayer.GetWorldCenterOfMass();
            // Some volumes use Unity triggers and others use the game's Shape
            // system. Collect geometry once for this selection, including bends.
            foreach(var collider in Physics.OverlapCapsule(start,hit.point,Range,OWLayerMask.effectVolumeMask,QueryTriggerInteraction.Collide))
            {
                if(!collider.isTrigger) continue;
                var volume=collider.GetComponentInParent<ForceVolume>();
                if(SurfaceField(volume)) nearbyFields.Add(new LocalField{volume=volume,trigger=collider});
            }
            var body=hit.collider.GetComponentInParent<OWRigidbody>();
            planetField=body==null?null:body.GetAttachedGravityVolume();
            if(body==null) return;
            foreach(var volume in body.GetComponentsInChildren<ForceVolume>())
            {
                if(!SurfaceField(volume)) continue;
                var trigger=volume.GetOWTriggerVolume();
                var shape=trigger==null?null:trigger.GetShape();
                var owCollider=trigger==null?null:trigger.GetOWCollider();
                var physical=owCollider==null?null:owCollider.GetCollider();
                if(physical!=null && physical.isTrigger)
                    nearbyFields.Add(new LocalField{volume=volume,trigger=physical});
                if(shape==null) continue;
                var bounds=shape.CalcWorldBounds();
                var segment=hit.point-start;
                var along=Mathf.Clamp01(Vector3.Dot(bounds.center-start,segment)/Mathf.Max(.01f,segment.sqrMagnitude));
                if(Vector3.Distance(bounds.center,start+along*segment)<=Range+bounds.radius)
                    nearbyFields.Add(new LocalField{volume=volume,shape=shape});
            }
        }

        private bool FieldUp(Vector3 point,out Vector3 localUp)
        {
            int priority=int.MinValue;
            sampledFields.Clear();
            Vector3 acceleration=Vector3.zero;
            foreach(var field in nearbyFields)
            {
                var volume=field.volume;
                if(volume==null || !volume.isActiveAndEnabled || !volume.IsVolumeActive() ||
                    !volume.GetAffectsAlignment(fieldPlayer) || volume.GetAlignmentPriority()<priority) continue;
                if(field.shape!=null)
                {
                    if(!field.shape.active || !field.shape.PointInside(point)) continue;
                }
                else if(field.trigger==null || !field.trigger.enabled || !field.trigger.bounds.Contains(point) ||
                        (field.trigger.ClosestPoint(point)-point).sqrMagnitude>.0001f) continue;
                if(!sampledFields.Add(volume)) continue;
                var force=volume.CalculateForceAccelerationAtPoint(point);
                if(force.sqrMagnitude<.01f) continue;
                if(volume.GetAlignmentPriority()>priority) acceleration=Vector3.zero;
                priority=volume.GetAlignmentPriority();
                acceleration+=force;
            }
            localUp=-acceleration.normalized;
            return localUp.sqrMagnitude>.5f;
        }

        private Vector3 OrdinaryUp(Vector3 point,Vector3 fallback)
        {
            if(planetField==null) return fallback;
            var force=planetField.CalculateForceAccelerationAtPoint(point);
            return force.sqrMagnitude>.01f ? -force.normalized : fallback;
        }

        private bool SurfaceUp(RaycastHit hit,out Vector3 localUp)
        {
            // The game tests the character's detector, above the soles. A crystal
            // can hold the whole character while its field stops short of the mesh.
            return FieldUp(hit.point+hit.normal*.28f,out localUp) ||
                FieldUp(hit.point+hit.normal*Mathf.Clamp(floorOffset,.75f,1.2f),out localUp);
        }

        private int dodgeSide;
        private float blockedSince=-1;
        private readonly RaycastHit[] flightHits=new RaycastHit[32];

        private float Headroom(Vector3 center)
        {
            float r=Mathf.Max(.12f,radius*.82f);
            var crown=center+up*(height-floorOffset-r-.05f);
            var count=Physics.OverlapSphereNonAlloc(crown,r,overlaps,mask,QueryTriggerInteraction.Ignore);
            if(count==overlaps.Length) return 0;
            for(int i=0;i<count;i++) if(!Own(overlaps[i])) return 0;
            count=Physics.SphereCastNonAlloc(crown,r,up,flightHits,18f,mask,QueryTriggerInteraction.Ignore);
            float room=count==flightHits.Length?0f:18f;
            for(int i=0;i<count;i++) if(!Own(flightHits[i].collider)) room=Mathf.Min(room,flightHits[i].distance);
            return Mathf.Max(0,room-.05f);
        }

        private float FlightRoom(Vector3 center,Vector3 delta)
        {
            return Mathf.Min(Headroom(center),Headroom(center+delta*.5f));
        }

        private float PackLane(Vector3 center,Vector3 direction,float distance,Vector3 goal)
        {
            Vector3 a,b;
            float r=radius*.90f;
            WalkingGround.BodyEnds(center-up*floorOffset,up,r,height,out a,out b);
            int count=Physics.CapsuleCastNonAlloc(a,b,r,direction,flightHits,distance,mask,QueryTriggerInteraction.Ignore);
            float free=count==flightHits.Length?0f:distance;
            for(int i=0;i<count;i++)
            {
                var h=flightHits[i];
                if(Own(h.collider)) continue;
                if(h.distance>.001f && Vector3.Dot(direction,h.normal)>-.09f) continue;
                if(approachLanding && Vector3.Dot(h.normal,up)>.59f &&
                   Vector3.Distance(h.point,goal-up*floorOffset)<1.25f) continue;
                free=Mathf.Min(free,h.distance);
            }
            return free;
        }

        private Vector3 ClearPackPath(Vector3 center,Vector3 desired,Vector3 velocity,float thrust,Vector3 goal,float now)
        {
            // Keep braking in the target's reference frame until the suit is slow
            // enough to release. A shorter probe as speed falls is not a new exit.
            if(blockedSince>=0) return Vector3.zero;
            var direction=desired.normalized;
            if(direction.sqrMagnitude<.1f) return desired;
            float look=Mathf.Min((goal-center).magnitude,Mathf.Clamp(.85f+velocity.sqrMagnitude/Mathf.Max(2f,thrust)+velocity.magnitude*.18f,1.65f,7f));
            if(PackLane(center,direction,look,goal)>=look-.03f)
            {dodgeSide=0;blockedSince=-1;return desired;}
            var forward=Vector3.ProjectOnPlane(direction,up).normalized;
            if(forward.sqrMagnitude<.1f) forward=Vector3.ProjectOnPlane(player.transform.forward,up).normalized;
            var right=Vector3.Cross(up,forward);
            float best=0;Vector3 dodge=Vector3.zero;int sign=0;
            foreach(var side in SideSigns)
            {
                var heading=(right*side+forward*.27f).normalized;
                float free=PackLane(center,heading,Mathf.Max(1.5f,look),goal);
                if(free<1.25f) continue;
                var ahead=center+heading*Mathf.Min(1.4f,free-.2f);
                float onward=PackLane(ahead,forward,1.8f,goal);
                float score=ApproachGeometry.SideScore(free,onward,dodgeSide==side);
                if(score>best) {best=score;sign=side;dodge=heading*Mathf.Min(2.8f,free);}
            }
            if(sign!=0) {dodgeSide=sign;blockedSince=-1;return dodge;}
            if(Headroom(center)>1.5f && PackLane(center,up,1.4f,goal)>1.35f &&
                PackLane(center+up*1.4f,forward,1.2f,goal)>1.15f)
            {blockedSince=-1;return up*1.65f;}
            if(blockedSince<0) blockedSince=now;
            return Vector3.zero;
        }
        private static readonly int[] SideSigns={-1,1};

        private sealed class Footstep
        {
            internal Vector3 foot;
            internal Vector3 normal;
            internal Footstep parent;
            internal float cost,rank;
            internal bool hop;
            internal Vector3Int cell;
        }
        private readonly List<Footstep> climbSteps=new List<Footstep>();
        private int climbIndex;
        private bool climbChecked;

        private bool ClimbFloor(Vector3 near,Vector3 nodeUp,float above,float below,out Vector3 floor,out Vector3 endUp)
        {
            RaycastHit hit;
            floor=Vector3.zero;endUp=nodeUp;
            if(!RayHit(near+nodeUp*above,-nodeUp,above+below,groundMask,QueryTriggerInteraction.Ignore,out hit)) return false;
            if(!SurfaceUp(hit,out endUp)) endUp=OrdinaryUp(hit.point,nodeUp);
            floor=hit.point;
            return Vector3.Dot(hit.normal,endUp)>.59f && ClearFeet(floor,endUp);
        }

        private bool ClimbEdge(Footstep at,Vector3 offset,bool jump,out Vector3 end,out Vector3 endUp)
        {
            var from=at.foot;var nodeUp=at.normal;
            if(!jump && nearbyFields.Count>0)
            {
                // A corner has a second floor facing the player's chest. Climb onto
                // it only if its own field holds the player against that surface.
                RaycastHit bend;
                var chest=from+nodeUp*(floorOffset+.32f);
                if(RayHit(chest,offset.normalized,offset.magnitude+.25f,groundMask,QueryTriggerInteraction.Ignore,out bend) &&
                    SurfaceUp(bend,out endUp) && Vector3.Dot(endUp,nodeUp)<.83f &&
                    Vector3.Dot(bend.normal,endUp)>.59f && ClearFeet(bend.point,endUp) &&
                    WalkingGround.BodyClear(player.transform,from,nodeUp,
                        Vector3.ClampMagnitude(offset,Mathf.Max(0,bend.distance-radius-.12f)),radius,height,mask))
                {end=bend.point;return true;}
            }
            float lift=jump?3.1f:1.05f;
            Vector3 probeUp;
            if(!FieldUp(from+offset+nodeUp*.4f,out probeUp)) probeUp=OrdinaryUp(from+offset,nodeUp);
            if(!ClimbFloor(from+offset,probeUp,lift,jump?1.65f:1.05f,out end,out endUp)) return false;
            float rise=Vector3.Dot(end-from,nodeUp);
            if(!jump)
            {
                Vector3 mid,midUp;
                return Mathf.Abs(rise)<offset.magnitude*.8f && ClimbFloor(from+offset*.5f,nodeUp,.9f,.9f,out mid,out midUp)
                    && WalkingGround.BodyClear(player.transform,from,nodeUp,mid-from,radius,height,mask)
                    && WalkingGround.BodyClear(player.transform,mid,midUp,end-mid,radius,height,mask);
            }
            Vector3 unused;
            if(rise>2.8f || rise< -1.55f || FieldUp(from+nodeUp*.4f,out unused) || FieldUp(end+endUp*.4f,out unused)) return false;
            var crest=from+nodeUp*(Mathf.Max(0,rise)+.85f);
            return WalkingGround.BodyClear(player.transform,from,nodeUp,crest-from,radius,height,mask)
                && WalkingGround.BodyClear(player.transform,crest,nodeUp,offset,radius,height,mask)
                && WalkingGround.BodyClear(player.transform,crest+offset,nodeUp,end-crest-offset,radius,height,mask);
        }

        private bool PlanClimb(Vector3 start,Vector3 goal,bool canJump,bool shortJumpOnly=false)
        {
            const float cellSize=1.25f;
            const int extent=19;
            var forward=Vector3.ProjectOnPlane(goal-start,up).normalized;
            if(forward.sqrMagnitude<.1f) forward=player.transform.forward;
            var right=Vector3.Cross(up,forward).normalized;
            var first=new Footstep{foot=start,normal=up};
            var open=new List<Footstep>{first};
            var best=new Dictionary<Vector3Int,float>{{Vector3Int.zero,0}};
            Footstep last=null;
            for(int count=0;open.Count>0 && count<1100;count++)
            {
                int pick=0;
                for(int i=1;i<open.Count;i++) if(open[i].rank<open[pick].rank) pick=i;
                var at=open[pick];open.RemoveAt(pick);
                if(at.cost>best[at.cell]) continue;
                if(Vector3.ProjectOnPlane(at.foot-goal,at.normal).magnitude<1.35f &&
                    Mathf.Abs(Vector3.Dot(at.foot-goal,at.normal))<.8f &&
                    Vector3.Dot(at.normal,selectedFrame.TransformDirection(goalUpLocal))>.6f &&
                    WalkingGround.BodyClear(player.transform,at.foot,at.normal,goal-at.foot,radius,height,mask))
                {last=at;break;}
                Vector3 along,across;
                ApproachGeometry.SurfaceAxes(forward,right,at.normal,out along,out across);
                for(int x=-1;x<=1;x++) for(int z=-1;z<=1;z++)
                {
                    if(x==0 && z==0) continue;
                    var stride=(across*x+along*z)*cellSize;
                    for(int length=1;length<=(canJump?2:1);length++)
                    {
                        Vector3 foot=Vector3.zero,normal=at.normal;
                        bool hop=length>1 || !ClimbEdge(at,stride,false,out foot,out normal);
                        if(hop && (!canJump || !ClimbEdge(at,stride*length,true,out foot,out normal))) continue;
                        if(hop && shortJumpOnly && !ApproachGeometry.ShortHopFits(stride.magnitude*length,Vector3.Dot(foot-at.foot,at.normal))) continue;
                        var delta=foot-start;
                        var key=new Vector3Int(Mathf.RoundToInt(Vector3.Dot(delta,right)/cellSize),
                            Mathf.RoundToInt(Vector3.Dot(delta,up)/cellSize),Mathf.RoundToInt(Vector3.Dot(delta,forward)/cellSize));
                        if(Mathf.Abs(key.x)>extent || Mathf.Abs(key.y)>extent || Mathf.Abs(key.z)>extent) continue;
                        float cost=at.cost+Vector3.Distance(at.foot,foot)+(hop?2.5f:0f),known;
                        if(best.TryGetValue(key,out known) && cost>=known-.02f) continue;
                        best[key]=cost;
                        open.Add(new Footstep{foot=foot,normal=normal,cell=key,parent=at,hop=hop,cost=cost,rank=cost+Vector3.Distance(foot,goal)*1.2f});
                    }
                }
            }
            if(last==null) return false;
            for(var node=last;node!=first;node=node.parent) climbSteps.Add(node);
            climbSteps.Reverse();
            climbSteps.Add(new Footstep{foot=goal,normal=selectedFrame.TransformDirection(goalUpLocal)});
            foreach(var step in climbSteps)
            {
                step.foot=selectedBody.transform.InverseTransformPoint(step.foot);
                step.normal=selectedBody.transform.InverseTransformDirection(step.normal);
            }
            return true;
        }

        private bool NextClimb(Vector3 center,bool grounded,out Vector3 dest,out bool hop)
        {
            while(climbIndex<climbSteps.Count)
            {
                var step=climbSteps[climbIndex];
                var normal=selectedBody.transform.TransformDirection(step.normal);
                dest=selectedBody.transform.TransformPoint(step.foot)+normal*floorOffset;
                if(Vector3.Dot(normal,up)<.8f)
                    dest=selectedBody.transform.TransformPoint(step.foot)-normal*.18f+up*floorOffset;
                var d=dest-center;hop=step.hop;
                if(Vector3.Dot(normal,up)<.8f || Vector3.ProjectOnPlane(d,up).magnitude>.55f || Mathf.Abs(Vector3.Dot(d,up))>.82f || (hop && !grounded))
                    return true;
                climbIndex++;lastAdvance=Time.time;
            }
            dest=Vector3.zero;hop=false;return false;
        }
    }
}
