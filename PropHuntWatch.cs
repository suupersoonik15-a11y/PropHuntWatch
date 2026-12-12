using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BepInEx;
using Photon.Pun;
using UnityEngine;
using Hashtable = ExitGames.Client.Photon.Hashtable;

namespace PropHuntWatch
{
    [BepInPlugin("com.custom.prophuntwatch", "Prop Hunt Watch", "2.1.0")]
    public class Plugin : BaseUnityPlugin
    {
        const float MaxSize = 2f, Range = 20f, ScanTime = 1.5f;
        static readonly Color Cyan = new Color(0.35f, 0.95f, 1f, 0.9f);

        class Piece { public Mesh mesh; public int sub, layer; public Material mat; public Matrix4x4 local; public MaterialPropertyBlock block; }
        class Model { public string key, name; public Vector3 size; public List<Piece> pieces = new List<Piece>(); }
        class Disguise
        {
            public Model model;
            public HashSet<Renderer> renderers = new HashSet<Renderer>();
            public HashSet<Canvas> canvases = new HashSet<Canvas>();
        }

        readonly Dictionary<VRRig, Disguise> active = new Dictionary<VRRig, Disguise>();
        readonly List<Model> library = new List<Model>();
        MeshRenderer[] scene = new MeshRenderer[0];
        MeshRenderer target;
        int selected;
        float progress, nextSync, nextScene, nextPick, addedUntil;
        string myKey = "";
        bool triggerWas, cycleWas;
        float nextRigs, nextText;
        VRRig[] rigs = new VRRig[0];
        readonly Dictionary<string, float> missed = new Dictionary<string, float>();
        static readonly RaycastHit[] hits = new RaycastHit[32];

        GameObject watch, holo;
        Transform face;
        Material screen, ghost, glow;
        TextMesh leftText, rightText, scanText;
        LineRenderer ringA, ringB, bar, bracket;
        LineRenderer[] beams = new LineRenderer[6];
        BepInEx.Configuration.ConfigEntry<Vector3> watchPos, watchRot;

        void Awake()
        {
            watchPos = Config.Bind("Watch", "Position", new Vector3(0f, 0.04f, -0.08f));
            watchRot = Config.Bind("Watch", "Rotation", Vector3.zero);
        }

        void LateUpdate()
        {
            if (GorillaTagger.Instance == null || VRRig.LocalRig == null || ControllerInputPoller.instance == null || !Camera.main) return;
            if (!watch) Build();

            bool modded = PhotonNetwork.InRoom
                && PhotonNetwork.CurrentRoom.CustomProperties.TryGetValue("gameMode", out object mode)
                && mode.ToString().Contains("MODDED");
            watch.SetActive(modded);
            holo.SetActive(modded);
            if (!modded)
            {
                if (myKey != "") SetKey("");
                foreach (var rig in active.Keys.ToList()) Remove(rig);
                return;
            }

            watch.transform.localPosition = watchPos.Value;
            watch.transform.localEulerAngles = watchRot.Value;

            var input = ControllerInputPoller.instance;
            bool scanning = input.rightControllerPrimaryButton;
            bool trigger = input.rightControllerIndexFloat > 0.6f;
            bool cycle = input.leftControllerPrimaryButton;

            if (scanning) { RefreshScene(); Scan(); } else { target = null; progress = 0f; }
            if (cycle && !cycleWas && library.Count > 0) selected = (selected + 1) % library.Count;
            if (trigger && !triggerWas && library.Count > 0) { SetKey(library[selected].key); Buzz(); }
            if (input.rightControllerSecondaryButton && myKey != "") SetKey("");
            triggerWas = trigger;
            cycleWas = cycle;

            if (Time.time > nextSync)
            {
                nextSync = Time.time + 1f;
                // Do nothing unless somebody is actually disguised
                if (active.Count > 0 || myKey != "" || PhotonNetwork.PlayerListOthers.Any(o => o.CustomProperties.TryGetValue("PHW", out object k) && k as string != ""))
                    Sync();
            }

            foreach (var pair in active)
            {
                var d = pair.Value;
                foreach (var r in d.renderers) if (r) r.forceRenderingOff = true;
                foreach (var c in d.canvases) if (c) c.enabled = false;
                if (!pair.Key) continue;
                Vector3 origin = pair.Key.transform.position;
                Vector3 ground = Solid(new Ray(origin, Vector3.down), 1.2f, out RaycastHit hit) ? hit.point : origin + Vector3.down * 0.4f;
                Draw(d.model, Matrix4x4.TRS(ground, Quaternion.Euler(0, pair.Key.transform.eulerAngles.y, 0), Vector3.one), null);
            }
            Hologram(scanning);
        }

