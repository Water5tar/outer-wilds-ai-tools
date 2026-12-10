using System;
using UnityEngine;

namespace LocalOuterWildsControl
{
    // Only the engine boundary is simulated. Each case goes through WalkingGround.Guard.
    class Transform
    {
        public Vector3 position=Vector3.zero, up=Vector3.up, lossyScale=Vector3.one;
        public Vector3 forward=Vector3.forward;
        public Vector3 TransformDirection(Vector3 v) { return v; }
        public Vector3 InverseTransformDirection(Vector3 v) { return v; }
        public Vector3 TransformVector(Vector3 v) { return v; }
        public Vector3 InverseTransformPoint(Vector3 p) { return p-position; }
        public bool IsChildOf(Transform parent) { return this==parent; }
    }
    class Collider {
        public Transform transform=new Transform(); public Bounds bounds;
        public object volume;
        public T GetComponentInParent<T>() where T:class { return volume as T; }
    }
    class FluidVolume { public bool isActiveAndEnabled=true; public enum Type {WATER} public Type GetFluidType(){return Type.WATER;} }
    class HazardVolume { public bool isActiveAndEnabled=true; }
    class DestructionVolume { public bool isActiveAndEnabled=true; }
    class Camera {
        public Transform transform=new Transform();
        public bool inView=true;
        public Vector3 WorldToViewportPoint(Vector3 point) { return new Vector3(.5f,inView ? .5f : -1f,1f); }
    }
    class PlayerResources { public bool usable=true; public bool IsJetpackUsable(){return usable;} }
    class CapsuleCollider : Collider { public float radius=.42f, height=1.8f; public int direction=1; }
    class SphereCollider : Collider { public float radius=.42f; }
    struct RaycastHit { public float distance; public Collider collider; public Vector3 point,normal; }
    enum QueryTriggerInteraction { Ignore, Collide }
    static class OWLayerMask { public const int groundMask=1, physicalMask=3; }
    static class Time { public static float time=1f; public static int frameCount=1; }
    enum InputMode { Character }
    static class InputLibrary { public const int jump=1, thrustUp=2; }
    static class OWInput
    {
        public static bool IsPressed(int key,float value) { return false; }
        public static bool IsNewlyReleased(int key,InputMode mode) { return false; }
        public static bool IsInputMode(InputMode mode) { return true; }
    }
    static class PlayerState
    {
        public static bool suited;
        public static bool IsWearingSuit() { return suited; }
        public static bool insideShip;
        public static bool IsInsideShip() { return insideShip; }
    }
    class ForceDetector { public Vector3 field; public Vector3 GetForceAcceleration() { return field; } }
    class Body
    {
        public Transform transform=new Transform();
        public ForceDetector forces;
        public Vector3 acceleration;
        public ForceDetector GetAttachedForceDetector() { return forces; }
        public Vector3 GetPointAcceleration(Vector3 p) { return acceleration; }
        public Vector3 GetAngularVelocity() { return Vector3.zero; }
        public Vector3 GetPointVelocity(Vector3 p) { return Vector3.zero; }
        public Vector3 GetVelocity() { return Vector3.zero; }
    }
    class PlayerCharacterController
    {
        public Transform transform=new Transform();
        public Vector3 velocity;
        public float normalLoad=12f;
        public PlayerResources pack=new PlayerResources();
        public float GetNormalAccelerationScalar() {return normalLoad;}
        public T GetComponent<T>() where T:class {return pack as T;}
        public bool IsGrounded() { return true; }
        public bool HasGroundControl() { return true; }
        public Body GetGroundBody() { return Locator.body; }
        public Vector3 GetGroundContactPoint() { return transform.position; }
        public Vector3 GetRelativeGroundVelocity() { return velocity; }
    }
    static class Locator
    {
        internal static readonly Body body=new Body();
        internal static readonly PlayerCharacterController player=new PlayerCharacterController();
        internal static readonly Camera cam=new Camera();
        public static Camera GetPlayerCamera() {return cam;}
        public static Camera GetActiveCamera() {return cam;}
        static readonly Collider capsule=new CapsuleCollider();
        public static PlayerCharacterController GetPlayerController() { return player; }
        public static Body GetPlayerBody() { return body; }
        public static Collider GetPlayerCollider() { return capsule; }
    }

