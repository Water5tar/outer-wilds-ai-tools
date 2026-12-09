using UnityEngine;

namespace LocalOuterWildsControl
{
    internal static class WalkingGround
    {
        internal static int EdgeStops { get; private set; }
        internal const int Edge = 1, Obstacle = 2, NewDown = 3;
        internal static int StopReason { get; private set; }
        private static Transform avatar, groundFrame;
        private static Vector3 referenceUp, referenceBodyUp, lastLocalPosition, lastHeading;
        private static PlayerCharacterController measuredPlayer;
        private static Collider measuredBody;
        private static readonly System.Reflection.FieldInfo controllerBody = typeof(PlayerCharacterController)
            .GetField("_bodyCollider",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic);
        internal static int SupportChanges { get; private set; }
        private static float upSince, lastGrounded, changedUntil = -1f, gentleUntil, progressSince, settlingUntil = -1f;
        private static bool tracking;
        private static int stoppedFrame = -1;
        private static Vector2 stoppedAxes;
        private static readonly RaycastHit[] bodyHits = new RaycastHit[32];

        internal static Vector2 CapsuleSize(float radius,float height,int axis,Vector3 scale)
        {
            float r=radius*Mathf.Max(Mathf.Abs(scale[(axis+1)%3]), Mathf.Abs(scale[(axis+2)%3]));
            return new Vector2(r,Mathf.Max(2f*r,height*Mathf.Abs(scale[axis])));
        }

        internal static void BodyEnds(Vector3 foot,Vector3 up,float radius,float height,
                                      out Vector3 lower,out Vector3 upper)
        {
            float top=Mathf.Max(radius,height-radius);
            lower=foot+up*Mathf.Min(radius+0.21f,top);
            upper=foot+up*top;
        }

