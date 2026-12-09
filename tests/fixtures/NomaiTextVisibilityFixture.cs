using System;
using LocalOuterWildsControl;
using UnityEngine;
using SightHit = LocalOuterWildsControl.NomaiTextVisibility.SightHit;

internal static class NomaiTextVisibilityFixture
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static SightHit Hit(float distance, bool owner = false, bool trigger = false, bool player = false,
        float endpointDistance = 1f, bool overlaps = false)
    {
        return new SightHit {
            Distance = distance, IsOwner = owner, IsTrigger = trigger, IsPlayer = player,
            EndpointDistanceSq = endpointDistance * endpointDistance, OverlapsTarget = overlaps
        };
    }

    private static bool Clear(bool backing, params SightHit[] hits)
    {
        return NomaiTextVisibility.EvaluateHits(hits, hits.Length, backing);
    }

    private static void CheckHits()
    {
        var owner = Hit(1f, owner: true, trigger: true);
        var farSolid = Hit(1.5f);
        var nearSolid = Hit(0.5f);
        var air = Hit(0.1f, trigger: true);
        Check(Clear(false, farSolid, owner), "owner before solid");
        Check(Clear(false, farSolid, air, owner), "unrelated trigger before owner");
        Check(!Clear(false, owner, nearSolid, air), "solid before owner");
        Check(!Clear(false, owner, Hit(1f)), "solid level with owner");
        Check(Clear(false, air) && Clear(false), "no obstruction");
        Check(Clear(false, Hit(2f, owner: true), Hit(0.1f, player: true)), "player before solid owner");
        Check(!Clear(false, Hit(0.1f, owner: true, trigger: true, player: true), nearSolid), "ignore player owner");
        Check(Clear(true, Hit(0.105f, endpointDistance: 0.015f)), "thin backing");
        Check(Clear(true, Hit(0.09f, endpointDistance: 0.03f)), "endpoint boundary");
        Check(!Clear(true, Hit(0.07f, endpointDistance: 0.05f)), "panel in gap");
        Check(Clear(true, Hit(0.07f, overlaps: true)), "solid overlaps endpoint");
        Check(!Clear(true, Hit(0.11f, overlaps: true), Hit(0.07f, endpointDistance: 0.05f)), "first solid only");
        Check(!Clear(false, Hit(0.1f, endpointDistance: 0.001f, overlaps: true)), "direct ray has no allowance");

        var crowded = new SightHit[82];
        for (int i = 0; i < 80; i++) crowded[i] = air;
        crowded[80] = owner;
        crowded[81] = nearSolid;
        Check(NomaiTextVisibility.EvaluateHits(crowded, 81, false), "use only current hits");
        Check(!NomaiTextVisibility.EvaluateHits(crowded, 82, false), "solid in extended results");
    }

    private static NomaiTextVisibility.SightTest ClearOfPlane(float depth)
    {
        return (from, to, backing) => {
            if ((from.z - depth) * (to.z - depth) > 0f) return true;
            float length = (to - from).magnitude;
            float distance = length * (from.z - depth) / (from.z - to.z);
            return Clear(backing, Hit(distance, endpointDistance: length - distance));
        };
    }

    public static void Main()
    {
        CheckHits();
        var point = Vector3.zero;
        var normal = Vector3.forward;
        var eye = new Vector3(3f, 0f, 1f);
        NomaiTextVisibility.SightTest clear = (from, to, backing) => true;
        Check(NomaiTextVisibility.Visible(eye, point, normal, null, clear), "clear front");
        Check(NomaiTextVisibility.Visible(eye, point, null, null, clear), "no surface normal");

        Vector3 lifted;
        Check(NomaiTextVisibility.ComputeLiftPoint(eye, point, 3f * normal, out lifted) &&
            (lifted - 0.12f * normal).sqrMagnitude < 1e-10f, "normalized lift at an angle");
        Check(NomaiTextVisibility.Visible(eye, point, normal, null, ClearOfPlane(0f)), "contact at an angle");
        Check(NomaiTextVisibility.Visible(eye, point, normal, null, ClearOfPlane(0.015f)), "embedded front face");
        Check(!NomaiTextVisibility.Visible(eye, point, normal, null, ClearOfPlane(0.05f)), "separate front panel");
        NomaiTextVisibility.SightTest solidBacking = (from, to, backing) => to.z > 0.035f || (backing && to.z <= 0.035f);
        Check(NomaiTextVisibility.Visible(eye, point, normal, null, solidBacking), "point embedded in backing");
        Check(!NomaiTextVisibility.Visible(eye, point, normal, null, ClearOfPlane(0.5f)), "door blocks both rays");
        Check(!NomaiTextVisibility.Visible(eye, point, normal, null, ClearOfPlane(0.04f)), "thin panel near text");
        NomaiTextVisibility.SightTest unexpected = (from, to, backing) => { throw new Exception("unexpected back-side ray"); };
        Check(!NomaiTextVisibility.Visible(-eye, point, normal, Vector3.right, unexpected), "wall from behind");
        Check(!NomaiTextVisibility.IsFrontSide(Vector3.right, point, normal), "edge on");
        Check(NomaiTextVisibility.IsFrontSide(-eye, point, Vector3.zero) &&
            !NomaiTextVisibility.ComputeLiftPoint(eye, point, Vector3.zero, out lifted), "unknown normal");
        Check(NomaiTextVisibility.ComputeLiftPoint(normal * 0.08f, point, normal, out lifted) &&
            Math.Abs(lifted.z - 0.03f) < 1e-5f, "near eye clearance");
        Check(!NomaiTextVisibility.ComputeLiftPoint(normal * 0.054f, point, normal, out lifted), "tiny lift");

        // A narrow post hides the center. The other sample on the curve has a clear ray.
        var centeredEye = normal * 2f;
        NomaiTextVisibility.SightTest pastPost = (from, to, backing) => {
            if (from.z < 1f || to.z > 1f) return true;
            float xAtPost = from.x + (to.x - from.x) * (1f - from.z) / (to.z - from.z);
            return Math.Abs(xAtPost) > 0.2f;
        };
        Check(!NomaiTextVisibility.Visible(centeredEye, point, normal, null, pastPost), "center hidden");
        Check(NomaiTextVisibility.Visible(centeredEye, point, normal, Vector3.right, pastPost), "curve midpoint");
        Check(!NomaiTextVisibility.Visible(centeredEye, point, normal, Vector3.right, ClearOfPlane(1f)), "both points hidden");
        Console.WriteLine("PASS");
    }
}
