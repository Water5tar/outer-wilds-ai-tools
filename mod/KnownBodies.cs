using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.UI;

namespace LocalOuterWildsControl
{
    internal sealed class KnownBodies : MonoBehaviour
    {
        private const string Channel = "Local\\CodexOuterWildsKnownBodies";
        private const int ReplyOffset = 256;
        private static readonly FieldInfo Markers = AccessTools.Field(typeof(MapMarkerManager), "_activeMarkers");
        private static readonly FieldInfo BodyTarget = AccessTools.Field(typeof(CanvasMapMarker), "_rigidbodyTarget");
        private static readonly FieldInfo Tracker = AccessTools.Field(typeof(Locator), "_rfTracker");
        private readonly Vector3[] labelCorners = new Vector3[4];
        private KnownBodyNames known;
        private string file;
        private MemoryMappedFile map;
        private MemoryMappedViewAccessor mailbox;
        private long lastCommand;
        private readonly ShoreSurvey shore = new ShoreSurvey();
        private readonly FootingSurvey footing = new FootingSurvey();
        private readonly AirMotion air = new AirMotion();
        private ReferenceFrame namedLock;
        private string namedLockLabel;

        internal ReferenceFrame NamedLock
        {
            get { return ReferenceEquals(namedLock,Locator.GetReferenceFrame(true))?namedLock:null; }
        }

        [Serializable]
        internal sealed class HudTarget
        {
            public string kind;
            public string label;
            public bool locked;
            public float distance_m;
            public float closing_mps;
            public float yaw_deg;
            public float pitch_deg;
            public bool in_view;
        }

        internal sealed class Movement
        {
            public bool grounded, suited, jetpack, visible_landing;
            public float gravity_x = -1f;
        }

        private static Movement ReadMovement(bool checkLanding)
        {
            var result = new Movement();
            var p = Locator.GetPlayerController();
            var body = Locator.GetPlayerBody();
            if (p==null || body==null || !p.IsGrounded() || !p.isActiveAndEnabled ||
                PlayerState.IsInsideShip() || PlayerState.IsAttached() || PlayerState.IsDead() ||
                PlayerState.IsCameraUnderwater()) return result;
            var fluid = body.GetAttachedFluidDetector();
            if (fluid!=null && fluid.InFluidType(FluidVolume.Type.WATER)) return result;
            result.grounded = true;
            result.gravity_x = WalkingGround.GravityX(p);
            result.suited = PlayerState.IsWearingSuit();
            result.jetpack = WalkingGround.HasPack(p,result.suited);
            if (checkLanding && CapturePause.IsFrozen && result.gravity_x>=0f && result.gravity_x<1.45f)
                result.visible_landing = WalkingGround.VisibleForwardLanding(p,
                    WalkingGround.StepDownLimit(result.gravity_x,result.jetpack));
            return result;
        }

        [Serializable] internal sealed class Reply
        {
            public string status;
            public string name;
            public string[] known;
            public string origin;
            public bool locked;
            public float distance_m;
            public float closing_mps;
            public float right_m;
            public float up_m;
            public float forward_m;
            public bool grounded;
            public bool in_water;
            public bool in_zero_g;
            public bool inside_ship;
            public HudTarget[] hud_targets;
            public ShoreSurvey.Reading shore;
            public FootingSurvey.Reading footing;
            public AirMotion.Reading air;
            public Movement movement;
        }

        public void Initialize()
        {
            file = Path.Combine(Path.GetDirectoryName(typeof(KnownBodies).Assembly.Location), "known-astro.txt");
            known = KnownBodyNames.Load(file);
            map = MemoryMappedFile.CreateOrOpen(Channel, 4096);
            mailbox = map.CreateViewAccessor();
            lastCommand = mailbox.ReadInt64(0);
            mailbox.Write(240,0x53485201);  // Shore survey protocol, outside the command payload.
            mailbox.Write(248,System.Diagnostics.Process.GetCurrentProcess().Id);
            mailbox.Write(244,0x46540101);
        }

