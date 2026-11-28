using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Runtime;
using MelonLoader;
using UnityEngine;

[assembly: MelonInfo(typeof(CornerShot.CornerShotMod), "CornerShot", "0.1.0", "Codex")]
[assembly: MelonGame(null, null)]

namespace CornerShot
{
    public sealed class CornerShotMod : MelonMod
    {
        const string WeaponName = "CornerShot";
        const string DisplayName = "CornerShot Pistol";
        const string DonorName = "Glock 45";
        // 180-degree total traverse: 90 degrees left and right from center.
        const float MaxSwing = 90f;
        const float SwingStep = 15f;

        static string LogPath => Path.Combine(MelonLoader.Utils.MelonEnvironment.GameRootDirectory, "Mods", "CornerShot.log");
        static readonly Dictionary<int, RuntimeRig> Rigs = new Dictionary<int, RuntimeRig>();
        static CornerShotMod _instance;
        GameObject _template;
        bool _registered;
        bool _hookBuilt;
        int _frames;
        float _swing;
        volatile float _phoneSwing;
        TcpListener _http;
        readonly object _frameLock = new object();
        byte[] _latestJpeg;
        Texture2D _captureTexture;
        int _captureFrames;
        int _feedClients;
        int _pendingPhoneShots;

        sealed class RuntimeRig
        {
            internal GameObject Weapon;
            internal Il2Cpp.WeaponV3 WeaponComponent;
            internal Transform Art;
            internal Transform Muzzle;
            internal Transform Pivot;
            internal Vector3 MuzzlePositionInArt;
            internal Quaternion MuzzleRotationInArt;
            internal Vector3 PivotPositionInArt;
            internal Camera FeedCamera;
            internal RenderTexture Feed;
            internal Transform Screen;
        }

        public override void OnInitializeMelon()
        {
            _instance = this;
            Log("loaded; waiting for the armoury.");
            try
            {
                var fire = AccessTools.Method(typeof(Il2Cpp.WeaponV3), "Fire");
                HarmonyInstance.Patch(fire, prefix: new HarmonyMethod(typeof(CornerShotMod).GetMethod(nameof(Pre_Fire), BindingFlags.Static | BindingFlags.NonPublic)));
                Log(fire == null ? "weapon fire hook not found." : "weapon fire hook installed for swivel muzzle sync.");
            }
            catch (Exception e) { Log("weapon fire hook failed: " + e.Message); }
            StartPhoneApi();
        }

        public override void OnSceneWasLoaded(int buildIndex, string sceneName)
        {
            _registered = false;
            _hookBuilt = false;
            _frames = 0;
            _swing = 0f;
            Rigs.Clear();
        }

        public override void OnUpdate()
        {
            try
            {
                ReadControls();
                if (Mathf.Abs(_swing - _phoneSwing) > 0.1f) _swing = _phoneSwing;
                if (++_frames % 15 == 0) TryRegister();
                if (_registered && !_hookBuilt && Time.frameCount % 30 == 0) TryBuildRackHook();
                if (_registered && Time.frameCount % 10 == 0) UpdateLiveWeapons();
                if (_registered) SyncWeaponPoseAndShot();
                ProcessPhoneFireRequests();
                CapturePhoneFrame();
            }
            catch (Exception e) { Log("update error: " + e); }
        }

