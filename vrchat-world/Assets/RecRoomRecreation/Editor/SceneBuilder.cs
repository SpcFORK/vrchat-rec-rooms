using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Rebuilds a Rec Room scene inside Unity from the JSON produced by
/// tools/export_bundle.py (scenes/levelNN.json).
///
/// Menu:
///   RecRoom &gt; Import Scene JSON...        — build the hierarchy
///   RecRoom &gt; Add VRC Scene Descriptor     — wires VRChat's descriptor via
///                                             reflection (safe without SDK)
///   RecRoom &gt; Create Spawn Points          — spawn container + 4 pads
///
/// Meshes are resolved by asset name (import the exported OBJs first, e.g.
/// into Assets/ImportedMeshes); textures likewise (Assets/ImportedTextures).
/// Gameplay MonoBehaviours are logged — attach the UdonSharp scripts from
/// Assets/RecRoomRecreation/Scripts manually (Udon needs its own wiring).
/// </summary>
public static class RecRoomSceneBuilder
{
    private static Dictionary<string, Mesh> meshCache;
    private static Dictionary<string, Texture2D> textureCache;
    private static Dictionary<string, Material> materialCache;
    private static readonly Dictionary<PrimitiveType, Mesh> primitiveCache = new Dictionary<PrimitiveType, Mesh>();

    // ------------------------------------------------------------- JSON schema

    [Serializable]
    private class SceneData
    {
        public string level;
        public string display_name;
        public string scene_manager;
        public int object_count;
        public int[] roots;
        public ObjData[] objects;
    }

    [Serializable]
    private class ObjData
    {
        public string name;
        public int parent = -1;
        public float[] position;
        public float[] rotation;
        public float[] scale;
        public bool active = true;
        public int layer;
        public string tag;
        public MeshF meshfilter;
        public MeshR meshrenderer;
        public BoxC boxcollider;
        public SphC spherecollider;
        public CapC capsulecollider;
        public MeshC meshcollider;
        public LightD light;
        public TextD textmesh;
        public RbD rigidbody;
        public AudioD audiosource;
        public CamD camera;
        public string[] scripts;
    }

    [Serializable] private class MeshF { public string type; public string mesh; }
    [Serializable] private class MatEntry { public string material; public string texture; }
    [Serializable] private class MeshR { public string type; public MatEntry[] materials; }
    [Serializable] private class BoxC { public string type; public float[] center; public float[] size; public bool is_trigger; }
    [Serializable] private class SphC { public string type; public float[] center; public float radius; public bool is_trigger; }
    [Serializable] private class CapC { public string type; public float[] center; public float radius; public float height; public int direction; public bool is_trigger; }
    [Serializable] private class MeshC { public string type; public string mesh; public bool convex; public bool is_trigger; }
    [Serializable] private class LightD { public string type; public int light_type; public float[] color; public float intensity; public float range; public float spot_angle; public int shadows; }
    [Serializable] private class TextD { public string type; public string text; public int font_size; public float character_size; }
    [Serializable] private class RbD { public string type; public float mass; public float drag; public bool is_kinematic; }
    [Serializable] private class AudioD { public string type; public string clip; public bool play_on_awake; public bool loop; public float volume; }
    [Serializable] private class CamD { public string type; public bool camera; public float fov; }

    // ------------------------------------------------------------------ menus --

    [MenuItem("RecRoom/Import Scene JSON...")]
    public static void ImportSceneJson()
    {
        string path = EditorUtility.OpenFilePanel("Import Rec Room scene JSON", "", "json");
        if (string.IsNullOrEmpty(path)) return;
        BuildFromJson(path);
    }

    [MenuItem("RecRoom/Create Spawn Points")]
    public static void CreateSpawns()
    {
        GameObject root = GameObject.Find("RecRoom_Spawns");
        if (root == null) root = new GameObject("RecRoom_Spawns");
        string[] names = { "Spawn_0", "Spawn_1", "Spawn_2", "Spawn_3" };
        for (int i = 0; i < names.Length; i++)
        {
            Transform existing = root.transform.Find(names[i]);
            if (existing != null) continue;
            GameObject pad = new GameObject(names[i]);
            pad.transform.SetParent(root.transform, false);
            pad.transform.localPosition = new Vector3((i % 2) * 2f - 1f, 0f, (i / 2) * 2f - 1f);
        }
        Selection.activeGameObject = root;
        Debug.Log("[RecRoom] Spawn points created — assign them to the VRC Scene Descriptor.");
    }