        private void OnDestroy()
        {
            if (mailbox != null) { mailbox.Write(244,0); mailbox.Write(248,0); mailbox.Write(240,0); mailbox.Dispose(); }
            if (map != null) map.Dispose();
        }

        private void Update()
        {
            if (mailbox == null) return;
            long command = mailbox.ReadInt64(0);
            if (command == lastCommand || (command & 1) != 0) return;
            int action = mailbox.ReadInt32(8);
            int length = mailbox.ReadInt32(12);
            if (length<0 || length>192)
            {
                lastCommand=command;
                Write(command,new Reply{status="bad_request"});
                return;
            }
            var bytes = new byte[length];
            mailbox.ReadArray(16,bytes,0,length);
            if (command!=mailbox.ReadInt64(0)) return;
            lastCommand=command;
            Reply answer;
            try
            {
                answer=Handle(action,Encoding.UTF8.GetString(bytes).Trim());
            }
            catch (IOException)
            {
                answer=new Reply{status="catalog_write_failed"};
            }
            catch (Exception error)
            {
                // Do not surface object names, hidden labels, or scene details in diagnostics.
                answer=new Reply{status="game_api_unavailable_"+error.GetType().Name};
            }
            Write(command,answer);
        }

        private Reply Handle(int action,string name)
        {
            if (action==1)
                return new Reply{status="ok",known=known.Names()};
            if (action == 5) return HandleHud();
            if (action == 6) return new Reply { status="ok", shore=shore.Read(name) };
            if (action == 7) return new Reply { status="ok", footing=footing.Read(), air=air.Read(),
                                                 movement=ReadMovement(name=="landing") };
            if (action == 8) return new Reply { status="ok", air=air.Read() };
            if (action<2 || action>4 || !KnownBodyNames.Valid(name))
                return new Reply{status="bad_request"};
            bool discovery=action==4;
            if (!discovery && !known.Contains(name))
                return new Reply{status="unknown_name"};
            var mapView=Locator.GetMapController();
            if (mapView==null)
                return new Reply{status="map_not_ready"};
            var tracker=Tracker==null?null:Tracker.GetValue(null) as ReferenceFrameTracker;
            bool open=OWInput.IsInputMode(InputMode.Map) && Application.isFocused &&
                !mapView.IsObservatoryMap() && tracker!=null && tracker.IsMapTargetingActive();
            if ((action==3 || discovery) && !open)
                return new Reply{status="open_flight_map"};
            var frame=Resolve(mapView,name,discovery);
            if (frame==null)
                return new Reply{status=discovery?"label_not_visible":"known_body_unavailable",name=discovery?null:name};
            if (discovery)
            {
                known.AddAndSave(file,name);
                return new Reply{status="learned",name=name};
            }
            if (action==3)
            {
                var observer=Locator.GetShipBody() ?? Locator.GetPlayerBody();
                if (observer==null) return new Reply{status="observer_not_ready",name=name};
                if ((observer.GetPosition()-frame.GetPosition()).sqrMagnitude>100000f*100000f)
                    return new Reply{status="out_of_targeting_range",name=name};
                if (!ReferenceEquals(tracker.GetReferenceFrame(true),frame))
                    tracker.TargetReferenceFrame(frame);
                if (!ReferenceEquals(tracker.GetReferenceFrame(true),frame))
                    return new Reply{status="lock_not_confirmed",name=name};
                namedLock=frame;
                namedLockLabel=name;
            }
            return Relative(frame,name,tracker);
        }

