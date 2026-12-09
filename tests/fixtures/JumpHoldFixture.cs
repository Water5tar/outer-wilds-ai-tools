using System;
using UnityEngine;

namespace LocalOuterWildsControl
{
    class Transform
    {
        internal Vector3 up=Vector3.up, right=Vector3.right, forward=Vector3.forward, position=Vector3.zero;
        internal Vector3 TransformPoint(Vector3 p) { return position+p; }
        internal Vector3 InverseTransformPoint(Vector3 p) { return p-position; }
    }
    class Collider { public Transform transform=new Transform(); public T GetComponentInParent<T>() where T:new(){return new T();} }
    struct RaycastHit { public Vector3 point,normal; public Collider collider; }
    enum QueryTriggerInteraction { Ignore }
    class PlayerResources
    {
        public float GetBoostChargeFraction() { return 1; }
        public bool IsJetpackUsable(){return true;} public bool IsBoosterAllowed(){return true;}
    }
    class JetpackThrusterModel
    {
        public int starts,stops;
        public float GetMaxTranslationalThrust(){return 18f;}
        public bool IsBoosterReadyToFire(){return starts==0;}
        public bool IsBoosterFiring(){return starts>stops;}
        public void ActivateBoost(){starts++;} public void DeactivateBoost(){stops++;}
    }
    class Player
    {
        public Transform transform=new Transform();
        public bool ground=true;
        public bool IsGrounded(){return ground;}
        public T GetComponent<T>() where T:new(){return new T();}
    }
    static class Time { public static float time; public static int frameCount; }
    class IInputCommands {}
    static class InputLibrary {public static IInputCommands thrustUp=new IInputCommands(),thrustX=new IInputCommands(),thrustZ=new IInputCommands();}
    static class PlayerState
    {
        public static bool wet;
        public static bool IsWearingSuit(){return true;} public static bool IsCameraUnderwater(){return wet;}
    }
    static class Locator {public static Body GetPlayerBody(){return new Body();}}
    class Body {
        public static float gravity=20f;
        public static Vector3 velocity;
        public Detector GetAttachedFluidDetector(){return null;}
        public Body GetAttachedForceDetector(){return this;}
        public Vector3 GetForceAcceleration(){return -Vector3.up*gravity;}
        public Vector3 GetVelocity(){return velocity;}
    }
    class OWRigidbody {
        public Vector3 GetPointAcceleration(Vector3 p){return Vector3.zero;}
        public Vector3 GetPointVelocity(Vector3 p){return Vector3.zero;}
        public Vector3 GetAngularVelocity(){return Vector3.zero;}
    }
    class FluidVolume {public enum Type{WATER}}
    class Detector {public bool InFluidType(FluidVolume.Type type){return false;}}
    class Box
    {
        public int issue; public void Write(int offset,float value){}
        public void Write(int offset,int value){if(offset==72)issue=value;}
    }

    internal sealed partial class PointNavigation
    {
        private static PointNavigation instance;
        private readonly Box mailbox=new Box();
        private Player player=new Player();
        private Vector3 up=Vector3.up;
        private Vector2 move;
        private int phase,groundMask=0,jumpPressedFrame,jumpReleasedFrame;
        private bool walking;
        private bool ClearFeet(Vector3 v){return true;}
        private bool Ready(){return true;}
        private bool RayHit(Vector3 p,Vector3 d,float r,int mask,QueryTriggerInteraction t,out RaycastHit hit)
        {hit=new RaycastHit();return false;}
        private void SetPhase(int value,string s){phase=value;}
        private void Finish(int value,string s){EndLeap();walking=false;SetPhase(value,s);}
        private static void Check(bool ok){if(!ok)throw new Exception("Jump hold lifecycle");}
        private static readonly Vector3 target=new Vector3(0,2,14);

