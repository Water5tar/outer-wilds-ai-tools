using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace LocalOuterWildsControl
{
    internal static class TerrainMapFixture
    {
        private static void Check(bool ok, string name)
        { if (!ok) throw new Exception(name); }

        private static TerrainMap.Frame FloorFrame()
        {
            return new TerrainMap.Frame { up=Vector3.up, right=Vector3.right, forward=Vector3.forward,
                eye=new Vector3(0,1.6f,0), eyeOffset=1.6f, halfFov=50, grounded=true };
        }

        // Finite, double-sided planes. Each ray sees only its first intersection.
        private sealed class Room
        {
            internal float floor=0f, lip=float.PositiveInfinity, lowFloor=0f;
            internal float farBank=float.PositiveInfinity;
            internal float ceiling=float.PositiveInfinity, wall=float.PositiveInfinity;
            internal float wallBottom=-100f, wallTop=100f;
            internal float shelf=float.PositiveInfinity;
            internal int rays;
            private static void Plane(Vector3 from, Vector3 dir, float length, Vector3 normal, float offset,
                                      Func<Vector3,bool> bounds, ref TerrainMap.Hit nearest)
            {
                float dot=Vector3.Dot(dir,normal);
                if (Math.Abs(dot)<1e-6f) return;
                float distance=(offset-Vector3.Dot(from,normal))/dot;
                Vector3 point=from+dir*distance;
                if (distance>0.0001f && distance<=length && distance<nearest.distance && bounds(point))
                    nearest=new TerrainMap.Hit {distance=distance,point=point,normal=dot<0 ? normal : -normal};
            }

            internal bool Cast(Vector3 from, Vector3 dir, float length, out TerrainMap.Hit hit)
            {
                rays++;
                hit=new TerrainMap.Hit {distance=float.PositiveInfinity};
                Plane(from,dir,length,Vector3.up,floor,p=>p.z<lip,ref hit);
                if (!float.IsInfinity(lip))
                    Plane(from,dir,length,Vector3.up,lowFloor,p=>p.z>=lip && p.z<farBank,ref hit);
                if (!float.IsInfinity(farBank))
                    Plane(from,dir,length,Vector3.up,-1f,p=>p.z>=farBank,ref hit);
                if (!float.IsInfinity(ceiling))
                    Plane(from,dir,length,Vector3.up,ceiling,p=>true,ref hit);
                if (!float.IsInfinity(shelf))
                    Plane(from,dir,length,Vector3.up,shelf,p=>Math.Abs(p.z)<.5f,ref hit);
                if (!float.IsInfinity(wall))
                    Plane(from,dir,length,Vector3.forward,wall,p=>p.y>=wallBottom && p.y<=wallTop,ref hit);
                return !float.IsInfinity(hit.distance);
            }
        }

        private static TerrainMap.Cell Sample(Room room, float z)
        {
            var f=FloorFrame();
            f.PrepareBodyViews(room.Cast);
            return TerrainMap.SampleCell(f,0,z,room.Cast,null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Suite(string output, string passage)
        {
            var wire = Newtonsoft.Json.Linq.JObject.Parse(KnownBodies.EncodeReply(new KnownBodies.Reply {
                hud_targets = new[] {new KnownBodies.HudTarget {kind="ship", label="飞船", distance_m=24.3f}},
                air = new AirMotion.Reading {velocity=Vector3.right}, known = new string[0]
            }));
            Check((string)wire["hud_targets"][0]["kind"]=="ship" && (string)wire["hud_targets"][0]["label"]=="飞船",
                "HUD transmits nested target in the actual reply");
            var vec=(Newtonsoft.Json.Linq.JObject)wire["air"]["velocity"];
            Check(vec.Count==3 && (float)vec["x"]==1f && wire["shore"]==null, "field-only vector and absent readings");
            Check(Math.Abs(VisitedSpace.Coordinates(Vector3.left).y-90f)<0.001f,"east matches globe rotation");
            Check(Math.Abs(VisitedSpace.Coordinates(Vector3.right).y+90f)<0.001f,"west matches globe rotation");
            Check(Math.Abs(VisitedSpace.Coordinates(Vector3.up).x-90f)<0.001f,"north latitude");
            foreach (float latitude in new[]{-89.9f,-36f,-0.1f,0f,0.1f,41f,89.9f})
            foreach (float longitude in new[]{-179.9f,-70f,0f,84f,179.9f})
            {
                float a=latitude*Mathf.Deg2Rad, b=longitude*Mathf.Deg2Rad;
                var radial = new Vector3(-Mathf.Sin(b)*Mathf.Cos(a),Mathf.Sin(a),Mathf.Cos(b)*Mathf.Cos(a));
                var north = new Vector3(Mathf.Sin(b)*Mathf.Sin(a),Mathf.Cos(a),-Mathf.Cos(b)*Mathf.Sin(a));
                var east = new Vector3(-Mathf.Cos(b),0f,-Mathf.Sin(b));
                foreach (float altitude in new[]{100f,140f})
                {
                    var location = radial*altitude;
                    var coords = VisitedSpace.Coordinates(location);
                    Check(Math.Abs(coords.x-latitude)<0.001f && Math.Abs(coords.y-longitude)<0.001f,"local coordinates");
                    for (int h=0; h<360; h+=45)
                    {
                        var view=north*Mathf.Cos(h*Mathf.Deg2Rad)+east*Mathf.Sin(h*Mathf.Deg2Rad)+0.6f*radial;
                        var heading=VisitedSpace.CompassHeading(location,view);
                        Check(heading.HasValue && Math.Abs(Mathf.DeltaAngle(h,heading.Value))<0.01f,"tangent heading");
                    }
                    Check(!VisitedSpace.CompassHeading(location,radial).HasValue,"vertical view");
                }
            }
            Check(!VisitedSpace.CompassHeading(Vector3.up,Vector3.forward).HasValue,"north pole singularity");
            Check(!VisitedSpace.CompassHeading(Vector3.down,Vector3.forward).HasValue,"south pole singularity");
            var watch = new VisitedSpace.WalkHistory();
            object area = new object();
            for (int i=0;i<2600;i++)
            {
                watch.Observe(area,new Vector3(1f+(i%2)*0.25f,0,0),i*0.1f,i>=1600,0);
                if(i<2499) Check(!watch.remind,"idle and reading do not count as walking");
            }
            Check(watch.remind,"repeated travel for 90 active seconds");
            watch.Observe(area,Vector3.right,260f,true,1);
            Check(!watch.remind,"a new observation clears the hint");
            for (int i=0;i<2000;i++) watch.Observe(area,Vector3.right*(1+i*.2f),260.1f+i*.1f,true,1);
            Check(!watch.remind,"forward progress over fresh ground");
            foreach (float fov in new float[]{42,50,55})
            {
                Check(TerrainMap.InCoverage(-10,0,fov) && TerrainMap.InCoverage(0,-10,fov),"10 m inclusive");
                Check(TerrainMap.InCoverage(0,20,fov) && !TerrainMap.InCoverage(0,20.01f,fov),"20 m inclusive");
                Check(!TerrainMap.InCoverage(0,-10.01f,fov) && !TerrainMap.InCoverage(10.1f,0,fov),"rear and side limit");
                foreach (int sign in new int[]{-1,1})
                    foreach (float delta in new float[]{-.01f,.01f})
                    {
                        float a=(fov+delta)*Mathf.Deg2Rad;
                        Check(TerrainMap.InCoverage(sign*15*Mathf.Sin(a),15*Mathf.Cos(a),fov)==(delta<0),"FOV edge");
                    }
            }
            var room=new Room();
            var f=FloorFrame();
            f.PrepareBodyViews(room.Cast);
            Check(room.rays==1,"lower origins share a single clearance check per scan");
            room.rays=0;
            Check(TerrainMap.SampleCell(f,0,21,room.Cast,null).kind==TerrainMap.Unseen && room.rays==0,"outside coverage does no work");
            Check((TerrainMap.SampleCell(f,0,0,room.Cast,null).flags&4)!=0 && room.rays==0,"standing footprint");
            Check(TerrainMap.SampleCell(f,0,7,room.Cast,null).kind==TerrainMap.Same && room.rays==5,"open floor stays on the eye-level fast path");
            room.wall=3;
            Check(Sample(room,3).kind==TerrainMap.Wall,"wall face");
            var c=Sample(room,8);
            Check(c.kind==TerrainMap.Unseen && c.heightCm==0 && (c.flags&12)==0,"room hidden by wall");
            room.ceiling=3.5f; room.wall=float.PositiveInfinity;
            c=Sample(room,7);
            Check(c.kind==TerrainMap.Same && c.heightCm==0 && (c.flags&12)==12,"indoor floor under ceiling");
            var lowRoom=new Room {ceiling=1.92f,wall=1f,wallBottom=1.29f};
            foreach (float bottom in new[]{1.29f,.93f})
            {
                lowRoom.wallBottom=bottom;
                foreach (float z in new[]{.75f,1.25f,3f,7f,12f})
                    Check(Sample(lowRoom,z).kind==TerrainMap.Same,"floor under hanging face at "+bottom+", z="+z);
            }
            lowRoom.wallBottom=0f;
            Check(Sample(lowRoom,7).kind==TerrainMap.Unseen,"solid wall in the same low room");
            lowRoom.wallBottom=1.29f;
            WriteGrid(passage,lowRoom);
            lowRoom.shelf=1.4f;
            Check(Sample(lowRoom,7).kind==TerrainMap.Unseen,"lower view cannot start through a solid shelf");
            room.ceiling=float.PositiveInfinity; room.wall=3; room.wallTop=1.1f; room.wallBottom=.95f;
            Check(Sample(room,3).kind==TerrainMap.Wall,"chest-high rail");
            room=new Room {wall=2,wallTop=1.8f,lip=6.9f,lowFloor=2.3f};
            Check(Sample(room,7).kind==TerrainMap.Higher,"look over low wall at visible high platform");
            room.lowFloor=0;
            Check(Sample(room,7).kind==TerrainMap.Unseen,"floor behind low wall is occluded");
            room=new Room {lip=4,lowFloor=-4.5f};
            c=Sample(room,6);
            Check(c.kind==TerrainMap.Drop && c.heightCm==-32000 && (c.flags&4)==0,"lip conceals valley depth");
            room.lowFloor=-25;
            Check(Sample(room,8).heightCm==-32000,"open column without bottom");
            room=new Room(); f.zeroG=true; f.foot=f.eye; f.eyeOffset=0;
            Check(TerrainMap.SampleCell(f,0,5,room.Cast,null).kind==TerrainMap.Open,"open zero-g slice");
            room.wall=3;
            Check(TerrainMap.SampleCell(f,0,3,room.Cast,null).kind==TerrainMap.Wall,"zero-g wall");
            Check(TerrainMap.SampleCell(f,0,6,room.Cast,null).kind==TerrainMap.Unseen,"occluded zero-g");
            f=FloorFrame(); room=new Room {floor=-2};
            TerrainMap.WaterProbe water=delegate(Vector3 top,Vector3 up,float length,out TerrainMap.Hit hit) {
                hit=new TerrainMap.Hit {distance=top.y,point=top-up*top.y,normal=up};
                return top.y>0 && top.y<length;
            };
            Check(TerrainMap.SampleCell(f,0,5,room.Cast,water).kind==TerrainMap.Water,"water in front of lake bed");
            room.wall=2;
            Check(TerrainMap.SampleCell(f,0,5,room.Cast,water).kind==TerrainMap.Unseen,"water behind wall");
            f=FloorFrame(); f.radius=120; f.center=new Vector3(0,-120,0);
            TerrainMap.Cast sphere=delegate(Vector3 from,Vector3 dir,float length,out TerrainMap.Hit hit) {
                hit=new TerrainMap.Hit();
                Vector3 offset=from-f.center;
                double b=Vector3.Dot(offset,dir), disc=b*b-offset.sqrMagnitude+120.0*120.0;
                if (disc<0) return false;
                float d=(float)(-b-Math.Sqrt(disc));
                if (d<0 || d>length) return false;
                hit.point=from+dir*d; hit.distance=d; hit.normal=(hit.point-f.center).normalized;
                return true;
            };
            c=TerrainMap.SampleCell(f,0,18,sphere,null);
            Check(c.kind==TerrainMap.Same && Math.Abs((int)c.heightCm)<=1 && (c.flags&4)!=0,"18 m on R120 sphere");
            float rate=PointNavigation.SmoothTurnRate(140,0,88,3.6f,260,.6f,.02f);
            Check(Math.Abs(rate-5.2f)<.0001f,"first frame acceleration");
            for (int i=0;i<50;i++) rate=PointNavigation.SmoothTurnRate(140,rate,88,3.6f,260,.6f,.02f);
            Check(rate==88,"maximum speed");
            float previous=rate;
            rate=PointNavigation.SmoothTurnRate(-140,rate,88,3.6f,260,.6f,.02f);
            Check(rate>0 && Math.Abs(previous-rate-5.2f)<.001f,"direction reversal brakes");
            for (int i=0;i<50;i++) rate=PointNavigation.SmoothTurnRate(.5f,rate,88,3.6f,260,.6f,.02f);
            Check(rate==0,"deadzone settles");

            room=new Room {lip=4,lowFloor=-4.5f,farBank=10};
            WriteGrid(output,room);
        }

        private static void WriteGrid(string output,Room room)
        {
            var f=FloorFrame();
            f.PrepareBodyViews(room.Cast);
            using (var writer=new BinaryWriter(File.Create(output)))
                for (int row=0;row<60;row++) for (int col=0;col<56;col++)
                {
                    var c=TerrainMap.SampleCell(f,-13.75f+col*.5f,-9.75f+row*.5f,room.Cast,null);
                    writer.Write(c.kind); writer.Write(c.flags); writer.Write(c.heightCm);
                }
        }
    }

    internal static class TerrainTestEntry
    {
        private static void Main(string[] dirs)
        {
            // Resolve the installed managed libraries in this isolated console process.
            AppDomain.CurrentDomain.AssemblyResolve+=delegate(object sender,ResolveEventArgs e) {
                for (int i=1;i>=0;i--)
                {
                    string path=Path.Combine(dirs[i],new AssemblyName(e.Name).Name+".dll");
                    if (File.Exists(path)) return Assembly.LoadFrom(path);
                }
                return null;
            };
            try { TerrainMapFixture.Suite(dirs[2],dirs[3]); }
            catch (Exception e)
            {
                Console.Error.WriteLine(e.ToString());
                Environment.ExitCode=1;
                return;
            }
            Console.WriteLine("Visible terrain geometry and smooth steering passed.");
        }
    }
}
