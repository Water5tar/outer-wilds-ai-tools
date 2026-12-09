using System;
using UnityEngine;

namespace LocalOuterWildsControl
{
    class Transform
    {
        public Vector3 position=Vector3.zero, forward=Vector3.forward;
        public bool IsChildOf(Transform t){return this==t;}
        public Vector3 InverseTransformDirection(Vector3 v){return v;}
    }
    class Collider
    {
        public Transform transform=new Transform();
        public OWRigidbody body;
        public T GetComponentInParent<T>() where T:class {return body as T;}
    }
    struct RaycastHit { public float distance; public Collider collider; public Vector3 normal,point; }
    enum QueryTriggerInteraction { Ignore }
    static class OWLayerMask { public const int physicalMask=7; }
    static class Physics
    {
        public static RaycastHit[] seen=new RaycastHit[0];
        internal static int RaycastNonAlloc(Vector3 o,Vector3 d,RaycastHit[] hits,float limit,int mask,QueryTriggerInteraction t)
        {Array.Copy(seen,hits,Math.Min(hits.Length,seen.Length));return Math.Min(seen.Length,hits.Length);}
    }
    enum InputMode { Character }
    static class OWInput {public static bool IsInputMode(InputMode m){return true;}}
    static class PlayerState
    {
        public static bool wet;
        public static bool IsCameraUnderwater(){return wet;}
        public static bool IsWearingSuit(){return true;}
        public static bool IsDead(){return false;} public static bool IsAttached(){return false;}
        public static bool IsInsideShip(){return false;}
    }
    class PlayerResources { public bool IsJetpackUsable(){return true;} }
    class JetpackThrusterModel { public float GetMaxTranslationalThrust(){return 11;} }
    class Player
    {
        public bool isActiveAndEnabled=true, ground=false;
        public bool IsGrounded(){return ground;}
        public T GetComponent<T>() where T:new(){return new T();}
    }
    class Camera { public Transform transform=new Transform(); }
    class FluidVolume {public enum Type { WATER }}
    class Detector { public bool InFluidType(FluidVolume.Type t){return false;} }
    class Forces {public Vector3 GetForceAcceleration(){return Vector3.down*2f;}}
    class OWRigidbody
    {
        public Transform transform=new Transform();
        public Vector3 velocity,spin;
        public Vector3 GetWorldCenterOfMass(){return transform.position;}
        public Vector3 GetVelocity(){return velocity;}
        public Vector3 GetPointVelocity(Vector3 at){return velocity+Vector3.Cross(spin,at-transform.position);}
        public Vector3 GetAngularVelocity(){return spin;}
        public Vector3 GetPointAcceleration(Vector3 at){return Vector3.Cross(spin,Vector3.Cross(spin,at-transform.position));}
        public Forces GetAttachedForceDetector(){return new Forces();}
        public Detector GetAttachedFluidDetector(){return null;}
        public int GetInstanceID(){return 1;}
    }
    static class Locator
    {
        public static Player p=new Player(); public static Camera c=new Camera();
        public static OWRigidbody b=new OWRigidbody();
        public static Player GetPlayerController(){return p;} public static Camera GetPlayerCamera(){return c;}
        public static Camera GetActiveCamera(){return c;} public static OWRigidbody GetPlayerBody(){return b;}
    }
    class AirFixture
    {
        static void Check(bool condition){if(!condition)throw new Exception("Relative motion reading");}
        public static void Main()
        {
            var air=new AirMotion();
            Check(air.Read().state=="no_surface");
            var surface=new OWRigidbody{velocity=new Vector3(100,0,300),spin=Vector3.up};
            var hit=new RaycastHit{distance=10,point=new Vector3(10,0,10),normal=Vector3.back,collider=new Collider{body=surface}};
            Physics.seen=new[]{hit};
            Locator.b.transform.position=new Vector3(10,0,0);
            Locator.b.velocity=surface.GetPointVelocity(Locator.b.transform.position);
            var r=air.Read();
            Check(r.velocity.sqrMagnitude<.001f && r.freeAcceleration.x==10f && r.clearance==10f);
            Locator.b.velocity+=Vector3.forward*4;
            r=air.Read();
            Check(r.approach==4f && r.velocity.z==4f && r.freeAcceleration.x==2f && r.thrust==11);
            Physics.seen=new[]{hit,new RaycastHit{distance=3,collider=new Collider()}};
            Check(air.Read().state=="no_surface");
            Locator.p.ground=true;Check(air.Read()==null);
            Locator.p.ground=false;PlayerState.wet=true;Check(air.Read()==null);
        }
    }
}
