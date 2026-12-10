// Opt-in OWML experiment. Build separately from the gameplay mod.
using System;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using OWML.ModHelper;
using UnityEngine;

namespace LandingExperiment
{
    public class LandingBench : ModBehaviour
    {
        enum Stage { Title, Profile, Solar, Seat, Ready, Position, Aim, Pin, Flight, Finished }
        Stage stage;
        float entered, awakeTime, began, nextSample;
        int trial, planSteps, physicsSteps;
        bool engaged;
        long sequence;
        string folder, variant;
        OWRigidbody ship, planet;
        Transform platform;
        GameObject obstacle;
        LandingPadManager pads;
        FlightContacts contacts;
        MonoBehaviour pilot;
        MemoryMappedFile file;
        MemoryMappedViewAccessor channel;
        StreamWriter log;
        Vector3 pixel;
        static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        void Start()
        {
            folder = Path.GetDirectoryName(GetType().Assembly.Location);
            string command = Path.Combine(folder, "command");
            if (!File.Exists(command)) { enabled = false; return; }
            switch (File.ReadAllText(command).Trim())
            {
                case "series A": variant = "A"; break;
                case "series B": variant = "B"; break;
                case "series C": variant = "C"; break;
                default: enabled = false; return;
            }
            log = new StreamWriter(new FileStream(Path.Combine(folder, "bench.log"),
                FileMode.Append, FileAccess.Write, FileShare.ReadWrite));
            log.AutoFlush = true;
            Enter(Stage.Title);
        }

        void Log(string message)
        {
            log.WriteLine(Time.realtimeSinceStartup.ToString("F2", Invariant) + " " + message);
        }

        void Enter(Stage next)
        {
            stage = next;
            entered = Time.realtimeSinceStartup;
            Log("stage " + next.ToString().ToLowerInvariant());
        }

        void Update()
        {
            try { Advance(); }
            catch (Exception e) { Log("error " + e.Message); enabled = false; }
        }

