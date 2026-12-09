using System;
using System.Collections.Generic;
using UnityEngine;

namespace LocalOuterWildsControl
{
    // Engine adapters for an isolated, rotatable plane. No game instance is opened.
    class Transform
    {
        public Vector3 up, forward, position;
        public bool IsChildOf(Transform parent) { return this==parent; }
    }
    class Component { public Transform transform=new Transform(); }
    class Player : Component
    {
        public bool grounded=true;
        public bool IsGrounded() { return grounded; }
        public Vector3 GetGroundContactPoint() { return Vector3.zero; }
    }
    class OWCamera : Component
    {
        public Vector3 WorldToViewportPoint(Vector3 p)
        {
            float side=Vector3.Dot(p,World.Right);
            return new Vector3(World.hideLeft && side<0 ? -1f : 0.5f+side/9f,
                               0.5f+Vector3.Dot(p,World.Forward)/9f,1f);
        }
    }
    static class Locator
    {
        public static Player p=new Player(); public static OWCamera cam=new OWCamera();
        public static OWRigidbody body=new OWRigidbody();
        public static Player GetPlayerController(){return p;}
        public static OWCamera GetPlayerCamera(){return cam;}
        public static OWCamera GetActiveCamera(){return cam;}
        public static OWRigidbody GetPlayerBody(){return body;}
    }
    static class CapturePause { public static bool IsFrozen=true; }
    static class PlayerState
    {
        public static bool IsInsideShip(){return false;}
        public static bool IsDead(){return false;}
        public static bool IsAttached(){return false;}
    }
    [Flags] enum InputMode { Character=1, ScopeZoom=2 }
    static class OWInput { public static bool IsInputMode(InputMode m){return true;} }
    class Detector : Component
    {
        private List<EffectVolume> _activeVolumes=new List<EffectVolume>();
        public void Set(EffectVolume v){_activeVolumes.Clear(); if(v!=null)_activeVolumes.Add(v);}
        public Shape GetShape(){return null;}
        public Collider GetCollider(){return null;}
    }
    class ForceDetector : Detector {public Vector3 GetForceAcceleration(){return -World.Up;}}
    class OWRigidbody {public ForceDetector detector=new ForceDetector(); public ForceDetector GetAttachedForceDetector(){return detector;}}
    class EffectVolume {}
    class DirectionalForceVolume : EffectVolume
    {
        public bool isActiveAndEnabled=true;
        public Vector3 direction;
        public OWTriggerVolume trigger=new OWTriggerVolume();
        public bool GetAffectsAlignment(OWRigidbody body){return true;}
        public float GetFieldMagnitude(){return 10;}
        public Vector3 GetFieldDirection(){return direction;}
        public OWTriggerVolume GetOWTriggerVolume(){return trigger;}
    }
    class Custom {public Func<Vector3,bool> inside; public bool IsPointInCollider(Vector3 p){return inside(p);}}
    class Shape {public Vector3 GetWorldSpaceCenter(){return Vector3.zero;} public bool PointInside(Vector3 p){return false;}}
    class OWCollider {public Collider GetCollider(){return null;}}
    class OWTriggerVolume
    {
        public Custom shape=new Custom(); public Custom GetOWCustomCollider(){return shape;}
        public Shape GetShape(){return null;} public OWCollider GetOWCollider(){return null;}
    }
    class Collider : Component
    {
        public DirectionalForceVolume volume;
        public T GetComponentInParent<T>() where T:class {return volume as T;}
        public Vector3 ClosestPoint(Vector3 p){return p;}
        public bool Raycast(Ray ray,out RaycastHit hit,float length)
        {hit=new RaycastHit();return false;}
    }
    class SphereCollider : Collider {} class CapsuleCollider : Collider {} class BoxCollider : Collider {}
    struct RaycastHit {public float distance;public Vector3 point,normal;public Collider collider;}
    enum QueryTriggerInteraction { Ignore,Collide }
    static class OWLayerMask {public const int physicalMask=1,groundMask=2,effectVolumeMask=4;}
    static class WalkingGround
    {
        public static void Dimensions(Player p,out float r,out float h){r=0.4f;h=1.8f;}
        public static void BodyEnds(Vector3 foot,Vector3 up,float r,float h,out Vector3 a,out Vector3 b)
        {a=foot+up*(r+0.21f);b=foot+up*(h-r);}
        public static bool BlocksBody(Vector3 normal,Vector3 up,Vector3 heading)
        {return Vector3.Dot(normal,up)<0.59f && Vector3.Dot(normal,heading)<-0.55f;}
    }
    static class World
    {
        public static Vector3 Up,Right,Forward;
        public static bool hideLeft, curtain, saturated, narrow, hiddenGround;
        public static float root, drop;
        public static Collider ground=new Collider(),wood=new Collider(),curtainCollider=new Collider();
        public static List<Collider> fields=new List<Collider>();
        public static DirectionalForceVolume Field(Func<Vector3,bool> contains, Vector3 down)
        {
            var f=new DirectionalForceVolume {direction=down};
            f.trigger.shape.inside=contains; fields.Add(new Collider {volume=f}); return f;
        }
        public static void Reset(Vector3 up)
        {
            Up=up; Forward=Vector3.forward; Right=Vector3.Cross(up,Forward);
            root=drop=float.PositiveInfinity; hideLeft=curtain=saturated=narrow=hiddenGround=false;
            CapturePause.IsFrozen=Locator.p.grounded=true;
            Locator.p.transform.up=up;Locator.p.transform.forward=Forward;
            Locator.p.transform.position=up*0.9f;Locator.cam.transform.position=up*1.5f;
            Locator.body.detector.transform.position=up*0.75f;fields.Clear();
            Locator.body.detector.Set(Field(p=>true,-up));
        }
    }
    static class Physics
    {
        public static int OverlapSphereNonAlloc(Vector3 p,float radius,Collider[] found,int mask,QueryTriggerInteraction mode)
        {
            int n=0; foreach(var c in World.fields) if(c.volume.trigger.shape.inside(p)) found[n++]=c;
            return n;
        }
        public static int RaycastNonAlloc(Vector3 from,Vector3 way,RaycastHit[] hits,float len,int mask,QueryTriggerInteraction mode)
        {
            if (World.saturated) return hits.Length;
            Vector3 target=from+way*len;
            if (mask==OWLayerMask.physicalMask && World.hiddenGround && Vector3.Dot(target,World.Up)<0.2f
                && Vector3.Dot(target,World.Forward)>1.05f)
            { hits[0]=new RaycastHit{distance=len*0.9f,collider=World.wood};return 1; }
            if(mask==OWLayerMask.physicalMask && World.curtain && (from-Locator.cam.transform.position).sqrMagnitude<0.001f
               && Vector3.Dot(from+way*len,World.Forward)>1f)
            {
                hits[0]=new RaycastHit{distance=len*0.75f,collider=World.curtainCollider};return 1;
            }
            float dot=Vector3.Dot(way,World.Up);
            if(dot>=-0.00001f) return 0;
            float d=-Vector3.Dot(from,World.Up)/dot; Vector3 at=from+way*d;
            if(d<0 || d>len || Vector3.Dot(at,World.Forward)>=World.drop) return 0;
            if(World.narrow && Vector3.Dot(at,World.Forward)>1f && Math.Abs(Vector3.Dot(at,World.Right))>0.15f) return 0;
            hits[0]=new RaycastHit{distance=d,point=at,normal=World.Up,collider=World.ground};return 1;
        }
        public static int CapsuleCastNonAlloc(Vector3 a,Vector3 b,float r,Vector3 way,RaycastHit[] hits,float len,int mask,QueryTriggerInteraction mode)
        {
            float dot=Vector3.Dot(way,World.Forward); if(dot<0.5f) return 0;
            float d=(World.root-Vector3.Dot(a,World.Forward)-r)/dot;
            if(d<0 || d>len) return 0;
            hits[0]=new RaycastHit{distance=d,point=a+way*(d+r),normal=-World.Forward,collider=World.wood};
            return 1;
        }
        public static int OverlapCapsuleNonAlloc(Vector3 a,Vector3 b,float r,Collider[] hits,int mask,QueryTriggerInteraction mode)
        {
            if (Vector3.Dot(a,World.Forward)+r<=World.root) return 0;
            hits[0]=World.wood; return 1;
        }
    }
    class FootingFixture
    {
        static void Check(bool condition,string name){if(!condition)throw new Exception(name);}
        static void Suite(Vector3 up)
        {
            var survey=new FootingSurvey();
            World.Reset(up);
            var r=survey.Read();
            Check(r.front.walk_m==3 && r.left.walk_m==3 && r.right.walk_m==3,"3 m limit on local plane");
            World.fields.Clear();
            var v=World.Field(p=>Vector3.Dot(p,World.Forward)<1.2f && Vector3.Dot(p,World.Right)>-0.7f,-up);
            Locator.body.detector.Set(v);
            r=survey.Read();
            Check(r.front.walk_m==1f && r.front.field==-1 && r.front.floor==1 && r.front.room==1,"field edge on open ground");
            Check(r.left.walk_m==0.5f && r.right.walk_m==3f,"independent body-relative lanes");
            World.Field(p=>Vector3.Dot(p,World.Forward)>0.95f,-up);
            Check(survey.Read().front.walk_m==3,"handover to overlapping local field");
            World.Field(p=>Vector3.Dot(p,World.Forward)>1.4f,World.Right);
            Check(survey.Read().front.field==0,"conflicting field not reported as safe");
            World.Reset(up); World.root=1.55f;
            r=survey.Read();
            Check(r.front.walk_m==1 && r.front.room==-1 && r.front.floor==1 && r.front.field_m==1.25f && r.left.walk_m==3,"root at shoulder width");
            World.hiddenGround=true;r=survey.Read();
            Check(r.front.end=="blocked" && r.front.room==-1 && r.front.floor==0 && r.front.field_m==1f,"visible root with hidden ground behind");
            World.Reset(up); World.drop=1.1f;r=survey.Read();
            Check(r.front.walk_m==1 && r.front.floor==-1 && r.front.field==1 && r.front.room==0,"attraction across unsupported gap");
            World.Reset(up); World.narrow=true;
            Check(survey.Read().front.floor==-1,"edge too narrow at sides of foot");
            World.Reset(up);World.hideLeft=true;r=survey.Read();
            Check(r.left.end=="unseen" && r.left.walk_m==0 && r.right.walk_m==3,"no off-screen left read");
            World.Reset(up);World.curtain=true;World.drop=2;r=survey.Read();
            Check(r.front.end=="unseen" && r.front.floor==0 && r.front.walk_m<=1.25f,"no floor or field behind obstruction");
            World.Reset(up);World.saturated=true;Check(survey.Read().front.walk_m==0,"uncertain ray gives no distance");
            World.Reset(up);Locator.p.grounded=false;Check(survey.Read().state=="inactive","airborne jump is untouched");
            Locator.p.grounded=true;CapturePause.IsFrozen=false;Check(survey.Read().state=="inactive","no probes while moving");
            World.Reset(up);Locator.body.detector.Set(null);Check(survey.Read().state=="inactive","ordinary ground is quiet");
        }
        static void Main(){Suite(Vector3.up);Suite(Vector3.left);Console.WriteLine("Footing geometry passed on level and vertical ground.");}
    }
}
