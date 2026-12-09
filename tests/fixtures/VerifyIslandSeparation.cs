using System;
using System.Reflection;
using UnityEngine;

internal static class VerifyIslandSeparation
{
    private delegate Vector3 Steer(Vector3 offset, Vector3 velocity, Vector3 up, Vector3 pole, float radius);
    private static readonly Vector3 North = Vector3.forward;
    private const float Radius = 258f;

    private static Vector3 CheckForce(Steer steer, Vector3 offset, Vector3 velocity, Vector3 up, Vector3 pole, float radius)
    {
        Vector3 a = steer(offset, velocity, up, pole, radius);
        if (float.IsNaN(a.sqrMagnitude) || a.magnitude > 6.001f || Math.Abs(Vector3.Dot(a, up)) > 0.001f)
            throw new Exception("Invalid surface acceleration");
        return a;
    }

    // A controllable current pulls the moving body back towards its native course.
    private static float Pass(Steer steer, float dt, float speed, float offsetZ, float drag)
    {
        Vector3 offset = new Vector3(-650f,0f,offsetZ);
        Vector3 current = Vector3.right * speed;
        Vector3 velocity = current;
        float minimum = float.MaxValue;
        for (int i = 0; i < 260 / dt; i++)
        {
            velocity += (CheckForce(steer,offset,velocity,Vector3.up,North,Radius) + (current-velocity)*drag)*dt;
            offset += velocity*dt;
            minimum = Math.Min(minimum,offset.magnitude);
            if (offset.x > 600f) return minimum;
        }
        throw new Exception(String.Format("No pass: dt={0}, speed={1}, miss={2}, min={3}, end x/z=({4},{5})",dt,speed,offsetZ,minimum,offset.x,offset.z));
    }

    // level1 ocean: surface current 10 m/s, equatorial band 20 degrees,
    // poleward component 1 m/s. Approximate the water drag and buoyancy here.
    private static Vector3 SurfaceCurrent(Vector3 up)
    {
        float latitude = up.y;
        float cosine = Mathf.Sqrt(Mathf.Max(0f, 1f-latitude*latitude));
        if (cosine < .34202f) return Vector3.zero;
        float hemisphere = latitude > 0f ? 1f : -1f;
        Vector3 current = Vector3.Cross(up,Vector3.up).normalized * (hemisphere*10f*cosine);
        if (Mathf.Abs(latitude) < .34202f) current += hemisphere * Vector3.up;
        return Vector3.ProjectOnPlane(current,up);
    }

    private static float SurfacePasses(Steer steer, bool enabled, bool gust)
    {
        Vector3 a = new Vector3(386.6f,-79f,-297.4f), b = new Vector3(267.6f,91.2f,412.4f);
        Vector3 va = Vector3.zero, vb = Vector3.zero;
        const float dt = 1f/60f;
        float minimum = float.MaxValue;
        bool intervened = false, perturbed=false;
        for (int i=0; i<22*60*60; i++)
        {
            Vector3 ua=a.normalized, ub=b.normalized;
            Vector3 courseA = SurfaceCurrent(ua);
            Vector3 courseB = SurfaceCurrent(ub);
            // A repeatable external perturbation, not a replay of the game's storms.
            if (gust && !perturbed && (b-a).magnitude<600f && Vector3.Dot(b-a,vb-va)<0f)
            {
                vb -= Vector3.ProjectOnPlane(Vector3.up,ub).normalized*32f;
                perturbed=true;
            }
            Vector3 correction = enabled ? CheckForce(steer,b-a,vb-va,ub,Vector3.up,Radius) : Vector3.zero;
            intervened |= correction.sqrMagnitude > 0.01f;
            va = Vector3.ProjectOnPlane(va + (courseA-va)*.25f*dt,ua);
            vb = Vector3.ProjectOnPlane(vb + ((courseB-vb)*.25f+correction)*dt,ub);
            a=(a+va*dt).normalized*495f;
            b=(b+vb*dt).normalized*500f;
            minimum=Math.Min(minimum,(b-a).magnitude);
        }
        Console.WriteLine("Surface scenario: gust={0}, enabled={1}, intervened={2}, minimum={3:F2} m",gust,enabled,intervened,minimum);
        if (enabled && (minimum < Radius || intervened!=gust)) throw new Exception("Spherical close pass");
        return minimum;
    }

    internal static void Run(Assembly mod)
    {
        var type=mod.GetType("LocalOuterWildsControl.IslandSeparation");
        if (type==null) return; // Previous builds may be checked by this same verifier.
        var method=type.GetMethod("PassingAcceleration",BindingFlags.NonPublic|BindingFlags.Static);
        var steer=(Steer)Delegate.CreateDelegate(typeof(Steer),method);
        foreach (float dt in new[]{1f/30f,1f/60f,1f/120f})
        foreach (float speed in new[]{8f,20f,38f})
        foreach (float miss in new[]{0f,-140f,200f})
        {
            float minimum=Pass(steer,dt,speed,miss,.25f);
            if (minimum<Radius) throw new Exception(String.Format("Overlap at dt={0} speed={1} miss={2}: {3} m",dt,speed,miss,minimum));
        }
        if (CheckForce(steer,Vector3.right*600f,Vector3.right*10f,Vector3.up,North,Radius)!=Vector3.zero ||
            CheckForce(steer,new Vector3(-400f,350f,0f),Vector3.right*30f,Vector3.up,North,Radius)!=Vector3.zero)
            throw new Exception("Correction on a safe trajectory");
        if (CheckForce(steer,Vector3.zero,Vector3.zero,Vector3.up,Vector3.up,Radius).sqrMagnitude==0f)
            throw new Exception("Coincident centers");
        const float deepRadius=133f;
        Vector3 descending=new Vector3(0f,-35f,0f), position=new Vector3(0f,700f,10f);
        float nearest=float.MaxValue;
        for (int i=0;i<60*40;i++)
        {
            descending+=CheckForce(steer,position,descending,Vector3.up,North,deepRadius)/60f;
            position+=descending/60f;
            nearest=Math.Min(nearest,position.magnitude);
        }
        if (nearest<deepRadius || descending.y != -35f) throw new Exception("Descending clearance");
        if (SurfacePasses(steer,false,false)!=SurfacePasses(steer,true,false)) throw new Exception("Changed safe orbit");
        float original=SurfacePasses(steer,false,true), adjusted=SurfacePasses(steer,true,true);
        if (original >= Radius || adjusted<=original) throw new Exception("Control did not exercise a close pass");
        Console.WriteLine("22-minute model, minimum center distance: control {0:F2} m, patched {1:F2} m",original,adjusted);
        Console.WriteLine("Passed 27 crossing scenarios, radial descent, safe trajectories and coincident centers.");
    }
}