        void TryRegister()
        {
            if (_registered) return;
            var lm = Il2Cpp.LoadoutManager.singleton;
            if (lm == null) return;
            var weapons = lm.Game_Weapons;
            if (weapons == null) return;

            for (int i = 0; i < weapons.Count; i++)
            {
                var w = weapons[i];
                if (w != null && w.name == WeaponName)
                {
                    _template = w;
                    _registered = true;
                    Log("found existing entry at weapon index " + i + ".");
                    return;
                }
            }

            if (_template != null)
            {
                weapons.Add(_template);
                int existingId = -1;
                try { existingId = lm.GetWeaponID(WeaponName); } catch { }
                _registered = existingId >= 0;
                if (_registered) Log("re-registered after scene change at weapon index " + existingId + ".");
                return;
            }

            GameObject donor = null;
            for (int i = 0; i < weapons.Count; i++)
            {
                var w = weapons[i];
                if (w != null && w.name == DonorName) { donor = w; break; }
            }
            if (donor == null) { LogOnce("donor", "could not find donor weapon '" + DonorName + "'."); return; }

            var holder = new GameObject("CornerShot_TemplateHolder");
            UnityEngine.Object.DontDestroyOnLoad(holder);
            holder.SetActive(false);
            var template = UnityEngine.Object.Instantiate(donor, holder.transform).TryCast<GameObject>();
            if (template == null) { LogOnce("clone", "Glock clone failed."); return; }
            template.name = WeaponName;
            template.transform.localPosition = Vector3.zero;
            template.transform.localRotation = Quaternion.identity;

            try
            {
                var w3 = template.GetComponent<Il2Cpp.WeaponV3>();
                if (w3 != null)
                {
                    w3.displayName = DisplayName;
                    w3.IsProduction = true;
                }
                else Log("donor has no WeaponV3 component.");
            }
            catch (Exception e) { Log("weapon metadata update failed: " + e.Message); }

            Transform art = FindChild(template.transform, "Weapon");
            if (art == null) art = template.transform;
            BuildFrame(art, template);

            weapons.Add(template);
            _template = template;
            int id = -1;
            try { id = lm.GetWeaponID(WeaponName); } catch { }
            _registered = id >= 0;
            Log(_registered
                ? "registered '" + DisplayName + "' at weapon index " + id + "; donor Glock fire and reload behavior retained."
                : "weapon was added but GetWeaponID did not resolve it yet.");
        }

        void TryBuildRackHook()
        {
            if (_template == null) return;
            var rack = FindRack();
            if (rack == null) return;

            try
            {
                var all = rack.GetComponentsInChildren<Transform>(true);
                Transform existing = null;
                Transform sample = null;
                for (int i = 0; i < all.Length; i++)
                {
                    var t = all[i];
                    if (t == null) continue;
                    if (t.name == "WeaponSpawn CornerShot") existing = t;
                    else if (sample == null && t.name.IndexOf("WeaponSpawn Glock 45", StringComparison.OrdinalIgnoreCase) >= 0) sample = t;
                    else if (sample == null && t.name.IndexOf("WeaponSpawn Glock", StringComparison.OrdinalIgnoreCase) >= 0) sample = t;
                }

                if (existing != null)
                {
                    var oldSpawner = existing.GetComponent<Il2Cpp.N_StaticWeaponSpawner>();
                    if (oldSpawner != null) oldSpawner.WeaponReference = _template;
                    _hookBuilt = oldSpawner != null;
                    if (_hookBuilt) Log("armory rack hook already present.");
                    return;
                }

                Vector3 baseLocal = sample != null
                    ? rack.InverseTransformPoint(sample.position)
                    : rack.InverseTransformPoint(new Vector3(-13.0111f, 0.7948f, -15.6253f));
                Vector3 chosen = baseLocal;
                bool foundSlot = false;
                float[] offsets = new float[] { 0f, -0.18f, 0.18f, -0.36f, 0.36f, -0.54f, 0.54f, -0.72f, 0.72f };
                var spawners = rack.GetComponentsInChildren<Il2Cpp.N_StaticWeaponSpawner>(true);
                for (int c = 0; c < offsets.Length && !foundSlot; c++)
                {
                    var candidate = baseLocal + new Vector3(offsets[c], 0f, 0f);
                    bool occupied = false;
                    for (int i = 0; i < spawners.Length; i++)
                    {
                        var sp = spawners[i];
                        if (sp == null || sp.gameObject == null) continue;
                        var p = rack.InverseTransformPoint(sp.transform.position);
                        if (Mathf.Abs(p.y - candidate.y) < 0.09f && Mathf.Abs(p.z - candidate.z) < 0.18f && Mathf.Abs(p.x - candidate.x) < 0.14f)
                        { occupied = true; break; }
                    }
                    if (!occupied) { chosen = candidate; foundSlot = true; }
                }

                var hook = new GameObject("WeaponSpawn CornerShot");
                hook.transform.SetParent(rack, false);
                hook.transform.localPosition = chosen;
                hook.transform.localRotation = sample != null ? sample.localRotation : Quaternion.Euler(0.4504f, 270f, 0f);
                hook.layer = 9;

                var box = hook.AddComponent(Il2CppType.Of<BoxCollider>()).TryCast<BoxCollider>();
                if (box != null)
                {
                    box.isTrigger = true;
                    box.center = new Vector3(0.04f, 0.01f, -0.18f);
                    box.size = new Vector3(0.14f, 0.18f, 0.42f);
                    if (sample != null)
                    {
                        var donorBox = sample.GetComponent<BoxCollider>();
                        if (donorBox != null) { box.center = donorBox.center; box.size = donorBox.size; }
                    }
                }

                hook.AddComponent(Il2CppType.Of<Il2CppMirror.NetworkIdentity>());
                var spawner = hook.AddComponent(Il2CppType.Of<Il2Cpp.N_StaticWeaponSpawner>()).TryCast<Il2Cpp.N_StaticWeaponSpawner>();
                if (spawner == null) { Log("rack hook could not create N_StaticWeaponSpawner."); return; }
                spawner.WeaponReference = _template;
                spawner.DisableWhenPickedUp = false;

                var display = UnityEngine.Object.Instantiate(_template, hook.transform).TryCast<GameObject>();
                if (display != null)
                {
                    display.name = "CornerShot_Display";
                    display.SetActive(true);
                    display.transform.localPosition = Vector3.zero;
                    display.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
                    display.transform.localScale = Vector3.one;
                    var behaviours = display.GetComponentsInChildren<Behaviour>(true);
                    for (int i = 0; i < behaviours.Length; i++) if (behaviours[i] != null) behaviours[i].enabled = false;
                    var colliders = display.GetComponentsInChildren<Collider>(true);
                    for (int i = 0; i < colliders.Length; i++) if (colliders[i] != null) colliders[i].enabled = false;
                    AlignDisplay(hook.transform, display.transform, sample);
                }

                _hookBuilt = true;
                Log("armory rack hook built at local " + chosen + " using " + (sample == null ? "fallback slot" : sample.name) + ".");
            }
            catch (Exception e) { Log("rack hook build failed: " + e.Message); }
        }