        internal static void Dimensions(PlayerCharacterController p, out float radius, out float height)
        {
            if (measuredPlayer!=p || measuredBody==null)
            {
                measuredPlayer=p;
                measuredBody=controllerBody==null ? null : controllerBody.GetValue(p) as Collider;
                if (measuredBody==null) measuredBody=Locator.GetPlayerCollider();
            }
            var body=measuredBody;
            var capsule = body as CapsuleCollider;
            if (capsule != null)
            {
                var size=CapsuleSize(capsule.radius,capsule.height,capsule.direction,capsule.transform.lossyScale);
                radius=size.x;
                height=size.y;
                return;
            }
            var sphere = body as SphereCollider;
            if (sphere != null)
            {
                var scale = sphere.transform.lossyScale;
                radius = sphere.radius * Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.y), Mathf.Abs(scale.z));
                height = 2f * radius;
                return;
            }
            radius = 0.42f;
            height = 1.8f;
            if (body != null)
            {
                // Project the world bounds onto the player's local vertical.
                var e = body.bounds.extents;
                var up = p.transform.up;
                height = Mathf.Max(height, 2f*(Mathf.Abs(up.x)*e.x + Mathf.Abs(up.y)*e.y + Mathf.Abs(up.z)*e.z));
            }
        }

        internal static bool BlocksBody(Vector3 normal, Vector3 up, Vector3 heading)
        {
            return Vector3.Dot(normal,up) < 0.59f && Vector3.Dot(normal,heading) < -0.55f;
        }

        internal static bool BodyClear(Transform actor, Vector3 feet, Vector3 up, Vector3 delta,
                                       float radius, float height, int layers)
        {
            if (delta.sqrMagnitude < 0.00001f) return true;
            Vector3 heading = delta.normalized;
            // Let the controller slide on glancing contact while still checking ankles and head.
            radius *= 0.78f;
            Vector3 lower, upper;
            BodyEnds(feet,up,radius,height,out lower,out upper);
            int count = Physics.CapsuleCastNonAlloc(lower,upper,radius,heading,bodyHits,delta.magnitude,
                                                    layers,QueryTriggerInteraction.Ignore);
            for (int i=0; i<count; i++)
            {
                var hit = bodyHits[i];
                if (hit.collider.transform.IsChildOf(actor)) continue;
                // Unity returns an artificial backwards normal for a cast starting overlapped.
                // Let the progress check handle sticking there, so retreat from contact still works.
                if (hit.distance > 0.001f && BlocksBody(hit.normal,up,heading)) return false;
            }
            return count < bodyHits.Length;
        }

        internal static bool TurnedDown(Vector3 previous, Vector3 current)
        {
            return Vector3.Dot(previous,current) < 0.82f;
        }

        internal static void SampleSupport(PlayerCharacterController p)
        {
            if (p == null || !p.IsGrounded()) { tracking=false; return; }
            var ground = p.GetGroundBody();
            if (ground == null) { tracking=false; return; }
            var frame = ground.transform;
            float now = Time.time;
            var body=Locator.GetPlayerBody();
            if (body==null) { tracking=false; return; }
            var forces=body.GetAttachedForceDetector();
            var field = forces == null ? Vector3.zero : forces.GetForceAcceleration();
            var up = field.sqrMagnitude > 1f ? -field.normalized : p.transform.up;
            bool fresh = avatar != p.transform || now < lastGrounded || now-lastGrounded > 1.5f;
            Vector3 before = groundFrame == null ? up : groundFrame.TransformDirection(referenceUp);
            var beforeBody = groundFrame == null ? p.transform.up : groundFrame.TransformDirection(referenceBodyUp);
            bool changed = fresh ? field.sqrMagnitude>1f && TurnedDown(up,p.transform.up)
                                 : TurnedDown(before,up) || TurnedDown(beforeBody,p.transform.up);
            if (fresh || changed || frame != groundFrame || now-upSince > 0.6f)
            {
                if (fresh) changedUntil = gentleUntil = settlingUntil = -1f;
                if (changed)
                {
                    if (now>settlingUntil) { changedUntil=now+1f; SupportChanges++; }
                    settlingUntil=now+0.55f;
                }
                if (frame != groundFrame || fresh || changed) tracking=false;
                upSince=now;
                referenceUp=frame.InverseTransformDirection(up);
                referenceBodyUp=frame.InverseTransformDirection(p.transform.up);
            }
            avatar=p.transform;
            groundFrame=frame;
            lastGrounded=now;
        }

        private static Vector2 Stop(int reason, Vector2 axes)
        {
            stoppedFrame=Time.frameCount;
            stoppedAxes=axes.normalized;
            StopReason = reason;
            EdgeStops++;
            tracking = false;
            return Vector2.zero;
        }

        internal static bool Stalled(float elapsed, float advance)
        {
            return elapsed >= 0.46f && advance < 0.10f;
        }

        private static bool NoProgress(Vector3 feet, Vector3 heading, float strength)
        {
            if (groundFrame == null || strength < 0.35f) { tracking=false; return false; }
            var pos = groundFrame.InverseTransformPoint(feet);
            var bearing = groundFrame.InverseTransformDirection(heading);
            float advance = Vector3.Dot(groundFrame.TransformVector(pos-lastLocalPosition),heading);
            float now = Time.time;
            if (!tracking || Vector3.Dot(bearing,lastHeading)<0.88f || advance>=0.10f)
            {
                tracking=true;
                lastLocalPosition=pos;
                lastHeading=bearing;
                progressSince=now;
            }
            return Stalled(now-progressSince, advance);
        }

        internal static void Idle() { tracking=false; }

        private static readonly RaycastHit[] hits = new RaycastHit[24];
        private static readonly Collider[] landingVolumes = new Collider[32];

        private static Vector3 Feet(PlayerCharacterController p)
        {
            var t = p.transform;
            return t.position + Vector3.Project(p.GetGroundContactPoint() - t.position, t.up);
        }

        private static bool Floor(Vector3 at, Vector3 up, float rise, float drop, float normal, out RaycastHit hit)
        {
            return WorldHit(at + up * rise, -up, rise + drop, OWLayerMask.groundMask, out hit)
                   && Vector3.Dot(hit.normal, up) >= normal;
        }

        private static bool WorldHit(Vector3 from, Vector3 direction, float distance, int layers, out RaycastHit nearest)
        {
            nearest = new RaycastHit();
            int count = Physics.RaycastNonAlloc(from, direction, hits, distance, layers, QueryTriggerInteraction.Ignore);
            if (count == hits.Length) return false;
            float best = float.PositiveInfinity;
            for (int i = 0; i < count; i++)
            {
                var hit = hits[i];
                if (hit.distance >= best || hit.collider.transform.IsChildOf(avatar)) continue;
                nearest = hit;
                best = hit.distance;
            }
            return nearest.collider != null;
        }

        private delegate bool FloorProbe(Vector3 at, Vector3 up, float rise, float drop, float normal, out RaycastHit hit);
        private static readonly FloorProbe Probe = Floor;
        private const float StepRise=0.45f, StrictDrop=0.42f, MinFloorNormal=0.62f;

        internal static float GravityX(PlayerCharacterController player)
        {
            // Measure in the supporting body's frame, like a directed jump.
            // A landing impact can briefly spike the native standing load.
            var body = Locator.GetPlayerBody();
            var forces = body == null ? null : body.GetAttachedForceDetector();
            float load;
            if (forces != null)
            {
                var field = forces.GetForceAcceleration();
                var ground = player.GetGroundBody();
                if (ground != null)
                {
                    var pos = player.transform.position;
                    var relative = body.GetVelocity()-ground.GetPointVelocity(pos);
                    field -= ground.GetPointAcceleration(pos)+2f*Vector3.Cross(ground.GetAngularVelocity(),relative);
                }
                load = field.magnitude;
            }
            else
            {
                load = Mathf.Abs(player.GetNormalAccelerationScalar());
                if (load==0f) return -1f;
            }
            // The native suit display divides m/s² by 12. A missing sample
            // does not establish that a low-gravity step is safe.
            return load >= 0f && !float.IsInfinity(load) ? load / 12f : -1f;
        }

        internal static bool HasPack(PlayerCharacterController player, bool suited)
        {
            if (!suited) return false;
            var pack = player.GetComponent<PlayerResources>();
            return pack != null && pack.IsJetpackUsable();
        }

        internal static float StepDownLimit(float gravityX, bool hasPack)
        {
            if (!hasPack || !(gravityX >= 0f) || gravityX >= 1.45f) return StrictDrop;
            return gravityX <= 0.85f ? 2.2f : 0.9f;
        }

        // A deep step needs a patch to stand on, with room for the body and
        // no water or hazardous trigger between the upper foot and touchdown.
        private static bool LandingRoom(Vector3 point, Vector3 up, Vector3 heading, float drop)
        {
            Vector3 side = Vector3.Cross(up, heading).normalized * 0.22f;
            RaycastHit hit;
            if (!Floor(point+side,up,0.21f,0.21f,MinFloorNormal,out hit) ||
                !Floor(point-side,up,0.21f,0.21f,MinFloorNormal,out hit) ||
                !Floor(point+heading*0.22f,up,0.21f,0.21f,MinFloorNormal,out hit) ||
                !Floor(point-heading*0.22f,up,0.21f,0.21f,MinFloorNormal,out hit)) return false;
            float radius, height;
            Dimensions(Locator.GetPlayerController(),out radius,out height);
            Vector3 lower, upper;
            BodyEnds(point,up,radius,height,out lower,out upper);
            int count = Physics.OverlapCapsuleNonAlloc(lower,upper,radius,landingVolumes,
                                                       OWLayerMask.physicalMask,QueryTriggerInteraction.Ignore);
            if (count == landingVolumes.Length) return false;
            for (int i=0;i<count;i++)
                if (!landingVolumes[i].transform.IsChildOf(avatar)) return false;
            count = Physics.OverlapCapsuleNonAlloc(point+up*0.08f,upper+up*Mathf.Max(0f,drop),0.14f,
                                                   landingVolumes,~0,QueryTriggerInteraction.Collide);
            if (count == landingVolumes.Length) return false;
            for (int i=0;i<count;i++)
            {
                var c = landingVolumes[i];
                var water = c.GetComponentInParent<FluidVolume>();
                if (water != null && water.isActiveAndEnabled && water.GetFluidType()==FluidVolume.Type.WATER)
                    return false;
                var hazard = c.GetComponentInParent<HazardVolume>();
                var death = c.GetComponentInParent<DestructionVolume>();
                if ((hazard!=null && hazard.isActiveAndEnabled) || (death!=null && death.isActiveAndEnabled)) return false;
            }
            return true;
        }

        private static bool NearLanding(RaycastHit hit, Vector3 feet, Vector3 up, Vector3 heading, float limit)
        {
            Vector3 offset = hit.point-feet;
            float rise = Vector3.Dot(offset,up);
            var flat = Vector3.ProjectOnPlane(offset,up);
            // Stepping down and jetting up are different moves. A visible rock
            // top may sit well above the walking step when the pack is usable.
            float climb = limit > StrictDrop ? 2f*limit : StepRise;
            if (Vector3.Dot(hit.normal,up)<MinFloorNormal || flat.magnitude<0.65f || flat.magnitude>5f ||
                Vector3.Dot(flat.normalized,heading)<0.97f || -rise>limit || rise>climb) return false;
            return LandingRoom(hit.point,up,heading,-rise);
        }

        internal static bool VisibleForwardLanding(PlayerCharacterController player, float limit)
        {
            var camera = Locator.GetPlayerCamera();
            if (camera==null || Locator.GetActiveCamera()!=camera) return false;
            avatar = player.transform;
            var up = avatar.up;
            var heading = avatar.forward;
            var feet = Feet(player);
            var eye = camera.transform.position;
            RaycastHit hit;
            if (WorldHit(eye,camera.transform.forward,8f,OWLayerMask.physicalMask,out hit) &&
                NearLanding(hit,feet,up,heading,limit)) return true;
            // A lower shelf already in view need not be exactly under the reticle.
            // Confirm the sight line to that same floor, never infer a hidden bench.
            for (float ahead=1.5f; ahead<=3.5f; ahead+=1f)
            {
                RaycastHit floor;
                if (!Floor(feet+heading*ahead,up,StepRise,limit,MinFloorNormal,out floor) ||
                    Vector3.Dot(feet-floor.point,up)<0.25f) continue;
                var view = camera.WorldToViewportPoint(floor.point);
                if (view.z<=0f || view.x<0.02f || view.x>0.98f || view.y<0.02f || view.y>0.98f) continue;
                Vector3 sight = floor.point-eye;
                if (WorldHit(eye,sight.normalized,sight.magnitude+0.06f,OWLayerMask.physicalMask,out hit) &&
                    hit.collider==floor.collider && (hit.point-floor.point).sqrMagnitude<0.01f &&
                    NearLanding(hit,feet,up,heading,limit)) return true;
            }
            return false;
        }

        private static bool AcrossSeam(Vector3 at, Vector3 up, Vector3 axis, FloorProbe probe, float drop, out RaycastHit hit)
        {
            RaycastHit other;
            bool plus=probe(at+axis*0.085f,up,StepRise,drop,MinFloorNormal,out hit);
            bool minus=probe(at-axis*0.085f,up,StepRise,drop,MinFloorNormal,out other);
            if (!plus && !minus) return false;
            if (!plus && !probe(at+axis*0.165f,up,StepRise,drop,MinFloorNormal,out hit)) return false;
            if (!minus && !probe(at-axis*0.165f,up,StepRise,drop,MinFloorNormal,out other)) return false;
            float difference=Vector3.Dot(other.point-hit.point,up);
            if (Mathf.Abs(difference)>StrictDrop) return false;
            hit.point=at+up*(Vector3.Dot(hit.point-at,up)+0.5f*difference);
            return true;
        }

        private static bool Supported(Vector3 feet, Vector3 up, Vector3 heading, float distance, FloorProbe probe, float height, float drop)
        {
            // Compare adjacent footholds so ordinary stairs and continuous slopes remain usable.
            int count = Mathf.CeilToInt(distance / 0.28f);
            Vector3 startFeet = feet;
            float stepLen = distance / count;
            Vector3 side=Vector3.Cross(up,heading);
            float limit=distance, lastSurveyLevel=float.NegativeInfinity;
            float allowedDescent=0f;
            for (int i = 0; i < count; i++)
            {
                float traveled=i*stepLen;
                float level=Vector3.Dot(feet-startFeet,up);
                // A distant stair riser can look chest-high from below. Survey again after climbing.
                if (height>0f && Mathf.Abs(level-lastSurveyLevel)>0.05f)
                {
                    limit=traveled+DistanceToBarrier(feet,up,heading,distance-traveled,height);
                    lastSurveyLevel=level;
                }
                float next=Mathf.Min((i+1)*stepLen,limit);
                if (next<=traveled) return true;
                RaycastHit hit;
                Vector3 at=feet+heading*(next-traveled);
                // Require support on opposite sides of a miss. A bare lip has only one bank.
                if (!probe(at,up,StepRise,drop,MinFloorNormal,out hit)
                    && !AcrossSeam(at,up,heading,probe,drop,out hit)
                    && !AcrossSeam(at,up,side,probe,drop,out hit)
                    && !AcrossSeam(at,up,(heading+side).normalized,probe,drop,out hit)
                    && !AcrossSeam(at,up,(heading-side).normalized,probe,drop,out hit)) return false;
                float step = Vector3.Dot(at-hit.point,up);
                if (drop>StrictDrop && step>StrictDrop+0.00001f)
                {
                    // At the first sample past a lip the riser is still behind
                    // the ankles. Check standing room one body radius onto the shelf.
                    float radius, bodyHeight;
                    Dimensions(Locator.GetPlayerController(),out radius,out bodyHeight);
                    RaycastHit landing;
                    if (!Floor(hit.point+heading*(radius+0.05f),up,0.25f,0.25f,MinFloorNormal,out landing) ||
                        !LandingRoom(landing.point,up,heading,step)) return false;
                }
                feet = hit.point;
                float totalDrop = Vector3.Dot(startFeet - feet, up);
                // A sustained descent must be backed by the measured downhill surface.
                // A flat shelf after a drop earns no extra braking allowance.
                float grade = Vector3.Dot(hit.normal,heading) / Mathf.Max(MinFloorNormal,Vector3.Dot(hit.normal,up));
                allowedDescent += (next-traveled)*Mathf.Clamp(grade+0.02f,0.72f,0.9f);
                if (totalDrop > Mathf.Max(drop, allowedDescent)+0.00001f) return false;
                if (next>=limit) break;
            }
            return true;
        }

        private static float DistanceToBarrier(Vector3 feet, Vector3 up, Vector3 heading, float distance, float height)
        {
            // Stop the floor survey just inside a solid face, and still test every step up to it.
            for (int i=0; i<2; i++)
            {
                Vector3 origin=feet+up*(height*(i==0 ? 0.45f : 0.65f));
                RaycastHit face;
                if (WorldHit(origin,heading,distance,OWLayerMask.physicalMask,out face)
                    && BlocksBody(face.normal,up,heading))
                    distance=Mathf.Max(0f,face.distance-0.02f);
            }
            return distance;
        }

        internal static bool FreeMovement(bool grounded, bool charge, bool release, bool thrust)
        {
            return !grounded || charge || release || thrust;
        }

        internal static bool LiftRequested()
        {
            return FreeMovement(true,OWInput.IsPressed(InputLibrary.jump,0f),
                OWInput.IsNewlyReleased(InputLibrary.jump,InputMode.Character),
                PlayerState.IsWearingSuit() && OWInput.IsPressed(InputLibrary.thrustUp,0f));
        }

        internal static Vector2 Guard(Vector2 axes, bool allowDrop=false)
        {
            var p = Locator.GetPlayerController();
            if (p == null) { tracking=false; return axes; }
            if (!p.IsGrounded() || LiftRequested())
            { tracking=false; changedUntil=-1f; return axes; }
            if (stoppedFrame==Time.frameCount && Vector2.Dot(stoppedAxes,axes.normalized)>0.9f)
                return Vector2.zero;
            SampleSupport(p);
            if (changedUntil >= Time.time)
            {
                changedUntil = -1f;
                gentleUntil = Time.time+0.55f;
                return Stop(NewDown,axes);
            }

            var t = p.transform;
            avatar = t;
            var feet = Feet(p);
            var heading = t.TransformDirection(new Vector3(axes.x, 0f, axes.y).normalized);
            float radius,height;
            Dimensions(p,out radius,out height);
            if (!BodyClear(t,feet,t.up,heading*0.34f,radius,height,OWLayerMask.physicalMask)
                || NoProgress(feet,heading,axes.magnitude)) return Stop(Obstacle,axes);
            if (Time.time < gentleUntil) axes *= 0.45f;
            // An open hatch is an intentional way out of the cabin.
            if (PlayerState.IsInsideShip() || allowDrop) return axes;
            var local = p.GetRelativeGroundVelocity();
            if (!p.HasGroundControl() && p.GetGroundBody() != null)
                local = t.InverseTransformDirection(Locator.GetPlayerBody().GetVelocity() - p.GetGroundBody().GetPointVelocity(feet));
            local.y = 0f;
            float speed = local.magnitude;
            // Leave room for the native controller to brake relative to its moving floor.
            float distance = 0.55f + speed * 0.12f + speed * speed / 14f;
            float drop = StepDownLimit(GravityX(p),HasPack(p,PlayerState.IsWearingSuit()));
            if (Supported(feet, t.up, heading, distance, Probe, height, drop))
            {
                var momentum=t.TransformDirection(local.normalized);
                if (speed < 0.5f || momentum==heading || Vector3.Dot(momentum,heading)<=0f
                    || Supported(feet,t.up,momentum,distance,Probe,height,drop)) return axes;
            }
            return Stop(Edge,axes);
        }

        internal static bool OnOpenPlain()
        {
            var p = Locator.GetPlayerController();
            if (p == null || !p.IsGrounded() || !OWInput.IsInputMode(InputMode.Character) || PlayerState.IsInsideShip())
                return false;
            var t = p.transform;
            avatar = t;
            var feet = Feet(p);
            for (int i = 0; i < 8; i++)
            {
                float angle = i * 45f * Mathf.Deg2Rad;
                Vector3 heading = t.TransformDirection(new Vector3(Mathf.Sin(angle),0f,Mathf.Cos(angle)));
                Vector3 previous = feet;
                for (int m = 1; m <= 6; m++)
                {
                    RaycastHit hit;
                    if (WorldHit(previous + t.up * 0.8f, heading, 1f, OWLayerMask.physicalMask, out hit))
                        return false;
                    // Measure each metre from the preceding foothold on the slope.
                    if (!Floor(previous + heading, t.up, 0.38f, 0.38f, 0.94f, out hit)) return false;
                    previous = hit.point;
                }
            }
            return true;
        }
    }
}