    static class Physics
    {
        internal static Func<Vector3,float> floor=p=>0f;
        internal static Vector3 floorNormal=Vector3.up, wallNormal=Vector3.back;
        internal static float wallOffset=float.NegativeInfinity, wallLow=0f, wallHigh=3f;
        static readonly Collider solid=new Collider();
        public static object volume;
        public static bool lowCeiling;
        public static int OverlapCapsuleNonAlloc(Vector3 low,Vector3 high,float radius,Collider[] hits,int mask,QueryTriggerInteraction mode)
        {
            if (mode==QueryTriggerInteraction.Ignore && lowCeiling) {hits[0]=solid;return 1;}
            if (mode==QueryTriggerInteraction.Collide && volume!=null) {hits[0]=new Collider {volume=volume};return 1;}
            return 0;
        }

        static int Wall(Vector3 p,Vector3 dir,float length,float radius,float low,float high,RaycastHit[] hits)
        {
            float approach=Vector3.Dot(dir,wallNormal);
            if (approach>=0f) return 0;
            float d=(wallOffset+radius-Vector3.Dot(p,wallNormal))/approach;
            if (d<0 || d>length || high<wallLow || low>wallHigh) return 0;
            hits[0]=new RaycastHit {point=p+d*dir-radius*wallNormal,normal=wallNormal,distance=d,collider=solid};
            return 1;
        }

        public static int RaycastNonAlloc(Vector3 from,Vector3 dir,RaycastHit[] hits,float length,int mask,QueryTriggerInteraction mode)
        {
            if (dir.y==0 && mask==OWLayerMask.physicalMask)
                return Wall(from,dir,length,0f,from.y,from.y,hits);
            if (dir.y>=0) return 0;
            float y=floor(from), d=(y-from.y)/dir.y;
            if (float.IsNaN(y) || d<0 || d>length) return 0;
            hits[0]=new RaycastHit {point=from+dir*d,normal=floorNormal,distance=d,collider=solid};
            return 1;
        }
        public static int CapsuleCastNonAlloc(Vector3 low,Vector3 high,float radius,Vector3 dir,RaycastHit[] hits,
                                             float length,int mask,QueryTriggerInteraction mode)
        { return Wall(low,dir,length,radius,low.y-radius,high.y+radius,hits); }
    }

    class WalkingGroundFixture
    {
        static void Expect(int reason, string caseName, bool allowDrop=false)
        {
            Time.frameCount++;
            var move=WalkingGround.Guard(new Vector2(0f,1f),allowDrop);
            int actual=move==Vector2.zero ? WalkingGround.StopReason : 0;
            if (actual!=reason) throw new Exception(caseName+": expected "+reason+", got "+actual);
        }
        static int Main(string[] args)
        {
            try { Run(args[0]); return 0; }
            catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
        }