        static void AlignDisplay(Transform hook, Transform display, Transform sample)
        {
            try
            {
                Vector3 desired = new Vector3(0f, 0.02f, -0.58f);
                if (sample != null)
                {
                    var sampleRenderers = sample.GetComponentsInChildren<Renderer>(true);
                    Bounds sampleBounds = new Bounds(); bool sampleHasBounds = false;
                    for (int i = 0; i < sampleRenderers.Length; i++)
                    {
                        if (sampleRenderers[i] == null) continue;
                        if (!sampleHasBounds) { sampleBounds = sampleRenderers[i].bounds; sampleHasBounds = true; }
                        else sampleBounds.Encapsulate(sampleRenderers[i].bounds);
                    }
                    if (sampleHasBounds) desired = hook.InverseTransformPoint(sampleBounds.center);
                }

                var renderers = display.GetComponentsInChildren<Renderer>(true);
                Bounds bounds = new Bounds(); bool hasBounds = false;
                for (int i = 0; i < renderers.Length; i++)
                {
                    if (renderers[i] == null) continue;
                    if (!hasBounds) { bounds = renderers[i].bounds; hasBounds = true; }
                    else bounds.Encapsulate(renderers[i].bounds);
                }
                if (hasBounds)
                {
                    var center = hook.InverseTransformPoint(bounds.center);
                    display.localPosition += desired - center;
                }
                else display.localPosition = desired;
            }
            catch { display.localPosition = new Vector3(0f, 0.02f, -0.58f); }
        }

        static Transform FindRack()
        {
            try
            {
                for (int s = 0; s < UnityEngine.SceneManagement.SceneManager.sceneCount; s++)
                {
                    var scene = UnityEngine.SceneManagement.SceneManager.GetSceneAt(s);
                    if (!scene.isLoaded) continue;
                    var roots = scene.GetRootGameObjects();
                    for (int r = 0; r < roots.Length; r++)
                    {
                        if (roots[r] == null || roots[r].name != "Weapons") continue;
                        var rack = roots[r].transform.Find("OPFOR");
                        if (rack != null) return rack;
                    }
                }
            }
            catch { }
            return null;
        }

