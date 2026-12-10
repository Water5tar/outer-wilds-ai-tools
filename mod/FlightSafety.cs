using System;
using System.IO.MemoryMappedFiles;
using HarmonyLib;
using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed partial class LocalFlight
    {
        // Only ordinary exterior bodies; do not enumerate objects, places or contacts behind them.
        private static readonly AstroObject.Name[] exterior={
            AstroObject.Name.Sun,AstroObject.Name.CaveTwin,AstroObject.Name.TowerTwin,AstroObject.Name.TimberHearth,
            AstroObject.Name.TimberMoon,AstroObject.Name.BrittleHollow,AstroObject.Name.VolcanicMoon,
            AstroObject.Name.GiantsDeep,AstroObject.Name.DarkBramble,AstroObject.Name.Comet};
        private MemoryMappedFile routeMap;
        private MemoryMappedViewAccessor routeBox;
        private OWRigidbody routeShip;
        private Autopilot routePilot;
        private ReferenceFrame cruiseLock;
        private readonly RaycastHit[] routeHits=new RaycastHit[64];
        private int routeFrame,side,routeReason,lastWarningReason;
        private float groundMargin,aimAngle,nextSurvey;
        private Vector3 departureAxes;
        private bool RequestedAlignment {get {return routeBox!=null &&
            routeBox.ReadInt64(296)>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();}}
        private long lastWarningMillis,lastRouteRequest;
        private byte[] lastWarningUtf8;
        private int approachObstacle;
        private float outward,upAlignment,obstacleClosing;
        private LandingPadManager routeGear;
        private bool inAtmosphere,overheadBlocked;
        private void InitRoute()
        {
            routeMap=MemoryMappedFile.CreateOrOpen("Local\\CodexOuterWildsRoute",576);
            routeBox=routeMap.CreateViewAccessor();
            routeBox.Write(4,System.Diagnostics.Process.GetCurrentProcess().Id);
            harmony.Patch(AccessTools.Method(typeof(Autopilot),"FlyToDestination",new[]{typeof(ReferenceFrame)}),
                prefix:new HarmonyMethod(typeof(LocalFlight),"AllowNativeCruise"));
            routeBox.Write(0,0x52544501);
        }
        private void CloseRoute()
        {
            if(routeBox!=null){routeBox.Write(0,0);routeBox.Dispose();}
            if(routeMap!=null)routeMap.Dispose();
        }
        private static bool AllowNativeCruise(Autopilot __instance,ReferenceFrame __0,ref bool __result)
        {
            var f=instance;
            if(f==null || Locator.GetShipBody()==null || __instance.GetComponentInParent<OWRigidbody>()!=Locator.GetShipBody()) return true;
            int reason=f.SurveyRoute(__0,false);
            if(reason==FlightRules.Clear){f.cruiseLock=__0;return true;}
            f.WarnRoute(reason);
            __result=false;
            return false;
        }
        private void WarnRoute(int reason)
        {
            lastWarningReason=reason;
            lastWarningMillis=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lastWarningUtf8=System.Text.Encoding.UTF8.GetBytes(FlightRules.Message(reason,side,groundMargin,aimAngle));
        }
        private void WriteRouteMessages(long nowMillis)
        {
            // Offset 48 is the recent-event flag. The actor can still read the last receipt after it expires.
            routeBox.Write(48,nowMillis-lastWarningMillis<3000 ? lastWarningReason : 0);
            var current=System.Text.Encoding.UTF8.GetBytes(FlightRules.Message(routeReason,side,groundMargin,aimAngle));
            routeBox.Write(72,current.Length);routeBox.WriteArray(76,current,0,current.Length);
            if(lastWarningUtf8==null)return;
            routeBox.Write(304,lastWarningMillis);routeBox.Write(312,lastWarningUtf8.Length);
            routeBox.WriteArray(316,lastWarningUtf8,0,lastWarningUtf8.Length);
        }
        private static int BearingSide(Transform hull,Vector3 offset)
        {
            var v=hull.InverseTransformDirection(offset.normalized);
            if(Mathf.Max(Mathf.Abs(v.x),Mathf.Abs(v.y))<.055f && v.z>0f)return 0;
            return Mathf.Abs(v.x)>=Mathf.Abs(v.y)?(v.x<0?1:2):(v.y>0?3:4);
        }
        private bool PhysicalObstacle(Vector3 origin,Vector3 direction,float length,OWRigidbody target,float width,out float closing)
        {
            closing=0f;
            if(length<=0f)return false;
            int n=Physics.SphereCastNonAlloc(origin,width,direction,routeHits,length,OWLayerMask.physicalMask,QueryTriggerInteraction.Ignore);
            float nearest=float.MaxValue;
            for(int i=0;i<n;i++){
                var c=routeHits[i].collider;
                if(c==null || c.transform.IsChildOf(routeShip.transform))continue;
                var body=c.GetComponentInParent<OWRigidbody>();
                if(body==routeShip || body==Locator.GetPlayerBody() || (target!=null && body==target))continue;
                if(routeHits[i].distance>=nearest)continue;
                nearest=routeHits[i].distance;
                Vector3 motion=body==null?Vector3.zero:body.GetPointVelocity(routeHits[i].point);
                closing=Vector3.Dot(routeShip.GetVelocity()-motion,direction);
            }
            return nearest<float.MaxValue || n==routeHits.Length;
        }
        private int SurveyRoute(ReferenceFrame target,bool flying)
        {
            groundMargin=float.MaxValue;aimAngle=180f;side=0;approachObstacle=0;overheadBlocked=false;inAtmosphere=false;
            if(!OWInput.IsInputMode(InputMode.ShipCockpit) || OWInput.IsPressed(InputLibrary.freeLook,0f))return FlightRules.View;
            var ship=Locator.GetShipBody();
            if(ship==null)return FlightRules.Unknown;
            if(ship!=routeShip){
                routeShip=ship;routePilot=ship.GetComponentInChildren<Autopilot>();
                routeGear=ship.GetComponentInChildren<LandingPadManager>();
            }
            var hull=ship.transform;
            Vector3 p=ship.GetWorldCenterOfMass();
            var fluid=ship.GetAttachedFluidDetector();
            inAtmosphere=fluid!=null && (fluid.InFluidType(FluidVolume.Type.AIR) || fluid.InFluidType(FluidVolume.Type.WATER));
            var targetBody=target==null?null:target.GetOWRigidBody();
            Vector3 delta=target==null?hull.forward*400f:target.GetPosition()-p;
            var dir=delta.normalized;
            float length=Mathf.Max(0f,delta.magnitude-(target==null?0f:target.GetAutopilotArrivalDistance()));
            aimAngle=Vector3.Angle(hull.forward,dir);

            int obstacle=FlightRules.Clear;
            float first=float.MaxValue;bool low=false;int bodies=0;
            OWRigidbody nearest=null,blockingBody=null;Vector3 radial=Vector3.zero;
            departureAxes=Vector3.zero;
            foreach(var name in exterior){
                var astro=Locator.GetAstroObject(name);
                var body=astro==null?null:astro.GetOWRigidbody();
                var frame=body==null?null:body.GetReferenceFrame();
                if(frame==null)continue;
                float radius=frame.GetBracketsRadius();
                if(name==AstroObject.Name.Sun && Locator.GetSunController()!=null)radius=Locator.GetSunController().GetSurfaceRadius();
                if(!(radius>0f))continue;
                bodies++;
                Vector3 offset=frame.GetPosition()-p;
                float margin=offset.magnitude-radius;
                if(margin<groundMargin){
                    groundMargin=margin;nearest=body;radial=-offset.normalized;
                    outward=Vector3.Dot(ship.GetVelocity()-body.GetPointVelocity(p),-offset.normalized);
                    upAlignment=Vector3.Dot(hull.up,-offset.normalized);
                }
                if(margin<FlightRules.MinimumHeight && !(flying && body==targetBody))low=true;
                if(body==targetBody)continue;
                float along=Vector3.Dot(offset,dir);
                // Leave a ship-width plus up to two seconds of transverse motion on each side.
                float padding=30f+Mathf.Min(170f,2f*Vector3.ProjectOnPlane(body.GetVelocity()-ship.GetVelocity(),dir).magnitude);
                float cross=(offset-dir*along).sqrMagnitude;
                if(!FlightRules.Intersects(along,cross,length,radius+padding))continue;
                float entry=along-Mathf.Sqrt(Mathf.Max(0f,(radius+padding)*(radius+padding)-cross));
                if(entry<first){
                    blockingBody=body;first=entry;obstacle=name==AstroObject.Name.Sun?FlightRules.Sun:FlightRules.Body;
                    side=BearingSide(hull,offset);
                    obstacleClosing=Vector3.Dot(ship.GetVelocity()-body.GetVelocity(),offset.normalized);
                }
            }
            // The stock centre of mass is below the cabin. Probe from the roof so the pad
            // under the landing feet cannot register as an obstacle above the ship.
            float ceilingClosing;
            overheadBlocked=PhysicalObstacle(hull.position+hull.up*3.5f,hull.up,45f,null,3.5f,out ceilingClosing);
            if(obstacle==FlightRules.Clear && PhysicalObstacle(p,dir,length,targetBody,6f,out obstacleClosing)){
                obstacle=FlightRules.Terrain;side=BearingSide(hull,dir);
            }
            if(obstacle==FlightRules.Clear)side=BearingSide(hull,delta);
            approachObstacle=obstacle;
            if(!flying && nearest!=null && nearest!=targetBody && target!=null && target.GetAllowAutopilot() &&
               !low && !inAtmosphere && !overheadBlocked && (obstacle==FlightRules.Clear || (obstacle==FlightRules.Body && blockingBody==nearest)) &&
               FlightRules.NeedsDeparture(groundMargin,outward,Vector3.Dot(dir,radial),blockingBody==nearest))
            {
                // Keep the launch body below the ship while moving round its limb.
                var tangent=Vector3.ProjectOnPlane(dir,radial);
                if(tangent.sqrMagnitude<.01f)tangent=Vector3.ProjectOnPlane(hull.right,radial);
                var desired=radial*55f+tangent.normalized*65f;
                var relative=ship.GetVelocity()-nearest.GetPointVelocity(p);
                departureAxes=Vector3.ClampMagnitude(hull.InverseTransformDirection(desired-relative)*.09f,1f);
                return FlightRules.Departure;
            }
            return FlightRules.Decide(true,bodies>0 && routePilot!=null,low || inAtmosphere,
                target!=null && target.GetAllowAutopilot(),obstacle);
        }
        private void PublishRoute()
        {
            if(routeBox==null || CapturePause.IsFrozen || Time.unscaledTime<nextSurvey)return;
            nextSurvey=Time.unscaledTime+.06f;
            bool cockpit=OWInput.IsInputMode(InputMode.ShipCockpit);
            bool flying=routePilot!=null && routePilot.IsFlyingToDestination();
            routeReason=SurveyRoute(cockpit?Locator.GetReferenceFrame(true):null,flying);
            if(cockpit && approachObstacle!=FlightRules.Clear && routeGear!=null &&
               FlightRules.WarnOnApproach(routeGear.IsLanded(),flying,obstacleClosing))WarnRoute(approachObstacle);
            // Also surface a refused physical X, even if the stock HUD rejects it before FlyToDestination.
            var key=UnityEngine.InputSystem.Keyboard.current;
            if(cockpit && !flying && key!=null && key.xKey.isPressed && routeReason!=FlightRules.Clear)WarnRoute(routeReason);
            routeBox.Write(8,++routeFrame);
            routeBox.Write(12,routeReason);routeBox.Write(16,groundMargin);routeBox.Write(20,aimAngle);
            routeBox.Write(24,side);routeBox.Write(28,inAtmosphere?1:0);routeBox.Write(32,flying?1:0);
            routeBox.Write(36,overheadBlocked?1:0);routeBox.Write(52,cockpit?1:0);
            routeBox.Write(60,FlightRules.LiftStroke(groundMargin,outward,inAtmosphere));
            routeBox.Write(288,outward);routeBox.Write(292,upAlignment);

            long request=routeBox.ReadInt64(64);
            if(request!=lastRouteRequest && cockpit && routeReason!=FlightRules.Clear)WarnRoute(routeReason);
            lastRouteRequest=request;
            long nowMillis=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            routeBox.Write(40,nowMillis);
            WriteRouteMessages(nowMillis);
            routeBox.Write(56,routeFrame);
        }
    }
}