        void Advance()
        {
            float waited = Time.realtimeSinceStartup - entered;
            switch (stage)
            {
                case Stage.Title:
                    var profiles = StandaloneProfileManager.SharedInstance;
                    if (LoadManager.GetCurrentScene() != OWScene.TitleScreen || profiles == null ||
                        !profiles.isInitialized || profiles.isBusyWithFileOps || waited < 5f) return;
                    if (profiles.currentProfile == null || profiles.currentProfile.profileName != "FlightQA")
                        throw new InvalidOperationException("Select the disposable FlightQA profile first");
                    Enter(Stage.Profile);
                    return;
                case Stage.Profile:
                    if (waited < 3f) return;
                    PlayerData.LearnLaunchCodes();
                    LoadManager.LoadScene(OWScene.SolarSystem, LoadManager.FadeType.ToBlack, 1f, false);
                    Enter(Stage.Solar);
                    return;
                case Stage.Solar:
                    if (LoadManager.GetCurrentScene() != OWScene.SolarSystem ||
                        Locator.GetShipBody() == null || Time.timeScale <= 0 || waited < 10f) return;
                    awakeTime += Time.deltaTime;
                    if (awakeTime < 7f) return;
                    ship = Locator.GetShipBody();
                    var cockpit = ship.GetComponentInChildren<ShipCockpitController>();
                    var player = Locator.GetPlayerBody();
                    player.WarpToPositionRotation(cockpit.transform.position, cockpit.transform.rotation);
                    player.SetVelocity(ship.GetPointVelocity(player.GetPosition()));
                    cockpit.SendMessage("OnPressInteract", SendMessageOptions.RequireReceiver);
                    Enter(Stage.Seat);
                    return;
                case Stage.Seat:
                    if (waited < 3f) return;
                    if (!PlayerState.AtFlightConsole()) throw new InvalidOperationException("Seat unavailable");
                    PrepareFixture();
                    Enter(Stage.Ready);
                    return;
                case Stage.Ready:
                    if (Time.timeSinceLevelLoad < 25f + 25f * trial) return;
                    trial++;
                    obstacle.SetActive(false);
                    if (OWInput.IsInputMode(InputMode.LandingCam))
                        ship.GetComponentInChildren<ShipCockpitController>().SendMessage("ExitLandingView");
                    Enter(Stage.Position);
                    return;
                case Stage.Position:
                    if (waited < .85f) return;
                    if (PlayerState.AtFlightConsole() && OWInput.IsInputMode(InputMode.Character))
                        OWInput.ChangeInputMode(InputMode.ShipCockpit);
                    ship.WarpToPositionRotation(platform.TransformPoint(new Vector3(0, 24, -46)), platform.rotation);
                    ship.SetVelocity(planet.GetPointVelocity(ship.GetPosition()));
                    ship.SetAngularVelocity(planet.GetAngularVelocity());
                    Enter(Stage.Aim);
                    return;
                case Stage.Aim:
                    if (waited < .15f) return;
                    pixel = Locator.GetActiveCamera().mainCamera.WorldToViewportPoint(
                        platform.TransformPoint(new Vector3(0, 1, 33)));
                    if (!Application.isFocused || !OWInput.IsInputMode(InputMode.ShipCockpit) ||
                        pixel.x <= 0 || pixel.x >= 1 || pixel.y <= 0 || pixel.y >= 1 || pixel.z <= 0)
                        throw new InvalidOperationException("Cockpit pick unavailable");
                    Log("aim " + variant + " " + trial + " levelTime=" + Time.timeSinceLevelLoad.ToString("F3", Invariant) +
                        " start=" + platform.InverseTransformPoint(ship.GetWorldCenterOfMass()).ToString("F3") +
                        " pick=" + pixel.ToString("F4") + " pads=" + pads.IsLanded());
                    sequence = DateTime.UtcNow.Ticks & ~1L;
                    Send(11, 0);
                    Enter(Stage.Pin);
                    return;
                case Stage.Pin:
                    if (channel.ReadInt64(48) != sequence)
                    {
                        if (waited > 2f) throw new TimeoutException("Selection was not acknowledged");
                        return;
                    }
                    // Reveal the wall after selecting the platform so the same
                    // visible pixel always binds the same body-fixed point.
                    obstacle.SetActive(trial > 3);
                    Physics.SyncTransforms();
                    sequence += 2;
                    Send(10, -1);
                    began = Time.time;
                    nextSample = 0;
                    contacts.tracking = true;
                    contacts.other = contacts.gear = planSteps = physicsSteps = 0;
                    engaged = false;
                    Enter(Stage.Flight);
                    return;
                case Stage.Flight:
                    ObserveFlight();
                    return;
            }
        }

        void PrepareFixture()
        {
            planet = Locator.GetAstroObject(AstroObject.Name.TimberHearth).GetOWRigidbody();
            Vector3 up = planet.transform.up;
            RaycastHit ground;
            if (!Physics.Raycast(planet.GetPosition() + up * 360f, -up, out ground, 360f,
                                 OWLayerMask.physicalMask, QueryTriggerInteraction.Ignore))
                throw new InvalidOperationException("Timber Hearth surface unavailable");
            var floor = new GameObject("Landing QA platform");
            floor.layer = ground.collider.gameObject.layer;
            floor.AddComponent<BoxCollider>().size = new Vector3(92, 2, 210);
            platform = floor.transform;
            platform.parent = planet.transform;
            platform.rotation = Quaternion.LookRotation(planet.transform.forward, up);
            platform.position = ground.point + up * 35f;
            obstacle = new GameObject("Landing QA obstacle");
            obstacle.layer = floor.layer;
            obstacle.transform.parent = platform;
            obstacle.transform.localPosition = new Vector3(0, 15, -9);
            obstacle.transform.localRotation = Quaternion.identity;
            obstacle.AddComponent<BoxCollider>().size = new Vector3(24, 30, 5);
            obstacle.SetActive(false);
            pads = ship.GetComponentInChildren<LandingPadManager>();
            contacts = ship.gameObject.AddComponent<FlightContacts>();
            contacts.write = Log;
            contacts.ship = ship.transform;
            foreach (var rigid in ship.GetComponentsInChildren<Rigidbody>(true))
            {
                if (rigid.gameObject == ship.gameObject) continue;
                rigid.gameObject.AddComponent<FlightContacts>().owner = contacts;
            }
            foreach (var component in FindObjectsOfType<MonoBehaviour>())
                if (component.GetType().FullName == "LocalOuterWildsControl.LocalFlight") pilot = component;
            if (pilot == null) throw new InvalidOperationException("Local.CameraInput unavailable");
            var setting = pilot.GetType().GetField("EnableApproachMppi", BindingFlags.Static | BindingFlags.NonPublic);
            if ((setting != null && (bool)setting.GetValue(null)) != (variant == "C"))
                throw new InvalidOperationException("Installed planner setting does not match the requested variant");
            file = MemoryMappedFile.OpenExisting(@"Local\CodexOuterWildsPoint");
            channel = file.CreateViewAccessor();
        }