        static void BuildFrame(Transform art, GameObject donor)
        {
            var material = FindDonorMaterial(donor);
            var dark = MakeMaterial(material, new Color(0.09f, 0.11f, 0.12f, 1f));
            var polymer = MakeMaterial(material, new Color(0.20f, 0.23f, 0.23f, 1f));
            var accent = MakeMaterial(material, new Color(0.30f, 0.34f, 0.32f, 1f));

            var body = new GameObject("CornerShot_Frame");
            body.transform.SetParent(art, false);
            body.transform.localScale = Vector3.one * 0.72f;

            // Long receiver and adjustable shoulder stock around the donor pistol.
            Part(body.transform, "LowerChassis", new Vector3(0f, -0.038f, -0.015f), new Vector3(0.105f, 0.022f, 0.43f), dark);
            Part(body.transform, "Receiver", new Vector3(0f, 0.003f, -0.01f), new Vector3(0.115f, 0.062f, 0.29f), polymer);
            Part(body.transform, "LeftSideRail", new Vector3(-0.059f, 0.003f, 0.015f), new Vector3(0.009f, 0.082f, 0.39f), accent);
            Part(body.transform, "RightSideRail", new Vector3(0.059f, 0.003f, 0.015f), new Vector3(0.009f, 0.082f, 0.39f), accent);
            Part(body.transform, "TopRail", new Vector3(0f, 0.038f, 0.005f), new Vector3(0.082f, 0.009f, 0.40f), dark);
            Part(body.transform, "StockTube", new Vector3(0f, 0.008f, -0.215f), new Vector3(0.048f, 0.035f, 0.25f), dark);
            Part(body.transform, "ShoulderStock", new Vector3(0f, -0.003f, -0.34f), new Vector3(0.085f, 0.055f, 0.16f), polymer);
            Part(body.transform, "ShoulderPad", new Vector3(0f, 0.002f, -0.425f), new Vector3(0.105f, 0.085f, 0.028f), dark);
            Part(body.transform, "VerticalForegrip", new Vector3(0f, -0.10f, 0.095f), new Vector3(0.055f, 0.11f, 0.06f), polymer);
            Part(body.transform, "TriggerGuard", new Vector3(0f, -0.045f, -0.065f), new Vector3(0.048f, 0.018f, 0.07f), dark);
            var pivot = new GameObject("CornerShot_Swivel");
            pivot.transform.SetParent(body.transform, false);
            pivot.transform.localPosition = new Vector3(0f, 0.01f, 0.11f);
            Part(pivot.transform, "CameraHousing", new Vector3(0f, 0.066f, 0.035f), new Vector3(0.078f, 0.052f, 0.085f), dark);
            Part(pivot.transform, "OpticBlock", new Vector3(0f, 0.11f, 0.035f), new Vector3(0.062f, 0.038f, 0.06f), polymer);
            Part(pivot.transform, "CameraLens", new Vector3(0f, 0.067f, 0.083f), new Vector3(0.034f, 0.034f, 0.012f), accent);
            Part(pivot.transform, "LensGlass", new Vector3(0f, 0.067f, 0.091f), new Vector3(0.022f, 0.022f, 0.005f), dark);
            var muzzle = FindChild(art, "MuzzleEnd");
            if (muzzle != null)
            {
                float sleeveLength = Mathf.Max(0.045f, muzzle.localPosition.z - pivot.transform.localPosition.z - 0.005f);
                Part(pivot.transform, "SwivellingBarrel", new Vector3(0f, 0.003f, sleeveLength * 0.5f), new Vector3(0.032f, 0.032f, sleeveLength), dark);
            }
            Part(body.transform, "RemoteTriggerLink", new Vector3(0f, -0.062f, -0.025f), new Vector3(0.025f, 0.06f, 0.018f), accent);
            Part(body.transform, "LeftPivot", new Vector3(-0.065f, 0.002f, 0.11f), new Vector3(0.012f, 0.026f, 0.026f), accent);
            Part(body.transform, "RightPivot", new Vector3(0.065f, 0.002f, 0.11f), new Vector3(0.012f, 0.026f, 0.026f), accent);

            var screen = GameObject.CreatePrimitive(PrimitiveType.Quad);
            screen.name = "CornerShot_LiveScreen";
            screen.transform.SetParent(body.transform, false);
            screen.transform.localPosition = new Vector3(-0.070f, 0.082f, 0.055f);
            screen.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
            screen.transform.localScale = new Vector3(0.061f, 0.044f, 1f);
            RemoveCollider(screen);
            screen.layer = 31;
            var renderer = screen.GetComponent<Renderer>();
            if (renderer != null) renderer.sharedMaterial = MakeMaterial(material, Color.black);

            Part(body.transform, "ScreenBezel", new Vector3(-0.070f, 0.082f, 0.055f), new Vector3(0.071f, 0.052f, 0.009f), dark);
            screen.transform.SetAsLastSibling();
        }