    [MenuItem("RecRoom/Add VRC Scene Descriptor")]
    public static void AddVrcDescriptor()
    {
        // Look the type up reflectively so this assembly compiles even before
        // the VRChat SDK is installed.
        Type descriptorType = null;
        try
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch { continue; }
                foreach (Type t in types)
                {
                    if (t.Name == "VRCSceneDescriptor" || t.Name == "VRC_SceneDescriptor")
                    {
                        descriptorType = t;
                        break;
                    }
                }
                if (descriptorType != null) break;
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("[RecRoom] descriptor lookup failed: " + e.Message);
        }

        if (descriptorType == null)
        {
            Debug.LogError("[RecRoom] VRChat SDK not found — install the Worlds SDK (VCC), then retry.");
            return;
        }

        GameObject host = GameObject.Find("[VRCWorld]");
        if (host == null) host = new GameObject("[VRCWorld]");
        if (host.GetComponent(descriptorType) == null)
        {
            Undo.AddComponent(host, descriptorType);
        }
        Selection.activeGameObject = host;
        Debug.Log("[RecRoom] VRC Scene Descriptor present. Assign spawn points + locomotion (Teleport).");
    }

    // ------------------------------------------------------------------ build --

    public static GameObject BuildFromJson(string jsonPath)
    {
        SceneData data = JsonUtility.FromJson<SceneData>(File.ReadAllText(jsonPath));
        if (data == null || data.objects == null)
        {
            Debug.LogError("[RecRoom] could not parse " + jsonPath);
            return null;
        }

        BuildCaches();

        string rootName = "RecRoom_" + data.level + (string.IsNullOrEmpty(data.display_name) ? "" : "_" + Sanitize(data.display_name));
        GameObject root = new GameObject(rootName);
        GameObject[] gos = new GameObject[data.objects.Length];
        var scriptSummary = new Dictionary<string, int>();

        // 1) create
        for (int i = 0; i < data.objects.Length; i++)
        {
            ObjData o = data.objects[i];
            GameObject go = new GameObject(string.IsNullOrEmpty(o.name) ? "obj_" + i : o.name);
            go.transform.SetParent(root.transform, false);
            gos[i] = go;
        }

        // 2) hierarchy
        for (int i = 0; i < data.objects.Length; i++)
        {
            int p = data.objects[i].parent;
            if (p >= 0 && p < gos.Length && p != i)
            {
                gos[i].transform.SetParent(gos[p].transform, false);
            }
        }

        // 3) transforms + components
        for (int i = 0; i < data.objects.Length; i++)
        {
            ObjData o = data.objects[i];
            GameObject go = gos[i];
            Transform t = go.transform;
            t.localPosition = ToVec3(o.position, Vector3.zero);
            t.localRotation = ToQuat(o.rotation, Quaternion.identity);
            t.localScale = ToVec3(o.scale, Vector3.one);

            if (o.layer >= 0 && o.layer <= 31) go.layer = o.layer;
            if (!string.IsNullOrEmpty(o.tag) && o.tag != "0" && o.tag != "Untagged")
            {
                try { go.tag = o.tag; } catch { /* tag not defined in project */ }
            }

            ApplyComponents(go, o, scriptSummary);

            if (!o.active) go.SetActive(false);
        }

        int tris = 0;
        var names = new List<string>(scriptSummary.Keys);
        names.Sort();
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("[RecRoom] built " + rootName + " (" + data.objects.Length + " objects)");
        if (!string.IsNullOrEmpty(data.scene_manager)) sb.AppendLine("  scene manager: " + data.scene_manager);
        foreach (string n in names)
        {
            sb.Append("  script: ").Append(n).Append(" x").AppendLine(scriptSummary[n].ToString());
        }
        Debug.Log(sb.ToString());

        Selection.activeGameObject = root;
        return root;
    }

    // -------------------------------------------------------------- components --

    private static void ApplyComponents(GameObject go, ObjData o, Dictionary<string, int> scriptSummary)
    {
        if (o.meshfilter != null && !string.IsNullOrEmpty(o.meshfilter.mesh))
        {
            Mesh mesh = FindMesh(o.meshfilter.mesh);
            if (mesh != null)
            {
                MeshFilter mf = go.AddComponent<MeshFilter>();
                mf.sharedMesh = mesh;
            }
        }

        if (o.meshrenderer != null && o.meshrenderer.materials != null)
        {
            MeshRenderer mr = go.AddComponent<MeshRenderer>();
            var mats = new List<Material>();
            foreach (MatEntry entry in o.meshrenderer.materials)
            {
                Material m = FindMaterial(entry);
                if (m != null) mats.Add(m);
            }
            if (mats.Count > 0) mr.sharedMaterials = mats.ToArray();
            else mr.sharedMaterial = DefaultMaterial();
        }

        if (o.boxcollider != null)
        {
            BoxCollider c = go.AddComponent<BoxCollider>();
            c.center = ToVec3(o.boxcollider.center, Vector3.zero);
            c.size = ToVec3(o.boxcollider.size, Vector3.one);
            c.isTrigger = o.boxcollider.is_trigger;
        }
        if (o.spherecollider != null)
        {
            SphereCollider c = go.AddComponent<SphereCollider>();
            c.center = ToVec3(o.spherecollider.center, Vector3.zero);
            c.radius = o.spherecollider.radius;
            c.isTrigger = o.spherecollider.is_trigger;
        }
        if (o.capsulecollider != null)
        {
            CapsuleCollider c = go.AddComponent<CapsuleCollider>();
            c.center = ToVec3(o.capsulecollider.center, Vector3.zero);
            c.radius = o.capsulecollider.radius;
            c.height = o.capsulecollider.height;
            c.direction = o.capsulecollider.direction;
            c.isTrigger = o.capsulecollider.is_trigger;
        }
        if (o.meshcollider != null && !string.IsNullOrEmpty(o.meshcollider.mesh))
        {
            MeshCollider c = go.AddComponent<MeshCollider>();
            Mesh mesh = FindMesh(o.meshcollider.mesh);
            if (mesh != null) c.sharedMesh = mesh;
            c.convex = o.meshcollider.convex || o.meshcollider.is_trigger;
            c.isTrigger = o.meshcollider.is_trigger;
        }

        if (o.light != null)
        {
            Light l = go.AddComponent<Light>();
            switch (o.light.light_type)
            {
                case 0: l.type = LightType.Spot; break;
                case 2: l.type = LightType.Point; break;
                case 3: l.type = LightType.Spot; break; // area -> spot approximation
                default: l.type = LightType.Directional; break;
            }
            if (o.light.color != null && o.light.color.Length >= 3)
            {
                l.color = new Color(o.light.color[0], o.light.color[1], o.light.color[2],
                    o.light.color.Length > 3 ? o.light.color[3] : 1f);
            }
            l.intensity = o.light.intensity;
            if (l.type == LightType.Spot) l.spotAngle = o.light.spot_angle;
            if (l.type != LightType.Directional) l.range = o.light.range;
            l.shadows = o.light.shadows == 0 ? LightShadows.None
                : o.light.shadows == 1 ? LightShadows.Hard : LightShadows.Soft;
        }

        if (o.textmesh != null)
        {
            TextMesh tm = go.AddComponent<TextMesh>();
            tm.text = o.textmesh.text ?? "";
            tm.fontSize = Mathf.Max(1, o.textmesh.font_size);
            tm.characterSize = o.textmesh.character_size > 0 ? o.textmesh.character_size : 0.1f;
            tm.anchor = TextAnchor.MiddleCenter;
            tm.alignment = TextAlignment.Center;
            Font font = null;
            try { font = Resources.GetBuiltinResource<Font>("Arial.ttf"); } catch { }
            if (font != null)
            {
                tm.font = font;
                MeshRenderer mr = go.GetComponent<MeshRenderer>();
                if (mr == null) mr = go.AddComponent<MeshRenderer>();
                mr.sharedMaterial = font.material;
            }
        }

        if (o.rigidbody != null)
        {
            Rigidbody rb = go.AddComponent<Rigidbody>();
            rb.mass = o.rigidbody.mass > 0 ? o.rigidbody.mass : 1f;
            rb.drag = o.rigidbody.drag;
            rb.isKinematic = o.rigidbody.is_kinematic;
        }

        if (o.audiosource != null && !string.IsNullOrEmpty(o.audiosource.clip))
        {
            AudioSource src = go.AddComponent<AudioSource>();
            AudioClip clip = FindAudioClip(o.audiosource.clip);
            if (clip != null) src.clip = clip;
            src.playOnAwake = o.audiosource.play_on_awake;
            src.loop = o.audiosource.loop;
            src.volume = o.audiosource.volume;
        }

        if (o.camera != null)
        {
            Camera cam = go.AddComponent<Camera>();
            cam.fieldOfView = o.camera.fov > 0 ? o.camera.fov : 60f;
            cam.enabled = false; // never hijack the VRChat view
        }

        if (o.scripts != null)
        {
            foreach (string s in o.scripts)
            {
                if (string.IsNullOrEmpty(s)) continue;
                if (s.StartsWith("UnityEngine.UI.")) continue;   // rebuilt by hand with world UI
                if (s == "Camera" || s == "AudioListener") continue;
                scriptSummary[s] = scriptSummary.ContainsKey(s) ? scriptSummary[s] + 1 : 1;
            }
        }
    }

    // ------------------------------------------------------------------ caches --

    private static void BuildCaches()
    {
        if (meshCache != null && textureCache != null && materialCache != null) return;

        meshCache = new Dictionary<string, Mesh>();
        foreach (string guid in AssetDatabase.FindAssets("t:Mesh"))
        {
            string p = AssetDatabase.GUIDToAssetPath(guid);
            Mesh m = AssetDatabase.LoadAssetAtPath<Mesh>(p);
            if (m != null && !meshCache.ContainsKey(m.name)) meshCache[m.name] = m;
        }

        textureCache = new Dictionary<string, Texture2D>();
        foreach (string guid in AssetDatabase.FindAssets("t:Texture2D"))
        {
            string p = AssetDatabase.GUIDToAssetPath(guid);
            Texture2D tex = AssetDatabase.LoadAssetAtPath<Texture2D>(p);
            if (tex != null && !textureCache.ContainsKey(tex.name)) textureCache[tex.name] = tex;
        }

        materialCache = new Dictionary<string, Material>();
        Debug.Log("[RecRoom] indexed " + meshCache.Count + " meshes, " + textureCache.Count + " textures");
    }

    private static Mesh FindMesh(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;

        // Unity default primitives are not in the exported bundle.
        if (name == "Cube") return Primitive(PrimitiveType.Cube);
        if (name == "Sphere") return Primitive(PrimitiveType.Sphere);
        if (name == "Capsule") return Primitive(PrimitiveType.Capsule);
        if (name == "Cylinder") return Primitive(PrimitiveType.Cylinder);
        if (name == "Plane") return Primitive(PrimitiveType.Plane);
        if (name == "Quad") return Primitive(PrimitiveType.Quad);

        Mesh m;
        if (meshCache != null && meshCache.TryGetValue(name, out m)) return m;
        return null;
    }

    private static Mesh Primitive(PrimitiveType type)
    {
        Mesh m;
        if (primitiveCache.TryGetValue(type, out m)) return m;
        GameObject tmp = GameObject.CreatePrimitive(type);
        m = tmp.GetComponent<MeshFilter>().sharedMesh;
        UnityEngine.Object.DestroyImmediate(tmp);
        primitiveCache[type] = m;
        return m;
    }

    private static Material FindMaterial(MatEntry entry)
    {
        if (entry == null) return null;
        string key = string.IsNullOrEmpty(entry.texture) ? (entry.material ?? "") : entry.texture;
        if (string.IsNullOrEmpty(key)) return DefaultMaterial();

        Material cached;
        if (materialCache.TryGetValue(key, out cached)) return cached;

        Material mat = new Material(Shader.Find("Standard"));
        mat.name = string.IsNullOrEmpty(entry.material) ? key : entry.material;
        if (!string.IsNullOrEmpty(entry.texture))
        {
            Texture2D tex;
            if (textureCache != null && textureCache.TryGetValue(entry.texture, out tex))
            {
                mat.mainTexture = tex;
            }
        }
        materialCache[key] = mat;
        return mat;
    }

    private static Material defaultMat;
    private static Material DefaultMaterial()
    {
        if (defaultMat == null)
        {
            defaultMat = new Material(Shader.Find("Standard"));
            defaultMat.name = "RecRoom_Default";
        }
        return defaultMat;
    }

    private static AudioClip FindAudioClip(string name)
    {
        string[] guids = AssetDatabase.FindAssets("t:AudioClip " + name);
        foreach (string g in guids)
        {
            string p = AssetDatabase.GUIDToAssetPath(g);
            AudioClip c = AssetDatabase.LoadAssetAtPath<AudioClip>(p);
            if (c != null && c.name == name) return c;
        }
        return null;
    }

    // ----------------------------------------------------------------- helpers --

    private static Vector3 ToVec3(float[] a, Vector3 fallback)
    {
        if (a == null || a.Length < 3) return fallback;
        return new Vector3(a[0], a[1], a[2]);
    }

    private static Quaternion ToQuat(float[] a, Quaternion fallback)
    {
        if (a == null || a.Length < 4) return fallback;
        return new Quaternion(a[0], a[1], a[2], a[3]);
    }

    private static string Sanitize(string s)
    {
        var sb = new System.Text.StringBuilder();
        foreach (char c in s)
        {
            if (char.IsLetterOrDigit(c)) sb.Append(c);
            else sb.Append('_');
        }
        return sb.ToString();
    }
}
