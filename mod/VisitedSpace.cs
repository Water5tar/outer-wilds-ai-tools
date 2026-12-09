using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed partial class VisitedSpace : MonoBehaviour
    {
        private const string Channel = "Local\\CodexOuterWildsVisitedSpace";
        private const string HarmonyId = "local.codex.outerwilds.visitedspace";
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("OWVS01\n");
        private const int Capacity = 1048576;
        private const int DataOffset = 64;
        private const float CellSize = 0.5f;
        private const float PaintRadius = 1f;
        private const float SampleInterval = 0.10f;

        private sealed class Area
        {
            internal int Id;
            internal readonly HashSet<Vector3Int> Cells = new HashSet<Vector3Int>();
        }

        private static VisitedSpace activeInstance;
        private readonly Dictionary<string, Area> areas = new Dictionary<string, Area>();
        private readonly List<float> snapshot = new List<float>();
        private MemoryMappedFile map;
        private MemoryMappedViewAccessor channel;
        private Harmony harmony;
        private Transform anchor;
        private Area currentArea;
        private PlayerCharacterController previousPlayer;
        private Vector3 previousPosition;
        private float nextSample, previousTime;
        private long handled;
        private string storageDir;
        private string loadedProfile;

        private void Awake()
        {
            activeInstance = this;
            storageDir = Path.Combine(Path.GetDirectoryName(typeof(VisitedSpace).Assembly.Location), "visited-space");
            map = MemoryMappedFile.CreateOrOpen(Channel, Capacity);
            channel = map.CreateViewAccessor();
            channel.Write(48, 20261202);
            channel.Write(52, 1); // Count extension: total across all areas at offset 56.
            channel.Write(60, 0);
            handled = channel.ReadInt64(0);
            using (var process = Process.GetCurrentProcess()) channel.Write(24, process.Id);

            harmony = new Harmony(HarmonyId);
            var saveMethod = AccessTools.Method(typeof(PlayerData), "SaveCurrentGame");
            if (saveMethod != null)
                harmony.Patch(saveMethod, postfix: new HarmonyMethod(typeof(VisitedSpace), "OnGameSaved"));
            var resetMethod = AccessTools.Method(typeof(PlayerData), "ResetGame");
            if (resetMethod != null)
                harmony.Patch(resetMethod, postfix: new HarmonyMethod(typeof(VisitedSpace), "OnGameReset"));
        }

        private static void OnGameSaved()
        {
            if (activeInstance != null) activeInstance.SaveToDisk();
        }

        private static void OnGameReset()
        {
            if (activeInstance != null) activeInstance.ResetAll();
        }

        private void LateUpdate()
        {
            long request = channel.ReadInt64(0);
            bool pending = request != handled && (request & 1) == 0;
            bool sample = Application.isFocused && Time.timeScale > 0f &&
                (OWInput.IsInputMode(InputMode.Character) || OWInput.IsInputMode(InputMode.ScopeZoom)) &&
                Time.unscaledTime >= nextSample;
            if (!pending && !sample) return;

            SyncProfile();

            var player = Locator.GetPlayerController();
            var body = Locator.GetPlayerBody();
            OWRigidbody planetBody = null;
            var anchorBody = player == null || body == null ? null : ResolveAnchor(player, body, out planetBody);
            Transform frame = anchorBody == null ? null : anchorBody.transform;
            if (frame != anchor || frame == null && currentArea != null)
            {
                recentPath.Clear();
                anchor = frame;
                currentArea = frame == null ? null : GetArea(frame);
                previousPlayer = null;
            }

            Vector3 position = frame == null ? Vector3.zero : frame.InverseTransformPoint(body.GetWorldCenterOfMass());
            if (sample)
            {
                nextSample = Time.unscaledTime + SampleInterval;
                if (currentArea != null)
                {
                    var fluid = body == null ? null : body.GetAttachedFluidDetector();
                    bool inWater = PlayerState.IsCameraUnderwater() || (fluid != null && fluid.InFluidType(FluidVolume.Type.WATER));
                    bool onPlanetFallback = planetBody != null && anchorBody == planetBody;
                    if (PlayerState.IsDead() || PlayerState.IsInsideShip() || (!player.IsGrounded() && !PlayerState.InZeroG() &&
                        (inWater || (PlayerState.InGiantsDeep() && onPlanetFallback))))
                    {
                        recentPath.Clear();
                        previousPlayer = null;
                    }
                    else
                    {
                        if (player != previousPlayer) recentPath.Clear();
                        recentPath.Observe(position, Time.time);
                        TrackWalk(player, position);
                        Record(player, position);
                    }
                }
            }
            if (pending) Reply(request, player, position);
        }

        private void SyncProfile()
        {
            var manager = StandaloneProfileManager.SharedInstance;
            var profile = manager == null ? null : manager.currentProfile;
            string profileName = profile == null ? null : profile.profileName;
            if (string.IsNullOrEmpty(profileName) || profileName == loadedProfile) return;

            loadedProfile = profileName;
            LoadFromDisk();
            currentArea = anchor == null ? null : GetArea(anchor);
            previousPlayer = null;
        }

        private string ProfileFilePath()
        {
            if (string.IsNullOrEmpty(loadedProfile)) SyncProfile();
            if (string.IsNullOrEmpty(loadedProfile)) return null;

            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(loadedProfile.Length);
            for (int i = 0; i < loadedProfile.Length; i++)
            {
                char ch = loadedProfile[i];
                sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
            }
            return Path.Combine(storageDir, "profile-" + sb.ToString() + ".bin");
        }

        private int TotalStoredCells()
        {
            int total = 0;
            foreach (var area in areas.Values) total += area.Cells.Count;
            return total;
        }

        private bool SaveToDisk()
        {
            string path = ProfileFilePath();
            if (string.IsNullOrEmpty(path)) return false;

            try
            {
                Directory.CreateDirectory(storageDir);
                string tmp = path + ".tmp";
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var bw = new BinaryWriter(fs, Encoding.UTF8))
                {
                    bw.Write(Magic);
                    bw.Write(areas.Count);
                    foreach (var kv in areas)
                    {
                        bw.Write(kv.Key);
                        bw.Write(kv.Value.Cells.Count);
                        foreach (var cell in kv.Value.Cells)
                        {
                            bw.Write(cell.x);
                            bw.Write(cell.y);
                            bw.Write(cell.z);
                        }
                    }
                    bw.Flush();
                }
                if (File.Exists(path))
                {
                    try { File.Replace(tmp, path, null); }
                    catch
                    {
                        File.Delete(path);
                        File.Move(tmp, path);
                    }
                }
                else
                {
                    File.Move(tmp, path);
                }
                return true;
            }
            catch (Exception err)
            {
                UnityEngine.Debug.LogWarning("[VisitedSpace] Save failed: " + err.Message);
                return false;
            }
        }

        private void LoadFromDisk()
        {
            recentPath.Clear();
            areas.Clear();
            string path = ProfileFilePath();
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var br = new BinaryReader(fs, Encoding.UTF8))
                {
                    byte[] header = br.ReadBytes(Magic.Length);
                    if (header.Length != Magic.Length) return;
                    for (int i = 0; i < Magic.Length; i++)
                        if (header[i] != Magic[i]) return;

                    int areaCount = br.ReadInt32();
                    if (areaCount < 0 || areaCount > 10000) return;
                    for (int a = 0; a < areaCount; a++)
                    {
                        string identity = br.ReadString();
                        int cellCount = br.ReadInt32();
                        if (cellCount < 0 || cellCount > 2000000) break;
                        var area = new Area { Id = a + 1 };
                        for (int c = 0; c < cellCount; c++)
                        {
                            int x = br.ReadInt32();
                            int y = br.ReadInt32();
                            int z = br.ReadInt32();
                            area.Cells.Add(new Vector3Int(x, y, z));
                        }
                        areas[identity] = area;
                    }
                }
            }
            catch (Exception err)
            {
                UnityEngine.Debug.LogWarning("[VisitedSpace] Load failed: " + err.Message);
            }
        }

        private void ResetAll()
        {
            recentPath.Clear();
            areas.Clear();
            string path = ProfileFilePath();
            if (!string.IsNullOrEmpty(path))
            {
                try { RenewAtlas(path); }
                catch (IOException err) { UnityEngine.Debug.LogWarning("[VisitedSpace] Could not reset pin scope: " + err.Message); }
            }
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                try { File.Delete(path); }
                catch (Exception err) { UnityEngine.Debug.LogWarning("[VisitedSpace] Delete failed: " + err.Message); }
            }
            currentArea = anchor == null ? null : GetArea(anchor);
            previousPlayer = null;
        }

        private static bool IsMovableTerrainBody(OWRigidbody candidate, OWRigidbody shipBody, OWRigidbody planetBody)
        {
            if (candidate == null || candidate == shipBody || candidate == planetBody) return false;
            return candidate.GetComponent<IslandController>() != null
                || candidate.GetComponentInParent<IslandController>() != null
                || candidate.GetComponentInChildren<Sector>() != null;
        }

        private static OWRigidbody ResolveAnchor(PlayerCharacterController player, OWRigidbody playerBody, out OWRigidbody planetBody)
        {
            var shipBody = Locator.GetShipBody();
            var detector = Locator.GetPlayerRulesetDetector();
            var ruleset = detector == null ? null : detector.GetPlanetoidRuleset();
            planetBody = ruleset == null ? null : ruleset.GetAttachedOWRigidbody();
            bool grounded = player.IsGrounded();
            var ground = grounded ? player.GetGroundBody() : null;
            if (ground != null && ground != shipBody &&
                (ground == planetBody || ground.GetComponent<AstroObject>() != null)) return ground;
            if (IsMovableTerrainBody(ground, shipBody, planetBody)) return ground;

            var sectors = Locator.GetPlayerSectorDetector();
            var sector = sectors == null ? null : sectors.GetLastEnteredSector();
            var localBody = SelectSectorBody(sector, shipBody, planetBody);
            if (localBody != null && localBody != planetBody) return localBody;

            if (!grounded && playerBody != null)
            {
                var lastGround = player.GetLastGroundBody();
                if (IsMovableTerrainBody(lastGround, shipBody, planetBody) &&
                    (planetBody == null || OnPlanet(lastGround, planetBody)) &&
                    (lastGround.GetWorldCenterOfMass() - playerBody.GetWorldCenterOfMass()).sqrMagnitude <= 120f * 120f)
                    return lastGround;
            }

            if (planetBody != null) return planetBody;
            var root = sector == null ? null : sector.GetRootSector();
            var fallback = root == null ? null : root.GetOWRigidbody();
            if (fallback != null && fallback != shipBody) return fallback;
            fallback = sector == null ? null : sector.GetOWRigidbody();
            if (fallback != null && fallback != shipBody) return fallback;
            return ground != shipBody ? ground : null;
        }

        private static string AreaKey(Transform frame)
        {
            // Use the local scene hierarchy only as a storage key. The bridge exposes an anonymous ID.
            var key = new StringBuilder(frame.gameObject.scene.name);
            for (Transform parent = frame; parent != null; parent = parent.parent)
                key.Append('/').Append(parent.name.Length).Append(':').Append(parent.name)
                    .Append('#').Append(parent.GetSiblingIndex());
            return key.ToString();
        }

        private Area GetArea(Transform frame)
        {
            string identity = AreaKey(frame);
            Area area;
            if (!areas.TryGetValue(identity, out area))
            {
                area = new Area { Id = areas.Count + 1 };
                areas.Add(identity, area);
            }
            return area;
        }

        private void Record(PlayerCharacterController player, Vector3 position)
        {
            float distance = Vector3.Distance(previousPosition, position);
            // Fill short gaps between samples. A warp or frame change starts a new stroke.
            if (previousPlayer == player && distance <= 2f && Time.time - previousTime <= 0.35f)
            {
                if (distance < 0.14f) return;
                int segments = Mathf.CeilToInt(distance / (CellSize * 0.5f));
                for (int step = 1; step < segments; step++)
                    Paint(currentArea.Cells, Vector3.Lerp(previousPosition, position, (float)step / segments));
            }
            Paint(currentArea.Cells, position);
            previousPosition = position;
            previousPlayer = player;
            previousTime = Time.time;
        }

        private static void Paint(HashSet<Vector3Int> cells, Vector3 position)
        {
            Vector3 low = (position - Vector3.one * PaintRadius) / CellSize;
            Vector3 high = (position + Vector3.one * PaintRadius) / CellSize;
            for (int x = Mathf.FloorToInt(low.x); x <= Mathf.FloorToInt(high.x); x++)
            for (int y = Mathf.FloorToInt(low.y); y <= Mathf.FloorToInt(high.y); y++)
            for (int z = Mathf.FloorToInt(low.z); z <= Mathf.FloorToInt(high.z); z++)
            {
                var cell = new Vector3Int(x, y, z);
                if ((CellCenter(cell) - position).sqrMagnitude <= PaintRadius * PaintRadius) cells.Add(cell);
            }
        }

        private static Vector3 CellCenter(Vector3Int cell)
        {
            return new Vector3(cell.x + 0.5f, cell.y + 0.5f, cell.z + 0.5f) * CellSize;
        }

        private bool TryArrival(PlayerCharacterController player, Vector3 position, out Vector3 view)
        {
            Vector3 delta;
            view = Vector3.zero;
            if (anchor == null || player == null || previousPlayer != player || PlayerState.IsInsideShip() ||
                PlayerState.IsDead() || !recentPath.TryPrevious(position, out delta)) return false;
            var camera = Locator.GetPlayerCamera();
            var up = player.transform.up;
            var forward = Vector3.ProjectOnPlane(camera == null ? player.transform.forward : camera.transform.forward, up);
            if (forward.sqrMagnitude < 0.03f) forward = Vector3.ProjectOnPlane(player.transform.forward, up);
            if (forward.sqrMagnitude < 0.001f) return false;
            forward.Normalize();
            view = ViewOffset(anchor.TransformDirection(delta), up, forward);
            return true;
        }

        private void Reply(long request, PlayerCharacterController player, Vector3 position)
        {
            int action = channel.ReadInt32(8);
            float radius = channel.ReadSingle(12);
            if (request != channel.ReadInt64(0)) return;
            handled = request;
            if (action >= 5 && action <= 7)
            {
                string reading;
                try { reading = PlanetReading(player, action == 6, action == 7); }
                catch (Exception err)
                {
                    UnityEngine.Debug.LogWarning("[VisitedSpace] Globe reading unavailable: " + err.GetType().Name);
                    reading = "{}";
                }
                Vector3 arrival;
                if (action != 6 && TryArrival(player, position, out arrival))
                {
                    reading = reading.Substring(0, reading.Length - 1) + (reading.Length == 2 ? "" : ",") +
                        string.Format(CultureInfo.InvariantCulture, "\"arrival\":[{0:F2},{1:F2},{2:F2}]}}", arrival.x, arrival.y, arrival.z);
                }
                var payload = Encoding.UTF8.GetBytes(reading);
                channel.WriteArray(DataOffset, payload, 0, payload.Length);
                channel.Write(28, payload.Length);
                channel.Write(16, request);
                return;
            }
            int count = -1;
            channel.Write(60, 0);
            int storedOut = currentArea == null ? 0 : currentArea.Cells.Count;

            if (action == 2)
            {
                ResetAll();
                count = 0;
                storedOut = 0;
            }
            else if (action == 3)
            {
                count = SaveToDisk() ? 0 : -3;
                storedOut = TotalStoredCells();
            }
            else if (action == 4)
            {
                LoadFromDisk();
                currentArea = anchor == null ? null : GetArea(anchor);
                previousPlayer = null;
                count = 0;
                storedOut = TotalStoredCells();
            }
            else if (action == 1 && currentArea != null && radius >= 6f && radius <= 12f)
            {
                var camera = Locator.GetPlayerCamera();
                Vector3 up = player.transform.up;
                Vector3 forward = Vector3.ProjectOnPlane(camera == null ? player.transform.forward : camera.transform.forward, up);
                if (forward.sqrMagnitude < 0.03f) forward = player.transform.forward;
                forward.Normalize();
                Vector3 right = anchor.InverseTransformDirection(Vector3.Cross(up, forward));
                forward = anchor.InverseTransformDirection(forward);
                up = anchor.InverseTransformDirection(up);
                snapshot.Clear();
                foreach (var cell in currentArea.Cells)
                {
                    Vector3 offset = CellCenter(cell) - position;
                    if (offset.sqrMagnitude > radius * radius) continue;
                    snapshot.Add(Vector3.Dot(offset, right));
                    snapshot.Add(Vector3.Dot(offset, up));
                    snapshot.Add(Vector3.Dot(offset, forward));
                }
                count = snapshot.Count / 3;
                if (DataOffset + snapshot.Count * sizeof(float) > Capacity)
                    count = -2;
                else if (count > 0)
                    channel.WriteArray(DataOffset, snapshot.ToArray(), 0, snapshot.Count);
                int end = DataOffset + snapshot.Count * sizeof(float);
                Vector3 arrival;
                if (count >= 0 && end + 12 <= Capacity && TryArrival(player, position, out arrival))
                {
                    channel.Write(end, arrival.x);
                    channel.Write(end + 4, arrival.y);
                    channel.Write(end + 8, arrival.z);
                    channel.Write(60, 0x41525231);
                }
            }
            channel.Write(28, count);
            channel.Write(32, currentArea == null ? 0 : currentArea.Id);
            channel.Write(36, storedOut);
            channel.Write(40, radius);
            channel.Write(44, CellSize);
            if (action == 1) channel.Write(56, TotalStoredCells());
            channel.Write(16, request);
        }

        private void OnDestroy()
        {
            if (activeInstance == this) activeInstance = null;
            if (harmony != null) harmony.UnpatchSelf();
            if (channel != null)
            {
                channel.Write(24, 0);
                channel.Dispose();
            }
            if (map != null) map.Dispose();
        }
    }
}