        static void UpdateLiveWeapons()
        {
            var all = UnityEngine.Object.FindObjectsOfType<Il2Cpp.WeaponV3>();
            for (int i = 0; i < all.Length; i++)
            {
                var w3 = all[i];
                if (w3 == null) continue;
                var weapon = w3.gameObject;
                if (weapon == null || !weapon.name.StartsWith(WeaponName, StringComparison.Ordinal)) continue;
                int id = weapon.GetInstanceID();
                if (!Rigs.TryGetValue(id, out var rig))
                {
                    rig = AttachFeed(weapon);
                    if (rig == null) continue;
                    Rigs[id] = rig;
                }
            }
        }

        static void SyncWeaponPoseAndShot()
        {
            foreach (var rig in Rigs.Values)
            {
                SyncRig(rig);
            }
        }

        static void Pre_Fire(Il2Cpp.WeaponV3 __instance)
        {
            if (__instance == null || __instance.gameObject == null || !__instance.gameObject.name.StartsWith(WeaponName, StringComparison.Ordinal)) return;
            if (Rigs.TryGetValue(__instance.gameObject.GetInstanceID(), out var rig)) SyncRig(rig);
        }

        static void SyncRig(RuntimeRig rig)
        {
            if (rig == null || rig.Weapon == null || rig.WeaponComponent == null || rig.Art == null || rig.Muzzle == null || rig.Pivot == null) return;
            var swing = Quaternion.Euler(0f, _instance._swing, 0f);
            rig.Pivot.localRotation = swing;
            Vector3 targetMuzzleArt = rig.PivotPositionInArt + swing * (rig.MuzzlePositionInArt - rig.PivotPositionInArt);
            Vector3 targetMuzzleWorld = rig.Art.TransformPoint(targetMuzzleArt);
            rig.Muzzle.localPosition = rig.Muzzle.parent.InverseTransformPoint(targetMuzzleWorld);
            Quaternion targetRotationWorld = rig.Art.rotation * swing * rig.MuzzleRotationInArt;
            rig.Muzzle.localRotation = Quaternion.Inverse(rig.Muzzle.parent.rotation) * targetRotationWorld;

            // WeaponV3 fires from cached world-space muzzle values, separately from the art transform.
            // Keep its projectile origin and direction on the same swung muzzle used by the live camera.
            rig.WeaponComponent.muzzlePosition = rig.Muzzle.position;
            rig.WeaponComponent.muzzleRotation = rig.Muzzle.rotation;
            if (rig.FeedCamera != null) rig.FeedCamera.enabled = rig.Weapon.activeInHierarchy;
        }

        static RuntimeRig AttachFeed(GameObject weapon)
        {
            var muzzle = FindChild(weapon.transform, "MuzzleEnd");
            var art = FindChild(weapon.transform, "Weapon");
            var pivot = FindChild(weapon.transform, "CornerShot_Swivel");
            if (muzzle == null || art == null) return null;
            if (pivot == null) return null;
            var screen = FindChild(weapon.transform, "CornerShot_LiveScreen");
            if (screen == null) return null;

            var feed = new RenderTexture(320, 200, 16, RenderTextureFormat.ARGB32);
            feed.name = "CornerShot_Feed_" + weapon.GetInstanceID();
            feed.Create();
            var screenRenderer = screen.GetComponent<Renderer>();
            if (screenRenderer != null)
            {
                var screenMat = new Material(screenRenderer.sharedMaterial);
                screenMat.mainTexture = feed;
                if (screenMat.HasProperty("_BaseColor")) screenMat.SetColor("_BaseColor", Color.white);
                screenMat.color = Color.white;
                screenRenderer.material = screenMat;
            }

            var camObject = new GameObject("CornerShot_OffsetCamera");
            camObject.transform.SetParent(muzzle, false);
            camObject.transform.localPosition = new Vector3(-0.012f, 0.025f, -0.02f);
            camObject.transform.localRotation = Quaternion.identity;
            camObject.layer = 31;
            var camera = camObject.AddComponent<Camera>();
            camera.targetTexture = feed;
            camera.fieldOfView = 67f;
            camera.nearClipPlane = 0.025f;
            camera.farClipPlane = 250f;
            camera.cullingMask = ~(1 << 31);
            camera.depth = -10f;
            camera.enabled = true;
            try { camera.allowHDR = true; camera.allowMSAA = false; } catch { }

            return new RuntimeRig
            {
                Weapon = weapon,
                WeaponComponent = weapon.GetComponent<Il2Cpp.WeaponV3>(),
                Art = art,
                Muzzle = muzzle,
                Pivot = pivot,
                MuzzlePositionInArt = art.InverseTransformPoint(muzzle.position),
                MuzzleRotationInArt = Quaternion.Inverse(art.rotation) * muzzle.rotation,
                PivotPositionInArt = art.InverseTransformPoint(pivot.position),
                FeedCamera = camera,
                Feed = feed,
                Screen = screen
            };
        }

