using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace LocalOuterWildsControl
{
    // A short look from the swimmer's present position. No scene search or object labels.
    internal sealed class ShoreSurvey
    {
        [Serializable] internal sealed class Reading
        {
            public string state;
            public int yaw;
            public float distance;
            public bool stalled;
            public bool rise_first;
        }

        private static readonly FieldInfo activeVolumes = typeof(Detector).GetField("_activeVolumes",
            BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly int[] bearings = {0,-15,15,-30,30,-45,45};
        private static readonly float[] ranges = {0.8f,1.35f,2f,2.8f,3.7f,4.8f,6.2f,8f,10f};
        private readonly RaycastHit[] hits = new RaycastHit[32];
        private readonly Collider[] overlaps = new Collider[24];
        private Transform swimmer, trackingWall;
        private Vector3 startPosition, startHeading;
        private float startTime, previousEnd = -100f;
        private bool tracking;
        private int failedSteps;

        private bool Own(Collider c) { return c.transform.IsChildOf(swimmer); }

        private bool First(Vector3 from, Vector3 direction, float length, out RaycastHit nearest)
        {
            nearest = new RaycastHit();
            int count = Physics.RaycastNonAlloc(from,direction,hits,length,OWLayerMask.physicalMask,
                                               QueryTriggerInteraction.Ignore);
            if (count == hits.Length) return false;
            float best = float.PositiveInfinity;
            for (int i=0;i<count;i++)
                if (!Own(hits[i].collider) && hits[i].distance<best) { nearest=hits[i]; best=nearest.distance; }
            return nearest.collider!=null;
        }

        private bool Room(Vector3 low, Vector3 high, float radius)
        {
            int count = Physics.OverlapCapsuleNonAlloc(low,high,radius,overlaps,OWLayerMask.physicalMask,
                                                       QueryTriggerInteraction.Ignore);
            for (int i=0;i<count;i++) if (!Own(overlaps[i])) return false;
            return count<overlaps.Length;
        }

        private bool Passage(Vector3 low, Vector3 high, float radius, Vector3 delta)
        {
            if (!Room(low,high,radius) || !Room(low+delta,high+delta,radius)) return false;
            if (delta.sqrMagnitude<0.001f) return true;
            int count=Physics.CapsuleCastNonAlloc(low,high,radius,delta.normalized,hits,delta.magnitude,
                OWLayerMask.physicalMask,QueryTriggerInteraction.Ignore);
            for (int i=0;i<count;i++) if (!Own(hits[i].collider)) return false;
            return count<hits.Length;
        }

        internal static bool LowBank(float exposed, float upNormal)
        {
            return exposed>=0.03f && exposed<=0.85f && upNormal>=0.67f;
        }

        private static WaveHeightCalculator Waves(FluidDetector detector)
        {
            var volumes=detector==null || activeVolumes==null ? null : activeVolumes.GetValue(detector) as List<EffectVolume>;
            if (volumes!=null) foreach (var volume in volumes)
            {
                var water=volume as FluidVolume;
                if (water!=null && water.GetFluidType()==FluidVolume.Type.WATER)
                {
                    var waves=water.GetComponent<WaveHeightCalculator>();
                    if (waves!=null) return waves;
                }
            }
            return null;
        }

        private bool Footprint(Vector3 foot, Vector3 up, Vector3 way, float r)
        {
            Vector3 side=Vector3.Cross(up,way);
            for (int i=0;i<3;i++)
            {
                Vector3 offset=(i==0 ? way : i==1 ? side : -side)*r;
                RaycastHit support;
                if (!First(foot+offset+up*0.55f,-up,1.1f,out support) ||
                    Vector3.Dot(support.normal,up)<0.60f || Mathf.Abs(Vector3.Dot(support.point-foot,up))>0.4f)
                    return false;
            }
            return true;
        }

        private bool Bank(OWCamera cam,WaveHeightCalculator waves,Vector3 up,Vector3 way,float distance,
                          Vector3 low,Vector3 high,float radius,float height, out bool riseFirst)
        {
            Vector3 eye=cam.transform.position;
            Vector3 surface=waves.GetWavePosition(eye+way*distance);
            RaycastHit h;
            riseFirst=false;
            if (!First(surface+up*1.25f,-up,1.65f,out h) ||
                !LowBank(Vector3.Dot(h.point-waves.GetWavePosition(h.point),up),Vector3.Dot(h.normal,up))) return false;
            var ship=Locator.GetShipBody();
            if (ship!=null && h.collider.transform.IsChildOf(ship.transform)) return false;
            Vector3 foot=h.point;
            Vector3 mark=foot+up*0.12f, screen=cam.WorldToViewportPoint(mark), sight=mark-eye;
            if (screen.z<=0f || screen.x<0.03f || screen.x>0.97f || screen.y<0.03f || screen.y>0.97f) return false;
            int count=Physics.RaycastNonAlloc(eye,sight.normalized,hits,Mathf.Max(0f,sight.magnitude-0.10f),
                                              OWLayerMask.physicalMask,QueryTriggerInteraction.Ignore);
            if (count==hits.Length) return false;
            for (int i=0;i<count;i++) if (!Own(hits[i].collider)) return false;
            if (!Footprint(foot,up,way,radius)) return false;
            Vector3 standLow,standHigh;
            WalkingGround.BodyEnds(foot,up,radius,height,out standLow,out standHigh);
            if (!Room(standLow,standHigh,radius)) return false;
            Vector3 delta=standLow-low;
            if (Passage(low,high,radius,delta)) return true;
            Vector3 lift=up*Mathf.Clamp(Vector3.Dot(delta,up),0f,1.35f);
            riseFirst=lift.sqrMagnitude>0.04f && Passage(low,high,radius,lift) &&
                      Passage(low+lift,high+lift,radius,delta-lift);
            return riseFirst;
        }

        internal static bool FailedPush(float seconds,float forward,float sideways)
        {
            return seconds>=0.30f && seconds<=1.65f && Mathf.Abs(forward)<0.14f && sideways<0.24f;
        }

        private bool Track(string phase,Vector3 eye,Vector3 heading,Vector3 up)
        {
            if (phase!="start" && phase!="after") return false;
            RaycastHit front;
            Transform wall=null;
            if (First(eye,heading,2.6f,out front) && Vector3.Dot(front.normal,heading)<-0.4f &&
                Mathf.Abs(Vector3.Dot(front.normal,up))<0.65f)
            {
                var body=front.collider.GetComponentInParent<OWRigidbody>();
                wall=body==null ? front.collider.transform : body.transform;
            }
            float now=Time.time;
            if (phase=="start")
            {
                if (wall==null || wall!=trackingWall || now<previousEnd || now-previousEnd>1.5f ||
                    Vector3.Dot(wall.InverseTransformDirection(heading),startHeading)<0.9f) failedSteps=0;
                trackingWall=wall;
                tracking=wall!=null;
                if (tracking)
                {
                    startPosition=wall.InverseTransformPoint(eye);
                    startHeading=wall.InverseTransformDirection(heading);
                    startTime=now;
                }
                return false;
            }
            if (!tracking || wall==null || wall!=trackingWall) { tracking=false; failedSteps=0; return false; }
            tracking=false;
            Vector3 move=wall.TransformVector(wall.InverseTransformPoint(eye)-startPosition);
            Vector3 bearing=wall.TransformDirection(startHeading);
            bool failed=Vector3.Dot(bearing,heading)>0.9f && FailedPush(now-startTime,
                Vector3.Dot(move,bearing),Vector3.ProjectOnPlane(move,bearing).magnitude);
            failedSteps=failed ? failedSteps+1 : 0;
            previousEnd=now;
            return failedSteps>=2;
        }

        internal Reading Read(string phase)
        {
            var result=new Reading { state="unavailable" };
            var p=Locator.GetPlayerController();
            var body=Locator.GetPlayerBody();
            var cam=Locator.GetPlayerCamera();
            if (!CapturePause.IsFrozen || p==null || cam==null || body==null || cam!=Locator.GetActiveCamera() ||
                PlayerState.IsInsideShip() || PlayerState.IsDead() || PlayerState.IsAttached() ||
                !OWInput.IsInputMode(InputMode.Character | InputMode.ScopeZoom)) return result;
            if (swimmer!=p.transform || phase=="reset" || phase=="clear") { tracking=false; failedSteps=0; }
            swimmer=p.transform;
            if (phase=="clear") { result.state="tracking"; return result; }
            var fluid=body.GetAttachedFluidDetector();
            bool wet=PlayerState.IsCameraUnderwater() || (fluid!=null && fluid.InFluidType(FluidVolume.Type.WATER));
            var waves=wet ? Waves(fluid) : null;
            Vector3 up=p.transform.up, eye=cam.transform.position;
            if (p.IsGrounded() && (!wet || (waves!=null && !waves.IsPointBelowWaves(p.GetGroundContactPoint()))))
            { result.state="ashore"; tracking=false; failedSteps=0; return result; }
            if (!wet) { result.state="out_of_water"; tracking=false; failedSteps=0; return result; }
            Vector3 forward=Vector3.ProjectOnPlane(cam.transform.forward,up).normalized;
            if (forward.sqrMagnitude<0.5f) forward=p.transform.forward;
            result.stalled=Track(phase,eye,forward,up);
            if (phase=="start") { result.state="tracking"; return result; }
            float radius,height;
            WalkingGround.Dimensions(p,out radius,out height);
            // Keep the probe centred on the swimmer and align its clearance with local gravity.
            Vector3 feet=body.GetWorldCenterOfMass()-up*(height*0.5f);
            Vector3 low,high;
            WalkingGround.BodyEnds(feet,up,radius,height,out low,out high);
            if (waves!=null && Vector3.Dot(waves.GetWavePosition(eye)-eye,up)<1.8f)
            {
                float best=float.PositiveInfinity;
                foreach (float distance in ranges) foreach (int yaw in bearings)
                {
                    float score=distance+0.035f*Mathf.Abs(yaw);
                    if (score>=best) continue;
                    Vector3 way=Quaternion.AngleAxis(yaw,up)*forward;
                    bool riseFirst;
                    if (!Bank(cam,waves,up,way,distance,low,high,radius,height,out riseFirst)) continue;
                    best=score; result.state="bank"; result.yaw=yaw; result.distance=distance; result.rise_first=riseFirst;
                }
                if (result.state=="bank") return result;
            }
            bool canRise=Passage(low,high,radius,up*1.1f);
            bool below=waves!=null && waves.IsPointBelowWaves(eye+up*0.35f);
            result.state=canRise ? (below ? "rise" : "look_along") : "head_blocked";
            if (!canRise) foreach (int yaw in new int[] {-35,35})
            {
                Vector3 delta=Quaternion.AngleAxis(yaw,up)*forward*1.2f;
                var projection=cam.WorldToViewportPoint(eye+delta);
                if (projection.z>0f && projection.x>0.02f && projection.x<0.98f &&
                    projection.y>0.02f && projection.y<0.98f && Passage(low,high,radius,delta))
                { result.yaw=yaw; break; }
            }
            return result;
        }
    }
}