        private Reply HandleHud()
        {
            var playerBody = Locator.GetPlayerBody();
            var playerCtrl = Locator.GetPlayerController();
            var cam = Locator.GetPlayerCamera();
            if (playerBody == null || cam == null) return new Reply { status = "observer_not_ready" };

            var fluid = playerBody.GetAttachedFluidDetector();
            bool grounded = playerCtrl != null && playerCtrl.IsGrounded();
            bool inWater = PlayerState.IsCameraUnderwater() || (fluid != null && fluid.InFluidType(FluidVolume.Type.WATER));
            bool inZeroG = PlayerState.InZeroG();
            bool insideShip = PlayerState.IsInsideShip();
            var shipBody = Locator.GetShipBody();
            var tracker = Tracker == null ? null : Tracker.GetValue(null) as ReferenceFrameTracker;
            var rf = tracker == null ? null : Locator.GetReferenceFrame(true);
            bool shipLocked = shipBody != null && rf != null && rf.GetOWRigidBody() == shipBody;
            var camT = cam.transform;
            var playerVel = playerBody.GetVelocity();
            var targets = new List<HudTarget>(2);
            if (!insideShip && shipBody != null)
                targets.Add(MakeHudTarget("ship", "飞船", shipLocked, shipBody.GetPosition(), shipBody.GetVelocity(), camT, playerVel));
            if (rf != null && (insideShip || !shipLocked))
            {
                string label = shipLocked ? "飞船" : LockedHudLabel(rf);
                targets.Add(MakeHudTarget("locked", label, true, rf.GetPosition(), rf.GetVelocity(), camT, playerVel));
            }

            return new Reply { status = "ok", origin = "player_camera", grounded = grounded, in_water = inWater,
                in_zero_g = inZeroG, inside_ship = insideShip, hud_targets = targets.ToArray() };
        }

        private string LockedHudLabel(ReferenceFrame frame)
        {
            if (ReferenceEquals(namedLock, frame) && known.Contains(namedLockLabel)) return namedLockLabel;
            var view = Locator.GetMapController();
            if (view != null)
            {
                var body = frame.GetOWRigidBody();
                foreach (string label in known.Names())
                {
                    var match = Resolve(view, label, false);
                    if (ReferenceEquals(match, frame) || (match != null && body != null && match.GetOWRigidBody() == body))
                        return label;
                }
            }
            return "locked_target";
        }

        private static HudTarget MakeHudTarget(string kind, string label, bool isLocked, Vector3 targetPos,
            Vector3 targetVel, Transform camT, Vector3 playerVel)
        {
            Vector3 delta = targetPos - camT.position;
            float dist = delta.magnitude;
            Vector3 local = camT.InverseTransformDirection(delta);
            float yaw = Mathf.Atan2(local.x, local.z) * Mathf.Rad2Deg;
            float horiz = Mathf.Sqrt(local.x * local.x + local.z * local.z);
            float pitch = Mathf.Atan2(local.y, horiz) * Mathf.Rad2Deg;
            float closing = dist > 0.001f ? Vector3.Dot(playerVel - targetVel, delta / dist) : 0f;
            return new HudTarget { kind = kind, label = label, locked = isLocked, distance_m = Round(dist),
                closing_mps = Round(closing), yaw_deg = Round(yaw), pitch_deg = Round(pitch),
                in_view = Mathf.Abs(yaw) <= 35f && Mathf.Abs(pitch) <= 25f };
        }

        internal ReferenceFrame GetLocked(string name)
        {
            if (!known.Contains(name)) return null;
            var current=Locator.GetReferenceFrame(true);
            var view=Locator.GetMapController();
            if (current==null || view==null) return null;
            var target=Resolve(view,name,false);
            return target!=null && target.GetOWRigidBody()==current.GetOWRigidBody()?current:null;
        }

        private ReferenceFrame Resolve(MapController view,string name,bool requireDrawn)
        {
            var manager=view.GetMarkerManager();
            var list=Markers==null || manager==null?null:Markers.GetValue(manager) as List<CanvasMapMarker>;
            if (list==null) return null;
            ReferenceFrame found=null;
            foreach (var marker in list)
            {
                if (marker==null || !String.Equals((marker.GetMarkerLabelName() ?? "").Trim(),name,StringComparison.Ordinal))
                    continue;
                if (requireDrawn && !IsDrawn(marker.GetTextElement(),name)) continue;
                var body=BodyTarget==null?null:BodyTarget.GetValue(marker) as OWRigidbody;
                if (body==null)
                {
                    var target=marker.GetMarkerTarget();
                    if (target!=null) body=target.GetComponentInParent<OWRigidbody>();
                }
                if (body==null) continue;
                var next=body.GetReferenceFrame();
                if (next==null) continue;
                if (found!=null && found.GetOWRigidBody()!=next.GetOWRigidBody())
                    return null;
                found=next;
            }
            return found;
        }