        void ReadControls()
        {
            bool keyboardChanged = false;
            if (Input.GetKeyDown(KeyCode.LeftBracket)) { _swing = Mathf.Max(-MaxSwing, _swing - SwingStep); keyboardChanged = true; }
            if (Input.GetKeyDown(KeyCode.RightBracket)) { _swing = Mathf.Min(MaxSwing, _swing + SwingStep); keyboardChanged = true; }
            if (Input.GetKeyDown(KeyCode.Backslash)) { _swing = 0f; keyboardChanged = true; }
            if (keyboardChanged) _phoneSwing = _swing;
        }

        void StartPhoneApi()
        {
            try
            {
                _http = new TcpListener(IPAddress.Any, 47821);
                _http.Start();
                Task.Run(async () =>
                {
                    while (true)
                    {
                        TcpClient client;
                        try { client = await _http.AcceptTcpClientAsync().ConfigureAwait(false); }
                        catch { return; }
                        _ = Task.Run(() => HandlePhoneClient(client));
                    }
                });
                foreach (var ip in Dns.GetHostEntry(Dns.GetHostName()).AddressList)
                    if (ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                        Log("iPhone live view: http://" + ip + ":47821/ (same Wi-Fi); API: /api/status, /api/swing?degrees=30");
                Log("iPhone live view server listening on port 47821.");
            }
            catch (Exception e) { Log("iPhone live view server failed: " + e.Message); }
        }

        void HandlePhoneClient(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 3000;
                    var stream = client.GetStream();
                    var buffer = new byte[4096];
                    int n = stream.Read(buffer, 0, buffer.Length);
                    if (n <= 0) return;
                    string request = Encoding.ASCII.GetString(buffer, 0, n);
                    string first = request.Split('\n')[0].Trim();
                    var bits = first.Split(' ');
                    if (bits.Length < 2) return;
                    string path = bits[1];
                    if (path.StartsWith("/stream.mjpg", StringComparison.Ordinal)) { StreamMjpeg(stream); return; }
                    if (path.StartsWith("/feed.jpg", StringComparison.Ordinal))
                    {
                        byte[] jpg; lock (_frameLock) jpg = _latestJpeg;
                        if (jpg == null) { Reply(stream, "503 Service Unavailable", "text/plain", "Feed starts when the CornerShot is active."); return; }
                        ReplyBytes(stream, "200 OK", "image/jpeg", jpg); return;
                    }
                    if (path.StartsWith("/api/status", StringComparison.Ordinal))
                    {
                        string json = "{\"weapon\":\"CornerShot Pistol\",\"swingDegrees\":" + _phoneSwing.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + ",\"feedClients\":" + _feedClients + "}";
                        Reply(stream, "200 OK", "application/json", json); return;
                    }
                    if (path.StartsWith("/api/fire", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref _pendingPhoneShots);
                        Reply(stream, "202 Accepted", "application/json", "{\"queued\":true}"); return;
                    }
                    if (path.StartsWith("/api/swing", StringComparison.Ordinal))
                    {
                        float degrees = _phoneSwing;
                        int q = path.IndexOf('?');
                        if (q >= 0)
                        {
                            string query = path.Substring(q + 1);
                            foreach (string pair in query.Split('&'))
                            {
                                string[] kv = pair.Split('=');
                                if (kv.Length != 2) continue;
                                float value;
                                if (kv[0] == "degrees" && float.TryParse(Uri.UnescapeDataString(kv[1]), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value)) degrees = value;
                                if (kv[0] == "step" && float.TryParse(Uri.UnescapeDataString(kv[1]), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value)) degrees += value;
                            }
                        }
                        _phoneSwing = Mathf.Clamp(degrees, -MaxSwing, MaxSwing);
                        Reply(stream, "200 OK", "application/json", "{\"swingDegrees\":" + _phoneSwing.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "}"); return;
                    }
                    Reply(stream, "200 OK", "text/html; charset=utf-8", PhonePage);
                }
                catch { }
            }
        }

