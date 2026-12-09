using System;
using UnityEngine;
using LocalOuterWildsControl;

internal class AstroObject { }
internal class BodyFrame
{
    internal BodyFrame parent;
    internal bool IsChildOf(BodyFrame root) { return parent == root; }
}
internal class OWRigidbody
{
    internal BodyFrame transform = new BodyFrame();
    internal AstroObject astro;
    internal Sector host;
    public T GetComponent<T>() where T : class { return astro as T; }
    internal Sector GetSimulateInSector() { return host; }
}
internal class Sector
{
    internal OWRigidbody body;
    internal Sector parent;
    internal OWRigidbody GetOWRigidbody() { return body; }
    internal Sector GetParentSector() { return parent; }
}
internal static class VisitedRouteFixture
{
    private static void Check(bool ok, string label) { if (!ok) throw new Exception(label); }
    public static void Main()
    {
        var star = new OWRigidbody { astro = new AstroObject() };
        var host = new OWRigidbody { astro = new AstroObject() };
        var ship = new OWRigidbody();
        var outer = new Sector { body = star };
        var surface = new Sector { body = host, parent = outer };
        var cave = new Sector { parent = surface };
        var island = new OWRigidbody { host = surface };
        var inside = new Sector { body = island, parent = surface };
        Check(VisitedSpace.SelectSectorBody(cave,ship,host) == host, "nested room on an orbiting body");
        Check(VisitedSpace.SelectSectorBody(outer,ship,host) == null, "unrelated outer frame");
        Check(VisitedSpace.SelectSectorBody(inside,ship,host) == island, "independent moving ground");
        island.host = null;
        Check(VisitedSpace.SelectSectorBody(inside,ship,host) == island, "nested independent sector");
        Check(VisitedSpace.SelectSectorBody(new Sector {body=ship,parent=surface},ship,host) == host, "exclude ship");
        island.transform.parent = host.transform;
        Check(VisitedSpace.OnPlanet(island,host), "attached terrain");
        Check(!VisitedSpace.OnPlanet(star,host), "foreign celestial body");
        var trail = new VisitedSpace.RecentPath();
        for (int i=0; i<=8; i++) trail.Observe(new Vector3(0,-i*0.4f,i*0.4f),i*0.1f);
        Vector3 delta;
        Check(trail.TryPrevious(new Vector3(0,-3.2f,3.2f),out delta) && delta.y>1 && delta.z< -1, "uphill arrival");
        var front = VisitedSpace.ViewOffset(delta,Vector3.up,Vector3.forward);
        var back = VisitedSpace.ViewOffset(delta,Vector3.up,-Vector3.forward);
        Check(front.z < -1 && back.z > 1 && front.y == back.y, "turning back swaps ahead and behind");
        var side = VisitedSpace.ViewOffset(delta,Vector3.up,Vector3.right);
        Check(side.x > 1 && side.y == front.y, "sideways view after turn");
        for (int i=9;i<100;i++) trail.Observe(new Vector3(0,-3.2f,3.2f),i*0.1f);
        Check(trail.TryPrevious(new Vector3(0,-3.2f,3.2f),out delta), "standing and turning preserves history");
        trail.Observe(new Vector3(80,0,0),10);
        Check(!trail.TryPrevious(new Vector3(80,0,0),out delta), "discontinuous travel");
        trail.Clear();
        Check(!trail.TryPrevious(Vector3.zero,out delta), "frame transition");
        Console.WriteLine("PASS");
    }
}