        // Searching the whole map is slow, so only do it when needed
        void RefreshScene()
        {
            if (Time.time < nextScene) return;
            nextScene = Time.time + 10f;
            scene = FindObjectsOfType<MeshRenderer>();
        }

        // Look at an object while holding A
        void Scan()
        {
            if (Time.time > nextPick)
            {
                nextPick = Time.time + 0.2f;
                var found = Pick(new Ray(Camera.main.transform.position, Camera.main.transform.forward));
                if (found != target) { target = found; progress = 0f; }
            }
            if (!target || progress >= 1f) return;
            progress += Time.deltaTime / ScanTime;
            if (progress < 1f) return;

            var model = Capture(target);
            if (model == null) return;
            int at = library.FindIndex(m => m.key == model.key);
            if (at < 0) { library.Add(model); at = library.Count - 1; }
            selected = at;
            addedUntil = Time.time + 2f;
            Buzz();
        }

        void Buzz() => GorillaTagger.Instance.StartVibration(false, 0.5f, 0.12f);

        static bool Usable(MeshRenderer r)
        {
            if (!r || !r.gameObject.activeInHierarchy || r.forceRenderingOff) return false;
            var f = r.GetComponent<MeshFilter>();
            if (!f || !f.sharedMesh || r.GetComponent<TextMesh>() || r.GetComponentInParent<VRRig>()) return false;
            Vector3 s = r.bounds.size;
            float big = Mathf.Max(s.x, s.y, s.z);
            return big > 0.03f && big <= MaxSize;
        }

        MeshRenderer Pick(Ray ray)
        {
            float best = Solid(ray, Range, out RaycastHit hit) ? hit.distance + 0.6f : Range;
            float hiddenBest = best;
            MeshRenderer seen = null, hidden = null;
            foreach (var r in scene)
            {
                if (!r) continue;
                Bounds b = r.bounds;
                b.Expand(0.1f);
                if (!b.IntersectRay(ray, out float d) || d <= 0.2f || r.transform.IsChildOf(watch.transform) || !Usable(r)) continue;
                if (r.enabled && d < best) { best = d; seen = r; }
                else if (!r.enabled && d < hiddenBest) { hiddenBest = d; hidden = r; }
            }
            // Fall back to source meshes the game has merged and switched off
            return seen ? seen : hidden;
        }

        static Model Capture(MeshRenderer target)
        {
            var parts = new List<MeshRenderer> { target };
            Bounds all = target.bounds;
            if (target.transform.parent)
            {
                var group = target.transform.parent.GetComponentsInChildren<MeshRenderer>().Where(r => r.enabled == target.enabled && Usable(r)).ToList();
                if (group.Count > 1 && group.Count < 20)
                {
                    Bounds g = target.bounds;
                    foreach (var r in group) g.Encapsulate(r.bounds);
                    if (Mathf.Max(g.size.x, g.size.y, g.size.z) <= MaxSize) { parts = group; all = g; }
                }
            }

            Vector3 c = target.bounds.center, pivot = new Vector3(all.center.x, all.min.y, all.center.z);
            var model = new Model
            {
                size = all.size,
                name = CleanName(target.name),
                key = string.Format(CultureInfo.InvariantCulture, "{0};{1:F2};{2:F2};{3:F2}", target.name, c.x, c.y, c.z)
            };

            foreach (var r in parts)
            {
                Mesh mesh = r.GetComponent<MeshFilter>().sharedMesh;
                Material[] mats = r.sharedMaterials;
                int start = r.isPartOfStaticBatch ? r.subMeshStartIndex : 0;
                Matrix4x4 local = Matrix4x4.Translate(-pivot) * r.localToWorldMatrix;
                // Batched meshes already have their position baked into the vertices
                if (r.isPartOfStaticBatch)
                    local = Matrix4x4.Translate(r.bounds.center - mesh.GetSubMesh(start).bounds.center - pivot);
                var block = new MaterialPropertyBlock();
                r.GetPropertyBlock(block);
                for (int i = 0; i < mats.Length && start + i < mesh.subMeshCount; i++)
                    if (mats[i]) model.pieces.Add(new Piece { mesh = mesh, sub = start + i, mat = mats[i], local = local, block = block, layer = r.gameObject.layer });
            }
            return model.pieces.Count > 0 ? model : null;
        }