        void Send(int kind, float pinned)
        {
            channel.Write(0, sequence - 1);
            channel.Write(8, kind);
            channel.Write(12, pixel.x);
            channel.Write(16, 1 - pixel.y);
            channel.Write(20, pinned);
            channel.Write(24, 0f);
            channel.Write(0, sequence);
        }

        void FixedUpdate()
        {
            if (stage != Stage.Flight) return;
            physicsSteps++;
            var plan = pilot.GetType().GetField("havePlan", Fields);
            if (plan != null && (bool)plan.GetValue(pilot)) planSteps++;
        }

        string Condition()
        {
            var damage = ship.GetComponentInChildren<ShipDamageController>();
            var mark = (Transform)pilot.GetType().GetField("flightMark", Fields).GetValue(pilot);
            var local = (Vector3)pilot.GetType().GetField("markLocal", Fields).GetValue(pilot);
            return " integrity=" + damage.GetLowestHullIntegrity().ToString("F3", Invariant) +
                " damaged=" + damage.IsDamaged() + " target=" +
                (mark == null ? "none" : platform.InverseTransformPoint(mark.TransformPoint(local)).ToString("F3")) +
                " planSteps=" + planSteps + "/" + physicsSteps;
        }

        void ObserveFlight()
        {
            float elapsed = Time.time - began;
            string key = variant + " " + trial;
            bool acknowledged = channel.ReadInt64(48) == sequence;
            if (!engaged && acknowledged) { Log("engaged " + key + Condition()); engaged = true; }
            if (elapsed >= nextSample)
            {
                nextSample = elapsed + .25f;
                var position = ship.GetWorldCenterOfMass();
                var speed = ship.GetVelocity() - planet.GetPointVelocity(position);
                Log("tick " + key + " " + elapsed.ToString("F3", Invariant) + " " +
                    platform.InverseTransformPoint(position).ToString("F3") + " " +
                    speed.magnitude.ToString("F3", Invariant) + " " + pads.GetContactCount() + " " + channel.ReadInt32(28));
            }
            if ((!acknowledged || channel.ReadInt32(28) < 3) && elapsed <= 42f) return;
            contacts.tracking = false;
            Log("end " + key + " obstacle=" + (trial > 3 ? 1 : 0) + " t=" + elapsed.ToString("F3", Invariant) +
                " phase=" + channel.ReadInt32(28) + " reason=" + channel.ReadInt32(72) +
                " initial=" + channel.ReadSingle(64) + " mark=" + channel.ReadSingle(56) +
                " pads=" + pads.IsLanded() + " bad=" + contacts.other + " gearContacts=" + contacts.gear + Condition());
            Enter(trial == 6 ? Stage.Finished : Stage.Ready);
        }

        void OnDestroy()
        {
            if (channel != null) channel.Dispose();
            if (file != null) file.Dispose();
            if (log != null) log.Dispose();
        }
    }

    public class FlightContacts : MonoBehaviour
    {
        public bool tracking;
        public int gear, other;
        public Action<string> write;
        public FlightContacts owner;
        public Transform ship;

        void OnCollisionEnter(Collision collision)
        {
            var recorder = owner == null ? this : owner;
            if (!recorder.tracking) return;
            foreach (var contact in collision.contacts)
            {
                if (contact.otherCollider.transform.IsChildOf(recorder.ship)) continue;
                Collider shape = contact.thisCollider;
                bool pad = shape.GetComponentInParent<LandingPadSensor>() != null ||
                           shape.GetComponentInParent<ShipLandingGear>() != null;
                if (pad) recorder.gear++; else recorder.other++;
                recorder.write("contact " + shape.name + " / " + contact.otherCollider.name + " gear=" + pad);
            }
        }
    }
}