        private static void TestGravity(float scale, bool fixedLaunch)
        {
            var n=instance=new PointNavigation();
            Time.time=0; Time.frameCount=0; PlayerState.wet=false;
            Body.gravity=9.81f*scale; Body.velocity=Vector3.zero;
            var goal=new Vector3(0,1.74f,5.79f);
            n.BeginLeap(false,true,new RaycastHit{point=goal, normal=Vector3.up, collider=new Collider()},Vector3.zero);
            const float dt=1f/60f;
            float highest=0f, farthest=0f;
            bool launched=false, landed=false;
            for(int i=1;i<=305 && n.leaping;i++)
            {
                Time.frameCount++; Time.time+=dt;
                if(!launched && n.jumpReleasedFrame>=0 && Time.frameCount>=n.jumpReleasedFrame)
                {
                    float t=Mathf.InverseLerp(.033f,.19f,n.chargeSeconds);
                    float launch=fixedLaunch?8f:Mathf.Lerp(2f,8f,t*t);
                    LimitSelectedLaunch(ref launch);
                    Body.velocity=Vector3.up*launch;
                    launched=true; n.player.ground=false;
                }
                n.UpdateLeap();
                if(!launched || !n.leaping)continue;
                float vertical=n.booster.IsBoosterFiring()?38f:n.liftInput*n.booster.GetMaxTranslationalThrust();
                Body.velocity+=new Vector3(n.move.x*12f,vertical-Body.gravity,n.move.y*12f)*dt;
                float previousHeight=n.player.transform.position.y;
                n.player.transform.position+=Body.velocity*dt;
                var p=n.player.transform.position;
                highest=Mathf.Max(highest,p.y); farthest=Mathf.Max(farthest,p.z);
                if(Mathf.Abs(p.z-goal.z)<0.9f && Body.velocity.y<=0f && p.y<=goal.y && previousHeight>=goal.y)
                { n.player.ground=true; landed=true; }
            }
            Console.WriteLine("{0:F1}g peak={1:F2}m forward={2:F2}m landed={3} fixedLaunch={4}",scale,highest,farthest,landed,fixedLaunch);
            if(!landed || highest>5 || farthest>7f || (scale<=1 && n.booster.starts!=0))
                throw new Exception("Selected ledge under gravity "+scale);
        }

        public static void Main()
        {
            foreach(string end in new[]{"land","water","checkpoint","timeout"})
            {
                var n=instance=new PointNavigation();
                Time.time=0; Time.frameCount=10; PlayerState.wet=false;
                var surface=new RaycastHit{point=target,normal=Vector3.up,collider=new Collider()};
                n.BeginLeap(false,true,surface,Vector3.zero);
                FreezeLeap(true); Time.frameCount+=2400;
                Check(n.phase==8 && ResumeHeldLeap() && n.jumpPressedFrame==Time.frameCount+1);
                Time.time=.36f; Time.frameCount+=12; n.UpdateLeap();
                Time.frameCount++; n.player.ground=false; n.UpdateLeap();
                Check(n.lifted && n.booster.starts==1);
                Time.time=1.12f; n.UpdateLeap();
                var direction=n.move;
                for(int i=0;i<2;i++)
                {
                    FreezeLeap(true); Check(n.phase==8 && n.walking && n.booster.IsBoosterFiring());
                    Time.frameCount+=900; Check(ResumeHeldLeap() && n.move==direction);
                    Time.time+=.5f; n.UpdateLeap();
                    Check(n.phase==2 && n.booster.starts==1 && n.booster.stops==0);
                }
                if(end=="checkpoint") {FreezeLeap(true);FreezeLeap(false);Check(!ResumeHeldLeap() && n.phase==6);}
                else
                {
                    if(end=="land")n.player.ground=true;
                    if(end=="water")PlayerState.wet=true;
                    if(end=="timeout")Time.time=5.1f;
                    n.UpdateLeap();
                    Check(n.phase==3 && n.mailbox.issue==(end=="water"?4:end=="timeout"?5:0));
                }
                Check(!n.leaping && n.booster.stops==1);
            }
            // EP06-c pointed at rock for which there was no standing-surface fix.
            foreach (bool assess in new[]{true,false})
            {
                var n=instance=new PointNavigation();
                Time.time=0; Time.frameCount=10;
                n.BeginLeap(assess,false,new RaycastHit(),Vector3.zero,new Vector3(.4f,0f,1f));
                if (assess) { Check(n.phase==5 && !n.walking); continue; }
                Check(n.leaping && n.phase==2);
                Time.time=.24f; Time.frameCount+=15; n.UpdateLeap();
                Check(n.jumpReleasedFrame==Time.frameCount+1 && n.move.x>0 && n.move.y>0);
                float launch=8f; LimitSelectedLaunch(ref launch); Check(launch==8f);
                n.player.ground=false; Time.frameCount++; n.UpdateLeap();
                Check(n.lifted && n.liftInput>0 && n.mailbox.issue==6);
                Time.time=1.46f; n.UpdateLeap(); Check(n.phase==3 && !n.walking);
            }
            foreach(float scale in new[]{.2f,.6f,.8f,1f,1.8f,2f,2.5f})
                foreach(bool fixedLaunch in new[]{false,true}) TestGravity(scale,fixedLaunch);
            float manual=8f;
            LimitSelectedLaunch(ref manual);
            Check(manual==8f);
        }
    }
}