        static void Run(string scene)
        {
            const float sample=.275f;
            switch (scene)
            {
                case "low-step":
                case "normal-step":
                case "high-step":
                case "no-pack":
                    PlayerState.suited=scene!="no-pack";
                    Locator.player.normalLoad=scene=="high-step" ? 24f : scene=="normal-step" ? 12f : 7.2f;
                    Locator.body.forces = new ForceDetector {field=Vector3.down*(Locator.player.normalLoad+3f)};
                    Locator.body.acceleration = Vector3.down*3f;
                    Locator.player.normalLoad=48f; // Momentary impact, not the local gravity.
                    float limit=scene=="low-step" ? 2.2f : scene=="normal-step" ? .9f : .42f;
                    foreach(float depth in new[]{.4f,.42f,.43f,.89f,.9f,.91f,1.5f,2f,2.2f,2.21f,8f})
                    {
                        Physics.floor=p=>p.z<.25f ? 0f : -depth;
                        Expect(depth<=limit ? 0 : WalkingGround.Edge,"drop "+depth);
                    }
                    Physics.floor=p=>p.z<.25f ? 0f : float.NaN;
                    Expect(WalkingGround.Edge,"no landing");
                    break;
                case "landing-room":
                    PlayerState.suited=true;
                    Locator.player.normalLoad=7.2f;
                    Physics.floor=p=>p.z<.25f ? 0f : -1.6f;
                    foreach(var unsafeVolume in new object[]{new FluidVolume(),new DestructionVolume(),new HazardVolume()})
                    {
                        Physics.volume=unsafeVolume; Expect(WalkingGround.Edge,"unsafe shelf");
                    }
                    Physics.volume=null;
                    Physics.lowCeiling=true; Expect(WalkingGround.Edge,"no headroom");
                    Physics.lowCeiling=false;
                    Physics.floor=p=>p.z<.25f ? 0f : Math.Abs(p.x)<.1f ? -1.6f : float.NaN;
                    Expect(WalkingGround.Edge,"only a sliver of floor");
                    Physics.floor=p=>p.z<.25f ? 0f : -1.6f;
                    Locator.player.pack.usable=false; Expect(WalkingGround.Edge,"pack offline");
                    break;
                case "visible-landing":
                    Locator.cam.transform.position=new Vector3(0,1.6f,0);
                    Locator.cam.transform.forward=new Vector3(0,-1,1).normalized;
                    Physics.floor=p=>-1.5f;
                    if (!WalkingGround.VisibleForwardLanding(Locator.player,2.2f) ||
                         WalkingGround.VisibleForwardLanding(Locator.player,.9f)) throw new Exception("visible drop");
                    Locator.cam.transform.forward=Vector3.forward;
                    if (!WalkingGround.VisibleForwardLanding(Locator.player,2.2f)) throw new Exception("visible shelf below reticle");
                    Locator.cam.inView=false;
                    if (WalkingGround.VisibleForwardLanding(Locator.player,2.2f)) throw new Exception("shelf out of view");
                    Locator.cam.inView=true;
                    Physics.volume=new FluidVolume();
                    if (WalkingGround.VisibleForwardLanding(Locator.player,2.2f)) throw new Exception("wet landing");
                    Physics.volume=null;
                    Physics.floor=p=>float.NaN;
                    if (WalkingGround.VisibleForwardLanding(Locator.player,2.2f)) throw new Exception("no solid landing");
                    break;
                case "gravity-boundaries":
                    foreach(var g in new[]{.6f,.85f,.851f,1f,1.449f,1.45f,2f,-1f,0f,float.NaN})
                    {
                        float expected=!(g>=0f) || g>=1.45f ? .42f : g<=.85f ? 2.2f : .9f;
                        if (WalkingGround.StepDownLimit(g,true)!=expected || WalkingGround.StepDownLimit(g,false)!=.42f)
                            throw new Exception("gravity boundary "+g);
                    }
                    break;
                case "gravity-strafe":
                    Locator.body.forces=new ForceDetector {field=Vector3.down*10f};
                    for(int i=0;i<87;i++)
                    {
                        if(i==17) Locator.body.forces.field=Vector3.left*10f;
                        Time.frameCount++;Time.time+=1f/60;
                        Locator.player.transform.position+=Vector3.right*.04f;
                        var axes=WalkingGround.Guard(Vector2.right);
                        if(axes!=Vector2.right) throw new Exception("strafe clipped on frame "+i);
                    }
                    if(WalkingGround.SupportChanges!=1) throw new Exception("missing gravity change");
                    break;
                case "seams":
                    foreach (float width in new[]{.05f,.10f,.15f})
                        foreach (float angle in new[]{0f,45f,90f})
                            foreach (float phase in new[]{-.47f,0f,.47f})
                            {
                                float a=angle*Mathf.Deg2Rad;
                                Physics.floor=p=>Math.Abs((p.z-sample)*Mathf.Cos(a)+p.x*Mathf.Sin(a)+phase*width)<width/2 ? float.NaN : 0f;
                                Expect(0,"seam "+width+" at "+angle+" degrees, phase "+phase);
                            }
                    break;
                case "rail":
                    Locator.player.velocity=Vector3.forward*4;
                    Physics.floor=p=>p.z<1.02f ? 0f : float.NaN;
                    Physics.wallOffset=-1f;
                    foreach (float height in new[]{.8f,1.15f})
                    {
                        Physics.wallLow=height-.09f; Physics.wallHigh=height+.09f;
                        Expect(0,"solid rail before drop at height "+height);
                    }
                    Physics.floor=p=>p.z<.48f ? 0f : float.NaN;
                    Expect(WalkingGround.Edge,"floor ends before the rail");
                    break;
                case "hatch":
                    Physics.floor=p=>p.z<.54f ? 0f : float.NaN;
                    PlayerState.insideShip=true;
                    Expect(0,"open hatch inside the ship");
                    PlayerState.insideShip=false;
                    Expect(WalkingGround.Edge,"same open lip outside the ship");
                    break;
                case "drop-step":
                    Physics.floor=p=>p.z<.54f ? 0f : float.NaN;
                    foreach (float load in new[]{2.4f, 12f, 24f})
                    {
                        Locator.player.normalLoad=load;
                        Expect(WalkingGround.Edge, "unannounced edge");
                        int stops=WalkingGround.EdgeStops;
                        Expect(0, "intentional forward step", true);
                        if (WalkingGround.EdgeStops!=stops) throw new Exception("unexpected stop");
                        Expect(WalkingGround.Edge, "next ordinary step");
                    }
                    Physics.wallOffset=-.55f;
                    Physics.wallLow=0f; Physics.wallHigh=2f;
                    Expect(WalkingGround.Obstacle, "obstacle during intentional descent", true);
                    break;
                case "cliff":
                    Physics.floor=p=>p.z<.54f ? 0f : float.NaN;
                    Expect(WalkingGround.Edge,"last sample just beyond bare lip");
                    Locator.player.velocity=Vector3.forward*4;
                    Physics.floor=p=>p.z<1.3f ? 0f : -3f;
                    Expect(WalkingGround.Edge,"braking room at speed");
                    Locator.player.velocity=new Vector3(3,0,3);
                    Physics.wallOffset=-1f;
                    Physics.floor=p=>p.x<.55f && p.z<1.02f ? 0f : float.NaN;
                    Expect(WalkingGround.Edge,"sideways momentum towards an open edge");
                    break;
                case "rocks":
                    Physics.floor=p=>p.z<.25f ? 0f : -.40f;
                    Physics.floorNormal=new Vector3(.76f,.65f,0).normalized;
                    Expect(0,"small uneven step");
                    Physics.floor=p=>p.z<.25f ? 0f : -.46f;
                    Expect(WalkingGround.Edge,"drop above tolerance");
                    Physics.floor=p=>0f;
                    Physics.floorNormal=new Vector3(.84f,.55f,0).normalized;
                    Expect(WalkingGround.Edge,"steep face");
                    break;
                case "open-sand":
                    Physics.floor=p=>0.16f*p.z;
                    Physics.floorNormal=new Vector3(0f,1f,-0.16f).normalized;
                    if (!WalkingGround.OnOpenPlain()) throw new Exception("continuous gentle grade");
                    Physics.floor=p=>p.z<3f ? 0.16f*p.z : float.NaN;
                    if (WalkingGround.OnOpenPlain()) throw new Exception("open lip on grade");
                    Physics.floor=p=>0f;
                    Physics.wallOffset=-2.5f;
                    if (WalkingGround.OnOpenPlain()) throw new Exception("wall in open-ground survey");
                    break;
                case "down-grade":
                    Locator.player.velocity=Vector3.forward*4f;
                    Physics.floorNormal=new Vector3(0f,1f,0.82f).normalized;
                    Physics.floor=p=>-0.82f*p.z;
                    Expect(0,"connected downhill rock");
                    Physics.floor=p=>p.z<1.3f ? -0.82f*p.z : -4f;
                    Expect(WalkingGround.Edge,"downhill ends at a cliff");
                    Physics.floor=p=>-0.82f*p.z;
                    Physics.floorNormal=Vector3.up;
                    Expect(WalkingGround.Edge,"unsupported descent across flat ledges");
                    break;
                case "stairs":
                    Locator.player.velocity=Vector3.forward*4f;
                    Physics.floor=p=>p.z<1.5f ? .21f*(float)Math.Floor(p.z/.26f) : float.NaN;
                    // A riser at the initial waist height becomes ankle-high on approach.
                    Physics.wallOffset=-1.04f; Physics.wallLow=.63f; Physics.wallHigh=.84f;
                    Expect(WalkingGround.Edge,"open drop beyond rising steps");
                    break;
                case "wall":
                    Physics.wallNormal=new Vector3(.99f,0,-.14f).normalized;
                    Physics.wallOffset=-.35f;
                    Expect(0,"grazing a post");
                    Physics.wallNormal=Vector3.back;
                    Physics.wallOffset=-.72f;
                    Expect(0,"outside the trimmed body sweep");
                    Physics.wallOffset=-.55f;
                    Expect(WalkingGround.Obstacle,"head-on wall");
                    break;
                case "stall":
                    Expect(0,"first step");
                    Time.time+=.45f; Expect(0,"still settling");
                    Time.time+=.02f; Expect(WalkingGround.Obstacle,"stationary against contact");
                    break;
                default: throw new ArgumentException("Unknown case");
            }
        }
    }
}