        void StreamMjpeg(NetworkStream stream)
        {
            Interlocked.Increment(ref _feedClients);
            try
            {
                WriteAscii(stream, "HTTP/1.1 200 OK\r\nContent-Type: multipart/x-mixed-replace; boundary=frame\r\nCache-Control: no-cache\r\nConnection: close\r\nAccess-Control-Allow-Origin: *\r\n\r\n");
                byte[] previous = null;
                while (stream.CanWrite)
                {
                    byte[] jpg; lock (_frameLock) jpg = _latestJpeg;
                    if (jpg != null && !ReferenceEquals(jpg, previous))
                    {
                        WriteAscii(stream, "--frame\r\nContent-Type: image/jpeg\r\nContent-Length: " + jpg.Length + "\r\n\r\n");
                        stream.Write(jpg, 0, jpg.Length); WriteAscii(stream, "\r\n"); previous = jpg;
                    }
                    Thread.Sleep(80);
                }
            }
            catch { }
            finally { Interlocked.Decrement(ref _feedClients); }
        }

        void CapturePhoneFrame()
        {
            if (++_captureFrames % 3 != 0 || (_feedClients == 0 && _latestJpeg != null)) return;
            try
            {
                RuntimeRig active = null;
                foreach (var pair in Rigs) if (pair.Value.Weapon != null && pair.Value.Weapon.activeInHierarchy) { active = pair.Value; break; }
                if (active == null || active.Feed == null || !active.Feed.IsCreated()) return;
                if (_captureTexture == null || _captureTexture.width != active.Feed.width || _captureTexture.height != active.Feed.height)
                    _captureTexture = new Texture2D(active.Feed.width, active.Feed.height, TextureFormat.RGB24, false);
                var old = RenderTexture.active; RenderTexture.active = active.Feed;
                _captureTexture.ReadPixels(new Rect(0, 0, active.Feed.width, active.Feed.height), 0, 0, false);
                _captureTexture.Apply(false, false); RenderTexture.active = old;
                byte[] jpg = _captureTexture.EncodeToJPG(72);
                lock (_frameLock) _latestJpeg = jpg;
            }
            catch { }
        }

        void ProcessPhoneFireRequests()
        {
            int requested = Math.Min(4, Interlocked.Exchange(ref _pendingPhoneShots, 0));
            for (int shot = 0; shot < requested; shot++)
            {
                RuntimeRig equipped = null;
                foreach (var rig in Rigs.Values)
                {
                    try
                    {
                        if (rig != null && rig.Weapon != null && rig.Weapon.activeInHierarchy && rig.WeaponComponent != null && rig.WeaponComponent.isEquiped)
                        { equipped = rig; break; }
                    }
                    catch { }
                }
                if (equipped == null) { Log("phone fire ignored: CornerShot is not equipped."); continue; }
                try
                {
                    SyncRig(equipped);
                    if (equipped.WeaponComponent.CanFire()) equipped.WeaponComponent.Fire();
                    else Log("phone fire ignored: weapon cannot fire now.");
                }
                catch (Exception e) { Log("phone fire failed: " + e.Message); }
            }
        }

        static void Reply(NetworkStream stream, string status, string type, string body)
        {
            ReplyBytes(stream, status, type, Encoding.UTF8.GetBytes(body));
        }

        static void ReplyBytes(NetworkStream stream, string status, string type, byte[] body)
        {
            WriteAscii(stream, "HTTP/1.1 " + status + "\r\nContent-Type: " + type + "\r\nContent-Length: " + body.Length + "\r\nCache-Control: no-store\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n");
            stream.Write(body, 0, body.Length);
        }

