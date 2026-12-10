using System;
using UnityEngine;

// Deterministic geometry for the production route search and flight controller.
// These objects exist only in the separate test executable.
namespace LocalOuterWildsControl
{
    class Transform
    {
        public Vector3 forward=Vector3.forward;
        public Vector3 TransformDirection(Vector3 v){return v;}
        public Vector3 InverseTransformDirection(Vector3 v){return v;}
        public Vector3 TransformPoint(Vector3 v){return v;}
        public Vector3 InverseTransformPoint(Vector3 v){return v;}
    }
    class OWRigidbody
    {
        public Transform transform=new Transform();
        public ForceVolume[] volumes=new ForceVolume[0];
        public Vector3 GetWorldCenterOfMass(){return Vector3.up;}
        public GravityVolume gravity;
        public GravityVolume GetAttachedGravityVolume(){return gravity;}
        public T[] GetComponentsInChildren<T>(){return (T[])(object)volumes;}
    }
    struct Bounds
    {
        public Vector3 center,extents;
        public Bounds(Vector3 at,Vector3 size){center=at;extents=size*.5f;}
        public bool Contains(Vector3 p)
        {
            p-=center;
            return Mathf.Abs(p.x)<=extents.x && Mathf.Abs(p.y)<=extents.y && Mathf.Abs(p.z)<=extents.z;
        }
    }
    class GravityVolume
    {
        public Vector3 CalculateForceAccelerationAtPoint(Vector3 point){return Vector3.down*10f;}
    }
    class Shape
    {
        internal Bounds box;
        public bool active=true;
        public bool PointInside(Vector3 p){return box.Contains(p);}
        public SphereBounds CalcWorldBounds(){return new SphereBounds{center=box.center,radius=box.extents.magnitude};}
    }
    struct SphereBounds { public Vector3 center;public float radius; }
    class OWCollider {public Collider collider;public Collider GetCollider(){return collider;}}
    class Trigger
    {
        internal Shape shape;
        internal OWCollider wrapped;
        public Shape GetShape(){return shape;}
        public OWCollider GetOWCollider(){return wrapped;}
    }
    class ForceVolume
    {
        public bool isActiveAndEnabled=true;
        public Vector3 force;
        public int priority;
        public Trigger trigger=new Trigger();
        public bool IsVolumeActive(){return true;}
        public bool GetAffectsAlignment(OWRigidbody body){return true;}
        public int GetAlignmentPriority(){return priority;}
        public bool GetPlayGravityCrystalAudio(){return false;}
        public Vector3 CalculateForceAccelerationAtPoint(Vector3 p){return force;}
        public Trigger GetOWTriggerVolume(){return trigger;}
    }
    class DirectionalForceVolume:ForceVolume {}
    class CylindricalForceVolume:ForceVolume {}
    class Collider
    {
        internal OWRigidbody body;
        internal ForceVolume volume;
        public bool isTrigger,enabled=true;
        public Bounds bounds;
        public Vector3 ClosestPoint(Vector3 p){return p;}
        public T GetComponentInParent<T>() where T:class {return typeof(T)==typeof(ForceVolume)?volume as T:body as T;}
    }
    struct RaycastHit {public Collider collider;public Vector3 point,normal;public float distance;}
    enum QueryTriggerInteraction {Ignore,Collide}
    static class Locator { public static OWRigidbody GetPlayerBody(){return Physics.body;} }
    static class OWLayerMask { public const int effectVolumeMask=8; }
    static class Time { public static float time=1; }
    static class Physics
    {
        internal static readonly OWRigidbody body=new OWRigidbody();
        internal static readonly Collider wall=new Collider{body=body};
        internal static Collider[] triggers=new Collider[0];
        internal static bool sealLeft,sealRight,roof,crystal;
        public static Collider[] OverlapCapsule(Vector3 a,Vector3 b,float r,int m,QueryTriggerInteraction q)
        {if(q!=QueryTriggerInteraction.Collide) throw new Exception("trigger missing");return triggers;}
        public static int OverlapSphereNonAlloc(Vector3 p,float r,Collider[] result,int m,QueryTriggerInteraction q){return 0;}
        public static int SphereCastNonAlloc(Vector3 p,float r,Vector3 dir,RaycastHit[] hits,float len,int mask,QueryTriggerInteraction q)
        {
            if(!roof || p.z<1) return 0;
            hits[0]=new RaycastHit{collider=wall,distance=.85f,normal=Vector3.down};return 1;
        }
        public static int CapsuleCastNonAlloc(Vector3 a,Vector3 b,float r,Vector3 dir,RaycastHit[] hits,float len,int mask,QueryTriggerInteraction q)
        {
            bool blocked=(dir.z>.7f && Mathf.Abs(a.x)<.8f && a.y<1.9f) ||
                (dir.y>.7f && roof) || (dir.x<-.5f && sealLeft) || (dir.x>.5f && sealRight);
            if(!blocked) return 0;
            hits[0]=new RaycastHit{collider=wall,distance=.3f,normal=-dir};return 1;
        }
    }
    static class WalkingGround
    {
        public static void BodyEnds(Vector3 foot,Vector3 up,float r,float h,out Vector3 a,out Vector3 b)
        {a=foot+up*(r+.21f);b=foot+up*(h-r);}
        public static bool BodyClear(Transform actor,Vector3 from,Vector3 up,Vector3 delta,float r,float h,int mask)
        {
            if(Physics.crystal) return true;
            for(int i=0;i<=8;i++)
            {
                var p=from+delta*i/8f;
                if(Mathf.Abs(p.x)<.95f && p.z>2 && p.z<4) return false;
            }
            return true;
        }
    }
    internal sealed partial class PointNavigation
    {
        Vector3 up=Vector3.up,goalUpLocal=Vector3.up;
        OWRigidbody player=Physics.body,selectedBody=Physics.body;
        Transform selectedFrame=new Transform();
        bool approachLanding=true;
        int mask=1,groundMask=1;
        const float Range=24;
        float floorOffset=.9f,height=1.8f,radius=.35f,lastAdvance;
        Collider[] overlaps=new Collider[24];
        bool Own(Collider c){return c==null;}
        bool ClearFeet(Vector3 foot,Vector3 normal){return true;}
        bool RayHit(Vector3 origin,Vector3 dir,float length,int layers,QueryTriggerInteraction q,out RaycastHit hit)
        {
            hit=new RaycastHit();float best=length+.001f;
            foreach(var normal in Physics.crystal?new[]{Vector3.up,Vector3.back,Vector3.down}:new[]{Vector3.up})
            {
                var at=normal==Vector3.back?Vector3.forward*4:normal==Vector3.down?Vector3.up*5:Vector3.zero;
                if(!Physics.crystal) at.y=Mathf.Floor(Mathf.Max(0,origin.z)/1.25f)*.40f;
                float denom=Vector3.Dot(normal,dir);
                if(denom>=-.01f) continue;
                float d=Vector3.Dot(at-origin,normal)/denom;
                var p=origin+d*dir;
                if(d<0 || d>=best || Mathf.Abs(p.x)>(Physics.crystal?.85f:4f) || p.z< -2 ||
                    (Physics.crystal && (p.z>4.01f || p.y<-.01f || p.y>5.01f))) continue;
                best=d;hit=new RaycastHit{collider=Physics.wall,point=p,normal=normal,distance=d};
            }
            return hit.collider!=null;
        }
        static void Check(bool value,string why){if(!value) throw new Exception(why);}
        static void WalkPastPost(float side)
        {
            var from=Vector3.zero;
            var goal=Vector3.forward*9f;
            var path=new[]{new Vector3(0,0,2.5f),new Vector3(side,0,3.3f),
                           new Vector3(side,0,4.7f),new Vector3(0,0,6.3f),goal};
            foreach(var point in path)
                Check(ApproachGeometry.LocalWaypoint(from,goal,point,Vector3.up),"post fits in local route");
            var pos=from;
            float yaw=0f,sideTime=0f,straightTime=0f,peak=0f;
            var velocity=Vector3.zero;
            int next=0;
            const float dt=1f/60f;
            for(int i=0;i<900 && next<path.Length;i++)
            {
                var travel=path[next]-pos;
                if(travel.magnitude<.13f){next++;continue;}
                var bearing=goal-pos;
                var f=new Vector3(Mathf.Sin(yaw*Mathf.Deg2Rad),0,Mathf.Cos(yaw*Mathf.Deg2Rad));
                var right=Vector3.Cross(Vector3.up,f);
                float error=Vector3.SignedAngle(f,bearing,Vector3.up);
                float course=Vector3.SignedAngle(f,travel,Vector3.up);
                float speed=ApproachGeometry.PassSpeed(4f,travel,bearing,Vector3.up);
                var axes=ApproachGeometry.GroundAxes(Vector3.Dot(right,travel.normalized),Vector3.Dot(f,travel.normalized),
                                                     course,error,speed/5.6f,true);
                yaw+=Mathf.Clamp(error*4.8f+ApproachGeometry.BearingRate(bearing,velocity,Vector3.up),-50f,50f)*dt;
                velocity=(right*axes.x+f*axes.y)*5.6f;
                pos+=velocity*dt;
                if(axes.x*side>.12f) sideTime+=dt;
                if(next==path.Length-1 && Mathf.Abs(axes.x)<.08f && axes.y>.5f) straightTime+=dt;
                if(bearing.magnitude>1f) peak=Mathf.Max(peak,Mathf.Abs(error));
                Check(!(Mathf.Abs(pos.x)<.62f && pos.z>3.45f && pos.z<4.55f),"capsule intersects small post");
            }
            Check((pos-goal).magnitude<.16f && sideTime>.12f && straightTime>.2f && peak<5f,"look, sidestep and resume W");
        }
        public static void Main(string[] args)
        {
            var nav=new PointNavigation();
            if(args[0]=="footing")
            {
                Check(ApproachGeometry.ExactFooting(true,false,false),"ordinary floor");
                Check(!ApproachGeometry.ExactFooting(false,false,false),"blocked stance");
                Check(!ApproachGeometry.ExactFooting(true,true,false),"inspect object");
            }
            else if(args[0]=="stop")
            {
                Check(!ApproachGeometry.Stopped(3.04f,false) && !ApproachGeometry.Stopped(2.99f,false),"no early finish");
                Check(ApproachGeometry.Stopped(.69f,false) && ApproachGeometry.Stopped(2.99f,true),"ground and pack finish");
                Check(ApproachGeometry.WalkSpeed(2f)>5.5f && ApproachGeometry.WalkSpeed(.7f)<4f,"approach braking");
            }
            else if(args[0]=="post-left" || args[0]=="post-right") WalkPastPost(args[0]=="post-right"?1:-1);
            else if(args[0]=="corner")
            {
                Check(!ApproachGeometry.LocalWaypoint(Vector3.zero,Vector3.forward*9,new Vector3(4,0,1),Vector3.up),"wide corridor");
                Check(!ApproachGeometry.LocalWaypoint(Vector3.zero,Vector3.forward*9,Vector3.back*2,Vector3.up),"reverse around wall");
                Check(ApproachGeometry.GroundAxes(1,0,90,90,1,true)==Vector2.zero,"turn before trying to strafe");
                Check(ApproachGeometry.GroundAxes(1,0,90,0,1,false)==Vector2.zero,"turn at corridor corner");
                Check(ApproachGeometry.ShortHopFits(1.6f,.4f) && !ApproachGeometry.ShortHopFits(2,.3f)
                    && !ApproachGeometry.ShortHopFits(1,1),"short unassisted hop");
            }
            else if(args[0]=="heading")
            {
                Check(ApproachGeometry.HeadingThrottle(90)==0 && ApproachGeometry.HeadingThrottle(-60)==0,"align before walking");
                Check(ApproachGeometry.HeadingThrottle(25)<.6f && ApproachGeometry.HeadingThrottle(4)==1,"blend forward");
            }
            else if(args[0]=="camera")
            {
                Check(ApproachGeometry.AlreadyAligned(0,0,.5f),"already level");
                Check(!ApproachGeometry.AlreadyAligned(0,0,79),"wake looking up");
                Check(!ApproachGeometry.AlreadyAligned(12,0,0),"requested yaw");
                Check(ApproachGeometry.WalkingTurnLimit(8)==50,"small turn");
                Check(ApproachGeometry.WalkingTurnLimit(-170)==132,"large turn");
                Check(!ApproachGeometry.FocusElevationAllowed(79,80),"sky beyond target");
                Check(ApproachGeometry.FocusElevationAllowed(-16,22),"visible detail");
                Check(ApproachGeometry.FocusElevationAllowed(-62,68),"read selected note at feet");
                Check(!ApproachGeometry.LandingViewMatches(true,false),"press binding to enter");
                Check(ApproachGeometry.LandingViewMatches(true,true),"no duplicate input");
                Check(!ApproachGeometry.LandingViewMatches(false,true),"press to exit");
                Check(ApproachGeometry.LiftFinished(true,false,true),"release on arrival");
                Check(!ApproachGeometry.LiftFinished(false,false,true),"must board");
                Check(!ApproachGeometry.LiftFinished(true,true,false),"still riding");
            }
            else if(args[0]=="edge")
            {
                Check(ApproachGeometry.ForegroundBreak(95,11),"bridge");
                Check(!ApproachGeometry.ForegroundBreak(95,88),"clear distant roof");
                Check(!ApproachGeometry.ForegroundBreak(95,70),"perspective slope");
            }
            else if(args[0]=="flight")
            {
                var p=new Vector3(0,.9f,2);var goal=p+Vector3.forward*8;
                Physics.roof=true;
                Check(nav.FlightRoom(p-Vector3.forward*2,Vector3.forward*6)<1,"midpoint roof");
                Check(ApproachGeometry.TransitClearance(.85f)==.25f && ApproachGeometry.TransitClearance(.10f)==0 &&
                      ApproachGeometry.TransitClearance(18)==2,"clearances");
                Check(ApproachGeometry.CeilingThrust(6,4,.45f,6,-9,.0167f)==-6,"brake before a low lintel");
                Check(ApproachGeometry.CeilingThrust(6,-.2f,.05f,6,-9,.0167f)==0,"release the ceiling");
                Check(ApproachGeometry.CeilingThrust(4,-2,.1f,6,-9,.0167f)==4,"brake a descent");
                Physics.sealLeft=true;
                var dodge=nav.ClearPackPath(p,Vector3.forward*4,Vector3.forward,12,goal,1);
                Check(dodge.x>1 && dodge.y==0,"right before lift");
                Physics.sealRight=true;
                Check(nav.ClearPackPath(p,Vector3.forward*4,Vector3.forward,12,goal,2)==Vector3.zero && nav.blockedSince==2,"brake");
                Physics.roof=false;
                nav.blockedSince=-1;
                Check(nav.ClearPackPath(p,Vector3.forward*4,Vector3.forward,12,goal,3).y>1,"open overhead");
            }
            else if(args[0]=="boarding")
            {
                Check(!ApproachGeometry.BoardingOutOfReach(11,13,3),"allow normal movement at the entrance");
                Check(!ApproachGeometry.BoardingOutOfReach(11,17,-4),"allow a closing ship");
                Check(ApproachGeometry.BoardingOutOfReach(11,17,6),"release while separating");
                Check(ApproachGeometry.BoardingOutOfReach(11,35,6),"release before the observed 63 metres");
                foreach(float gravity in new[]{0f,7f,12f})
                {
                    var p=new Vector3(4f,-4f,0f);
                    var v=new Vector3(3f,-2f,0f);
                    var g=Vector3.down*gravity;
                    for(int tick=0;tick<180;tick++)
                    {
                        var demand=ApproachGeometry.BoardingAcceleration(Vector3.left*p.x,-p.y,Vector3.up,v,g);
                        v+=(Vector3.ClampMagnitude(demand,24f)+g)/60f;
                        p+=v/60f;
                    }
                    Check(p.magnitude<.8f,"brake sideways drift and reach entrance "+gravity);
                }
            }
            else if(args[0]=="ruins")
            {
                Check(nav.PlanClimb(Vector3.zero,new Vector3(0,2.4f,7.5f),false),"ordinary gravity stairs");
                Check(nav.climbSteps.Exists(s=>Mathf.Abs(s.foot.x)>.95f),"detour around column");
                Check(!nav.climbSteps.Exists(s=>s.hop),"walkable stairs");
            }
            else if(args[0]=="crystal")
            {
                Physics.crystal=true;
                var wall=new DirectionalForceVolume{force=Vector3.forward*14};
                var ceiling=new CylindricalForceVolume{force=Vector3.up*16,priority=1};
                ceiling.trigger.shape=new Shape{box=new Bounds(new Vector3(0,5,2),new Vector3(4,2.3f,6))};
                Physics.triggers=new[]{new Collider{volume=wall,isTrigger=true,bounds=new Bounds(new Vector3(0,2.5f,4),new Vector3(4,6,2.2f))}};
                Physics.body.volumes=new ForceVolume[]{wall,ceiling};
                nav.CollectFields(new RaycastHit{collider=Physics.wall,point=Vector3.up*5});
                Vector3 normal;
                Check(nav.FieldUp(new Vector3(0,3,3.9f),out normal) && normal==Vector3.back,"vertical field");
                Check(nav.FieldUp(new Vector3(0,4.9f,3.9f),out normal) && normal==Vector3.down,"overlap priority");
                nav.goalUpLocal=Vector3.down;
                Check(nav.PlanClimb(Vector3.zero,Vector3.up*5,true),"floor-wall-ceiling");
                Check(nav.climbSteps.Exists(s=>s.normal==Vector3.back) && !nav.climbSteps.Exists(s=>s.hop),"wall without a jet hop");
                Physics.triggers=new Collider[0];
                ceiling.trigger.shape=null;
                ceiling.trigger.wrapped=new OWCollider{collider=new Collider{isTrigger=true,bounds=new Bounds(new Vector3(0,4,0),Vector3.one*.55f)}};
                Physics.body.gravity=new GravityVolume();
                nav.CollectFields(new RaycastHit{collider=Physics.wall,point=Vector3.up*5});
                nav.floorOffset=1f;
                Check(nav.SurfaceUp(new RaycastHit{point=Vector3.up*5,normal=Vector3.down},out normal) && normal==Vector3.down,"detector center above soles");
                Check(nav.OrdinaryUp(Vector3.zero,Vector3.back)==Vector3.up,"walking off the crystal");
            }
            else throw new Exception("unknown fixture case");
        }
    }
}