        static string CleanName(string n)
        {
            n = n.Replace("(Clone)", "").Replace('_', ' ').Trim().ToUpperInvariant();
            if (n.Contains("COMBINE") || n.Contains("TEMPFILE")) return "MAP PROP";
            return n.Length > 18 ? n.Substring(0, 18) : n;
        }

        static void Draw(Model m, Matrix4x4 world, Material over)
        {
            foreach (var p in m.pieces)
                if (p.mesh) Graphics.DrawMesh(p.mesh, world * p.local, over ? over : p.mat, over ? 0 : p.layer, null, p.sub, over ? null : p.block, false);
        }

        void SetKey(string key)
        {
            myKey = key;
            nextSync = 0f;
            PhotonNetwork.LocalPlayer.SetCustomProperties(new Hashtable { { "PHW", key } });
        }

        // Your disguise, plus those of others running the mod
        void Sync()
        {
            foreach (var rig in active.Keys.ToList()) if (!rig || !rig.gameObject.activeInHierarchy) Remove(rig);
            if (Time.time > nextRigs) { nextRigs = Time.time + 5f; rigs = FindObjectsOfType<VRRig>(); }
            foreach (var rig in rigs)
            {
                if (!rig || !rig.gameObject.activeInHierarchy) continue;
                string key = rig == VRRig.LocalRig ? myKey : "";
                if (rig != VRRig.LocalRig && rig.Creator != null)
                {
                    var player = PhotonNetwork.CurrentRoom.GetPlayer(rig.Creator.ActorNumber);
                    if (player != null && player.CustomProperties.TryGetValue("PHW", out object v)) key = v as string ?? "";
                }
                active.TryGetValue(rig, out Disguise d);
                if (d != null && d.model.key != key) { Remove(rig); d = null; }
                if (key == "") continue;
                if (d == null)
                {
                    var model = library.Find(m => m.key == key) ?? Find(key);
                    if (model == null) continue;
                    active[rig] = d = new Disguise { model = model };
                }
                foreach (var r in rig.GetComponentsInChildren<Renderer>(true)) if (!r.forceRenderingOff) d.renderers.Add(r);
                foreach (var cv in rig.GetComponentsInChildren<Canvas>(true)) if (cv.enabled) d.canvases.Add(cv);
            }
        }

