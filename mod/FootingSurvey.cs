using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace LocalOuterWildsControl
{
    // Read-only, straight-line samples from the current frozen footprint.
    internal sealed class FootingSurvey
    {
        [Serializable] internal sealed class Lane
        {
            public float walk_m, field_m;
            public string end = "unseen";
            // 1 = confirmed, -1 = not supported / obstructed, 0 = unknown.
            public int field, floor, room;
        }

        [Serializable] internal sealed class Reading
        {
            public string state;
            public Lane front, left, right;
        }

        private static readonly FieldInfo activeVolumes = typeof(Detector).GetField("_activeVolumes",
            BindingFlags.Instance | BindingFlags.NonPublic);
        private readonly RaycastHit[] hits = new RaycastHit[48];
        private readonly Collider[] nearby = new Collider[48];
        private readonly List<DirectionalForceVolume> current = new List<DirectionalForceVolume>();
        private Transform actor;
        private OWCamera camera;
        private OWRigidbody body;
        private Vector3 up, foot, detectorOffset;
        private float radius, height;

        private bool Own(Collider c) { return c.transform.IsChildOf(actor); }

        // Test the same trigger geometry that the game uses, including custom capsules.
        private static int Contains(DirectionalForceVolume v, Vector3 point)
        {
            var trigger = v.GetOWTriggerVolume();
            if (trigger == null) return 0;
            var custom = trigger.GetOWCustomCollider();
            if (custom != null) return custom.IsPointInCollider(point) ? 1 : -1;
            var shape = trigger.GetShape();
            if (shape != null) return shape.PointInside(point) ? 1 : -1;
            var item = trigger.GetOWCollider();
            var c = item == null ? null : item.GetCollider();
            if (c is BoxCollider || c is SphereCollider || c is CapsuleCollider)
                return (c.ClosestPoint(point)-point).sqrMagnitude < 0.000001f ? 1 : -1;
            return 0;
        }

        private bool Applies(DirectionalForceVolume v)
        {
            return v != null && v.isActiveAndEnabled && v.GetAffectsAlignment(body)
                && Mathf.Abs(v.GetFieldMagnitude()) > 0.01f;
        }

        private bool Aligned(DirectionalForceVolume v)
        {
            return Vector3.Dot((v.GetFieldDirection()*v.GetFieldMagnitude()).normalized, -up) >= 0.8f;
        }

        private int FieldAt(Vector3 point)
        {
            bool inside = false, uncertain = false;
            foreach (var volume in current)
            {
                int test = Contains(volume,point);
                if (test == 1 && Aligned(volume)) inside = true;
                if (test == 0 || (test == 1 && !Aligned(volume))) uncertain = true;
            }
            // Adjacent fields can overlap. Query only the sampled body position.
            int count = Physics.OverlapSphereNonAlloc(point,0.05f,nearby,OWLayerMask.effectVolumeMask,
                QueryTriggerInteraction.Collide);
            if (count == nearby.Length) return 0;
            for (int i=0; i<count; i++)
            {
                var v = nearby[i].GetComponentInParent<DirectionalForceVolume>();
                if (!Applies(v) || current.Contains(v)) continue;
                int test = Contains(v,point);
                if (test == 1 && Aligned(v)) inside = true;
                if (test == 0 || (test == 1 && !Aligned(v))) uncertain = true;
            }
            return uncertain ? 0 : inside ? 1 : -1;
        }

        // Saturation is unknown, not a clear ray.
        private int First(Vector3 from,Vector3 direction,float length,int mask,out RaycastHit nearest)
        {
            nearest = new RaycastHit();
            int count=Physics.RaycastNonAlloc(from,direction,hits,length,mask,QueryTriggerInteraction.Ignore);
            if (count==hits.Length) return 0;
            float best=float.PositiveInfinity;
            for (int i=0;i<count;i++)
            {
                if (Own(hits[i].collider) || hits[i].distance>=best) continue;
                nearest=hits[i]; best=nearest.distance;
            }
            return nearest.collider==null ? -1 : 1;
        }

        private bool Visible(Vector3 point, Collider witness=null)
        {
            Vector3 screen=camera.WorldToViewportPoint(point);
            if (screen.z<=0 || screen.x<0.02f || screen.x>0.98f || screen.y<0.02f || screen.y>0.98f)
                return false;
            Vector3 sight=point-camera.transform.position;
            RaycastHit hit;
            int ray=First(camera.transform.position,sight.normalized,Mathf.Max(0,sight.magnitude-0.035f),
                          OWLayerMask.physicalMask,out hit);
            return ray==-1 || (ray==1 && hit.collider==witness);
        }

        private int Ground(Vector3 sample,out Vector3 ground)
        {
            RaycastHit hit;
            int found=First(sample+up*0.32f,-up,0.66f,OWLayerMask.groundMask,out hit);
            ground=found==1 ? hit.point : sample;
            return found==1 && Vector3.Dot(hit.normal,up)<0.60f ? -1 : found;
        }

        private int Room(Vector3 from,Vector3 to,out bool obstructionVisible)
        {
            obstructionVisible=false;
            Vector3 low,high;
            WalkingGround.BodyEnds(from,up,radius,height,out low,out high);
            Vector3 delta=to-from;
            int count=Physics.CapsuleCastNonAlloc(low,high,radius,delta.normalized,hits,delta.magnitude,
                                                  OWLayerMask.physicalMask,QueryTriggerInteraction.Ignore);
            if (count==hits.Length) return 0;
            RaycastHit nearest=new RaycastHit();
            float best=float.PositiveInfinity;
            for (int i=0;i<count;i++)
            {
                var h=hits[i];
                if (!Own(h.collider) && h.distance>0.001f && h.distance<best &&
                    WalkingGround.BlocksBody(h.normal,up,delta.normalized)) { best=h.distance; nearest=h; }
            }
            if (nearest.collider!=null)
            {
                obstructionVisible=Visible(nearest.point,nearest.collider);
                return -1;
            }
            // A cast starting inside a root can miss it. Check the destination at body width too.
            count=Physics.OverlapCapsuleNonAlloc(low+delta,high+delta,radius,nearby,OWLayerMask.physicalMask,
                                                 QueryTriggerInteraction.Ignore);
            if (count==nearby.Length) return 0;
            for (int i=0;i<count;i++)
            {
                var c=nearby[i];
                if (Own(c)) continue;
                Vector3 middle=(low+high)*0.5f+delta;
                Vector3 sight=middle-camera.transform.position;
                RaycastHit surface;
                if (c.Raycast(new Ray(camera.transform.position,sight.normalized),out surface,sight.magnitude+radius)
                    && Visible(surface.point,c)) obstructionVisible=true;
                return -1;
            }
            return 1;
        }

        private Lane Scan(Vector3 way)
        {
            var lane=new Lane();
            Vector3 last=foot, side=Vector3.Cross(up,way)*radius*0.6f;
            for (int i=1;i<=12;i++)
            {
                Vector3 next, flank;
                int floor=Ground(last+way*0.25f,out next);
                if (floor==1)
                {
                    int left=Ground(next-side,out flank), right=Ground(next+side,out flank);
                    floor=Math.Min(left,right);
                }
                if (floor!=1) next=last+way*0.25f;
                Vector3 mark=next+up*0.08f;
                bool visible=Visible(mark);
                bool obstacle;
                int room=Room(last,next,out obstacle);
                if (floor!=1 && room==1) room=0;
                if (room==-1 && obstacle && !visible)
                { lane.end="blocked"; lane.room=-1; return lane; }
                // Never expose terrain behind an occluder. The first samples can lie under
                // the screen edge; check continuity there, but publish only a visible endpoint.
                Vector3 sight=mark-camera.transform.position;
                RaycastHit obstruction;
                if (!visible && (lane.walk_m>0 || First(camera.transform.position,sight.normalized,
                    Mathf.Max(0,sight.magnitude-0.035f),OWLayerMask.physicalMask,out obstruction)!=-1))
                    return lane;
                int field=FieldAt(next+detectorOffset);
                if (visible && field==1) lane.field_m=i*0.25f;
                if (field!=1 || floor!=1 || room!=1)
                {
                    if (visible)
                    {
                        lane.end="sample"; lane.field=field; lane.floor=floor;
                        lane.room=room==-1 && !obstacle ? 0 : room;
                    }
                    return lane;
                }
                if (visible) lane.walk_m=i*0.25f;
                last=next;
            }
            if (lane.walk_m==3f) lane.end="limit";
            return lane;
        }

        internal Reading Read()
        {
            var reading=new Reading { state="inactive" };
            var p=Locator.GetPlayerController();
            camera=Locator.GetPlayerCamera();
            body=Locator.GetPlayerBody();
            if (!CapturePause.IsFrozen || p==null || camera==null || body==null || camera!=Locator.GetActiveCamera()
                || !p.IsGrounded() || PlayerState.IsInsideShip() || PlayerState.IsDead() || PlayerState.IsAttached()
                || !OWInput.IsInputMode(InputMode.Character | InputMode.ScopeZoom)) return reading;
            var detector=body.GetAttachedForceDetector();
            var volumes=detector==null || activeVolumes==null ? null : activeVolumes.GetValue(detector) as List<EffectVolume>;
            if (volumes==null) { reading.state="unavailable"; return reading; }
            current.Clear();
            foreach (var volume in volumes)
            {
                var v=volume as DirectionalForceVolume;
                if (Applies(v)) current.Add(v);
            }
            if (current.Count==0) return reading;
            actor=p.transform;
            up=actor.up;
            foot=actor.position+Vector3.Project(p.GetGroundContactPoint()-actor.position,up);
            var shape=detector.GetShape();
            var c=detector.GetCollider();
            Vector3 center=c!=null ? c.transform.position : shape!=null ? shape.GetWorldSpaceCenter() : detector.transform.position;
            detectorOffset=center-foot;
            if (FieldAt(center)!=1 || Vector3.Dot(detector.GetForceAcceleration().normalized,-up)<0.75f)
            { reading.state="unsettled"; return reading; }
            WalkingGround.Dimensions(p,out radius,out height);
            Vector3 forward=Vector3.ProjectOnPlane(actor.forward,up).normalized;
            Vector3 right=Vector3.Cross(up,forward).normalized;
            reading.state="surface";
            reading.front=Scan(forward); reading.left=Scan(-right); reading.right=Scan(right);
            return reading;
        }
    }
}
