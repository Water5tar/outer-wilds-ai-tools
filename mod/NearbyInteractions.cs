using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace LocalOuterWildsControl
{
    internal sealed class NearbyInteractions : MonoBehaviour
    {
        private const int Capacity = 65536;
        private const float Radius = 20f;
        private const int PayloadOffset = 24;
        private readonly List<Candidate> targets = new List<Candidate>();
        private static readonly FieldInfo TextId = AccessTools.Field(typeof(SingleInteractionVolume), "_textID");
        private static readonly FieldInfo CharacterName = AccessTools.Field(typeof(CharacterDialogueTree), "_characterName");
        private static readonly FieldInfo Attention = AccessTools.Field(typeof(CharacterDialogueTree), "_attentionPoint");
        private static readonly FieldInfo AttentionOffset = AccessTools.Field(typeof(CharacterDialogueTree), "_attentionPointOffset");
        private static readonly FieldInfo AnimatedDialogue = AccessTools.Field(typeof(CharacterAnimController), "_dialogueTree");
        private readonly Dictionary<CharacterDialogueTree, CharacterAnimController> models = new Dictionary<CharacterDialogueTree, CharacterAnimController>();
        private static readonly FieldInfo TriggerActive = AccessTools.Field(typeof(OWTriggerVolume), "_active");
        private static readonly FieldInfo ReceiverCollider = AccessTools.Field(typeof(InteractReceiver), "_owCollider");
        private static readonly FieldInfo MultiCollider = AccessTools.Field(typeof(MultiInteractReceiver), "_owCollider");
        private static readonly FieldInfo ZoneTrigger = AccessTools.Field(typeof(InteractZone), "_trigger");
        private static readonly FieldInfo Options = AccessTools.Field(typeof(MultipleInteractionVolume), "_listInteractions");
        private readonly Dictionary<InteractVolume, CharacterDialogueTree> dialogues =
            new Dictionary<InteractVolume, CharacterDialogueTree>();
        private readonly ConditionalWeakTable<InteractVolume, string> keys = new ConditionalWeakTable<InteractVolume, string>();
        private readonly HashSet<string> seen = new HashSet<string>();
        private static NearbyInteractions instance;
        internal static int Progress { get; private set; }
        private NomaiTextLine[] wallLines = new NomaiTextLine[0];
        private NomaiComputerRing[] rings = new NomaiComputerRing[0];
        private readonly RaycastHit[] sightHits = new RaycastHit[64];
        private readonly NomaiTextVisibility.SightHit[] textHits = new NomaiTextVisibility.SightHit[64];
        private readonly Collider[] textContacts = new Collider[16];
        private readonly ConditionalWeakTable<NomaiText, string> textKeys = new ConditionalWeakTable<NomaiText, string>();
        private Harmony harmony;
        private string loadedProfile, profilePath;
        private bool dirty, profileReady;
        private float nextFlush;
        private MemoryMappedFile map;
        private MemoryMappedViewAccessor channel;
        private InteractVolume[] interactVolumes = new InteractVolume[0];
        private RepairReceiver[] repairReceivers = new RepairReceiver[0];
        private int servedRequest;
        private readonly NearbyRefreshSchedule refresh = new NearbyRefreshSchedule();
        private readonly string sightCheck = Environment.GetEnvironmentVariable("OW_DIRECTOR_SIGHT_CHECK");
        private string sightFlagPath, sightLogPath;
        private long sequence;

        private sealed class Candidate
        {
            public string kind;
            public bool seen;
            public Vector3 offset;
            public float meters;
        }

        internal void Initialize(PointNavigation pointNavigation)
        {
            instance = this;
            var assemblyPath = typeof(NearbyInteractions).Assembly.Location;
            var modDirectory = string.IsNullOrEmpty(assemblyPath) ? GetComponent<CameraInput>().ModHelper.Manifest.ModFolderPath :
                Path.GetDirectoryName(assemblyPath);
            sightFlagPath = Path.Combine(modDirectory, "sight-check.flag");
            sightLogPath = Path.Combine(modDirectory, "sight-check.log");
            harmony = new Harmony("local.codex.outerwilds.nearbyinteractions");
            Patch(typeof(SingleInteractionVolume), "UpdateInput", "SingleInput");
            Patch(typeof(MultipleInteractionVolume), "UpdateInput", "MultipleInput");
            Patch(typeof(CharacterDialogueTree), "StartConversation", "ConversationStarted");
            Patch(typeof(PlayerData), "SaveCurrentGame", "GameSaved");
            Patch(typeof(PlayerData), "ResetGame", "GameReset");
            harmony.Patch(AccessTools.Method(typeof(NomaiText), "SetAsTranslated", new[] { typeof(int) }),
                postfix: new HarmonyMethod(typeof(NearbyInteractions), "Translated"));
            map = MemoryMappedFile.CreateOrOpen("Local\\CodexOuterWildsInteractionSphere", Capacity);
            channel = map.CreateViewAccessor();
            servedRequest = channel.ReadInt32(20);
            sequence = channel.ReadInt64(0) & ~1L;
            channel.Write(0, ++sequence);
            channel.Write(8, 0);
            channel.Write(12, servedRequest);
            using (var process = Process.GetCurrentProcess()) channel.Write(16, process.Id);
            channel.Write(0, ++sequence);
        }

        private void Patch(Type type, string original, string postfix)
        {
            harmony.Patch(AccessTools.Method(type, original, Type.EmptyTypes),
                postfix: new HarmonyMethod(typeof(NearbyInteractions), postfix));
        }

        private static void SingleInput(SingleInteractionVolume __instance, bool ____hasInteracted, bool ____isInteractPressed)
        {
            if (____hasInteracted || ____isInteractPressed) RecordFocused(__instance);
        }

        private static void MultipleInput(MultipleInteractionVolume __instance, bool ____hasInteracted, bool ____isInteractPressed)
        {
            if (____hasInteracted || ____isInteractPressed) RecordFocused(__instance);
        }

        private static void RecordFocused(InteractVolume volume)
        {
            try
            {
                if (instance != null && volume != null && volume.isActiveAndEnabled && volume.IsFocused())
                    instance.MarkSeen(volume);
            }
            catch (Exception ex) { Warn(ex); }
        }

        private static void ConversationStarted(CharacterDialogueTree __instance)
        {
            try
            {
                if (instance != null && __instance != null) instance.MarkSeen(__instance.GetInteractVolume());
            }
            catch (Exception ex) { Warn(ex); }
        }

        private static void GameSaved()
        {
            try { if (instance != null && instance.SyncProfile()) instance.Flush(); }
            catch (Exception ex) { Warn(ex); }
        }

        private static void GameReset()
        {
            try
            {
                if (instance == null || !instance.SyncProfile()) return;
                instance.seen.Clear();
                instance.dirty = true;
                instance.Flush();
            }
            catch (Exception ex) { Warn(ex); }
        }

        private static void Warn(Exception error)
        {
            UnityEngine.Debug.LogWarning("Nearby interaction tracking: " + error.GetType().Name);
        }

        private void MarkSeen(InteractVolume volume)
        {
            if (volume != null && SyncProfile() && seen.Add(keys.GetValue(volume, StableKey))) { dirty = true; Progress++; }
        }

        private static void Translated(NomaiText __instance, int __0)
        {
            try
            {
                if (instance != null && instance.SyncProfile() && __instance.IsTranslated(__0) &&
                    instance.seen.Add(instance.NodeKey(__instance, __0))) { instance.dirty = true; Progress++; }
            }
            catch (Exception ex) { Warn(ex); }
        }

        private string NodeKey(NomaiText owner, int entry)
        {
            return textKeys.GetValue(owner, StableKey) + "/" + entry.ToString(CultureInfo.InvariantCulture);
        }

        private static string StableKey(Component volume)
        {
            var transform = volume.transform;
            var names = new Stack<string>();
            for (var node = transform; node != null; node = node.parent)
            {
                // Distinguish repeated prefab branches without depending on unrelated siblings.
                int ordinal = 0;
                if (node.parent != null)
                    for (int i = 0; i < node.GetSiblingIndex(); i++)
                        if (node.parent.GetChild(i).name == node.name) ordinal++;
                names.Push(Uri.EscapeDataString(node.name) + ":" + ordinal.ToString(CultureInfo.InvariantCulture));
            }
            var local = transform.localPosition;
            string identity = string.Format(CultureInfo.InvariantCulture, "{0}|{1}|{2}|{3},{4},{5}",
                volume.gameObject.scene.name, transform.root.name, string.Join("/", names.ToArray()),
                Mathf.RoundToInt(local.x * 10f), Mathf.RoundToInt(local.y * 10f), Mathf.RoundToInt(local.z * 10f));
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(identity)), 0, 16)
                    .Replace("-", "").ToLowerInvariant();
        }

        private bool SyncProfile()
        {
            var manager = StandaloneProfileManager.SharedInstance;
            var profile = manager == null ? null : manager.currentProfile;
            string name = profile == null ? null : profile.profileName;
            if (string.IsNullOrEmpty(name)) return false;
            if (name == loadedProfile) return true;
            Flush();
            var safe = new StringBuilder();
            var invalid = Path.GetInvalidFileNameChars();
            foreach (char ch in name)
            {
                if (Array.IndexOf(invalid, ch) >= 0 || ch == '%') safe.AppendFormat("%{0:X4}", (int)ch);
                else safe.Append(ch);
            }
            string path = Path.Combine(Path.GetDirectoryName(typeof(NearbyInteractions).Assembly.Location),
                "seen-interactions", safe + ".txt");
            var lines = File.Exists(path) ? File.ReadAllLines(path) : new string[0];
            seen.Clear();
            seen.UnionWith(lines);
            profilePath = path;
            loadedProfile = name;
            return true;
        }

        private void Flush()
        {
            if (!dirty) return;
            Directory.CreateDirectory(Path.GetDirectoryName(profilePath));
            string temp = profilePath + ".tmp";
            File.WriteAllLines(temp, seen);
            if (File.Exists(profilePath)) File.Replace(temp, profilePath, null);
            else File.Move(temp, profilePath);
            dirty = false;
        }

        private void LateUpdate()
        {
            if (channel == null) return;
            int requested = channel.ReadInt32(20);
            if (requested == servedRequest)
            {
                if (dirty && Time.timeScale == 0f) FlushIfDue();
                return;
            }
            profileReady = false;
            try
            {
                profileReady = SyncProfile();
                if (dirty && Time.timeScale == 0f) FlushIfDue();
            }
            catch (Exception ex) { Warn(ex); }
            targets.Clear();
            var player = Locator.GetPlayerController();
            bool ready = player != null && Application.isFocused &&
                Cursor.lockState == CursorLockMode.Locked && OWInput.IsInputMode(InputMode.Character);
            if (ready) Scan(player.transform);
            byte[] bytes = Encoding.UTF8.GetBytes(EncodeSnapshot(ready));
            channel.Write(0, ++sequence);
            if (bytes.Length <= Capacity - PayloadOffset)
            {
                channel.WriteArray(PayloadOffset, bytes, 0, bytes.Length);
                channel.Write(8, bytes.Length);
            }
            else channel.Write(8, -1);
            channel.Write(12, requested);
            servedRequest = requested;
            channel.Write(0, ++sequence);
        }

        private void FlushIfDue()
        {
            if (Time.unscaledTime < nextFlush) return;
            nextFlush = Time.unscaledTime + 4f;
            try { Flush(); }
            catch (Exception ex) { Warn(ex); }
        }

        private string EncodeSnapshot(bool ready)
        {
            var json = new StringBuilder();
            json.AppendFormat(CultureInfo.InvariantCulture,
                "{{\"visible_only\":true,\"radius\":{0:0},\"ready\":{1},\"targets\":[", Radius, ready && profileReady ? "true" : "false");
            for (int index = 0; index < targets.Count; index++)
            {
                if (index != 0) json.Append(',');
                var target = targets[index];
                json.AppendFormat(CultureInfo.InvariantCulture,
                    "{{\"kind\":\"{0}\",\"seen\":{5},\"right_m\":{1:0.00},\"up_m\":{2:0.00},\"forward_m\":{3:0.00},\"meters\":{4:0.00}}}",
                    target.kind, target.offset.x, target.offset.y, target.offset.z, target.meters, target.seen ? "true" : "false");
            }
            return json.Append("]}").ToString();
        }

        private void Scan(Transform player)
        {
            // Native interactors can use different physics layers and the game's own
            // trigger shapes. Measure their positions without invoking observation.
            var playerBody = Locator.GetPlayerBody();
            var detector = Locator.GetPlayerRulesetDetector();
            var rule = detector == null ? null : detector.GetPlanetoidRuleset();
            var planet = rule == null ? null : rule.GetAttachedOWRigidbody();
            var sectors = Locator.GetPlayerSectorDetector();
            var lastSector = sectors == null ? null : sectors.GetLastEnteredSector();
            int sectorSignature = sectors == null ? 0 : unchecked(sectors.GetNumberOccupiedSectors() * 397 ^
                (lastSector == null ? 0 : lastSector.GetInstanceID()));
            bool diagnostics = File.Exists(sightFlagPath) || File.Exists(sightCheck);
            if (refresh.Due(Time.unscaledTime, UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle,
                playerBody == null ? 0 : playerBody.GetInstanceID(), planet == null ? 0 : planet.GetInstanceID(), sectorSignature))
            {
                interactVolumes = FindObjectsOfType<InteractVolume>();
                repairReceivers = FindObjectsOfType<RepairReceiver>();
                var lines = new HashSet<NomaiTextLine>(FindObjectsOfType<NomaiTextLine>());
                foreach (var wall in FindObjectsOfType<NomaiWallText>())
                    lines.UnionWith(wall.GetComponentsInChildren<NomaiTextLine>(false));
                wallLines = new NomaiTextLine[lines.Count];
                lines.CopyTo(wallLines);
                rings = FindObjectsOfType<NomaiComputerRing>();
                dialogues.Clear();
                models.Clear();
                foreach (var model in FindObjectsOfType<CharacterAnimController>())
                {
                    var tree = (CharacterDialogueTree)AnimatedDialogue.GetValue(model);
                    if (tree != null) models[tree] = model;
                }
                foreach (var dialogue in FindObjectsOfType<CharacterDialogueTree>())
                {
                    if (!dialogue.gameObject.activeInHierarchy) continue;
                    var volume = dialogue.GetInteractVolume();
                    if (volume != null) dialogues[volume] = dialogue;
                }
                refresh.Refreshed(Time.unscaledTime, interactVolumes.Length == 0 || repairReceivers.Length == 0 ||
                    wallLines.Length == 0 || rings.Length == 0 || models.Count == 0 || dialogues.Count == 0);
            }
            Vector3 origin = player.position;
            var sightRows = diagnostics ? new List<string>() : null;
            foreach (var line in wallLines)
            {
                if (line == null) { refresh.DestroyedEntry(); continue; }
                if (!line.gameObject.activeInHierarchy) continue;
                bool active = line.IsActive(), hidden = line.IsHidden();
                if ((!active || hidden) && !diagnostics) continue;
                var point = line.GetWorldCenter();
                if ((point-origin).sqrMagnitude > Radius*Radius) continue;
                var owner = line.GetComponentInParent<NomaiText>();
                Vector3? normal = owner is NomaiWallText ? owner.transform.forward : (Vector3?)null;
                bool visible = active && !hidden && AddText(owner, line.GetEntryID(), point, player, origin,
                    normal, line.GetPointAlongLine(0.5f));
                if (diagnostics)
                    sightRows.Add(DescribeTextSight(player, point, owner, normal, active, hidden, visible));
            }
            if (diagnostics) WriteSightCheck(sightRows);
            foreach (var ring in rings)
            {
                if (ring == null) { refresh.DestroyedEntry(); continue; }
                if (!ring.gameObject.activeInHierarchy || !ring.IsActivated()) continue;
                AddText(ring.GetComputer(), ring.GetEntryID(), ring.GetPointOnRing(0.5f, origin), player, origin, null, null);
            }
            foreach (var volume in interactVolumes)
            {
                if (volume == null) { refresh.DestroyedEntry(); continue; }
                if (!volume.gameObject.activeInHierarchy || volume.transform.IsChildOf(player)) continue;
                Vector3 point;
                if (TryGetInteractionPoint(volume, out point) || volume.IsFocused()) AddCandidate(volume, point, player, origin);
            }
            foreach (var repair in repairReceivers)
            {
                if (repair == null) { refresh.DestroyedEntry(); continue; }
                if (!repair.gameObject.activeInHierarchy || !repair.IsRepairable()) continue;
                var collider = repair.GetComponent<Collider>();
                if (collider != null && collider.enabled) AddCandidate(repair, collider.bounds.center, player, origin);
            }
            targets.Sort((left, right) => left.meters.CompareTo(right.meters));
        }

        private static bool TryGetInteractionPoint(InteractVolume volume, out Vector3 point)
        {
            point = volume.transform.position;
            if (volume is MultipleInteractionVolume)
            {
                var options = (List<MultipleInteractionVolume.Interaction>)Options.GetValue(volume);
                if (options == null || !options.Exists(option => option != null && option.interactionEnabled)) return false;
            }
            OWCollider receiver = null;
            if (volume is InteractReceiver) receiver = (OWCollider)ReceiverCollider.GetValue(volume);
            if (volume is MultiInteractReceiver) receiver = (OWCollider)MultiCollider.GetValue(volume);
            if (receiver != null && !receiver.IsActive()) return false;
            var trigger = volume is InteractZone ? (OWTriggerVolume)ZoneTrigger.GetValue(volume) : volume.GetComponent<OWTriggerVolume>();
            if (trigger != null)
            {
                if (!(bool)TriggerActive.GetValue(trigger)) return false;
                var shape = trigger.GetShape();
                if (shape != null)
                {
                    point = shape.GetWorldSpaceCenter();
                    return shape.active;
                }
            }
            var collider = receiver == null ? volume.GetComponent<Collider>() : receiver.GetCollider();
            if (collider == null) return true;
            point = collider.bounds.center;
            return collider.enabled;
        }

        private string Kind(InteractVolume volume)
        {
            if (volume is SingleInteractionVolume)
            {
                var id = (UITextType)TextId.GetValue(volume);
                if (id == UITextType.ReadPrompt || id == UITextType.RecordingPrompt) return "read";
                if (id == UITextType.TalkPrompt || id == UITextType.TalkToPrompt) return "talk";
            }
            CharacterDialogueTree dialogue;
            if (dialogues.TryGetValue(volume, out dialogue) && dialogue != null && dialogue.gameObject.activeInHierarchy)
                return string.IsNullOrEmpty((string)CharacterName.GetValue(dialogue)) ? "read" : "talk";
            return "interact";
        }

        private void AddCandidate(Component target, Vector3 point, Transform player, Vector3 origin)
        {
            var volume = target as InteractVolume;
            Transform witness = target.transform;
            CharacterDialogueTree dialogue = null;
            CharacterAnimController model = null;
            if (volume != null && dialogues.TryGetValue(volume, out dialogue))
            {
                if (dialogue == null) refresh.DestroyedEntry();
                else if (models.TryGetValue(dialogue, out model) && model == null) refresh.DestroyedEntry();
                var focus = dialogue == null ? null : (Transform)Attention.GetValue(dialogue);
                if (focus != null)
                {
                    witness = focus;
                    point = focus.TransformPoint((Vector3)AttentionOffset.GetValue(dialogue));
                }
            }
            Vector3 displacement = point - origin;
            float distanceSquared = displacement.sqrMagnitude;
            if (distanceSquared > Radius * Radius) return;
            if (!Visible(point, witness, volume, model) && !FocusedSurfaceVisible(volume, model))
            {
                if (model == null) return;
                var animator = model.GetComponentInChildren<Animator>();
                var head = animator != null && animator.isHuman ? animator.GetBoneTransform(HumanBodyBones.Head) : null;
                if (head == null || !Visible(head.position, head, volume, model)) return;
                displacement = head.position - origin;
                distanceSquared = displacement.sqrMagnitude;
                if (distanceSquared > Radius*Radius) return;
            }
            float meters = Mathf.Sqrt(distanceSquared);
            targets.Add(new Candidate {
                kind = volume == null ? "repair" : Kind(volume),
                seen = volume != null && profileReady && seen.Contains(keys.GetValue(volume, StableKey)),
                offset = player.InverseTransformDirection(displacement), meters = meters
            });
        }

        private bool FocusedSurfaceVisible(InteractVolume volume, CharacterAnimController model)
        {
            if (!(volume is InteractReceiver) || !volume.IsFocused()) return false;
            var wrapper = (OWCollider)ReceiverCollider.GetValue(volume);
            var collider = wrapper == null ? null : wrapper.GetCollider();
            var camera = Locator.GetPlayerCamera();
            if (collider == null || camera == null) return false;
            RaycastHit hit;
            return collider.Raycast(new Ray(camera.transform.position, camera.transform.forward), out hit, Radius) &&
                Visible(hit.point, collider.transform, volume, model);
        }

        private bool Visible(Vector3 point, Transform target, InteractVolume volume = null, CharacterAnimController model = null)
        {
            var camera = Locator.GetPlayerCamera();
            if (camera == null) return false;
            var eye = camera.transform.position;
            var delta = point - eye;
            int count = Physics.RaycastNonAlloc(eye, delta.normalized, sightHits, delta.magnitude, OWLayerMask.physicalMask, QueryTriggerInteraction.Ignore);
            if (count == sightHits.Length) return false;
            var player = Locator.GetPlayerController();
            int nearest = -1;
            for (int i=0; i<count; i++)
            {
                var hit = sightHits[i];
                var obstacle = hit.collider.transform;
                if (player != null && obstacle.IsChildOf(player.transform)) continue;
                if (nearest < 0 || hit.distance < sightHits[nearest].distance) nearest = i;
            }
            if (nearest < 0) return true;
            var first = sightHits[nearest];
            var solid = first.collider.transform;
            if (model != null && solid.IsChildOf(model.transform)) return true;
            if (volume != null && first.collider.GetComponentInParent<InteractVolume>() == volume) return true;
            return solid == target && (first.point-point).sqrMagnitude < 0.01f;
        }

        private sealed class DirectSight
        {
            internal float firstSolidDist = -1f, firstSolidToPointM = -1f;
            internal int firstSolidLayer = -1;
            internal bool hitOwnerTrigger;

            internal void ReadSorted(NomaiTextVisibility.SightHit[] hits, int count)
            {
                for (int i = 0; i < count; i++)
                {
                    var hit = hits[i];
                    if (hit.IsPlayer) continue;
                    if (hit.IsOwner && hit.IsTrigger) hitOwnerTrigger = true;
                    if (hit.IsTrigger || firstSolidLayer >= 0) continue;
                    firstSolidDist = hit.Distance;
                    firstSolidLayer = hit.Layer;
                    firstSolidToPointM = Mathf.Sqrt(hit.EndpointDistanceSq);
                }
            }
        }

        private Collider[] GetTextContacts(Vector3 targetPoint, out int count)
        {
            count = Physics.OverlapSphereNonAlloc(targetPoint, 0.02f, textContacts,
                OWLayerMask.blockableInteractMask, QueryTriggerInteraction.Ignore);
            if (count < textContacts.Length) return textContacts;
            var all = Physics.OverlapSphere(targetPoint, 0.02f,
                OWLayerMask.blockableInteractMask, QueryTriggerInteraction.Ignore);
            count = all.Length;
            return all;
        }

        private bool CastTextSight(Vector3 eye, Vector3 targetPoint, NomaiText owner, Transform playerTransform,
            bool acceptBackingAtEndpoint, DirectSight direct = null)
        {
            var delta = targetPoint - eye;
            if (delta.sqrMagnitude < 1e-8f) return true;
            var direction = delta.normalized;
            float length = delta.magnitude;
            var hits = sightHits;
            int count = Physics.RaycastNonAlloc(eye, direction, hits, length,
                OWLayerMask.blockableInteractMask, QueryTriggerInteraction.Collide);
            if (count == sightHits.Length)
            {
                hits = Physics.RaycastAll(eye, direction, length,
                    OWLayerMask.blockableInteractMask, QueryTriggerInteraction.Collide);
                count = hits.Length;
            }
            var values = count <= textHits.Length ? textHits : new NomaiTextVisibility.SightHit[count];
            int used = 0, contactCount = 0;
            Collider[] contacts = null;
            for (int i = 0; i < count; i++)
            {
                var hit = hits[i];
                var collider = hit.collider;
                if (collider == null) continue;
                bool player = collider.transform.IsChildOf(playerTransform);
                bool own = !player && owner != null && collider.GetComponentInParent<NomaiText>() == owner;
                bool trigger = collider.isTrigger;
                bool overlaps = false;
                if (acceptBackingAtEndpoint && !player && !own && !trigger)
                {
                    if (contacts == null) contacts = GetTextContacts(targetPoint, out contactCount);
                    overlaps = Array.IndexOf(contacts, collider, 0, contactCount) >= 0;
                }
                values[used++] = new NomaiTextVisibility.SightHit {
                    Distance = hit.distance, EndpointDistanceSq = (hit.point - targetPoint).sqrMagnitude,
                    IsPlayer = player, IsOwner = own, IsTrigger = trigger, OverlapsTarget = overlaps,
                    Layer = direct == null ? -1 : collider.gameObject.layer
                };
            }
            bool clear = NomaiTextVisibility.EvaluateHits(values, used, acceptBackingAtEndpoint);
            if (direct != null) direct.ReadSorted(values, used);
            return clear;
        }

        private string DescribeTextSight(Transform player, Vector3 point, NomaiText owner, Vector3? normal,
            bool active, bool hidden, bool visible)
        {
            var camera = Locator.GetPlayerCamera();
            var direct = new DirectSight();
            float frontDot = 0f;
            bool directClear = false, liftedClear = false, backingClear = false;
            if (camera != null)
            {
                var eye = camera.transform.position;
                if (normal.HasValue) frontDot = Vector3.Dot(eye - point, normal.Value);
                if (!normal.HasValue || NomaiTextVisibility.IsFrontSide(eye, point, normal.Value))
                {
                    directClear = CastTextSight(eye, point, owner, player, false, direct);
                    Vector3 lifted;
                    if (normal.HasValue && NomaiTextVisibility.ComputeLiftPoint(eye, point, normal.Value, out lifted))
                    {
                        liftedClear = CastTextSight(eye, lifted, owner, player, false);
                        backingClear = liftedClear && CastTextSight(lifted, point, owner, player, true);
                    }
                }
            }
            return string.Format(CultureInfo.InvariantCulture,
                "[sight check] distance={0:F3} IsActive={1} IsHidden={2} ownerKind={3} ownerActive={4} " +
                "frontDot={5:F4} directClear={6} liftedClear={7} backingClear={8} firstSolidDist={9:F4} " +
                "firstSolidLayer={10} firstSolidToPointM={11:F4} hitOwnerTrigger={12} visible={13}",
                Vector3.Distance(player.position, point), active, hidden, owner == null ? "none" : owner is NomaiWallText ? "wall" : "text",
                owner != null && owner.gameObject.activeInHierarchy, frontDot, directClear, liftedClear, backingClear,
                direct.firstSolidDist, direct.firstSolidLayer, direct.firstSolidToPointM, direct.hitOwnerTrigger, visible);
        }

        private void WriteSightCheck(List<string> rows)
        {
            var header = string.Format(CultureInfo.InvariantCulture, "[sight check] wallLines={0} inRange={1}",
                wallLines.Length, rows.Count);
            var batch = new StringBuilder().AppendLine(header);
            UnityEngine.Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "{0}", header);
            foreach (var row in rows)
            {
                UnityEngine.Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "{0}", row);
                batch.AppendLine(row);
            }
            try { File.AppendAllText(sightLogPath, batch.ToString()); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private bool VisibleText(Vector3 point, NomaiText owner, Vector3? outwardNormal, Vector3? fallbackPoint)
        {
            var camera = Locator.GetPlayerCamera();
            var player = Locator.GetPlayerController();
            if (camera == null || player == null) return false;
            var playerTransform = player.transform;
            return NomaiTextVisibility.Visible(camera.transform.position, point, outwardNormal, fallbackPoint,
                (eye, target, acceptBacking) => CastTextSight(eye, target, owner, playerTransform, acceptBacking));
        }

        private bool AddText(NomaiText owner, int id, Vector3 point, Transform player, Vector3 origin,
            Vector3? outwardNormal, Vector3? fallbackPoint)
        {
            var delta = point - origin;
            if (!profileReady || owner == null || !owner.gameObject.activeInHierarchy || delta.sqrMagnitude > Radius*Radius ||
                !VisibleText(point, owner, outwardNormal, fallbackPoint)) return false;
            targets.Add(new Candidate { kind = "nomai_text", seen = owner.IsTranslated(id) || seen.Contains(NodeKey(owner,id)),
                offset = player.InverseTransformDirection(delta), meters = delta.magnitude });
            return true;
        }

        private void OnDestroy()
        {
            if (instance == this) instance = null;
            if (harmony != null) harmony.UnpatchSelf();
            try { Flush(); }
            catch (Exception ex) { Warn(ex); }
            if (channel != null)
            {
                channel.Write(16, 0);
                channel.Dispose();
            }
            if (map != null) map.Dispose();
        }
    }
}