        Model Find(string key)
        {
            var p = key.Split(';');
            if (p.Length != 4) return null;
            float N(int i) => float.TryParse(p[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? f : 0f;
            var pos = new Vector3(N(1), N(2), N(3));
            if (missed.TryGetValue(key, out float retry) && Time.time < retry) return null;
            missed[key] = Time.time + 10f;
            RefreshScene();
            var hit = scene.FirstOrDefault(r => r && r.name == p[0] && Vector3.Distance(r.bounds.center, pos) < 0.1f && Usable(r));
            return hit ? Capture(hit) : null;
        }

        void Remove(VRRig rig)
        {
            var d = active[rig];
            foreach (var r in d.renderers) if (r) r.forceRenderingOff = false;
            foreach (var c in d.canvases) if (c) c.enabled = true;
            active.Remove(rig);
        }

        static bool Solid(Ray ray, float range, out RaycastHit closest)
        {
            closest = default;
            float best = float.MaxValue;
            Transform me = GorillaTagger.Instance.transform.root;
            int count = Physics.RaycastNonAlloc(ray, hits, range, ~0, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < count; i++)
            {
                var h = hits[i];
                if (h.distance < best && h.transform.root != me && !h.transform.GetComponentInParent<VRRig>()) { best = h.distance; closest = h; }
            }
            return best < float.MaxValue;
        }

        void Hologram(bool scanning)
        {
            Transform cam = Camera.main.transform;
            Vector3 center = face.position + Vector3.up * 0.17f, right = cam.right, up = cam.up;
            bool lockOn = scanning && target;
            Model shown = library.Count > 0 ? library[selected] : null;
            screen.color = Color.Lerp(new Color(0.05f, 0.45f, 0.55f), Cyan, Mathf.PingPong(Time.time, 1f));

            if (shown != null)
            {
                float s = 0.09f / Mathf.Max(shown.size.x, shown.size.y, shown.size.z);
                Draw(shown, Matrix4x4.TRS(center, Quaternion.Euler(0, Time.time * 45f, 0), Vector3.one * s) * Matrix4x4.Translate(Vector3.down * shown.size.y / 2f), ghost);
            }
            Arc(ringA, center, right, up, 0.085f, 1f);
            Arc(ringB, center, right, Vector3.Cross(right, Vector3.up).normalized * 0.3f, 0.11f, 1f);
            bar.enabled = lockOn;
            Arc(bar, center, right, up, 0.07f, progress);

            bool write = Time.time > nextText;
            if (write) nextText = Time.time + 0.2f;
            Label(leftText, center - right * 0.14f + up * 0.06f, write ? "PROP SCAN:\n" + (scanning ? (target ? "LOCKED" : "NO TARGET") : "READY") : null);
            Label(rightText, center + right * 0.14f + up * 0.06f, write ? "OBJECT:\n" + (shown != null ? shown.name + "\n" + (selected + 1) + "/" + library.Count : "NONE") : null);
            Label(scanText, center + up * 0.13f, !write ? null : Time.time < addedUntil ? "+ ADDED TO WATCH" : lockOn && progress < 1f ? "SCANNING OBJECT... " + (int)(progress * 100) + "%" : "");
            bracket.enabled = lockOn;
            foreach (var b in beams) b.enabled = lockOn;
            if (!lockOn) return;
            Vector3 t = target.bounds.center;
            float size = target.bounds.extents.magnitude;
            for (int i = 0; i < beams.Length; i++)
            {
                float a = i * Mathf.PI * 2f / beams.Length + Time.time;
                beams[i].SetPosition(0, face.position);
                beams[i].SetPosition(1, t + (right * Mathf.Cos(a) + up * Mathf.Sin(a)) * size);
            }
            Arc(bracket, t, right, up, size * 1.15f, 1f);
        }

        static void Arc(LineRenderer line, Vector3 c, Vector3 x, Vector3 y, float radius, float fill)
        {
            for (int i = 0; i < line.positionCount; i++)
            {
                float a = i / (line.positionCount - 1f) * Mathf.PI * 2f * Mathf.Clamp01(fill);
                line.SetPosition(i, c + (x * Mathf.Sin(a) + y * Mathf.Cos(a)) * radius);
            }
        }

        void Label(TextMesh t, Vector3 pos, string text)
        {
            if (text != null) t.text = text;
            t.transform.position = pos;
            t.transform.rotation = Quaternion.LookRotation(pos - Camera.main.transform.position);
        }

        LineRenderer Line(float width, int points)
        {
            var l = new GameObject("HoloLine").AddComponent<LineRenderer>();
            l.transform.SetParent(holo.transform);
            l.material = glow;
            l.widthMultiplier = width;
            l.positionCount = points;
            return l;
        }

        TextMesh Text(Font font)
        {
            var t = new GameObject("HoloText").AddComponent<TextMesh>();
            t.transform.SetParent(holo.transform);
            t.font = font;
            t.GetComponent<MeshRenderer>().material = font.material;
            t.fontSize = 60;
            t.characterSize = 0.0025f;
            t.anchor = TextAnchor.MiddleCenter;
            t.color = Cyan;
            return t;
        }

        static Material Mat(Color color, bool solid)
        {
            Shader s = solid ? Shader.Find("GorillaTag/UberShader") : null;
            var m = new Material(s ? s : Shader.Find("GUI/Text Shader"));
            m.color = color;
            return m;
        }

        Transform Part(Mesh mesh, Material mat, Vector3 pos, Vector3 scale, float roll = 0f)
        {
            var g = new GameObject("WatchPart");
            g.transform.SetParent(watch.transform, false);
            g.transform.localPosition = pos;
            g.transform.localScale = scale;
            g.transform.localEulerAngles = new Vector3(0, 0, roll);
            g.AddComponent<MeshFilter>().sharedMesh = mesh;
            g.AddComponent<MeshRenderer>().sharedMaterial = mat;
            return g.transform;
        }

        // Flat-shaded octagon, 1 wide and 1 tall
        static Mesh Octagon()
        {
            var v = new List<Vector3>();
            for (int i = 0; i < 8; i++)
            {
                float a = (i + 0.5f) * Mathf.PI / 4f, b = a + Mathf.PI / 4f;
                Vector3 p = new Vector3(Mathf.Cos(a), 0, Mathf.Sin(a)) * 0.5f, q = new Vector3(Mathf.Cos(b), 0, Mathf.Sin(b)) * 0.5f;
                Vector3 h = Vector3.up * 0.5f;
                v.AddRange(new[] { h, q + h, p + h, -h, p - h, q - h, p - h, p + h, q + h, p - h, q + h, q - h });
            }
            var m = new Mesh { vertices = v.ToArray(), triangles = Enumerable.Range(0, v.Count).ToArray() };
            m.RecalculateNormals();
            return m;
        }

        void Build()
        {
            watch = new GameObject("PropHuntWatch");
            watch.transform.SetParent(GorillaTagger.Instance.leftHandTransform, false);
            holo = new GameObject("PropHuntHolo");

            var temp = GameObject.CreatePrimitive(PrimitiveType.Cube);
            Mesh cube = temp.GetComponent<MeshFilter>().sharedMesh, oct = Octagon();
            Destroy(temp);

            Material body = Mat(new Color(0.22f, 0.36f, 0.38f), true), rim = Mat(new Color(0.45f, 0.58f, 0.6f), true),
                     dark = Mat(new Color(0.09f, 0.11f, 0.13f), true), led = Mat(new Color(0.3f, 1f, 0.5f), true);
            screen = Mat(Cyan, true);

            Part(oct, body, Vector3.zero, new Vector3(0.085f, 0.022f, 0.085f));
            Part(oct, rim, new Vector3(0, 0.013f, 0), new Vector3(0.076f, 0.007f, 0.076f));
            Part(oct, dark, new Vector3(0, 0.017f, 0), new Vector3(0.062f, 0.003f, 0.062f));
            face = Part(oct, screen, new Vector3(0, 0.019f, 0), new Vector3(0.042f, 0.002f, 0.042f));
            Part(oct, dark, new Vector3(0, 0.0205f, 0), new Vector3(0.018f, 0.001f, 0.018f));
            for (int side = -1; side <= 1; side += 2)
            {
                Part(cube, rim, new Vector3(side * 0.042f, 0, 0.016f), new Vector3(0.01f, 0.012f, 0.016f));
                Part(cube, dark, new Vector3(side * 0.042f, 0, -0.016f), new Vector3(0.012f, 0.009f, 0.012f));
                Part(cube, led, new Vector3(side * 0.008f, 0.018f, -0.033f), new Vector3(0.008f, 0.003f, 0.004f));
            }
            Part(cube, dark, new Vector3(-0.038f, 0.024f, 0.028f), new Vector3(0.004f, 0.035f, 0.004f), 25f);
            for (int i = 1; i < 12; i++) // chunky strap links
            {
                float a = i * 30f * Mathf.Deg2Rad;
                Part(cube, i % 2 == 0 ? dark : body, new Vector3(Mathf.Sin(a) * 0.045f, Mathf.Cos(a) * 0.045f - 0.048f, 0), new Vector3(0.025f, 0.01f, 0.04f), -i * 30f);
            }

            glow = Mat(Cyan, false);
            ghost = Mat(new Color(0.35f, 0.95f, 1f, 0.35f), false);
            ringA = Line(0.004f, 33);
            ringB = Line(0.002f, 33);
            bar = Line(0.009f, 33);
            bracket = Line(0.008f, 9);
            for (int i = 0; i < beams.Length; i++) beams[i] = Line(0.003f, 2);
            var font = Font.CreateDynamicFontFromOSFont("Arial", 60);
            leftText = Text(font);
            rightText = Text(font);
            scanText = Text(font);
        }
    }
}
