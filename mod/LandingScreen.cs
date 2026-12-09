using System.IO;
using UnityEngine;

namespace LocalOuterWildsControl
{
    internal static class LandingScreen
    {
        private static readonly Vector3[] vertices;
        private static readonly Vector2[] uv;
        private static readonly byte[] triangles;
        private static MeshFilter screen;
        private static LandingCamera owner;
        private static Vector2 scale,offset;

        static LandingScreen()
        {
            // The native monitor mesh is not CPU-readable in the player build.
            // These positions, UVs and indices are from its LandingCamScreen mesh.
            using(var reader=new BinaryReader(typeof(LandingScreen).Assembly.GetManifestResourceStream("LandingScreenUV")))
            {
                int count=reader.ReadInt32(),faces=reader.ReadInt32();
                vertices=new Vector3[count];uv=new Vector2[count];
                for(int i=0;i<count;i++)
                {
                    vertices[i]=new Vector3(reader.ReadSingle(),reader.ReadSingle(),reader.ReadSingle());
                    uv[i]=new Vector2(reader.ReadSingle(),reader.ReadSingle());
                }
                triangles=reader.ReadBytes(faces*3);
            }
        }

        internal static bool TryMap(LandingCamera camera,ref Vector3 pixel)
        {
            if(camera.mode==LandingCamera.Mode.Swap) return true;
            if(owner!=camera || screen==null)
            {
                screen=null;owner=camera;
                var hull=Locator.GetShipTransform();
                if(hull==null) return false;
                foreach(var mesh in hull.GetComponentsInChildren<MeshFilter>(true))
                {
                    if(mesh.sharedMesh==null || mesh.sharedMesh.name!="LandingCamScreen" ||
                       mesh.sharedMesh.vertexCount!=vertices.Length) continue;
                    var renderer=mesh.GetComponent<Renderer>();
                    if(renderer==null) continue;
                    var material=renderer.sharedMaterial;
                    if(material==null || material.mainTexture!=camera.owCamera.targetTexture) continue;
                    screen=mesh;scale=material.mainTextureScale;offset=material.mainTextureOffset;break;
                }
            }
            var eye=Locator.GetPlayerCamera();
            if(screen==null || eye==null || eye.mainCamera==null) return false;
            // The cockpit ray only finds a texel on the monitor. The world ray
            // is subsequently constructed with the active downward-facing camera.
            Ray ray=eye.mainCamera.ViewportPointToRay(pixel);
            var inverse=screen.transform.worldToLocalMatrix;
            Vector2 texel;
            if(!Intersect(inverse.MultiplyPoint3x4(ray.origin),inverse.MultiplyVector(ray.direction),out texel)) return false;
            pixel=Vector2.Scale(texel,scale)+offset;
            return true;
        }

        internal static bool Intersect(Vector3 origin,Vector3 direction,out Vector2 point)
        {
            point=Vector2.zero;
            float nearest=float.PositiveInfinity;
            for(int i=0;i<triangles.Length;i+=3)
            {
                int a=triangles[i],b=triangles[i+1],c=triangles[i+2];
                var ab=vertices[b]-vertices[a];var ac=vertices[c]-vertices[a];
                var cross=Vector3.Cross(direction,ac);
                float det=Vector3.Dot(ab,cross);
                if(Mathf.Abs(det)<1e-9f) continue;
                var from=origin-vertices[a];
                float u=Vector3.Dot(from,cross)/det;
                if(u<0f || u>1f) continue;
                var q=Vector3.Cross(from,ab);
                float v=Vector3.Dot(direction,q)/det;
                float depth=Vector3.Dot(ac,q)/det;
                if(v<0f || u+v>1f || depth<0f || depth>=nearest) continue;
                nearest=depth;point=uv[a]+u*(uv[b]-uv[a])+v*(uv[c]-uv[a]);
            }
            return !float.IsInfinity(nearest);
        }
    }
}