        private bool IsDrawn(Text text,string name)
        {
            if (text==null || !text.isActiveAndEnabled || text.canvas==null || !text.canvas.isActiveAndEnabled ||
                text.canvasRenderer.cull || text.canvasRenderer.GetInheritedAlpha()<0.25f || text.color.a<0.25f ||
                !String.Equals(text.text.Trim(),name,StringComparison.Ordinal) ||
                text.cachedTextGenerator.characterCountVisible<name.Length)
                return false;
            Camera camera=text.canvas.renderMode==RenderMode.ScreenSpaceOverlay?null:text.canvas.worldCamera;
            text.rectTransform.GetWorldCorners(labelCorners);
            for(int i=0;i<labelCorners.Length;i++)
            {
                var p=RectTransformUtility.WorldToScreenPoint(camera,labelCorners[i]);
                if(p.x<1 || p.y<1 || p.x>=Screen.width-1 || p.y>=Screen.height-1)
                    return false;
            }
            return true;
        }

        private static Reply Relative(ReferenceFrame frame,string name,ReferenceFrameTracker tracker)
        {
            var own=Locator.GetShipBody();
            string origin="ship";
            if (own==null) { own=Locator.GetPlayerBody(); origin="player"; }
            if (own==null) return new Reply{status="observer_not_ready",name=name};
            var delta=frame.GetPosition()-own.GetPosition();
            Vector3 local=own.transform.InverseTransformDirection(delta);
            var relative=own.GetVelocity()-frame.GetVelocity();
            return new Reply
            {
                status="ok",
                name=name,
                origin=origin,
                locked=tracker!=null && ReferenceEquals(tracker.GetReferenceFrame(true),frame),
                distance_m=Round(delta.magnitude),
                closing_mps=Round(Vector3.Dot(relative,delta.normalized)),
                right_m=Round(local.x),
                up_m=Round(local.y),
                forward_m=Round(local.z)
            };
        }

        private static float Round(float number) { return Mathf.Round(number*10f)/10f; }

        private static readonly JsonSerializerSettings WireSettings = new JsonSerializerSettings {
            NullValueHandling = NullValueHandling.Ignore
        };

        private static object Coordinates(Vector3 v) { return new { v.x, v.y, v.z }; }

        internal static string EncodeReply(Reply answer)
        {
            var a = answer.air;
            return JsonConvert.SerializeObject(new {
                answer.status, answer.name, answer.known, answer.origin, answer.locked, answer.distance_m,
                answer.closing_mps, answer.right_m, answer.up_m, answer.forward_m, answer.grounded,
                answer.in_water, answer.in_zero_g, answer.inside_ship, answer.hud_targets, answer.shore, answer.footing, answer.movement,
                air = a == null ? null : new { a.state, a.frame, a.clearance, a.approach, a.thrust,
                    velocity=Coordinates(a.velocity), freeAcceleration=Coordinates(a.freeAcceleration), normal=Coordinates(a.normal) }
            }, WireSettings);
        }

        private void Write(long command,Reply answer)
        {
            var data=Encoding.UTF8.GetBytes(EncodeReply(answer));
            if (data.Length>3800)
                data=Encoding.UTF8.GetBytes("{\"status\":\"catalog_too_large\"}");
            mailbox.Write(ReplyOffset,command-1);
            mailbox.Write(ReplyOffset+8,data.Length);
            mailbox.WriteArray(ReplyOffset+16,data,0,data.Length);
            mailbox.Write(ReplyOffset,command);
        }
    }
}