        static void WriteAscii(NetworkStream stream, string value)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(value); stream.Write(bytes, 0, bytes.Length);
        }

        const string PhonePage = "<!doctype html><html><head><meta name=viewport content='width=device-width,initial-scale=1,maximum-scale=1'><title>CornerShot Live</title><style>body{margin:0;background:#101416;color:#e9eeee;font:16px system-ui;text-align:center}h2{margin:14px}#view{position:relative;display:inline-block;width:100vw;line-height:0;background:#050606}#cam{display:block;width:100vw;max-height:66vh;object-fit:contain}#cam.nvg{filter:grayscale(1) contrast(1.3) brightness(1.14) sepia(1) saturate(6) hue-rotate(82deg)}#reticle{position:absolute;left:50%;top:50%;width:30px;height:30px;transform:translate(-50%,-50%);border:1px solid #baffbd;border-radius:50%;filter:drop-shadow(0 0 2px #061006);pointer-events:none}#reticle:before,#reticle:after{content:'';position:absolute;background:#baffbd;left:50%;top:50%;transform:translate(-50%,-50%)}#reticle:before{width:44px;height:1px}#reticle:after{width:1px;height:44px}#reticle i{position:absolute;left:50%;top:50%;width:3px;height:3px;transform:translate(-50%,-50%);border-radius:50%;background:#eaffea}button{font-size:20px;padding:13px 18px;margin:6px;border:0;border-radius:10px;background:#39464b;color:white;touch-action:manipulation}.fire{background:#a93232;font-weight:700;width:84%;font-size:24px}#s{color:#b9c6c9;margin:8px}</style></head><body><h2>CornerShot Live</h2><div id=view><img id=cam src='/stream.mjpg'><div id=reticle><i></i></div></div><div><button onclick='move(-15)'>↶ Left</button><button onclick='move(0)'>Center</button><button onclick='move(15)'>Right ↷</button></div><div><button class=fire onclick='fire()'>FIRE</button><button id=nvgb onclick='nvg()'>NVG: OFF</button><button id=reticleb onclick='reticle()'>RETICLE: ON</button></div><div id=s>Connecting to the game feed…</div><script>async function move(n){let s=await fetch('/api/status').then(r=>r.json());await fetch('/api/swing?degrees='+(n===0?0:s.swingDegrees+n));}async function fire(){let b=document.querySelector('.fire');b.disabled=true;try{let r=await fetch('/api/fire');document.querySelector('#s').textContent=r.ok?'Shot request sent':'Fire request failed'}catch(e){document.querySelector('#s').textContent='Game connection lost'}setTimeout(()=>b.disabled=false,350)}function nvg(){let on=document.querySelector('#cam').classList.toggle('nvg');document.querySelector('#nvgb').textContent='NVG: '+(on?'ON':'OFF')}function reticle(){let on=document.querySelector('#reticle').hidden=!document.querySelector('#reticle').hidden;document.querySelector('#reticleb').textContent='RETICLE: '+(on?'OFF':'ON')}setInterval(()=>fetch('/api/status').then(r=>r.json()).then(s=>document.querySelector('#s').textContent='Swing '+s.swingDegrees+'° · '+s.feedClients+' phone feed(s)').catch(()=>document.querySelector('#s').textContent='Game connection lost'),1000)</script></body></html>";

        static GameObject Part(Transform parent, string name, Vector3 pos, Vector3 size, Material mat)
        {
            var part = GameObject.CreatePrimitive(PrimitiveType.Cube);
            part.name = name;
            part.transform.SetParent(parent, false);
            part.transform.localPosition = pos;
            part.transform.localRotation = Quaternion.identity;
            part.transform.localScale = size;
            RemoveCollider(part);
            var renderer = part.GetComponent<Renderer>();
            if (renderer != null && mat != null) renderer.sharedMaterial = mat;
            return part;
        }

        static void RemoveCollider(GameObject go)
        {
            try { var c = go.GetComponent<Collider>(); if (c != null) UnityEngine.Object.Destroy(c); } catch { }
        }

        static Material FindDonorMaterial(GameObject donor)
        {
            try
            {
                var renderers = donor.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < renderers.Length; i++)
                    if (renderers[i] != null && renderers[i].sharedMaterial != null)
                        return renderers[i].sharedMaterial;
            }
            catch { }
            var shader = Shader.Find("HDRP/Lit") ?? Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
            return shader == null ? null : new Material(shader);
        }

        static Material MakeMaterial(Material source, Color color)
        {
            if (source == null) return null;
            var material = new Material(source);
            if (material.HasProperty("_BaseColor")) material.SetColor("_BaseColor", color);
            if (material.HasProperty("_Color")) material.SetColor("_Color", color);
            return material;
        }

        static Transform FindChild(Transform root, string name)
        {
            if (root == null) return null;
            if (root.name == name) return root;
            var children = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < children.Length; i++)
                if (children[i] != null && children[i].name == name) return children[i];
            return null;
        }

        static void LogOnce(string key, string message)
        {
            if (_instance == null || _instance._frames % 300 == 15) Log(message);
        }

        static void Log(string message)
        {
            try { File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + message + Environment.NewLine); } catch { }
        }
    }
}
