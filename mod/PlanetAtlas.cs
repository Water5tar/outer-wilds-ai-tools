using System;
using System.Globalization;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed partial class VisitedSpace
    {
        internal sealed class WalkHistory
        {
            private Vector3 center, last;
            private object area;
            private float seconds, lastTime;
            private int progress;
            private readonly HashSet<Vector3Int> tiles = new HashSet<Vector3Int>();
            internal bool remind;

            internal void Observe(object frame, Vector3 pos, float now, bool walking, int progressMark)
            {
                float dt = now-lastTime, step = Vector3.Distance(last,pos);
                if (area != frame || Vector3.Distance(center,pos)>30f || progress != progressMark || step>3f)
                {
                    center=pos; tiles.Clear(); seconds=0f; remind=false;
                }
                else if (walking && dt>0f && dt<0.35f && step>0.035f)
                {
                    if (tiles.Add(Vector3Int.FloorToInt(pos/5f))) { seconds=0f; remind=false; }
                    else seconds+=dt;
                    if (seconds>=90f) { remind=true; seconds=0f; }
                }
                area=frame; progress=progressMark; last=pos; lastTime=now;
            }
        }
        private readonly WalkHistory walkHistory = new WalkHistory();
        private float lastGroundTime;
        private string atlasProfile, atlasId;
        private Transform atlasFrame;

        private void RenewAtlas(string profilePath)
        {
            atlasFrame = null;
            Directory.CreateDirectory(storageDir);
            string path = profilePath + ".atlas";
            string temp = path + ".tmp";
            File.WriteAllText(temp, Guid.NewGuid().ToString("N"));
            if (File.Exists(path)) File.Replace(temp,path,null);
            else File.Move(temp,path);
        }

        private void TrackWalk(PlayerCharacterController player, Vector3 position)
        {
            float now = Time.time;
            bool grounded = player.IsGrounded();
            if (grounded) lastGroundTime = now;
            var tools = Locator.GetToolModeSwapper();
            bool walking = OWInput.IsInputMode(InputMode.Character) && (grounded || now - lastGroundTime < 0.9f)
                && (tools == null || !tools.IsInToolMode(ToolMode.Translator));
            walkHistory.Observe(currentArea, position, now, walking, NearbyInteractions.Progress);
        }

        internal static Vector2 Coordinates(Vector3 local)
        {
            float horizontal = Mathf.Sqrt(local.x*local.x + local.z*local.z);
            return new Vector2(Mathf.Atan2(local.y, horizontal) * Mathf.Rad2Deg,
                               Mathf.Atan2(-local.x, local.z) * Mathf.Rad2Deg);
        }

        internal static float? CompassHeading(Vector3 local, Vector3 view)
        {
            var normal = local.normalized;
            var east = Vector3.Cross(normal,Vector3.up);
            var ahead = Vector3.ProjectOnPlane(view.normalized,normal);
            if (normal.sqrMagnitude < 0.5f || east.sqrMagnitude < 1e-10f || ahead.sqrMagnitude < 0.001f)
                return null;
            east.Normalize();
            var north = Vector3.Cross(east,normal);
            return Mathf.Repeat(Mathf.Atan2(Vector3.Dot(ahead,east),Vector3.Dot(ahead,north))*Mathf.Rad2Deg,360f);
        }

        private static string Pair(Vector2 p)
        {
            return string.Format(CultureInfo.InvariantCulture, "[{0:F6},{1:F6}]", p.x, p.y);
        }

        private string PlanetReading(PlayerCharacterController player, bool full, bool consumeNote)
        {
            var detector = Locator.GetPlayerRulesetDetector();
            var rule = detector == null ? null : detector.GetPlanetoidRuleset();
            bool piloting = OWInput.IsInputMode(InputMode.ShipCockpit | InputMode.LandingCam);
            var vessel = piloting ? Locator.GetShipBody() : null;
            if (vessel != null && (rule == null || !detector.GetUseMinimap()))
            {
                var shipDetector = Locator.GetShipDetector();
                detector = shipDetector == null ? null : shipDetector.GetComponent<RulesetDetector>();
                rule = detector == null ? null : detector.GetPlanetoidRuleset();
            }
            if (player == null || rule == null || !detector.GetUseMinimap() || string.IsNullOrEmpty(loadedProfile))
                return "{}";
            var frame = rule.transform;
            var local = frame.InverseTransformPoint(vessel == null ? player.transform.position : vessel.GetPosition());
            if (local.sqrMagnitude < 0.01f) return "{}";
            if (atlasFrame != frame || atlasProfile != loadedProfile)
            {
                string generationPath = ProfileFilePath() + ".atlas";
                string generation = File.Exists(generationPath) ? File.ReadAllText(generationPath) : "";
                using (var hash = SHA256.Create())
                    atlasId = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(loadedProfile + "|" + generation + "|" + AreaKey(frame)))).Replace("-", "");
                atlasFrame = frame; atlasProfile = loadedProfile;
            }
            var cam = Locator.GetPlayerCamera();
            var facing = vessel != null ? vessel.transform : cam == null ? player.transform : cam.transform;
            var degrees = CompassHeading(local,frame.InverseTransformDirection(facing.forward));
            string yaw = degrees.HasValue ? degrees.Value.ToString("F2",CultureInfo.InvariantCulture) : "null";
            var json = new StringBuilder("{\"planet\":\"").Append(atlasId).Append("\",\"player\":")
                .Append(Pair(Coordinates(local))).Append(vessel == null ? ",\"facing\":\"view\"" : ",\"facing\":\"ship\"").Append(",\"yaw\":").Append(yaw)
                .Append(",\"wander\":").Append(walkHistory.remind ? "true" : "false");
            if (consumeNote) walkHistory.remind = false;
            if (full)
            {
                var ship = Locator.GetShipBody();
                var shipDetector = Locator.GetShipDetector();
                var shipRule = shipDetector == null ? null : shipDetector.GetComponent<RulesetDetector>();
                if (ship != null && shipRule != null && shipRule.GetPlanetoidRuleset() == rule)
                    json.Append(",\"ship\":").Append(Pair(Coordinates(frame.InverseTransformPoint(ship.transform.position))));
                var pixels = new byte[360 * 180 / 8];
                var planetBody = rule.GetAttachedOWRigidbody();
                if (planetBody != null)
                {
                    foreach (var body in FindObjectsOfType<OWRigidbody>())
                    {
                        if (body == null) continue;
                        bool belongs = body == planetBody || (anchor == body.transform && currentArea != null);
                        for (var sector = body.GetSimulateInSector(); !belongs && sector != null; sector = sector.GetParentSector())
                            belongs = sector.GetOWRigidbody() == planetBody;
                        Area area;
                        if (!belongs || !areas.TryGetValue(AreaKey(body.transform), out area) || area.Cells.Count == 0) continue;
                        var matrix = frame.worldToLocalMatrix * body.transform.localToWorldMatrix;
                        foreach (var cell in area.Cells)
                        {
                            var ll = Coordinates(matrix.MultiplyPoint3x4(CellCenter(cell)));
                            int x = (Mathf.FloorToInt(ll.y + 180f) + 360) % 360;
                            int y = Mathf.Clamp(Mathf.FloorToInt(90f - ll.x), 0, 179);
                            int bit = y * 360 + x;
                            pixels[bit >> 3] |= (byte)(1 << (bit & 7));
                        }
                    }
                }
                json.Append(",\"footprint\":\"").Append(Convert.ToBase64String(pixels)).Append('"');
            }
            return json.Append('}').ToString();
        }
    }
}
