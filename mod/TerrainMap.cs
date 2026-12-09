using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Threading;
using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed class TerrainMap : MonoBehaviour
    {
        private const int Cols = 56, Rows = 60, Version = 0x4F575431;
        internal const byte Unseen=0, Same=1, Higher=2, Lower=3, Drop=4, Wall=5, Water=6, Open=7;
        private const short HiddenDepth = -32000;
        // Try lower sight lines before the existing high-platform and downhill views.
        private static readonly float[] sightLifts={0f,-0.55f,-1.1f,3.2f,-2.2f};
        private MemoryMappedFile map;
        private MemoryMappedViewAccessor channel;
        private long handled;
        private readonly byte[] cells = new byte[Cols * Rows * 4];
        private readonly RaycastHit[] hits = new RaycastHit[32];
        private Transform actor;
        private static readonly FieldInfo activeVolumes = typeof(Detector).GetField("_activeVolumes",
            BindingFlags.Instance | BindingFlags.NonPublic);

        internal struct Cell
        {
            internal byte kind, flags;
            internal short heightCm;
            internal Cell(byte kind, byte flags, short height)
            { this.kind=kind; this.flags=flags; heightCm=height; }
        }

        internal struct Hit
        {
            internal Vector3 point, normal;
            internal float distance;
        }
        internal delegate bool Cast(Vector3 from, Vector3 direction, float length, out Hit hit);
        internal delegate bool WaterProbe(Vector3 top, Vector3 up, float depth, out Hit hit);

        internal struct Frame
        {
            internal Vector3 foot, eye, up, right, forward, center;
            internal float radius, eyeOffset, halfFov;
            internal bool zeroG, grounded;
            private float clearBelowEye;

            internal void PrepareBodyViews(Cast cast)
            {
                // All columns share these origins. Prove the path down the body once per scan.
                clearBelowEye=zeroG ? 0f : Mathf.Clamp(eyeOffset-0.15f,0f,1.1f);
                Hit hit;
                if (clearBelowEye>0f && cast(eye,-up,clearBelowEye,out hit))
                    clearBelowEye=Mathf.Max(0f,hit.distance-0.01f);
            }

            internal bool CanLowerEye(float depth) { return depth<=clearBelowEye; }

            internal float Height(Vector3 point)
            {
                return radius > 0f ? (point-center).magnitude-radius : Vector3.Dot(point-foot,up);
            }

            internal Vector3 Column(Vector3 horiz, out Vector3 cellUp)
            {
                cellUp=up;
                if (radius<=0f) return foot+horiz;
                float angle=horiz.magnitude/radius;
                Vector3 radial=(foot-center).normalized;
                cellUp=radial*Mathf.Cos(angle)+Vector3.ProjectOnPlane(horiz,radial).normalized*Mathf.Sin(angle);
                return center+radius*cellUp;
            }
        }

        private static byte Coverage(float x, float z, float halfFov)
        {
            float r2=x*x+z*z;
            int around=r2<=100f ? 1 : 0;
            bool ahead=z>0f && r2<=400f && Mathf.Abs(Mathf.Atan2(x,z)*Mathf.Rad2Deg)<=halfFov;
            return (byte)(around | (ahead ? 2 : 0));
        }

        internal static bool InCoverage(float x, float z, float halfHorizFovDeg)
        { return Coverage(x,z,halfHorizFovDeg)!=0; }

        private static Cell Surface(float dh, float nUp, byte flags, bool eyeHit)
        {
            byte kind;
            if (nUp<0.68f) kind=eyeHit || dh>=-0.45f ? Wall : Drop;
            else if (dh < -2.2f) kind=Drop;
            else if (dh < -0.55f) kind=Lower;
            else kind=dh>0.55f ? Higher : Same;
            if (nUp>=0.68f) flags|=4;
            return new Cell(kind,flags,Centimeters(dh));
        }

        private static short Centimeters(float dh)
        { return (short)Mathf.Clamp(Mathf.RoundToInt(dh*100f),-32000,32000); }

        internal static Cell SampleCell(Frame f, float x, float z, Cast cast, WaterProbe water)
        {
            byte flags=Coverage(x,z,f.halfFov);
            Cell hidden=new Cell(Unseen,flags,0);
            if (flags==0) return hidden;
            if (f.grounded && !f.zeroG && x*x+z*z<0.35f*0.35f) return new Cell(Same,(byte)(flags|4),0);

            Vector3 cellUp;
            Vector3 column=f.Column(f.right*x+f.forward*z,out cellUp);
            Vector3 colEye=column+cellUp*f.eyeOffset;
            Cell blocked=hidden;
            Hit h;
            for (int attempt=0; attempt<sightLifts.Length; attempt++)
            {
                bool bodyView=attempt==1 || attempt==2;
                float lift=sightLifts[attempt];
                Vector3 origin=f.eye;
                if (bodyView)
                {
                    if (!f.CanLowerEye(-lift)) continue;
                    origin+=f.up*lift;
                }
                Vector3 airPoint=colEye+cellUp*lift;
                Vector3 delta=airPoint-origin;
                float d=delta.magnitude;
                if (d>=0.001f && cast(origin,delta/d,d+0.35f,out h))
                {
                    bool near=h.distance>=d-0.42f;
                    if (f.zeroG) return near ? new Cell(Wall,flags,0) : hidden;
                    if (near)
                    {
                        var face=Surface(f.Height(h.point),Vector3.Dot(h.normal,cellUp),flags,true);
                        if (face.kind!=Wall) return face;
                        if (blocked.kind==Unseen) blocked=face;
                    }
                    continue;
                }
                if (f.zeroG) return new Cell(Open,flags,0);
                Cell floor=VisibleFloor(f,column,cellUp,airPoint,origin,flags,!bodyView,cast,water);
                if (floor.kind!=Unseen) return floor;
            }
            return blocked;
        }

        private static Cell VisibleFloor(Frame f,Vector3 column,Vector3 cellUp,Vector3 airPoint,Vector3 origin,
                                         byte flags,bool checkRail,Cast cast,WaterProbe water)
        {
            Hit h;
            // A narrow rail can sit below the clear eye ray and above the floor ray.
            Vector3 chest=column+cellUp*(f.eyeOffset*0.65f)-origin;
            float chestDistance=chest.magnitude;
            if (checkRail && chestDistance>0.001f && cast(origin,chest/chestDistance,chestDistance+0.35f,out h) &&
                h.distance>=chestDistance-0.42f && Mathf.Abs(Vector3.Dot(h.normal,cellUp))<0.68f)
                return new Cell(Wall,flags,Centimeters(f.Height(h.point)));

            float liftRoom=2.5f;
            if (cast(airPoint,cellUp,3f,out h))
            {
                flags|=8;
                liftRoom=Mathf.Clamp(h.distance-0.15f,0f,2.5f);
            }
            Vector3 top=airPoint+cellUp*liftRoom;
            float depth=liftRoom+f.eyeOffset+12f;
            bool ground=cast(top,-cellUp,depth,out h);
            Hit surface=new Hit();
            bool wet=water!=null && water(top,cellUp,ground ? h.distance : depth,out surface);
            if (wet) h=surface;
            else if (!ground) return new Cell(Drop,flags,HiddenDepth);

            float dh=f.Height(h.point);
            Vector3 sight=h.point+cellUp*0.12f-origin;
            float length=sight.magnitude;
            Hit obstacle;
            if (length>0.001f && cast(origin,sight/length,length,out obstacle))
                return !wet && dh < -1.2f ? new Cell(Drop,flags,HiddenDepth) : new Cell(Unseen,(byte)(flags&3),0);
            if (wet) return new Cell(Water,flags,Centimeters(dh));
            return Surface(dh,Vector3.Dot(h.normal,cellUp),(byte)(flags|4),false);
        }

        private bool First(Vector3 from, Vector3 dir, float length, out Hit hit)
        {
            hit=new Hit();
            var buffer=hits;
            int count=Physics.RaycastNonAlloc(from,dir,buffer,length,OWLayerMask.physicalMask,QueryTriggerInteraction.Ignore);
            if (count==buffer.Length)
            {
                // NonAlloc may omit the nearest wall when full.
                buffer=Physics.RaycastAll(from,dir,length,OWLayerMask.physicalMask,QueryTriggerInteraction.Ignore);
                count=buffer.Length;
            }
            float best=float.PositiveInfinity;
            for (int i=0;i<count;i++)
            {
                var h=buffer[i];
                if (h.distance>=best || h.collider.transform.IsChildOf(actor)) continue;
                best=h.distance;
                hit=new Hit {distance=best,point=h.point,normal=h.normal};
            }
            return best<float.PositiveInfinity;
        }

        // Only check the current detector and columns already reached by a sight ray.
        private struct WaterSurface
        {
            internal FluidVolume volume;
            internal WaveHeightCalculator waves;
            internal FlatFluidVolume flat;
        }
        private readonly List<WaterSurface> waters=new List<WaterSurface>();
        private readonly Collider[] volumeHits=new Collider[24];
        private readonly HashSet<Collider> checkedVolumes=new HashSet<Collider>();
        private void AddWater(FluidVolume volume)
        {
            if (volume==null || !volume.isActiveAndEnabled || volume.GetFluidType()!=FluidVolume.Type.WATER) return;
            foreach (var item in waters) if (item.volume==volume) return;
            var waves=volume.GetComponent<WaveHeightCalculator>();
            var flat=volume as FlatFluidVolume;
            if (waves!=null || flat!=null) waters.Add(new WaterSurface {volume=volume,waves=waves,flat=flat});
        }

        private void BeginWaterScan(OWRigidbody body)
        {
            waters.Clear();
            checkedVolumes.Clear();
            var detector=body.GetAttachedFluidDetector();
            var active=detector==null || activeVolumes==null ? null : activeVolumes.GetValue(detector) as List<EffectVolume>;
            if (active!=null) foreach (var v in active) AddWater(v as FluidVolume);
        }

        private static bool ContainsWater(FluidVolume volume, Vector3 point)
        {
            var trigger=volume.GetOWTriggerVolume();
            if (trigger==null) return false;
            var custom=trigger.GetOWCustomCollider();
            if (custom!=null) return custom.IsPointInCollider(point);
            var shape=trigger.GetShape();
            if (shape!=null) return shape.PointInside(point);
            var item=trigger.GetOWCollider();
            var c=item==null ? null : item.GetCollider();
            return (c is SphereCollider || c is BoxCollider || c is CapsuleCollider) &&
                   (c.ClosestPoint(point)-point).sqrMagnitude<0.000001f;
        }

        private bool FirstWater(Vector3 top, Vector3 up, float depth, out Hit hit)
        {
            hit=new Hit();
            Vector3 bottom=top-up*depth;
            var nearby=volumeHits;
            int count=Physics.OverlapCapsuleNonAlloc(top,bottom,0.03f,nearby,OWLayerMask.effectVolumeMask,QueryTriggerInteraction.Collide);
            if (count==nearby.Length)
            {
                nearby=Physics.OverlapCapsule(top,bottom,0.03f,OWLayerMask.effectVolumeMask,QueryTriggerInteraction.Collide);
                count=nearby.Length;
            }
            for (int i=0;i<count;i++)
                if (checkedVolumes.Add(nearby[i])) AddWater(nearby[i].GetComponentInParent<FluidVolume>());
            bool found=false;
            foreach (var water in waters)
            {
                Vector3 point;
                if (water.waves!=null) point=water.waves.GetWavePosition(top);
                else
                {
                    Vector3 normal=water.flat.transform.up;
                    float alignment=Vector3.Dot(normal,up);
                    if (alignment<0.68f) continue;
                    point=top-up*(Vector3.Dot(top-water.flat.transform.position,normal)/alignment);
                }
                Vector3 delta=top-point;
                float d=Vector3.Dot(delta,up);
                if (d<0f || d>=depth || (delta-d*up).sqrMagnitude>0.25f*0.25f ||
                    !ContainsWater(water.volume,point-up*0.12f)) continue;
                depth=d;
                hit=new Hit {point=point,normal=up,distance=d};
                found=true;
            }
            return found;
        }

        private void Awake()
        {
            map=MemoryMappedFile.CreateOrOpen(@"Local\CodexOuterWildsTerrainMap",65536);
            channel=map.CreateViewAccessor();
            handled=channel.ReadInt64(0);
            channel.Write(16,0L);
            channel.Write(28,Version);
            channel.Write(36,Cols); channel.Write(40,Rows);
            channel.Write(44,0.5f); channel.Write(48,-14f); channel.Write(52,-10f);
            using (var process=Process.GetCurrentProcess()) channel.Write(24,process.Id);
        }

        private int Scan()
        {
            if (PlayerState.IsInsideShip()) return 2;
            var player=Locator.GetPlayerController();
            var body=Locator.GetPlayerBody();
            var cam=Locator.GetPlayerCamera();
            if (player==null || body==null || cam==null || cam!=Locator.GetActiveCamera() ||
                PlayerState.IsDead() || PlayerState.IsAttached()) return 3;
            if (!CapturePause.IsFrozen && !OWInput.IsInputMode(InputMode.Character | InputMode.ScopeZoom)) return 4;

            Frame f=new Frame();
            actor=player.transform;
            f.zeroG=PlayerState.InZeroG(); f.grounded=player.IsGrounded();
            var detector=body.GetAttachedForceDetector();
            Vector3 acc=detector==null ? Vector3.zero : detector.GetForceAcceleration();
            f.up=f.zeroG ? cam.transform.up : f.grounded || acc.sqrMagnitude<0.0001f ? actor.up : -acc.normalized;
            f.forward=Vector3.ProjectOnPlane(cam.transform.forward,f.up).normalized;
            if (f.forward.sqrMagnitude<0.5f) f.forward=Vector3.Cross(cam.transform.right,f.up).normalized;
            if (f.forward.sqrMagnitude<0.5f) return 3;
            f.right=Vector3.Cross(f.up,f.forward).normalized;
            f.eye=cam.transform.position;
            f.foot=f.eye;
            if (!f.zeroG)
            {
                float radius,height;
                WalkingGround.Dimensions(player,out radius,out height);
                f.foot=f.grounded ? actor.position+Vector3.Project(player.GetGroundContactPoint()-actor.position,f.up)
                                  : body.GetWorldCenterOfMass()-f.up*(height*0.5f);
                f.eyeOffset=Mathf.Max(0f,Vector3.Dot(f.eye-f.foot,f.up));
                var fields=detector==null || activeVolumes==null ? null : activeVolumes.GetValue(detector) as List<EffectVolume>;
                if (fields!=null) foreach (var field in fields)
                {
                    var g=field as GravityVolume;
                    if (g==null || !g.isActiveAndEnabled) continue;
                    Vector3 center=g.GetCenterPosition(), radial=f.foot-center;
                    float r=radial.magnitude;
                    if (r>=30f && r<=3000f && Vector3.Dot(radial.normalized,f.up)>0.9f)
                    { f.radius=r; f.center=center; break; }
                }
                BeginWaterScan(body);
            }
            f.halfFov=Mathf.Clamp(Mathf.Atan(Mathf.Tan(cam.fieldOfView*Mathf.Deg2Rad*0.5f)*cam.aspect)*Mathf.Rad2Deg,42f,55f);
            Cast cast=First;
            WaterProbe water=FirstWater;
            f.PrepareBodyViews(cast);
            for (int row=0;row<Rows;row++) for (int col=0;col<Cols;col++)
            {
                Cell c=SampleCell(f,-13.75f+col*0.5f,-9.75f+row*0.5f,cast,water);
                int i=4*(row*Cols+col);
                cells[i]=c.kind; cells[i+1]=c.flags;
                cells[i+2]=(byte)c.heightCm; cells[i+3]=(byte)(c.heightCm>>8);
            }
            channel.Write(56,f.halfFov); channel.Write(60,f.grounded ? 1f : 0f);
            channel.WriteArray(64,cells,0,cells.Length);
            return f.zeroG ? 1 : 0;
        }

        private void LateUpdate()
        {
            long id=channel.ReadInt64(0);
            if (id==handled || (id&1)!=0) return;
            int action=channel.ReadInt32(8);
            Thread.MemoryBarrier();
            if (id!=channel.ReadInt64(0)) return;
            handled=id;
            int status=3;
            try { if (action==1) status=Scan(); }
            catch (Exception) { status=3; }
            channel.Write(32,status);
            Thread.MemoryBarrier();
            channel.Write(16,id);
        }

        private void OnDestroy()
        {
            if (channel!=null) { channel.Write(24,0); channel.Write(28,0); channel.Dispose(); }
            if (map!=null) map.Dispose();
        }
    }
}
