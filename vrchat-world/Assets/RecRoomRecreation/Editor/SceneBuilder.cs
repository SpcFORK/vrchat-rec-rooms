using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

/// <summary>
/// Rebuilds a Rec Room scene inside Unity from the JSON produced by
/// tools/export_bundle.py (scenes/levelNN.json + terrains/*.json +
/// meshes/*.uv1.json sidecars).
///
/// Menu:
///   RecRoom &gt; Import Scene JSON...        — build the hierarchy + components
///                                             + lighting settings
///   RecRoom &gt; Import Animations...        — rebuild AnimatorControllers +
///                                             AnimationClips from
///                                             animations/*.json (run BEFORE
///                                             importing scenes so the
///                                             Animator wiring finds them)
///   RecRoom &gt; Add VRC Scene Descriptor     — wires VRChat's descriptor via
///                                             reflection (safe without SDK)
///   RecRoom &gt; Create Spawn Points          — spawn container + 4 pads
///
/// What gets applied beyond plain geometry:
///   * RenderSettings: skybox (recreated from shader/floats/colors/textures),
///     ambient mode + colors + baked SH probe, fog, reflection settings.
///   * LightmapSettings: baked lightmap textures (imported as linear),
///     lightmaps mode, per-renderer lightmap index/scale-offset — so rooms
///     keep their baked look WITHOUT re-baking.
///   * Light probe positions (baked SH must be re-baked once: Lighting window
///     → Generate Lighting).
///   * Static flags heuristic (player builds strip m_StaticEditorFlags).
///   * Full component set: LODGroup, Animator, SkinnedMeshRenderer bones,
///     ReflectionProbe, WindZone, ParticleSystem(+Renderer), TrailRenderer,
///     Cloth, Terrain (heightmaps/splats/alphamaps), ConfigurableJoint,
///     NavMeshObstacle, AudioLowPassFilter, OcclusionArea, Canvas +
///     RectTransform layout, LightProbeGroup.
///   * uGUI: Image/Text/RawImage/Button/Slider/InputField/Outline/Mask/
///     CanvasScaler/GraphicRaycaster/LayoutElement/LayoutGroups rebuilt from
///     the `ui` arrays (fields parsed by the exporter from source-derived
///     layouts); sprites are recreated from atlas rect/pivot/ppu/border and
///     Text fonts load from the exported fonts/. UnityEvent listeners are
///     logged for manual/Udon re-binding — editor code cannot rebind them.
///   * UV1 sidecars restore lightmap UVs on imported meshes.
///
/// Gameplay MonoBehaviours are logged — attach the UdonSharp scripts from
/// Assets/RecRoomRecreation/Scripts manually (Udon needs its own wiring).
/// </summary>
public static class RecRoomSceneBuilder
{
    private static Dictionary<string, Mesh> meshCache;
    private static Dictionary<string, Texture2D> textureCache;
    private static Dictionary<string, Material> materialCache;
    private static readonly Dictionary<PrimitiveType, Mesh> primitiveCache = new Dictionary<PrimitiveType, Mesh>();
    private static readonly HashSet<string> uv1Applied = new HashSet<string>();
    private static readonly HashSet<string> linearTextures = new HashSet<string>();

    // ------------------------------------------------------------- JSON schema

    [Serializable]
    private class SceneData
    {
        public string level;
        public string display_name;
        public string scene_manager;
        public int object_count;
        public int[] roots;
        public SceneSettings settings;
        public ObjData[] objects;
    }

    [Serializable]
    private class SceneSettings
    {
        public RenderCfg render;
        public LightmapCfg lightmap;
        public NavMeshCfg navmesh;
        public OcclusionCfg occlusion;
    }

    [Serializable]
    private class RenderCfg
    {
        public bool fog;
        public float[] fog_color;
        public int fog_mode;
        public float fog_density;
        public float linear_fog_start;
        public float linear_fog_end;
        public float[] ambient_sky_color;
        public float[] ambient_equator_color;
        public float[] ambient_ground_color;
        public float ambient_intensity;
        public int ambient_mode;
        public float[] subtractive_shadow_color;
        public SkyboxCfg skybox;
        public float halo_strength;
        public float flare_strength;
        public float flare_fade_speed;
        public int default_reflection_mode;
        public int default_reflection_resolution;
        public int reflection_bounces;
        public float reflection_intensity;
        public float[] ambient_probe;   // 27 SH coefficients
        public float[] indirect_specular_color;
        public string sun;
    }

    [Serializable]
    private class SkyboxCfg
    {
        public string material;
        public string shader;
        public string keywords;
        public KVFloat[] floats;
        public KVColor[] colors;
        public KVTexture[] textures;
    }

    [Serializable] private class KVFloat { public string key; public float value; }
    [Serializable] private class KVColor { public string key; public float[] value; }
    [Serializable] private class KVTexture { public string key; public string texture; }

    [Serializable]
    private class LightmapCfg
    {
        public LightmapEntry[] lightmaps;
        public int mode;
        public bool use_shadowmask;
        public GiCfg gi;
        public ProbeCfg probes;
    }

    [Serializable]
    private class LightmapEntry
    {
        public string name;
        public int width;
        public int height;
        public int color_space;
    }

    [Serializable]
    private class GiCfg
    {
        public float bounce_scale;
        public float indirect_output_scale;
        public float albedo_boost;
        public int environment_lighting_mode;
        public bool enable_baked_lightmaps;
        public bool enable_realtime_lightmaps;
    }

    [Serializable]
    private class ProbeCfg
    {
        public int count;
        public float[] positions_flat; // x,y,z triplets (JsonUtility: no jagged arrays)
        // SH coefficients are exported for reference but not injected — probes
        // must be re-baked once after import (Lighting window).
    }

    [Serializable] private class NavMeshCfg { public bool has_data; }
    [Serializable] private class OcclusionCfg { public bool settings_found; public string note; }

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
        public RectCfg rect;
        public MeshF meshfilter;
        public MeshR meshrenderer;
        public MeshR skinnedmeshrenderer;
        public PSRendererF particlesystemrenderer;
        public BoxC boxcollider;
        public SphC spherecollider;
        public CapC capsulecollider;
        public MeshC meshcollider;
        public LightD light;
        public TextD textmesh;
        public RbD rigidbody;
        public AudioD audiosource;
        public CamD camera;
        public LodF lodgroup;
        public AnimF animator;
        public ReflF reflectionprobe;
        public WindF windzone;
        public PsF particlesystem;
        public TrailF trailrenderer;
        public ClothF cloth;
        public TerrainF terrain;
        public TerrainColliderF terraincollider;
        public JointF configurablejoint;
        public NavObsF navmeshobstacle;
        public LowPassF audiolowpassfilter;
        public OcclF occlusionarea;
        public CanvasF canvas;
        public CanvasRendererF canvasrenderer;
        public LpgF lightprobegroup;
        // Duplicate components on one GameObject (e.g. door = solid + trigger
        // box colliders) — routed into typed arrays by the exporter.
        public BoxC[] extra_boxcollider;
        public SphC[] extra_spherecollider;
        public CapC[] extra_capsulecollider;
        public MeshC[] extra_meshcollider;
        public AudioD[] extra_audiosource;
        public string[] scripts;
        // uGUI components (Image/Text/Button/...) rebuilt by ApplyUi — field
        // layouts derived from uGUI tag 2017.4.16f1 by the exporter.
        public UiC[] ui;
        public ExtraF[] extra;
    }

    [Serializable] private class RectCfg
    {
        public float[] anchor_min;
        public float[] anchor_max;
        public float[] anchored_position;
        public float[] size_delta;
        public float[] pivot;
    }

    // ------------------------------------------------------------------ uGUI --

    /// <summary>UnityEvent persistent calls (exported for reference; not
    /// rebindable in editor code — port handlers via Udon).</summary>
    [Serializable] private class UeC
    {
        public string type_name;
        public CallC[] calls;
    }

    [Serializable] private class CallC
    {
        public int target = -1;
        public string method;
        public int mode;
        public int arg_object = -1;
        public string arg_type;
        public int arg_int;
        public float arg_float;
        public string arg_string;
        public bool arg_bool;
        public int state;
    }

    [Serializable] private class SprC
    {
        public string texture;
        public float[] rect;     // x, y, w, h (texture space)
        public float[] pivot;    // x, y
        public float ppu = 100f;
        public float[] border;   // l, r, t, b (sliced)
    }

    [Serializable] private class NavC
    {
        public int mode;
        public int[] select;     // up, down, left, right -> scene indices (-1 = none)
    }

    /// <summary>Flat union of every uGUI component field the exporter emits
    /// (JsonUtility ignores absent keys; each branch reads only its own).</summary>
    [Serializable] private class UiC
    {
        public string type;
        // Graphic + MaskableGraphic prefix (Image/Text/RawImage)
        public string material;
        public float[] color;
        public bool raycast_target;
        public UeC on_cull;
        // Image
        public SprC sprite;
        public int image_type;
        public bool preserve_aspect;
        public bool fill_center;
        public int fill_method;
        public float fill_amount = 1f;
        public bool fill_clockwise;
        public int fill_origin;
        // Text
        public string font;
        public int font_size;
        public int font_style;
        public bool best_fit;
        public int min_size;
        public int max_size;
        public int alignment;
        public bool align_by_geometry;
        public bool rich_text;
        public int horizontal_overflow;
        public int vertical_overflow;
        public float line_spacing = 1f;
        public string text;
        // RawImage
        public string texture;
        public float[] uv_rect;
        // Selectable prefix (Button/Slider/InputField)
        public NavC navigation;
        public int transition;
        public float[] colors;          // 4x(Color) + multiplier, fade = 18 floats
        public SprC[] sprite_state;     // highlighted, pressed, disabled
        public string[] anim_triggers;  // normal, highlighted, pressed, disabled
        public bool interactable = true;
        public int target_graphic = -1;
        // Button
        public UeC on_click;
        // Slider
        public int fill_rect = -1;
        public int handle_rect = -1;
        public int direction;
        public float min_value;
        public float max_value = 1f;
        public bool whole_numbers;
        public float value;
        public UeC on_value_changed;
        // LayoutElement
        public bool ignore_layout;
        public float min_width;
        public float min_height;
        public float preferred_width;
        public float preferred_height;
        public float flexible_width;
        public float flexible_height;
        public int layout_priority;
        // Shadow / Outline
        public float[] effect_color;
        public float[] effect_distance;
        public bool use_graphic_alpha = true;
        // Mask
        public bool show_mask_graphic = true;
        // CanvasScaler
        public int scale_mode;
        public float reference_pixels_per_unit = 100f;
        public float scale_factor = 1f;
        public float[] reference_resolution;
        public int screen_match_mode;
        public float match_width_or_height;
        public int physical_unit;
        public float fallback_screen_dpi = 96f;
        public float default_sprite_dpi = 96f;
        public float dynamic_pixels_per_unit = 1f;
        // GraphicRaycaster
        public bool ignore_reversed_graphics = true;
        public int blocking_objects;
        public int blocking_mask;
        // LayoutGroup (Horizontal/Vertical)
        public int[] padding;           // left, right, top, bottom
        public int child_alignment;
        public float spacing;
        public bool child_force_expand_width = true;
        public bool child_force_expand_height = true;
        public bool child_control_width = true;
        public bool child_control_height = true;
        // InputField
        public int text_component = -1;
        public int placeholder = -1;
        public int content_type;
        public int input_type;
        public int asterisk_char;
        public int keyboard_type;
        public int line_type;
        public bool hide_mobile_input;
        public int character_validation;
        public int character_limit;
        public UeC on_end_edit;
        public float[] caret_color;
        public bool custom_caret_color;
        public float[] selection_color;
        public float caret_blink_rate = 0.85f;
        public int caret_width = 1;
        public bool read_only;
    }

    [Serializable] private class MeshF { public string type; public string mesh; }
    [Serializable] private class MatEntry { public string material; public string texture; }
    [Serializable]
    private class MeshR
    {
        public string type;
        public MatEntry[] materials;
        public int lightmap_index = 65535;
        public float[] lightmap_offset;
        public int reflection_probe_usage = 1;
        public int light_probe_usage = 1;
        public int probe_anchor = -1;
        public string mesh;
        public int[] bones;
        public int root_bone = -1;
        public bool update_when_offscreen;
        public int quality;
    }

    [Serializable]
    private class PSRendererF
    {
        public string type;
        public MatEntry[] materials;
        public int lightmap_index = 65535;
        public float[] lightmap_offset;
        public int reflection_probe_usage = 1;
        public int light_probe_usage = 1;
        public int probe_anchor = -1;
        public int render_mode;
        public int sort_mode;
        public string mesh;
        public float min_particle_size;
        public float max_particle_size = 1f;
        public float[] pivot;
        public int alignment;
        public float sorting_fudge;
    }

    [Serializable] private class BoxC { public string type; public float[] center; public float[] size; public bool is_trigger; }
    [Serializable] private class SphC { public string type; public float[] center; public float radius; public bool is_trigger; }
    [Serializable] private class CapC { public string type; public float[] center; public float radius; public float height; public int direction; public bool is_trigger; }
    [Serializable] private class MeshC { public string type; public string mesh; public bool convex; public bool is_trigger; }

    [Serializable]
    private class LightD
    {
        public string type;
        public int light_type;
        public float[] color;
        public float intensity;
        public float range;
        public float spot_angle;
        public int shadows;
        public int bake_mode = 4;
        public bool is_baked;
        public int baking_output_type;
        public long culling_mask = 4294967295L;
        public float bounce_intensity = 1f;
        public float[] area_size;
    }

    [Serializable] private class TextD { public string type; public string text; public int font_size; public float character_size; }
    [Serializable] private class RbD { public string type; public float mass; public float drag; public bool is_kinematic; }
    [Serializable] private class AudioD { public string type; public string clip; public bool play_on_awake; public bool loop; public float volume; }
    [Serializable] private class CamD { public string type; public bool camera; public float fov; }

    [Serializable]
    private class LodF
    {
        public string type;
        public int fade_mode;
        public bool animate_cross_fading;
        public float size = 1f;
        public float[] reference_point;
        public LodEntry[] lods;
    }
    [Serializable] private class LodEntry { public float screen_height; public float fade_width; public int[] renderers; }

    [Serializable]
    private class AnimF
    {
        public string type;
        public string controller;
        public bool apply_root_motion;
        public int culling_mode;
        public int update_mode;
    }

    [Serializable]
    private class ReflF
    {
        public string type;
        public int mode;
        public int resolution = 128;
        public float[] box_size;
        public float[] box_offset;
        public float near_clip = 0.3f;
        public float far_clip = 1000f;
        public int clear_flags = 1;
        public float[] background_color;
        public float intensity = 1f;
        public float blend_distance;
        public bool hdr = true;
        public bool box_projection;
        public bool render_dynamic_objects;
        public bool use_occlusion_culling = true;
        public int importance = 1;
        public string baked_texture;
    }

    [Serializable]
    private class WindF
    {
        public string type;
        public int mode;
        public float radius = 20f;
        public float wind_main;
        public float wind_turbulence;
        public float wind_pulse_magnitude = 1f;
        public float wind_pulse_frequency;
    }

    [Serializable]
    private class PsF
    {
        public string type;
        public float length = 5f;
        public float simulation_speed = 1f;
        public bool looping;
        public bool prewarm;
        public bool play_on_awake = true;
        public int stop_action;
        public int move_with_transform = 1;
        public int scaling_mode = 1;
        public float start_delay;
        public float start_lifetime = 5f;
        public float start_speed = 5f;
        public float start_size = 1f;
        public float[] start_color_min;
        public float[] start_color_max;
        public float gravity_modifier;
        public int max_particles = 1000;
        public bool emission_enabled = true;
        public float emission_rate;
        public bool shape_enabled = true;
        public int shape_type;
        public float shape_angle = 25f;
        public float shape_radius = 1f;
    }

    [Serializable]
    private class TrailF
    {
        public string type;
        public float time;
        public float min_vertex_distance = 0.1f;
        public float width_multiplier = 1f;
        public float[] width_curve;      // flattened [t,v, t,v...]
        public float[] color_keys;       // flattened rgba,rgba...
        public float[] alpha_keys;
        public int alignment;
        public int texture_mode;
        public bool autodestruct;
    }

    [Serializable]
    private class ClothF
    {
        public string type;
        public float stretching_stiffness = 0.9f;
        public float bending_stiffness = 0.7f;
        public bool use_gravity = true;
        public float damping = 0.2f;
        public float[] external_acceleration;
        public float[] random_acceleration;
        public float world_velocity_scale = 0.5f;
        public float world_acceleration_scale = 1f;
        public float friction;
        public float solver_frequency = 120f;
        public bool use_continuous_collision;
        public int coefficient_count;
    }

    [Serializable]
    private class TerrainF
    {
        public string type;
        public string terrain_data;
        public int material_type;
        public string material_template;
        public float tree_distance = 2000f;
        public float tree_billboard_distance = 50f;
        public float detail_object_distance = 80f;
        public float detail_object_density = 1f;
        public float heightmap_pixel_error = 5f;
        public float splat_map_distance = 1000f;
        public bool cast_shadows;
        public bool draw_heightmap = true;
        public bool draw_trees_and_foliage = true;
        public int reflection_probe_usage = 1;
        public int lightmap_index = 65535;
        public int heightmap_maximum_lod;
    }

    [Serializable] private class TerrainColliderF { public string type; public string terrain_data; public bool enable_tree_colliders = true; }

    [Serializable]
    private class JointF
    {
        public string type;
        public int connected_body = -1;
        public float[] anchor;
        public float[] axis;
        public float[] secondary_axis;
        public bool auto_configure_connected_anchor = true;
        public float[] connected_anchor;
        public int x_motion;
        public int y_motion;
        public int z_motion;
        public int angular_x_motion;
        public int angular_y_motion;
        public int angular_z_motion;
        public float linear_limit;
        public float low_angular_x_limit;
        public float high_angular_x_limit;
        public float angular_y_limit;
        public float angular_z_limit;
        public float x_drive_spring;
        public float x_drive_damper;
        public float y_drive_spring;
        public float y_drive_damper;
        public float z_drive_spring;
        public float z_drive_damper;
        public int projection_mode;
        public float projection_distance = 0.1f;
        public float projection_angle = 180f;
        public bool configured_in_world_space;
        public bool swap_bodies;
        public bool enable_collision;
        public float break_force = 3.4e38f;
        public float break_torque = 3.4e38f;
        public float mass_scale = 1f;
        public float connected_mass_scale = 1f;
    }

    [Serializable]
    private class NavObsF
    {
        public string type;
        public int shape = 1;
        public float[] extents;
        public float[] center;
        public float move_threshold = 0.1f;
        public bool carve;
        public bool carve_only_stationary = true;
        public float time_to_stationary = 0.5f;
    }

    [Serializable] private class LowPassF { public string type; public float cutoff_frequency = 5000f; public float resonance_q = 1f; }
    [Serializable] private class OcclF { public string type; public float[] center; public float[] size; public bool is_view_volume = true; }

    [Serializable]
    private class CanvasF
    {
        public string type;
        public int render_mode;
        public float plane_distance = 100f;
        public int sorting_order;
        public int sorting_layer_id;
        public bool pixel_perfect;
        public int target_display;
    }

    [Serializable] private class CanvasRendererF { public string type; public bool cull; public bool cull_transparent_mesh; }
    [Serializable] private class LpgF { public string type; public bool is_light_probe_group; public bool has_baked_data; }
    [Serializable] private class ExtraF { public string type; }

    // Terrain sidecar ---------------------------------------------------------
    [Serializable]
    private class TerrainPayload
    {
        public string name;
        public float[] size;
        public int heightmap_resolution = 513;
        public float heightmap_thickness = 1f;
        public string heights_encoding;
        public float heights_divisor = 65535f;
        public string heights_b64;
        public SplatEntry[] splats;
        public AlphamapCfg alphamap;
        public int tree_instance_count;
        public TreeProto[] tree_prototypes;
        public DetailPayload detail;
    }
    [Serializable] private class SplatEntry { public string texture; public string normal_map; public float[] tile_size; public float[] tile_offset; public float smoothness; }
    [Serializable] private class AlphamapCfg { public string[] textures; public int resolution = 512; public int base_map_resolution = 1024; public int color_space; }
    [Serializable] private class TreeProto { public string name; }

    // Grass/detail (TerrainData.m_DetailDatabase) sidecar: prototypes,
    // sparse painted placement patches and waving-grass parameters.
    [Serializable]
    private class DetailPayload
    {
        public DetailProto[] prototypes;
        public PatchPayload patches;
        public WavingPayload waving;
    }
    [Serializable]
    private class DetailProto
    {
        public string name;
        public string mesh;
        public string[] materials;
        public string texture;
        public float min_width = 1f;
        public float max_width = 1f;
        public float min_height = 1f;
        public float max_height = 1f;
        public float noise_spread;
        public float bend_factor;
        public float lightmap_factor = 1f;
        public float[] healthy_color;
        public float[] dry_color;
        public int render_mode;
        public bool use_prototype_mesh;
    }
    [Serializable] private class PatchPayload { public int count; public int samples; public PatchEntry[] entries; }
    [Serializable] private class PatchEntry { public int index; public int[] layers; public int[] counts; }
    [Serializable] private class WavingPayload { public float amount; public float speed; public float strength; public float[] tint; }

    [Serializable] private class UV1Payload { public int channel; public int count; public float[] uv; }

    // ------------------------------------------------- animations JSON schema --

    // Flat, JsonUtility-safe shapes matching tools/export_bundle.py output
    // under animations/clips/*.json and animations/controllers/*.json.
    // Curve keys are flat quadruplets: [time, value, inTangent, outTangent].
    [Serializable] private class AnimCurve
    {
        public int type;            // 4=Transform, 1=GameObject, 23/137=renderer,
                                    // 95=Animator(muscle idx), 114=MonoBehaviour
        public int attr_index;      // Transform attr (1 pos, 2 rot, 3 scale, 4 euler) or muscle idx
        public string attr_name;    // resolved property name (m_IsActive, _TintColor.r, mouthSprite, ...)
        public string script_class; // type-114 only: originating MonoScript (from IL2CPP metadata)
        public long attr_crc;
        public long path_hash;      // CRC32 of the binding path (0 = root)
        public string path;         // resolved path relative to the Animator
        public string[] paths;      // all candidates
        public int component;       // which curve within the binding (x/y/z/w)
        public float[] keys;
    }

    [Serializable] private class ClipData
    {
        public int path_id;
        public string file;
        public string name;
        public float sample_rate;
        public float start_time;
        public float stop_time;
        public bool loop;
        public bool mirror;
        public float cycle_offset;
        public int curve_count;
        public AnimCurve[] curves;
    }

    [Serializable] private class CParam
    {
        public string name;
        public string type;         // Float | Trigger | Int | Bool
        public int index;
        public float default_float;
        public int default_int;
        public bool default_bool;
    }

    [Serializable] private class CLayer
    {
        public string name;
        public int state_machine;
        public float weight;
        public int blend;
        public bool ik;
        public bool synced;
    }

    [Serializable] private class ClipRef
    {
        public int index;
        public long path_id;
        public string file;
        public string name;
    }

    [Serializable] private class CondData
    {
        public int mode;            // 1 If, 2 IfNot, 3 Greater, 4 Less, 6 Equals, 7 NotEqual
        public string param;
        public float threshold;
    }

    [Serializable] private class TransitionData
    {
        public int to;
        public bool has_exit_time;
        public float exit_time;
        public float duration;
        public float offset;
        public bool fixed_duration;
        public int interruption;
        public bool ordered;
        public bool can_self;
        public CondData[] conditions;
    }

    [Serializable] private class BNode
    {
        public int blend_type;
        public int clip;            // leaf: index into clip_table
        public int[] children;
        public float[] thresholds;
        public float[] positions;   // flat x,y pairs
        public string[] direct_params;
        public bool normalized;
        public float duration;
        public bool mirror;
        public float cycle_offset;
        public string blend_event;
        public string blend_event_y;
    }

    [Serializable] private class BTree { public int root; public BNode[] nodes; }

    [Serializable] private class MotionData
    {
        public string kind;         // none | clip | tree
        public int clip;
        public BTree[] trees;
    }

    [Serializable] private class StateData
    {
        public string name;
        public float speed;
        public bool loop;
        public bool write_default;
        public float cycle_offset;
        public bool mirror;
        public bool ik_on_feet;
        public string tag;
        public string speed_param;
        public MotionData motion;
        public TransitionData[] transitions;
    }

    [Serializable] private class SMData
    {
        public int default_state;
        public StateData[] states;
        public TransitionData[] any_state_transitions;
        public int selector_state_count;
    }

    [Serializable] private class ControllerData
    {
        public string name;
        public CParam[] parameters;
        public CLayer[] layers;
        public ClipRef[] clip_table;
        public SMData[] state_machines;
        public int state_machine_behaviour_count;
    }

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
        string sceneDir = Path.GetDirectoryName(jsonPath);

        string rootName = "RecRoom_" + data.level + (string.IsNullOrEmpty(data.display_name) ? "" : "_" + Sanitize(data.display_name));
        GameObject root = new GameObject(rootName);
        GameObject[] gos = new GameObject[data.objects.Length];
        var scriptSummary = new Dictionary<string, int>();
        var log = new System.Text.StringBuilder();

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

            if (o.rect != null)
            {
                RectTransform rt = go.GetComponent<RectTransform>();
                if (rt == null) rt = go.AddComponent<RectTransform>();
                rt.anchorMin = ToVec2(o.rect.anchor_min, new Vector2(0.5f, 0.5f));
                rt.anchorMax = ToVec2(o.rect.anchor_max, new Vector2(0.5f, 0.5f));
                rt.sizeDelta = ToVec2(o.rect.size_delta, Vector2.zero);
                rt.pivot = ToVec2(o.rect.pivot, new Vector2(0.5f, 0.5f));
                rt.anchoredPosition = ToVec2(o.rect.anchored_position, Vector2.zero);
            }

            if (o.layer >= 0 && o.layer <= 31) go.layer = o.layer;
            if (!string.IsNullOrEmpty(o.tag) && o.tag != "0" && o.tag != "Untagged")
            {
                try { go.tag = o.tag; } catch { /* tag not defined in project */ }
            }

            ApplyComponents(go, o, gos, sceneDir, scriptSummary, log);

            if (!o.active) go.SetActive(false);
        }

        // 4) scene settings (lighting, probes, static flags)
        if (data.settings != null)
        {
            ApplySettings(data.settings, gos, log);
        }

        var names = new List<string>(scriptSummary.Keys);
        names.Sort();
        log.AppendLine("[RecRoom] built " + rootName + " (" + data.objects.Length + " objects)");
        if (!string.IsNullOrEmpty(data.scene_manager)) log.AppendLine("  scene manager: " + data.scene_manager);
        foreach (string n in names)
        {
            log.Append("  script: ").Append(n).Append(" x").AppendLine(scriptSummary[n].ToString());
        }
        Debug.Log(log.ToString());

        Selection.activeGameObject = root;
        return root;
    }

    // -------------------------------------------------------------- components --

    private static void ApplyComponents(GameObject go, ObjData o, GameObject[] gos,
        string sceneDir, Dictionary<string, int> scriptSummary, System.Text.StringBuilder log)
    {
        if (o.meshfilter != null && !string.IsNullOrEmpty(o.meshfilter.mesh))
        {
            Mesh mesh = FindMesh(o.meshfilter.mesh);
            if (mesh != null)
            {
                MeshFilter mf = go.AddComponent<MeshFilter>();
                mf.sharedMesh = mesh;
                TryApplyUV1(mesh);
            }
        }

        if (o.meshrenderer != null && o.meshrenderer.materials != null)
        {
            MeshRenderer mr = go.AddComponent<MeshRenderer>();
            ApplyRendererCommon(mr, o.meshrenderer, gos);
        }

        if (o.skinnedmeshrenderer != null)
        {
            SkinnedMeshRenderer smr = go.AddComponent<SkinnedMeshRenderer>();
            ApplyRendererCommon(smr, o.skinnedmeshrenderer, gos);
            if (!string.IsNullOrEmpty(o.skinnedmeshrenderer.mesh))
            {
                smr.sharedMesh = FindMesh(o.skinnedmeshrenderer.mesh);
            }
            if (o.skinnedmeshrenderer.bones != null)
            {
                var bones = new List<Transform>();
                foreach (int idx in o.skinnedmeshrenderer.bones)
                {
                    if (idx >= 0 && idx < gos.Length) bones.Add(gos[idx].transform);
                }
                smr.bones = bones.ToArray();
            }
            if (o.skinnedmeshrenderer.root_bone >= 0 && o.skinnedmeshrenderer.root_bone < gos.Length)
            {
                smr.rootBone = gos[o.skinnedmeshrenderer.root_bone].transform;
            }
            smr.updateWhenOffscreen = o.skinnedmeshrenderer.update_when_offscreen;
        }

        if (o.boxcollider != null) AddBoxCollider(go, o.boxcollider);
        if (o.spherecollider != null) AddSphereCollider(go, o.spherecollider);
        if (o.capsulecollider != null) AddCapsuleCollider(go, o.capsulecollider);
        if (o.meshcollider != null && !string.IsNullOrEmpty(o.meshcollider.mesh))
        {
            AddMeshCollider(go, o.meshcollider);
        }
        if (o.extra_boxcollider != null)
        {
            foreach (BoxC p in o.extra_boxcollider) AddBoxCollider(go, p);
        }
        if (o.extra_spherecollider != null)
        {
            foreach (SphC p in o.extra_spherecollider) AddSphereCollider(go, p);
        }
        if (o.extra_capsulecollider != null)
        {
            foreach (CapC p in o.extra_capsulecollider) AddCapsuleCollider(go, p);
        }
        if (o.extra_meshcollider != null)
        {
            foreach (MeshC p in o.extra_meshcollider) AddMeshCollider(go, p);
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
            l.color = ToColor(o.light.color, Color.white);
            l.intensity = o.light.intensity;
            if (l.type == LightType.Spot) l.spotAngle = o.light.spot_angle;
            if (l.type != LightType.Directional) l.range = o.light.range;
            l.shadows = o.light.shadows == 0 ? LightShadows.None
                : o.light.shadows == 1 ? LightShadows.Hard : LightShadows.Soft;
            // Bake mode: prefer the baking output flag, else map m_Lightmapping
            // (1=Mixed, 2=Baked, 4=Realtime — same numbers as LightmapBakeType).
            if (o.light.is_baked)
            {
                l.lightmapBakeType = LightmapBakeType.Baked;
            }
            else if (o.light.bake_mode == 1)
            {
                l.lightmapBakeType = LightmapBakeType.Mixed;
            }
            else if (o.light.bake_mode == 2)
            {
                l.lightmapBakeType = LightmapBakeType.Baked;
            }
            else
            {
                l.lightmapBakeType = LightmapBakeType.Realtime;
            }
            l.cullingMask = unchecked((int)o.light.culling_mask); // 4294967295 -> -1
            l.bounceIntensity = o.light.bounce_intensity;
            if (o.light.area_size != null && o.light.area_size.Length >= 2)
            {
                l.areaSize = new Vector2(o.light.area_size[0], o.light.area_size[1]);
            }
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

        if (o.audiosource != null) AddAudioSource(go, o.audiosource);
        if (o.extra_audiosource != null)
        {
            foreach (AudioD p in o.extra_audiosource) AddAudioSource(go, p);
        }

        if (o.audiolowpassfilter != null)
        {
            AudioLowPassFilter f = go.AddComponent<AudioLowPassFilter>();
            f.cutoffFrequency = o.audiolowpassfilter.cutoff_frequency;
            f.resonanceQ = o.audiolowpassfilter.resonance_q;
        }

        if (o.camera != null)
        {
            Camera cam = go.AddComponent<Camera>();
            cam.fieldOfView = o.camera.fov > 0 ? o.camera.fov : 60f;
            cam.enabled = false; // never hijack the VRChat view
        }

        if (o.lodgroup != null)
        {
            LODGroup lg = go.AddComponent<LODGroup>();
            if (o.lodgroup.lods != null && o.lodgroup.lods.Length > 0)
            {
                var lods = new LOD[o.lodgroup.lods.Length];
                for (int i = 0; i < o.lodgroup.lods.Length; i++)
                {
                    LodEntry e = o.lodgroup.lods[i];
                    var rends = new List<Renderer>();
                    if (e.renderers != null)
                    {
                        foreach (int idx in e.renderers)
                        {
                            if (idx >= 0 && idx < gos.Length)
                            {
                                Renderer r = gos[idx].GetComponent<Renderer>();
                                if (r != null) rends.Add(r);
                            }
                        }
                    }
                    lods[i] = new LOD(Mathf.Max(0.0001f, e.screen_height), rends.ToArray());
                }
                lg.SetLODs(lods);
            }
            lg.fadeMode = (LODFadeMode)o.lodgroup.fade_mode;
            lg.animateCrossFading = o.lodgroup.animate_cross_fading;
        }

        if (o.animator != null)
        {
            Animator an = go.AddComponent<Animator>();
            if (!string.IsNullOrEmpty(o.animator.controller))
            {
                RuntimeAnimatorController ctrl = FindAsset<RuntimeAnimatorController>(o.animator.controller, "t:AnimatorController");
                if (ctrl != null) an.runtimeAnimatorController = ctrl;
                else log.Append("  ! animator controller missing: ").AppendLine(o.animator.controller);
            }
            an.applyRootMotion = o.animator.apply_root_motion;
            an.cullingMode = (AnimatorCullingMode)o.animator.culling_mode;
            an.updateMode = (AnimatorUpdateMode)o.animator.update_mode;
        }

        if (o.reflectionprobe != null)
        {
            ReflectionProbe rp = go.AddComponent<ReflectionProbe>();
            rp.mode = (ReflectionProbeMode)o.reflectionprobe.mode;
            rp.resolution = o.reflectionprobe.resolution;
            rp.boxSize = ToVec3(o.reflectionprobe.box_size, new Vector3(10, 10, 10));
            rp.boxOffset = ToVec3(o.reflectionprobe.box_offset, Vector3.zero);
            rp.clearFlags = (ReflectionProbeClearFlags)o.reflectionprobe.clear_flags;
            rp.backgroundColor = ToColor(o.reflectionprobe.background_color, new Color(0.19f, 0.3f, 0.47f, 0f));
            rp.intensity = o.reflectionprobe.intensity;
            rp.blendDistance = o.reflectionprobe.blend_distance;
            rp.hdr = o.reflectionprobe.hdr;
            rp.boxProjection = o.reflectionprobe.box_projection;
            rp.renderDynamicObjects = o.reflectionprobe.render_dynamic_objects;
            rp.useOcclusionCulling = o.reflectionprobe.use_occlusion_culling;
            rp.importance = o.reflectionprobe.importance;
            if (!string.IsNullOrEmpty(o.reflectionprobe.baked_texture))
            {
                Texture baked = FindTexture(o.reflectionprobe.baked_texture);
                if (baked != null) rp.bakedTexture = baked;
            }
        }

        if (o.windzone != null)
        {
            WindZone wz = go.AddComponent<WindZone>();
            wz.mode = (WindZoneMode)o.windzone.mode;
            if (wz.mode == WindZoneMode.Spherical) wz.radius = o.windzone.radius;
            wz.windMain = o.windzone.wind_main;
            wz.windTurbulence = o.windzone.wind_turbulence;
            wz.windPulseMagnitude = o.windzone.wind_pulse_magnitude;
            wz.windPulseFrequency = o.windzone.wind_pulse_frequency;
        }

        if (o.particlesystem != null)
        {
            ParticleSystem ps = go.AddComponent<ParticleSystem>();
            PsF p = o.particlesystem;
            var main = ps.main;
            main.duration = Mathf.Max(0.1f, p.length);
            main.loop = p.looping;
            main.prewarm = p.prewarm;
            main.playOnAwake = p.play_on_awake;
            main.simulationSpeed = p.simulation_speed;
            main.stopAction = (ParticleSystemStopAction)p.stop_action;
            main.simulationSpace = p.move_with_transform == 1
                ? ParticleSystemSimulationSpace.Local : ParticleSystemSimulationSpace.World;
            main.scalingMode = (ParticleSystemScalingMode)p.scaling_mode;
            main.startDelay = new ParticleSystem.MinMaxCurve(p.start_delay);
            main.startLifetime = new ParticleSystem.MinMaxCurve(p.start_lifetime);
            main.startSpeed = new ParticleSystem.MinMaxCurve(p.start_speed);
            main.startSize = new ParticleSystem.MinMaxCurve(p.start_size);
            main.startColor = new ParticleSystem.MinMaxGradient(
                ToColor(p.start_color_min, Color.white), ToColor(p.start_color_max, Color.white));
            main.gravityModifier = p.gravity_modifier;
            main.maxParticles = p.max_particles;

            var em = ps.emission;
            em.enabled = p.emission_enabled;
            em.rateOverTime = new ParticleSystem.MinMaxCurve(p.emission_rate);

            var sh = ps.shape;
            sh.enabled = p.shape_enabled;
            sh.shapeType = (ParticleSystemShapeType)p.shape_type;
            sh.angle = p.shape_angle;
            sh.radius = p.shape_radius;

            if (o.particlesystemrenderer != null)
            {
                ParticleSystemRenderer psr = go.GetComponent<ParticleSystemRenderer>();
                if (psr == null) psr = go.AddComponent<ParticleSystemRenderer>();
                PSRendererF pr = o.particlesystemrenderer;
                psr.renderMode = (ParticleSystemRenderMode)pr.render_mode;
                psr.sortMode = (ParticleSystemSortMode)pr.sort_mode;
                if (!string.IsNullOrEmpty(pr.mesh))
                {
                    Mesh m = FindMesh(pr.mesh);
                    if (m != null) psr.mesh = m;
                }
                psr.minParticleSize = pr.min_particle_size;
                psr.maxParticleSize = pr.max_particle_size;
                psr.pivot = ToVec3(pr.pivot, Vector3.zero);
                psr.alignment = (ParticleSystemAlignmentMode)pr.alignment;
                psr.sortingFudge = pr.sorting_fudge;
                if (pr.materials != null && pr.materials.Length > 0)
                {
                    Material m = FindMaterial(pr.materials[0]);
                    if (m != null) psr.sharedMaterial = m;
                }
            }
        }
        else if (o.particlesystemrenderer != null)
        {
            go.AddComponent<ParticleSystemRenderer>();
        }

        if (o.trailrenderer != null)
        {
            TrailRenderer tr = go.AddComponent<TrailRenderer>();
            TrailF p = o.trailrenderer;
            tr.time = p.time;
            tr.minVertexDistance = p.min_vertex_distance;
            tr.autodestruct = p.autodestruct;
            tr.alignment = (ParticleSystemAlignmentMode)p.alignment;
            tr.textureMode = (ParticleSystemTextureMode)p.texture_mode;
            if (p.width_curve != null && p.width_curve.Length >= 4)
            {
                int n = p.width_curve.Length / 2;
                var keys = new Keyframe[n];
                for (int i = 0; i < n; i++)
                {
                    keys[i] = new Keyframe(p.width_curve[i * 2], p.width_curve[i * 2 + 1]);
                }
                tr.widthCurve = new AnimationCurve(keys);
            }
            if (p.color_keys != null && p.color_keys.Length >= 4)
            {
                var grad = new Gradient();
                int nck = p.color_keys.Length / 4;
                var ckeys = new GradientColorKey[nck];
                for (int i = 0; i < nck; i++)
                {
                    float pos = nck == 1 ? 0f : (float)i / (nck - 1);
                    ckeys[i] = new GradientColorKey(
                        new Color(p.color_keys[i * 4], p.color_keys[i * 4 + 1], p.color_keys[i * 4 + 2]),
                        pos);
                }
                int nak = p.alpha_keys != null ? p.alpha_keys.Length : 0;
                var akeys = new GradientAlphaKey[Mathf.Max(1, nak)];
                if (nak > 0)
                {
                    for (int i = 0; i < nak; i++)
                    {
                        float pos = nak == 1 ? 0f : (float)i / (nak - 1);
                        akeys[i] = new GradientAlphaKey(p.alpha_keys[i], pos);
                    }
                }
                else
                {
                    akeys[0] = new GradientAlphaKey(1f, 0f);
                }
                grad.SetKeys(ckeys, akeys);
                tr.colorGradient = grad;
            }
        }

        if (o.cloth != null)
        {
            Cloth cl = go.AddComponent<Cloth>();
            cl.stretchingStiffness = o.cloth.stretching_stiffness;
            cl.bendingStiffness = o.cloth.bending_stiffness;
            cl.useGravity = o.cloth.use_gravity;
            cl.damping = o.cloth.damping;
            cl.externalAcceleration = ToVec3(o.cloth.external_acceleration, Vector3.zero);
            cl.randomAcceleration = ToVec3(o.cloth.random_acceleration, Vector3.zero);
            cl.worldVelocityScale = o.cloth.world_velocity_scale;
            cl.worldAccelerationScale = o.cloth.world_acceleration_scale;
            cl.friction = o.cloth.friction;
            // solverFrequency/continuous collision + per-vertex coefficients are
            // left at defaults; Unity re-derives coefficients from the mesh.
        }

        if (o.terrain != null)
        {
            Terrain t = go.AddComponent<Terrain>();
            TerrainPayload tp = LoadTerrainPayload(o.terrain.terrain_data, sceneDir);
            if (tp != null)
            {
                t.terrainData = CreateTerrainData(tp, log);
            }
            else
            {
                log.Append("  ! terrain data missing: ").AppendLine(o.terrain.terrain_data);
            }
            t.treeDistance = o.terrain.tree_distance;
            t.treeBillboardDistance = o.terrain.tree_billboard_distance;
            t.detailObjectDistance = o.terrain.detail_object_distance;
            t.detailObjectDensity = o.terrain.detail_object_density;
            t.heightmapPixelError = o.terrain.heightmap_pixel_error;
            t.splatMapDistance = o.terrain.splat_map_distance;
            t.drawHeightmap = o.terrain.draw_heightmap;
            t.drawTreesAndFoliage = o.terrain.draw_trees_and_foliage;
            t.reflectionProbeUsage = (ReflectionProbeUsage)o.terrain.reflection_probe_usage;
            t.heightmapMaximumLOD = o.terrain.heightmap_maximum_lod;
            t.lightmapIndex = o.terrain.lightmap_index;
            if (o.terrain.lightmap_index != 65535 && o.terrain.lightmap_index >= 0)
            {
                // Terrain lightmap scale/offset defaults (1,1,0,0) are fine.
            }
        }

        if (o.terraincollider != null && !string.IsNullOrEmpty(o.terraincollider.terrain_data))
        {
            // TerrainCollider shares the Terrain's TerrainData on the same GO.
            Terrain t = go.GetComponent<Terrain>();
            if (t != null && t.terrainData != null)
            {
                TerrainCollider tc = go.GetComponent<TerrainCollider>();
                if (tc == null) tc = go.AddComponent<TerrainCollider>();
                tc.terrainData = t.terrainData;
            }
        }

        if (o.configurablejoint != null)
        {
            ConfigurableJoint j = go.AddComponent<ConfigurableJoint>();
            JointF p = o.configurablejoint;
            if (p.connected_body >= 0 && p.connected_body < gos.Length)
            {
                j.connectedBody = gos[p.connected_body].GetComponent<Rigidbody>();
            }
            j.anchor = ToVec3(p.anchor, Vector3.zero);
            j.axis = ToVec3(p.axis, Vector3.right);
            j.secondaryAxis = ToVec3(p.secondary_axis, Vector3.up);
            j.autoConfigureConnectedAnchor = p.auto_configure_connected_anchor;
            j.connectedAnchor = ToVec3(p.connected_anchor, Vector3.zero);
            j.xMotion = (ConfigurableJointMotion)p.x_motion;
            j.yMotion = (ConfigurableJointMotion)p.y_motion;
            j.zMotion = (ConfigurableJointMotion)p.z_motion;
            j.angularXMotion = (ConfigurableJointAngularMotion)p.angular_x_motion;
            j.angularYMotion = (ConfigurableJointAngularMotion)p.angular_y_motion;
            j.angularZMotion = (ConfigurableJointAngularMotion)p.angular_z_motion;
            j.linearLimit = new SoftJointLimit { limit = p.linear_limit };
            j.lowAngularXLimit = new SoftJointLimit { limit = p.low_angular_x_limit };
            j.highAngularXLimit = new SoftJointLimit { limit = p.high_angular_x_limit };
            j.angularYLimit = new SoftJointLimit { limit = p.angular_y_limit };
            j.angularZLimit = new SoftJointLimit { limit = p.angular_z_limit };
            j.xDrive = new JointDrive { positionSpring = p.x_drive_spring, positionDamper = p.x_drive_damper, maximumForce = float.MaxValue };
            j.yDrive = new JointDrive { positionSpring = p.y_drive_spring, positionDamper = p.y_drive_damper, maximumForce = float.MaxValue };
            j.zDrive = new JointDrive { positionSpring = p.z_drive_spring, positionDamper = p.z_drive_damper, maximumForce = float.MaxValue };
            j.projectionMode = (JointProjectionMode)p.projection_mode;
            j.projectionDistance = p.projection_distance;
            j.projectionAngle = p.projection_angle;
            j.configuredInWorldSpace = p.configured_in_world_space;
            j.swapBodies = p.swap_bodies;
            j.enableCollision = p.enable_collision;
            j.breakForce = p.break_force;
            j.breakTorque = p.break_torque;
            j.massScale = p.mass_scale;
            j.connectedMassScale = p.connected_mass_scale;
        }

        if (o.navmeshobstacle != null)
        {
            NavMeshObstacle obs = go.AddComponent<NavMeshObstacle>();
            NavObsF p = o.navmeshobstacle;
            obs.shape = (NavMeshObstacleShape)p.shape;
            obs.extents = ToVec3(p.extents, new Vector3(0.5f, 0.5f, 0.5f));
            obs.center = ToVec3(p.center, Vector3.zero);
            obs.carve = p.carve;
            obs.carveOnlyStationary = p.carve_only_stationary;
        }

        if (o.occlusionarea != null)
        {
            OcclusionArea oa = go.AddComponent<OcclusionArea>();
            oa.center = ToVec3(o.occlusionarea.center, Vector3.zero);
            oa.size = ToVec3(o.occlusionarea.size, Vector3.one);
            oa.isViewVolume = o.occlusionarea.is_view_volume;
        }

        if (o.canvas != null)
        {
            Canvas c = go.GetComponent<Canvas>();
            if (c == null) c = go.AddComponent<Canvas>();
            c.renderMode = (RenderMode)o.canvas.render_mode;
            c.planeDistance = o.canvas.plane_distance;
            c.sortingOrder = o.canvas.sorting_order;
            c.sortingLayerID = o.canvas.sorting_layer_id;
            c.pixelPerfect = o.canvas.pixel_perfect;
            c.targetDisplay = o.canvas.target_display;
        }

        if (o.canvasrenderer != null)
        {
            if (go.GetComponent<CanvasRenderer>() == null) go.AddComponent<CanvasRenderer>();
        }

        if (o.lightprobegroup != null)
        {
            if (go.GetComponent<LightProbeGroup>() == null) go.AddComponent<LightProbeGroup>();
        }

        // uGUI (Image/Text/Button/...) — rebuilt from the source-derived
        // field layouts the exporter parsed out of the stripped MonoBehaviours.
        ApplyUi(go, o, gos, scriptSummary, log);

        if (o.scripts != null)
        {
            foreach (string s in o.scripts)
            {
                if (string.IsNullOrEmpty(s)) continue;
                // rebuilt by ApplyUi above (counted there); EventSystem* and
                // StandaloneInputModule stay log-only — VRChat owns input.
                if (s.StartsWith("UnityEngine.UI.")) continue;
                if (s == "Camera" || s == "AudioListener") continue;
                scriptSummary[s] = scriptSummary.ContainsKey(s) ? scriptSummary[s] + 1 : 1;
            }
        }
        if (o.extra != null && o.extra.Length > 0)
        {
            foreach (ExtraF e in o.extra)
            {
                log.Append("  ! ignored duplicate component of unhandled type: ").AppendLine(e.type);
            }
        }
    }

    // ------------------------------------------------------------------ uGUI --

    private static readonly Dictionary<string, Sprite> uiSpriteCache = new Dictionary<string, Sprite>();

    private static Color UiColor(float[] a, Color def)
    {
        if (a == null || a.Length < 4) return def;
        return new Color(a[0], a[1], a[2], a[3]);
    }

    private static Vector2 UiVec2(float[] a, Vector2 def)
    {
        if (a == null || a.Length < 2) return def;
        return new Vector2(a[0], a[1]);
    }

    private static Rect UiRect4(float[] a, Rect def)
    {
        if (a == null || a.Length < 4) return def;
        return new Rect(a[0], a[1], a[2], a[3]);
    }

    private static RectTransform UiTarget(GameObject[] gos, int idx)
    {
        if (idx < 0 || idx >= gos.Length || gos[idx] == null) return null;
        return gos[idx].transform as RectTransform;
    }

    /// <summary>Rebuild a Sprite (texture + atlas rect/pivot/ppu/border) once
    /// per unique signature; sprites are created on demand and cached.</summary>
    private static Sprite UiSprite(SprC s)
    {
        if (s == null || string.IsNullOrEmpty(s.texture)) return null;
        string key = s.texture + "#" + (s.rect != null && s.rect.Length == 4
            ? s.rect[0] + "," + s.rect[1] + "," + s.rect[2] + "," + s.rect[3] : "")
            + "#" + s.ppu;
        Sprite sp;
        if (uiSpriteCache.TryGetValue(key, out sp)) return sp;
        Texture2D tex = FindTexture(s.texture);
        if (tex == null)
        {
            Debug.LogWarning("[RecRoom] UI sprite texture not imported: " + s.texture);
            return null;
        }
        Rect rect = UiRect4(s.rect, new Rect(0, 0, tex.width, tex.height));
        Vector2 pivot = UiVec2(s.pivot, new Vector2(0.5f, 0.5f));
        Vector4 border = Vector4.zero;
        if (s.border != null && s.border.Length == 4)
            border = new Vector4(s.border[0], s.border[1], s.border[2], s.border[3]);
        sp = Sprite.Create(tex, rect, pivot, s.ppu <= 0 ? 100f : s.ppu, 0,
                           SpriteMeshType.FullRect, border);
        sp.name = s.texture + "_ui";
        uiSpriteCache[key] = sp;
        return sp;
    }

    private static void UiEvent(UeC ev, string where, GameObject[] gos,
        Dictionary<string, int> scriptSummary, System.Text.StringBuilder log)
    {
        if (ev == null || ev.calls == null) return;
        foreach (CallC c in ev.calls)
        {
            if (c == null || string.IsNullOrEmpty(c.method)) continue;
            string tgt = (c.target >= 0 && c.target < gos.Length && gos[c.target] != null)
                ? gos[c.target].name : "?";
            log.Append("  uGUI event: ").Append(where).Append(" -> ")
                .Append(tgt).Append(".").Append(c.method)
                .AppendLine(" (not rebound — port via Udon)");
            scriptSummary["uGUI listeners (port via Udon)"] =
                scriptSummary.ContainsKey("uGUI listeners (port via Udon)")
                    ? scriptSummary["uGUI listeners (port via Udon)"] + 1 : 1;
        }
    }

    private static void ApplyGraphic(Graphic g, UiC u, GameObject[] gos,
        Dictionary<string, int> scriptSummary, System.Text.StringBuilder log)
    {
        if (!string.IsNullOrEmpty(u.material))
        {
            Material mat = FindAsset<Material>(u.material, "t:Material");
            if (mat != null) g.material = mat;
            else log.Append("  uGUI material not imported: ").AppendLine(u.material);
        }
        g.color = UiColor(u.color, Color.white);
        g.raycastTarget = u.raycast_target;
        UiEvent(u.on_cull, g.GetType().Name + " onCullStateChanged", gos, scriptSummary, log);
    }

    private static void ApplySelectable(Selectable s, UiC u, GameObject[] gos)
    {
        s.interactable = u.interactable;
        s.transition = (Selectable.Transition)u.transition;
        if (u.colors != null && u.colors.Length >= 18)
        {
            ColorBlock cb = s.colors;
            cb.normalColor = new Color(u.colors[0], u.colors[1], u.colors[2], u.colors[3]);
            cb.highlightedColor = new Color(u.colors[4], u.colors[5], u.colors[6], u.colors[7]);
            cb.pressedColor = new Color(u.colors[8], u.colors[9], u.colors[10], u.colors[11]);
            cb.disabledColor = new Color(u.colors[12], u.colors[13], u.colors[14], u.colors[15]);
            cb.colorMultiplier = u.colors[16];
            cb.fadeDuration = u.colors[17];
            s.colors = cb;
        }
        if (u.sprite_state != null && u.sprite_state.Length >= 3)
        {
            SpriteState ss = s.spriteState;
            ss.highlightedSprite = UiSprite(u.sprite_state[0]);
            ss.pressedSprite = UiSprite(u.sprite_state[1]);
            ss.disabledSprite = UiSprite(u.sprite_state[2]);
            s.spriteState = ss;
        }
        if (u.navigation != null)
        {
            Navigation nav = s.navigation;
            nav.mode = (Navigation.Mode)u.navigation.mode;
            int[] sel = u.navigation.select;
            if (sel != null && sel.Length >= 4)
            {
                nav.selectOnUp = UiTarget(gos, sel[0]);
                nav.selectOnDown = UiTarget(gos, sel[1]);
                nav.selectOnLeft = UiTarget(gos, sel[2]);
                nav.selectOnRight = UiTarget(gos, sel[3]);
            }
            s.navigation = nav;
        }
        if (u.target_graphic >= 0 && u.target_graphic < gos.Length && gos[u.target_graphic] != null)
        {
            Graphic tg = gos[u.target_graphic].GetComponent<Graphic>();
            if (tg != null) s.targetGraphic = tg;
        }
    }

    private static void ApplyLayoutGroup(LayoutGroup g, UiC u)
    {
        if (u.padding != null && u.padding.Length >= 4)
            g.padding = new RectOffset(u.padding[0], u.padding[1], u.padding[2], u.padding[3]);
        g.childAlignment = (TextAnchor)u.child_alignment;
    }

    private static void ApplyUi(GameObject go, ObjData o, GameObject[] gos,
        Dictionary<string, int> scriptSummary, System.Text.StringBuilder log)
    {
        if (o.ui == null) return;
        foreach (UiC u in o.ui)
        {
            if (u == null || string.IsNullOrEmpty(u.type)) continue;
            string skey = "UnityEngine.UI." + u.type;
            scriptSummary[skey] = scriptSummary.ContainsKey(skey) ? scriptSummary[skey] + 1 : 1;
            switch (u.type)
            {
                case "Image":
                {
                    Image c = go.GetComponent<Image>();
                    if (c == null) c = go.AddComponent<Image>();
                    ApplyGraphic(c, u, gos, scriptSummary, log);
                    Sprite sp = UiSprite(u.sprite);
                    if (sp != null) c.sprite = sp;
                    c.type = (Image.Type)u.image_type;
                    c.preserveAspect = u.preserve_aspect;
                    c.fillCenter = u.fill_center;
                    c.fillMethod = (Image.FillMethod)u.fill_method;
                    c.fillAmount = u.fill_amount;
                    c.fillClockwise = u.fill_clockwise;
                    c.fillOrigin = u.fill_origin;
                    break;
                }
                case "Text":
                {
                    Text c = go.GetComponent<Text>();
                    if (c == null) c = go.AddComponent<Text>();
                    ApplyGraphic(c, u, gos, scriptSummary, log);
                    c.text = u.text ?? "";
                    c.fontSize = u.font_size;
                    c.fontStyle = (FontStyle)u.font_style;
                    c.alignment = (TextAnchor)u.alignment;
                    c.richText = u.rich_text;
                    c.horizontalOverflow = (HorizontalWrapMode)u.horizontal_overflow;
                    c.verticalOverflow = (VerticalWrapMode)u.vertical_overflow;
                    c.lineSpacing = u.line_spacing;
                    c.alignByGeometry = u.align_by_geometry;
                    c.resizeTextForBestFit = u.best_fit;
                    c.resizeTextMinSize = u.min_size;
                    c.resizeTextMaxSize = u.max_size;
                    if (!string.IsNullOrEmpty(u.font))
                    {
                        Font f = FindAsset<Font>(u.font, "t:Font");
                        if (f != null) c.font = f;
                        else log.Append("  uGUI font not imported: ").AppendLine(u.font);
                    }
                    if (c.font == null)
                        c.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
                    break;
                }
                case "RawImage":
                {
                    RawImage c = go.GetComponent<RawImage>();
                    if (c == null) c = go.AddComponent<RawImage>();
                    ApplyGraphic(c, u, gos, scriptSummary, log);
                    if (!string.IsNullOrEmpty(u.texture))
                    {
                        Texture2D t = FindTexture(u.texture);
                        if (t != null) c.texture = t;
                        else log.Append("  uGUI raw texture not imported: ").AppendLine(u.texture);
                    }
                    c.uvRect = UiRect4(u.uv_rect, new Rect(0, 0, 1, 1));
                    break;
                }
                case "Button":
                {
                    Button c = go.GetComponent<Button>();
                    if (c == null) c = go.AddComponent<Button>();
                    ApplySelectable(c, u, gos);
                    UiEvent(u.on_click, "Button " + go.name + ".onClick", gos, scriptSummary, log);
                    break;
                }
                case "Slider":
                {
                    Slider c = go.GetComponent<Slider>();
                    if (c == null) c = go.AddComponent<Slider>();
                    ApplySelectable(c, u, gos);
                    c.fillRect = UiTarget(gos, u.fill_rect);
                    c.handleRect = UiTarget(gos, u.handle_rect);
                    c.direction = (Slider.Direction)u.direction;
                    c.minValue = u.min_value;
                    c.maxValue = u.max_value;
                    c.wholeNumbers = u.whole_numbers;
                    c.value = u.value;
                    UiEvent(u.on_value_changed, "Slider " + go.name + ".onValueChanged",
                            gos, scriptSummary, log);
                    break;
                }
                case "InputField":
                {
                    InputField c = go.GetComponent<InputField>();
                    if (c == null) c = go.AddComponent<InputField>();
                    ApplySelectable(c, u, gos);
                    if (u.text_component >= 0 && u.text_component < gos.Length && gos[u.text_component] != null)
                    {
                        Text t = gos[u.text_component].GetComponent<Text>();
                        if (t != null) c.textComponent = t;
                    }
                    if (u.placeholder >= 0 && u.placeholder < gos.Length && gos[u.placeholder] != null)
                    {
                        Graphic pg = gos[u.placeholder].GetComponent<Graphic>();
                        if (pg != null) c.placeholder = pg;
                    }
                    c.contentType = (InputField.ContentType)u.content_type;
                    c.inputType = (InputField.InputType)u.input_type;
                    c.asteriskChar = (char)u.asterisk_char;
                    c.keyboardType = (TouchScreenKeyboardType)u.keyboard_type;
                    c.lineType = (InputField.LineType)u.line_type;
                    c.hideMobileInput = u.hide_mobile_input;
                    c.characterValidation = (InputField.CharacterValidation)u.character_validation;
                    c.characterLimit = u.character_limit;
                    c.text = u.text ?? "";
                    c.caretColor = UiColor(u.caret_color, Color.black);
                    c.customCaretColor = u.custom_caret_color;
                    c.selectionColor = UiColor(u.selection_color, Color.clear);
                    c.caretBlinkRate = u.caret_blink_rate;
                    c.caretWidth = u.caret_width;
                    c.readOnly = u.read_only;
                    UiEvent(u.on_end_edit, "InputField " + go.name + ".onEndEdit",
                            gos, scriptSummary, log);
                    UiEvent(u.on_value_changed, "InputField " + go.name + ".onValueChanged",
                            gos, scriptSummary, log);
                    break;
                }
                case "Outline":
                {
                    Outline c = go.GetComponent<Outline>();
                    if (c == null) c = go.AddComponent<Outline>();
                    c.effectColor = UiColor(u.effect_color, new Color(0, 0, 0, 0.5f));
                    c.effectDistance = UiVec2(u.effect_distance, new Vector2(1, -1));
                    c.useGraphicAlpha = u.use_graphic_alpha;
                    break;
                }
                case "Shadow":
                {
                    Shadow c = go.GetComponent<Shadow>();
                    if (c == null) c = go.AddComponent<Shadow>();
                    c.effectColor = UiColor(u.effect_color, new Color(0, 0, 0, 0.5f));
                    c.effectDistance = UiVec2(u.effect_distance, new Vector2(1, -1));
                    c.useGraphicAlpha = u.use_graphic_alpha;
                    break;
                }
                case "Mask":
                {
                    Mask c = go.GetComponent<Mask>();
                    if (c == null) c = go.AddComponent<Mask>();
                    c.showMaskGraphic = u.show_mask_graphic;
                    break;
                }
                case "CanvasScaler":
                {
                    CanvasScaler c = go.GetComponent<CanvasScaler>();
                    if (c == null) c = go.AddComponent<CanvasScaler>();
                    c.uiScaleMode = (CanvasScaler.ScaleMode)u.scale_mode;
                    c.referencePixelsPerUnit = u.reference_pixels_per_unit;
                    c.scaleFactor = u.scale_factor;
                    c.referenceResolution = UiVec2(u.reference_resolution, new Vector2(800, 600));
                    c.screenMatchMode = (CanvasScaler.ScreenMatchMode)u.screen_match_mode;
                    c.matchWidthOrHeight = u.match_width_or_height;
                    c.physicalUnit = (CanvasScaler.Unit)u.physical_unit;
                    c.fallbackScreenDPI = u.fallback_screen_dpi;
                    c.defaultSpriteDPI = u.default_sprite_dpi;
                    c.dynamicPixelsPerUnit = u.dynamic_pixels_per_unit;
                    break;
                }
                case "GraphicRaycaster":
                {
                    GraphicRaycaster c = go.GetComponent<GraphicRaycaster>();
                    if (c == null) c = go.AddComponent<GraphicRaycaster>();
                    c.ignoreReversedGraphics = u.ignore_reversed_graphics;
                    c.blockingObjects = (GraphicRaycaster.BlockingObjects)u.blocking_objects;
                    c.blockingMask = u.blocking_mask;
                    break;
                }
                case "LayoutElement":
                {
                    LayoutElement c = go.GetComponent<LayoutElement>();
                    if (c == null) c = go.AddComponent<LayoutElement>();
                    c.ignoreLayout = u.ignore_layout;
                    c.minWidth = u.min_width;
                    c.minHeight = u.min_height;
                    c.preferredWidth = u.preferred_width;
                    c.preferredHeight = u.preferred_height;
                    c.flexibleWidth = u.flexible_width;
                    c.flexibleHeight = u.flexible_height;
                    c.layoutPriority = u.layout_priority;
                    break;
                }
                case "HorizontalLayoutGroup":
                {
                    HorizontalLayoutGroup c = go.GetComponent<HorizontalLayoutGroup>();
                    if (c == null) c = go.AddComponent<HorizontalLayoutGroup>();
                    ApplyLayoutGroup(c, u);
                    c.spacing = u.spacing;
                    c.childForceExpandWidth = u.child_force_expand_width;
                    c.childForceExpandHeight = u.child_force_expand_height;
                    c.childControlWidth = u.child_control_width;
                    c.childControlHeight = u.child_control_height;
                    break;
                }
                case "VerticalLayoutGroup":
                {
                    VerticalLayoutGroup c = go.GetComponent<VerticalLayoutGroup>();
                    if (c == null) c = go.AddComponent<VerticalLayoutGroup>();
                    ApplyLayoutGroup(c, u);
                    c.spacing = u.spacing;
                    c.childForceExpandWidth = u.child_force_expand_width;
                    c.childForceExpandHeight = u.child_force_expand_height;
                    c.childControlWidth = u.child_control_width;
                    c.childControlHeight = u.child_control_height;
                    break;
                }
                default:
                    log.Append("  ! uGUI component not imported: ").AppendLine(u.type);
                    break;
            }
        }
    }

    // ------------------------------------------------- helper component adds --

    private static void AddBoxCollider(GameObject go, BoxC p)
    {
        BoxCollider c = go.AddComponent<BoxCollider>();
        c.center = ToVec3(p.center, Vector3.zero);
        c.size = ToVec3(p.size, Vector3.one);
        c.isTrigger = p.is_trigger;
    }

    private static void AddSphereCollider(GameObject go, SphC p)
    {
        SphereCollider c = go.AddComponent<SphereCollider>();
        c.center = ToVec3(p.center, Vector3.zero);
        c.radius = p.radius;
        c.isTrigger = p.is_trigger;
    }

    private static void AddCapsuleCollider(GameObject go, CapC p)
    {
        CapsuleCollider c = go.AddComponent<CapsuleCollider>();
        c.center = ToVec3(p.center, Vector3.zero);
        c.radius = p.radius;
        c.height = p.height;
        c.direction = p.direction;
        c.isTrigger = p.is_trigger;
    }

    private static void AddMeshCollider(GameObject go, MeshC p)
    {
        MeshCollider c = go.AddComponent<MeshCollider>();
        Mesh mesh = FindMesh(p.mesh);
        if (mesh != null) c.sharedMesh = mesh;
        c.convex = p.convex || p.is_trigger;
        c.isTrigger = p.is_trigger;
    }

    private static void AddAudioSource(GameObject go, AudioD p)
    {
        if (string.IsNullOrEmpty(p.clip)) return;
        AudioSource src = go.AddComponent<AudioSource>();
        AudioClip clip = FindAudioClip(p.clip);
        if (clip != null) src.clip = clip;
        src.playOnAwake = p.play_on_awake;
        src.loop = p.loop;
        src.volume = p.volume;
    }

    private static void ApplyRendererCommon(Renderer r, MeshR p, GameObject[] gos)
    {
        if (p.materials != null)
        {
            var mats = new List<Material>();
            foreach (MatEntry entry in p.materials)
            {
                Material m = FindMaterial(entry);
                if (m != null) mats.Add(m);
            }
            if (mats.Count > 0) r.sharedMaterials = mats.ToArray();
            else r.sharedMaterial = DefaultMaterial();
        }
        r.lightmapIndex = p.lightmap_index;
        if (p.lightmap_offset != null && p.lightmap_offset.Length >= 4)
        {
            r.lightmapScaleOffset = new Vector4(
                p.lightmap_offset[0], p.lightmap_offset[1],
                p.lightmap_offset[2], p.lightmap_offset[3]);
        }
        r.reflectionProbeUsage = (ReflectionProbeUsage)p.reflection_probe_usage;
        r.lightProbeUsage = (LightProbeUsage)p.light_probe_usage;
        if (p.probe_anchor >= 0 && p.probe_anchor < gos.Length)
        {
            r.probeAnchor = gos[p.probe_anchor].transform;
        }
    }

    // --------------------------------------------------------------- settings --

    private static void ApplySettings(SceneSettings s, GameObject[] gos, System.Text.StringBuilder log)
    {
        if (s.render != null)
        {
            RenderCfg r = s.render;
            RenderSettings.fog = r.fog;
            RenderSettings.fogColor = ToColor(r.fog_color, Color.white);
            RenderSettings.fogMode = r.fog_mode == 1 ? FogMode.Linear
                : r.fog_mode == 2 ? FogMode.Exponential : FogMode.ExponentialSquared;
            RenderSettings.fogDensity = r.fog_density;
            RenderSettings.fogStartDistance = r.linear_fog_start;
            RenderSettings.fogEndDistance = r.linear_fog_end;

            RenderSettings.ambientMode = r.ambient_mode == 1 ? AmbientMode.Trilight
                : r.ambient_mode == 3 ? (AmbientMode)3 : AmbientMode.Skybox;
            RenderSettings.ambientSkyColor = ToColor(r.ambient_sky_color, Color.white);
            RenderSettings.ambientEquatorColor = ToColor(r.ambient_equator_color, Color.gray);
            RenderSettings.ambientGroundColor = ToColor(r.ambient_ground_color, Color.gray);
            RenderSettings.ambientIntensity = r.ambient_intensity;
            RenderSettings.subtractiveShadowColor = ToColor(r.subtractive_shadow_color, new Color(0.42f, 0.478f, 0.627f));

            RenderSettings.haloStrength = r.halo_strength;
            RenderSettings.flareStrength = r.flare_strength;
            RenderSettings.flareFadeSpeed = r.flare_fade_speed;
            RenderSettings.defaultReflectionMode = (DefaultReflectionMode)r.default_reflection_mode;
            RenderSettings.defaultReflectionResolution = r.default_reflection_resolution;
            RenderSettings.reflectionBounces = r.reflection_bounces;
            RenderSettings.reflectionIntensity = r.reflection_intensity;

            if (r.ambient_probe != null && r.ambient_probe.Length >= 27)
            {
                var sh = new SphericalHarmonicsL2();
                for (int i = 0; i < 27; i++)
                {
                    sh[i / 3, i % 3] = r.ambient_probe[i];
                }
                RenderSettings.ambientProbe = sh;
            }

            if (r.skybox != null)
            {
                Shader shader = null;
                if (!string.IsNullOrEmpty(r.skybox.shader)) shader = Shader.Find(r.skybox.shader);
                if (shader == null) shader = Shader.Find("Skybox/Procedural");
                if (shader != null)
                {
                    Material mat = new Material(shader);
                    mat.name = string.IsNullOrEmpty(r.skybox.material) ? "RecRoom_Skybox" : r.skybox.material;
                    if (r.skybox.floats != null)
                    {
                        foreach (KVFloat f in r.skybox.floats)
                        {
                            if (mat.HasProperty(f.key)) mat.SetFloat(f.key, f.value);
                        }
                    }
                    if (r.skybox.colors != null)
                    {
                        foreach (KVColor c in r.skybox.colors)
                        {
                            if (mat.HasProperty(c.key)) mat.SetColor(c.key, ToColor(c.value, Color.white));
                        }
                    }
                    if (r.skybox.textures != null)
                    {
                        foreach (KVTexture t in r.skybox.textures)
                        {
                            Texture tex = FindTexture(t.texture);
                            if (tex != null && mat.HasProperty(t.key)) mat.SetTexture(t.key, tex);
                        }
                    }
                    RenderSettings.skybox = mat;
                }
            }

            if (!string.IsNullOrEmpty(r.sun))
            {
                log.Append("  sun light (by name): ").AppendLine(r.sun);
            }
        }

        if (s.lightmap != null)
        {
            LightmapCfg lm = s.lightmap;
            LightmapSettings.lightmapsMode = (LightmapsMode)lm.mode;

            if (lm.lightmaps != null && lm.lightmaps.Length > 0)
            {
                var datas = new List<LightmapData>();
                foreach (LightmapEntry e in lm.lightmaps)
                {
                    EnsureLinearImport(e.name);
                    Texture2D tex = FindTexture(e.name);
                    if (tex != null)
                    {
                        datas.Add(new LightmapData { lightmapColor = tex });
                    }
                    else
                    {
                        log.Append("  ! lightmap texture missing: ").AppendLine(e.name);
                    }
                }
                if (datas.Count > 0) LightmapSettings.lightmaps = datas.ToArray();
                log.Append("  applied ").Append(datas.Count).AppendLine(
                    " baked lightmap(s) — meshes keep UV1 via sidecars; no re-bake needed for statics");
            }

            if (lm.gi != null)
            {
                log.Append("  GI config (enter in Lighting window if re-baking): baked=")
                    .Append(lm.gi.enable_baked_lightmaps)
                    .Append(" bounce=").Append(lm.gi.bounce_scale)
                    .Append(" indirect=").Append(lm.gi.indirect_output_scale)
                    .Append(" albedo=").Append(lm.gi.albedo_boost).AppendLine();
            }

            if (lm.probes != null && lm.probes.positions_flat != null && lm.probes.positions_flat.Length >= 3)
            {
                int applied = ApplyProbePositions(lm.probes.positions_flat, gos);
                log.Append("  applied ").Append(applied).Append(" light probe position(s); ")
                    .Append("run Lighting → Generate Lighting once to bake SH ")
                    .Append("(original coefficients exported for reference)").AppendLine();
            }
        }

        if (s.navmesh != null && s.navmesh.has_data)
        {
            log.AppendLine("  note: scene had baked navmesh data — re-bake via Window > AI > Navigation if needed");
        }
        if (s.occlusion != null && !string.IsNullOrEmpty(s.occlusion.note))
        {
            log.Append("  occlusion: ").AppendLine(s.occlusion.note);
        }

        // Static flags heuristic: player builds strip m_StaticEditorFlags, so
        // re-mark what the lightmap data implies (GI/batching/occlusion).
        int marked = 0;
        foreach (GameObject go in gos)
        {
            Renderer r = go.GetComponent<Renderer>();
            if (r == null) continue;
            if (r.lightmapIndex == 65535 || r.lightmapIndex < 0) continue;
            var flags = GameObjectUtility.GetStaticEditorFlags(go);
            flags |= StaticEditorFlags.ContributeGI | StaticEditorFlags.BatchingStatic
                   | StaticEditorFlags.OccluderStatic | StaticEditorFlags.OccludeeStatic
                   | StaticEditorFlags.ReflectionProbeStatic;
            GameObjectUtility.SetStaticEditorFlags(go, flags);
            marked++;
        }
        if (marked > 0) log.Append("  marked ").Append(marked).AppendLine(" lightmapped object(s) static (heuristic)");
    }

    /// <summary>Put probe positions on the scene's first LightProbeGroup.</summary>
    private static int ApplyProbePositions(float[] flat, GameObject[] gos)
    {
        LightProbeGroup group = null;
        foreach (GameObject go in gos)
        {
            group = go.GetComponent<LightProbeGroup>();
            if (group != null) break;
        }
        if (group == null)
        {
            GameObject host = new GameObject("RecRoom_LightProbes");
            group = host.AddComponent<LightProbeGroup>();
        }
        var so = new SerializedObject(group);
        SerializedProperty prop = so.FindProperty("m_Positions");
        if (prop == null || !prop.isArray) return 0;
        int n = flat.Length / 3;
        prop.arraySize = n;
        for (int i = 0; i < n; i++)
        {
            prop.GetArrayElementAtIndex(i).vector3Value =
                new Vector3(flat[i * 3], flat[i * 3 + 1], flat[i * 3 + 2]);
        }
        so.ApplyModifiedPropertiesWithoutUndo();
        return n;
    }

    // ---------------------------------------------------------------- caches --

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

    private static void TryApplyUV1(Mesh mesh)
    {
            if (mesh == null || mesh.name == null || !uv1Applied.Add(mesh.name)) return;
        try
        {
            var existing = new List<Vector2>();
            mesh.GetUVs(1, existing);
            if (existing.Count > 0) return; // already has lightmap UVs
            string assetPath = AssetDatabase.GetAssetPath(mesh);
            if (string.IsNullOrEmpty(assetPath)) return;
            string dir = Path.GetDirectoryName(assetPath);
            string side = Path.Combine(dir ?? "",
                Path.GetFileNameWithoutExtension(assetPath) + ".uv1.json");
            if (!File.Exists(side)) return;
            UV1Payload data = JsonUtility.FromJson<UV1Payload>(File.ReadAllText(side));
            if (data == null || data.uv == null || data.uv.Length < 4) return;
            int n = data.uv.Length / 2;
            var v2 = new Vector2[n];
            for (int i = 0; i < n; i++)
            {
                v2[i] = new Vector2(data.uv[i * 2], data.uv[i * 2 + 1]);
            }
            mesh.uv1 = v2;
            EditorUtility.SetDirty(mesh);
        }
        catch (Exception e)
        {
            Debug.LogWarning("[RecRoom] UV1 sidecar failed for " + mesh.name + ": " + e.Message);
        }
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

    private static Texture2D FindTexture(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        Texture2D tex;
        if (textureCache != null && textureCache.TryGetValue(name, out tex)) return tex;
        return null;
    }

    /// <summary>Lightmaps must import as linear (color_space=1 in the source).</summary>
    private static void EnsureLinearImport(string name)
    {
        if (string.IsNullOrEmpty(name) || !linearTextures.Add(name)) return;
        try
        {
            Texture2D tex = FindTexture(name);
            if (tex == null) return;
            string path = AssetDatabase.GetAssetPath(tex);
            if (string.IsNullOrEmpty(path)) return;
            TextureImporter imp = AssetImporter.GetAtPath(path) as TextureImporter;
            if (imp != null && imp.sRGBTexture)
            {
                imp.sRGBTexture = false;
                imp.SaveAndReimport();
                Debug.Log("[RecRoom] set linear import for lightmap " + name);
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("[RecRoom] lightmap import tweak failed for " + name + ": " + e.Message);
        }
    }

    // -------------------------------------------------------------- animations --

    [MenuItem("RecRoom/Import Animations...")]
    public static void ImportAnimationsMenu()
    {
        string path = EditorUtility.OpenFilePanel(
            "Select any JSON under <export>/animations/clips or .../controllers", "", "json");
        if (string.IsNullOrEmpty(path)) return;
        string dir = Path.GetDirectoryName(path);
        string parent = string.IsNullOrEmpty(dir) ? null : Path.GetDirectoryName(dir);
        string leaf = string.IsNullOrEmpty(dir) ? "" : Path.GetFileName(dir);
        string leaf2 = string.IsNullOrEmpty(parent) ? "" : Path.GetFileName(parent);
        if (!((leaf == "clips" || leaf == "controllers") && leaf2 == "animations"))
        {
            EditorUtility.DisplayDialog("RecRoom",
                "Pick a file inside <export>/animations/clips or <export>/animations/controllers.", "OK");
            return;
        }
        ImportAnimationsFrom(Path.GetDirectoryName(parent));
    }

    /// <summary>
    /// Rebuilds AnimationClip assets and AnimatorController assets from the
    /// exporter's animations/ folder. Curve keys are quadruplets
    /// [time, value, inTangent, outTangent]; binding paths were resolved
    /// against the source scene/prefab hierarchies at export time.
    /// </summary>
    public static void ImportAnimationsFrom(string exportRoot)
    {
        string clipsJsonDir = Path.Combine(exportRoot, "animations", "clips");
        string ctrlsJsonDir = Path.Combine(exportRoot, "animations", "controllers");
        if (!Directory.Exists(clipsJsonDir) || !Directory.Exists(ctrlsJsonDir))
        {
            EditorUtility.DisplayDialog("RecRoom",
                "No animations/ folder under:\n" + exportRoot, "OK");
            return;
        }

        const string clipOut = "Assets/RecRoomRecreation/Animations/Clips";
        const string ctrlOut = "Assets/RecRoomRecreation/Animations/Controllers";
        Directory.CreateDirectory(clipOut);
        Directory.CreateDirectory(ctrlOut);

        var log = new System.Text.StringBuilder();
        var clipByPid = new Dictionary<long, AnimationClip>();
        int nClips = 0, nCtrl = 0;

        foreach (string f in Directory.GetFiles(clipsJsonDir, "*.json"))
        {
            ClipData cd;
            try { cd = JsonUtility.FromJson<ClipData>(File.ReadAllText(f)); }
            catch (Exception e)
            {
                log.Append("  ! bad clip json ").Append(Path.GetFileName(f)).Append(": ")
                   .Append(e.Message).AppendLine();
                continue;
            }
            if (cd == null || string.IsNullOrEmpty(cd.name)) continue;

            AnimationClip clip = BuildClip(cd, log);
            if (clip == null)
            {
                log.Append("  ! no applicable curves in ").Append(cd.name).AppendLine();
                continue;
            }
            string assetPath = clipOut + "/" + Sanitize(cd.name) + "_" + cd.path_id + ".asset";
            AssetDatabase.DeleteAsset(assetPath);
            AssetDatabase.CreateAsset(clip, assetPath);
            clipByPid[cd.path_id] = clip;
            nClips++;
        }

        foreach (string f in Directory.GetFiles(ctrlsJsonDir, "*.json"))
        {
            ControllerData jd;
            try { jd = JsonUtility.FromJson<ControllerData>(File.ReadAllText(f)); }
            catch (Exception e)
            {
                log.Append("  ! bad controller json ").Append(Path.GetFileName(f)).Append(": ")
                   .Append(e.Message).AppendLine();
                continue;
            }
            if (jd == null || string.IsNullOrEmpty(jd.name)) continue;
            if (BuildController(jd, clipByPid, ctrlOut, log)) nCtrl++;
        }

        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();
        Debug.Log("[RecRoom] animations imported: " + nClips + " clips, " + nCtrl
                  + " controllers -> " + clipOut + "\n" + log);
    }

    private static AnimationClip BuildClip(ClipData cd, System.Text.StringBuilder log)
    {
        if (cd.curves == null || cd.curves.Length == 0) return null;

        var clip = new AnimationClip { frameRate = cd.sample_rate > 0f ? cd.sample_rate : 30f };
        int applied = 0, skipped = 0;
        foreach (AnimCurve c in cd.curves)
        {
            EditorCurveBinding b;
            string reason;
            if (!TryCurveBinding(c, out b, out reason))
            {
                skipped++;
                if (skipped <= 3)
                    log.Append("    ").Append(cd.name).Append(": skip ").Append(reason).AppendLine();
                continue;
            }
            int n = c.keys != null ? c.keys.Length / 4 : 0;
            if (n == 0) { skipped++; continue; }
            var keys = new Keyframe[n];
            for (int i = 0; i < n; i++)
                keys[i] = new Keyframe(c.keys[4 * i], c.keys[4 * i + 1],
                                       c.keys[4 * i + 2], c.keys[4 * i + 3]);
            AnimationUtility.SetEditorCurve(clip, b, new AnimationCurve(keys));
            applied++;
        }
        if (applied == 0) return null;

        AnimationClipSettings settings = AnimationUtility.GetAnimationClipSettings(clip);
        settings.loopTime = cd.loop;
        AnimationUtility.SetAnimationClipSettings(clip, settings);
        clip.name = cd.name;
        log.Append("  clip ").Append(cd.name).Append(" (").Append(applied).Append(" curves");
        if (skipped > 0) log.Append(", ").Append(skipped).Append(" skipped");
        log.Append(")").AppendLine();
        return clip;
    }

    private static string CompLetter(int component, string set)
    {
        return component >= 0 && component < set.Length
            ? set[component].ToString()
            : set[0].ToString();
    }

    private static bool TryCurveBinding(AnimCurve c, out EditorCurveBinding b, out string reason)
    {
        b = default(EditorCurveBinding);
        reason = null;
        string p = c.path ?? "";

        switch (c.type)
        {
            case 4: // Transform
                if (c.path == null && c.path_hash != 0)
                {
                    reason = "unresolved path hash " + c.path_hash.ToString("X8");
                    return false;
                }
                switch (c.attr_index)
                {
                    case 1:
                        b = EditorCurveBinding.FloatCurve(p, typeof(Transform),
                            "localPosition." + CompLetter(c.component, "xyz"));
                        return true;
                    case 2:
                        b = EditorCurveBinding.FloatCurve(p, typeof(Transform),
                            "localRotation." + CompLetter(c.component, "xyzw"));
                        return true;
                    case 3:
                        b = EditorCurveBinding.FloatCurve(p, typeof(Transform),
                            "localScale." + CompLetter(c.component, "xyz"));
                        return true;
                    case 4:
                        b = EditorCurveBinding.FloatCurve(p, typeof(Transform),
                            "localEulerAnglesRaw." + CompLetter(c.component, "xyz"));
                        return true;
                    default:
                        reason = "transform attr " + c.attr_index;
                        return false;
                }

            case 1: // GameObject (m_IsActive toggles)
                b = EditorCurveBinding.FloatCurve(p, typeof(GameObject),
                    string.IsNullOrEmpty(c.attr_name) ? "m_IsActive" : c.attr_name);
                return true;

            case 23:   // MeshRenderer material property
            case 137:  // SkinnedMeshRenderer material property
                if (string.IsNullOrEmpty(c.attr_name))
                {
                    reason = "material property crc " + c.attr_crc.ToString("X8");
                    return false;
                }
                b = EditorCurveBinding.FloatCurve(p, typeof(Material), c.attr_name);
                return true;

            case 95: // Animator: numeric attribute = humanoid muscle index
                if (c.attr_index >= 0 && c.attr_index < HumanTrait.MuscleName.Length)
                {
                    b = EditorCurveBinding.FloatCurve(p, typeof(Animator),
                        HumanTrait.MuscleName[c.attr_index]);
                    return true;
                }
                reason = "animator attribute " + c.attr_index;
                return false;

            case 114: // MonoBehaviour script field — no script type to bind to
                reason = "MonoBehaviour script curve"
                       + (string.IsNullOrEmpty(c.attr_name) ? "" : " " + c.attr_name)
                       + (string.IsNullOrEmpty(c.script_class) ? "" : " (" + c.script_class + ")")
                       + " — original scripts absent; see docs/SCRIPT_ABLATION.md";
                return false;

            default:
                reason = "binding type " + c.type;
                return false;
        }
    }

    private static bool BuildController(ControllerData jd, Dictionary<long, AnimationClip> clipByPid,
                                        string ctrlOut, System.Text.StringBuilder log)
    {
        string assetPath = ctrlOut + "/" + Sanitize(jd.name) + ".controller";
        AssetDatabase.DeleteAsset(assetPath);
        AnimatorController ctrl = AnimatorController.CreateAnimatorControllerAtPath(assetPath);
        if (ctrl == null)
        {
            log.Append("  ! failed to create controller ").Append(jd.name).AppendLine();
            return false;
        }
        ctrl.name = jd.name;

        var pnames = new HashSet<string>();
        if (jd.parameters != null)
        {
            foreach (CParam p in jd.parameters)
            {
                if (string.IsNullOrEmpty(p.name)) continue;
                AnimatorControllerParameterType t = AnimatorControllerParameterType.Bool;
                if (p.type == "Float") t = AnimatorControllerParameterType.Float;
                else if (p.type == "Int") t = AnimatorControllerParameterType.Int;
                else if (p.type == "Trigger") t = AnimatorControllerParameterType.Trigger;
                var par = new AnimatorControllerParameter { name = p.name, type = t };
                par.defaultFloat = p.default_float;
                par.defaultInt = p.default_int;
                par.defaultBool = p.default_bool;
                ctrl.AddParameter(par);
                pnames.Add(p.name);
            }
        }

        // Layers -> state machines (JSON index maps layers onto SMs; layers may
        // share an SM, in which case the first one wins and later layers reuse it)
        CLayer[] layers = jd.layers ?? new CLayer[0];
        var smObjects = new List<AnimatorStateMachine>();
        AnimatorControllerLayer[] cls = ctrl.layers;
        for (int li = 0; li < layers.Length; li++)
        {
            CLayer L = layers[li];
            AnimatorControllerLayer cl;
            if (li < cls.Length)
            {
                cl = cls[li];
            }
            else
            {
                ctrl.AddLayer(string.IsNullOrEmpty(L.name) ? "Layer " + li : L.name);
                cls = ctrl.layers;
                cl = cls[cls.Length - 1];
            }
            if (cl.stateMachine == null)
                cl.stateMachine = ctrl.AddStateMachine("State Machine " + li);
            cl.defaultWeight = L.weight;
            cl.blendingMode = (AnimatorLayerBlendingMode)L.blend;
            cl.IKPass = L.ik;
            if (!string.IsNullOrEmpty(L.name)) cl.name = L.name;
            smObjects.Add(cl.stateMachine);
        }
        ctrl.layers = cls;

        var built = new Dictionary<int, AnimatorStateMachine>();
        SMData[] sms = jd.state_machines ?? new SMData[0];
        for (int li = 0; li < layers.Length && li < smObjects.Count; li++)
        {
            int smi = layers[li].state_machine;
            if (smi < 0 || smi >= sms.Length) continue;
            if (!built.ContainsKey(smi))
            {
                built[smi] = smObjects[li];
            }
            else if (built[smi] != smObjects[li])
            {
                AnimatorControllerLayer[] fix = ctrl.layers;
                fix[li].stateMachine = built[smi];
                ctrl.layers = fix;
                smObjects[li] = built[smi];
            }
        }
        if (layers.Length == 0 && sms.Length > 0)
        {
            // no layer metadata — use the default layer for SM 0
            AnimatorControllerLayer[] fix = ctrl.layers;
            if (fix.Length == 0) return false;
            if (fix[0].stateMachine == null) fix[0].stateMachine = ctrl.AddStateMachine("Base Layer");
            ctrl.layers = fix;
            built[0] = fix[0].stateMachine;
        }

        int smBuilt = 0;
        foreach (KeyValuePair<int, AnimatorStateMachine> kv in built)
        {
            if (BuildStateMachine(sms[kv.Key], kv.Value, jd, clipByPid, ctrl, pnames, log))
                smBuilt++;
        }

        AssetDatabase.SaveAssets();
        log.Append("  controller ").Append(jd.name).Append(" (").Append(smBuilt).Append(" state machines)");
        if (jd.state_machine_behaviour_count > 0)
            log.Append(", ").Append(jd.state_machine_behaviour_count).Append(" behaviours not imported");
        if (jd.clip_table != null)
        {
            int missing = 0;
            foreach (ClipRef r in jd.clip_table)
                if (r.path_id != 0 && !clipByPid.ContainsKey(r.path_id)) missing++;
            if (missing > 0) log.Append(", ").Append(missing).Append(" clips missing");
        }
        log.AppendLine();
        return true;
    }

    private static bool BuildStateMachine(SMData smd, AnimatorStateMachine sm, ControllerData jd,
                                          Dictionary<long, AnimationClip> clipByPid,
                                          AnimatorController ctrl, HashSet<string> pnames,
                                          System.Text.StringBuilder log)
    {
        if (smd == null || sm == null) return false;
        var states = new List<AnimatorState>();
        StateData[] stateDefs = smd.states ?? new StateData[0];
        foreach (StateData s in stateDefs)
        {
            AnimatorState st = sm.AddState(string.IsNullOrEmpty(s.name) ? "State" : s.name);
            st.speed = s.speed;
            st.writeDefaultValues = s.write_default;
            st.cycleOffset = s.cycle_offset;
            st.mirror = s.mirror;
            if (!string.IsNullOrEmpty(s.tag))
            {
                try { st.tag = s.tag; } catch (Exception) { /* tag not registered */ }
            }
            st.motion = ResolveMotion(s.motion, jd, clipByPid, ctrl, log, 0);
            states.Add(st);
        }

        for (int i = 0; i < stateDefs.Length && i < states.Count; i++)
        {
            TransitionData[] trs = stateDefs[i].transitions;
            if (trs == null) continue;
            foreach (TransitionData t in trs)
                WireTransition(sm, states[i], t, states, pnames, log);
        }
        if (smd.any_state_transitions != null)
        {
            foreach (TransitionData t in smd.any_state_transitions)
                WireTransition(sm, null, t, states, pnames, log);
        }

        if (smd.default_state >= 0 && smd.default_state < states.Count)
            sm.defaultState = states[smd.default_state];
        return states.Count > 0;
    }

    private static void WireTransition(AnimatorStateMachine sm, AnimatorState from, TransitionData t,
                                       List<AnimatorState> states, HashSet<string> pnames,
                                       System.Text.StringBuilder log)
    {
        if (t == null || t.to < 0 || t.to >= states.Count)
        {
            log.Append("    ! transition to invalid state ").Append(t != null ? t.to : -1).AppendLine();
            return;
        }
        AnimatorStateTransition tr = from == null
            ? sm.AddAnyStateTransition(states[t.to])
            : from.AddTransition(states[t.to]);
        tr.hasExitTime = t.has_exit_time;
        tr.exitTime = t.exit_time;
        tr.duration = t.duration;
        tr.offset = t.offset;
        tr.isFixedDuration = t.fixed_duration;
        tr.interruptionSource = (TransitionInterruptionSource)t.interruption;
        tr.orderedInterruption = t.ordered;
        tr.canTransitionToSelf = t.can_self;
        if (t.conditions == null) return;
        foreach (CondData cd in t.conditions)
        {
            if (cd.mode < 1 || cd.mode > 7 || cd.mode == 5)
            {
                log.Append("    ! unknown condition mode ").Append(cd.mode).AppendLine();
                continue;
            }
            if (string.IsNullOrEmpty(cd.param) || !pnames.Contains(cd.param))
            {
                log.Append("    ! condition on missing parameter '").Append(cd.param).AppendLine("'");
                continue;
            }
            tr.AddCondition((AnimatorConditionMode)cd.mode, cd.threshold, cd.param);
        }
    }

    private static Motion ResolveMotion(MotionData m, ControllerData jd,
                                        Dictionary<long, AnimationClip> clipByPid,
                                        AnimatorController ctrl, System.Text.StringBuilder log,
                                        int depth)
    {
        if (m == null || string.IsNullOrEmpty(m.kind) || m.kind == "none") return null;
        if (m.kind == "clip")
            return LoadClipByIndex(m.clip, jd, clipByPid, log);
        if (m.kind == "tree" && m.trees != null && m.trees.Length > 0)
        {
            BTree t = m.trees[0];
            if (t.nodes == null || t.nodes.Length == 0) return null;
            int root = t.root >= 0 && t.root < t.nodes.Length ? t.root : 0;
            return BuildTreeNode(t, root, jd, clipByPid, ctrl, log, depth);
        }
        return null;
    }

    private static Motion BuildTreeNode(BTree t, int idx, ControllerData jd,
                                        Dictionary<long, AnimationClip> clipByPid,
                                        AnimatorController ctrl, System.Text.StringBuilder log,
                                        int depth)
    {
        if (depth > 32 || t.nodes == null || idx < 0 || idx >= t.nodes.Length) return null;
        BNode n = t.nodes[idx];
        if (n.children == null || n.children.Length == 0)
            return LoadClipByIndex(n.clip, jd, clipByPid, log);

        var bt = new BlendTree
        {
            blendType = (BlendTreeType)n.blend_type,
            useAutomaticThresholds = false,
            normalizedBlendValues = n.normalized,
        };
        if (!string.IsNullOrEmpty(n.blend_event)) bt.blendParameter = n.blend_event;
        if (!string.IsNullOrEmpty(n.blend_event_y)) bt.blendParameterY = n.blend_event_y;

        int count = n.children.Length;
        var kids = new ChildMotion[count];
        for (int i = 0; i < count; i++)
        {
            Motion child = BuildTreeNode(t, n.children[i], jd, clipByPid, ctrl, log, depth + 1);
            float th = n.thresholds != null && i < n.thresholds.Length ? n.thresholds[i] : 0f;
            var pos = Vector2.zero;
            if (n.positions != null && 2 * i + 1 < n.positions.Length)
                pos = new Vector2(n.positions[2 * i], n.positions[2 * i + 1]);
            string dp = n.direct_params != null && i < n.direct_params.Length
                ? n.direct_params[i] : "";
            kids[i] = new ChildMotion
            {
                motion = child,
                threshold = th,
                position = pos,
                directBlendParameter = dp,
                mirror = n.mirror,
                duration = n.duration > 0f ? Mathf.Max(1, Mathf.RoundToInt(n.duration)) : 1,
            };
        }
        bt.children = kids;
        AssetDatabase.AddObjectToAsset(bt, ctrl);
        EditorUtility.SetDirty(bt);
        return bt;
    }

    private static AnimationClip LoadClipByIndex(int idx, ControllerData jd,
                                                 Dictionary<long, AnimationClip> clipByPid,
                                                 System.Text.StringBuilder log)
    {
        if (jd.clip_table == null || idx < 0 || idx >= jd.clip_table.Length) return null;
        ClipRef r = jd.clip_table[idx];
        AnimationClip c;
        if (clipByPid.TryGetValue(r.path_id, out c)) return c;
        if (!string.IsNullOrEmpty(r.name))
        {
            c = FindAsset<AnimationClip>(r.name, "t:AnimationClip");
            if (c != null) return c;
        }
        log.Append("    ! clip missing: ").Append(r.name)
           .Append(" (path_id ").Append(r.path_id).AppendLine(")");
        return null;
    }

    private static T FindAsset<T>(string name, string filter) where T : UnityEngine.Object
    {
        foreach (string guid in AssetDatabase.FindAssets(filter))
        {
            string p = AssetDatabase.GUIDToAssetPath(guid);
            UnityEngine.Object o = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(p);
            if (o != null && o.name == name)
            {
                T t = o as T;
                if (t != null) return t;
            }
        }
        return null;
    }

    private static AudioClip FindAudioClip(string name)
    {
        return FindAsset<AudioClip>(name, "t:AudioClip " + name);
    }

    // ---------------------------------------------------------------- terrains --

    private static TerrainPayload LoadTerrainPayload(string name, string sceneDir)
    {
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(sceneDir)) return null;
        string[] candidates =
        {
            Path.Combine(sceneDir, "terrains", name + ".json"),
            Path.Combine(sceneDir, "..", "terrains", name + ".json"),
            Path.Combine(sceneDir, name + ".json"),
        };
        foreach (string c in candidates)
        {
            if (File.Exists(c))
            {
                try
                {
                    return JsonUtility.FromJson<TerrainPayload>(File.ReadAllText(c));
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[RecRoom] terrain parse failed " + c + ": " + e.Message);
                }
            }
        }
        return null;
    }

    private static TerrainData CreateTerrainData(TerrainPayload tp, System.Text.StringBuilder log)
    {
        if (tp == null || string.IsNullOrEmpty(tp.heights_b64)) return null;

        // Reuse a previously created asset so re-imports don't duplicate.
        TerrainData td = FindAsset<TerrainData>(tp.name, "t:TerrainData");
        bool fresh = td == null;
        if (fresh) td = new TerrainData();

        int res = tp.heightmap_resolution > 0 ? tp.heightmap_resolution : 513;
        td.heightmapResolution = res;
        if (tp.size != null && tp.size.Length >= 3)
        {
            td.size = new Vector3(tp.size[0], tp.size[1], tp.size[2]);
        }

        byte[] raw = Convert.FromBase64String(tp.heights_b64);
        int count = raw.Length / 2;
        var u16 = new ushort[count];
        Buffer.BlockCopy(raw, 0, u16, 0, raw.Length);
        int w = res, h = Mathf.Max(1, count / Mathf.Max(1, w));
        var heights = new float[h, w];
        float div = tp.heights_divisor > 0 ? tp.heights_divisor : 65535f;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                heights[y, x] = i < u16.Length ? u16[i] / div : 0f;
            }
        }
        td.SetHeights(0, 0, heights);

        // Splat layers (TerrainLayers) + alphamap weights.
        if (tp.splats != null && tp.splats.Length > 0)
        {
            var layers = new TerrainLayer[tp.splats.Length];
            for (int i = 0; i < tp.splats.Length; i++)
            {
                SplatEntry s = tp.splats[i];
                TerrainLayer layer = FindAsset<TerrainLayer>(s.texture ?? (tp.name + "_layer" + i), "t:TerrainLayer");
                if (layer == null)
                {
                    layer = ScriptableObject.CreateInstance<TerrainLayer>();
                    layer.name = (string.IsNullOrEmpty(s.texture) ? tp.name : s.texture) + "_Layer";
                    if (!string.IsNullOrEmpty(s.texture))
                    {
                        Texture2D diff = FindTexture(s.texture);
                        if (diff != null) layer.diffuseTexture = diff;
                    }
                    if (s.tile_size != null && s.tile_size.Length >= 2)
                    {
                        layer.tileSize = new Vector2(s.tile_size[0], s.tile_size[1]);
                    }
                    if (s.tile_offset != null && s.tile_offset.Length >= 2)
                    {
                        layer.tileOffset = new Vector2(s.tile_offset[0], s.tile_offset[1]);
                    }
                    layer.smoothness = s.smoothness;
                    string folder = "Assets/ImportedTerrain";
                    if (!AssetDatabase.IsValidFolder(folder))
                    {
                        AssetDatabase.CreateFolder("Assets", "ImportedTerrain");
                    }
                    string safe = Sanitize(layer.name);
                    if (AssetDatabase.LoadAssetAtPath<TerrainLayer>(folder + "/" + safe + ".asset") == null)
                    {
                        AssetDatabase.CreateAsset(layer, folder + "/" + safe + ".asset");
                    }
                    else
                    {
                        layer = AssetDatabase.LoadAssetAtPath<TerrainLayer>(folder + "/" + safe + ".asset");
                    }
                }
                layers[i] = layer;
            }
            td.terrainLayers = layers;

            if (tp.alphamap != null && tp.alphamap.textures != null && tp.alphamap.textures.Length > 0)
            {
                try
                {
                    string texName = tp.alphamap.textures[0];
                    Texture2D alphaTex = EnsureReadable(texName);
                    if (alphaTex != null)
                    {
                        td.alphamapResolution = tp.alphamap.resolution > 0 ? tp.alphamap.resolution : 512;
                        Color[] px = alphaTex.GetPixels();
                        int aw = alphaTex.width, ah = alphaTex.height;
                        int layersN = Mathf.Min(tp.splats.Length, 4);
                        var alphas = new float[ah, aw, layersN];
                        for (int y = 0; y < ah; y++)
                        {
                            for (int x = 0; x < aw; x++)
                            {
                                Color c = px[y * aw + x];
                                float[] ch = { c.r, c.g, c.b, c.a };
                                for (int l = 0; l < layersN; l++)
                                {
                                    alphas[y, x, l] = ch[l];
                                }
                            }
                        }
                        td.SetAlphamaps(0, 0, alphas);
                    }
                    else
                    {
                        log.Append("  ! alphamap texture missing: ").AppendLine(texName);
                    }
                }
                catch (Exception e)
                {
                    log.Append("  ! alphamap apply failed: ").AppendLine(e.Message);
                }
            }
        }

        // Grass/detail prototypes, painted placement and waving params.
        try
        {
            ApplyDetail(td, tp, log);
        }
        catch (Exception e)
        {
            log.Append("  ! detail apply failed: ").AppendLine(e.Message);
        }

        if (fresh)
        {
            string folder = "Assets/ImportedTerrain";
            if (!AssetDatabase.IsValidFolder(folder))
            {
                AssetDatabase.CreateFolder("Assets", "ImportedTerrain");
            }
            string path = folder + "/" + Sanitize(tp.name) + ".asset";
            if (AssetDatabase.LoadAssetAtPath<TerrainData>(path) == null)
            {
                AssetDatabase.CreateAsset(td, path);
            }
            else
            {
                td = AssetDatabase.LoadAssetAtPath<TerrainData>(path);
            }
        }
        return td;
    }

    /// <summary>
    /// Apply terrain grass: detail prototypes (mesh-based Rec Room grass),
    /// the sparse painted placement patches (count grids per patch) and the
    /// waving-grass parameters from the terrains/*.json sidecar.
    /// </summary>
    private static void ApplyDetail(TerrainData td, TerrainPayload tp, System.Text.StringBuilder log)
    {
        DetailPayload det = tp.detail;
        if (det == null) return;

        if (det.waving != null)
        {
            td.wavingGrassAmount = det.waving.amount;
            td.wavingGrassSpeed = det.waving.speed;
            td.wavingGrassStrength = det.waving.strength;
            if (det.waving.tint != null && det.waving.tint.Length >= 4)
            {
                td.wavingGrassTint = new Color(det.waving.tint[0], det.waving.tint[1],
                                               det.waving.tint[2], det.waving.tint[3]);
            }
        }

        if (det.prototypes == null || det.prototypes.Length == 0) return;

        var dps = new DetailPrototype[det.prototypes.Length];
        for (int i = 0; i < det.prototypes.Length; i++)
        {
            DetailProto p = det.prototypes[i];
            var dp = new DetailPrototype();
            GameObject protoGo = EnsurePrototypePrefab(p, log);
            if (protoGo != null) dp.prototype = protoGo;
            dp.minWidth = p.min_width;
            dp.maxWidth = p.max_width;
            dp.minHeight = p.min_height;
            dp.maxHeight = p.max_height;
            dp.noiseSpread = p.noise_spread;
            dp.bendFactor = p.bend_factor;
            dp.lightmapFactor = p.lightmap_factor;
            if (p.healthy_color != null && p.healthy_color.Length >= 4)
                dp.healthyColor = new Color(p.healthy_color[0], p.healthy_color[1],
                                            p.healthy_color[2], p.healthy_color[3]);
            if (p.dry_color != null && p.dry_color.Length >= 4)
                dp.dryColor = new Color(p.dry_color[0], p.dry_color[1],
                                        p.dry_color[2], p.dry_color[3]);
            dp.renderMode = (DetailRenderMode)p.render_mode;
            dp.usePrototypeMesh = p.use_prototype_mesh;
            dps[i] = dp;
        }
        td.detailPrototypes = dps;

        PatchPayload pp = det.patches;
        if (pp == null || pp.entries == null || pp.entries.Length == 0) return;
        if (pp.count <= 0 || pp.samples <= 0) return;
        try
        {
            int pc = pp.count, ps = pp.samples;
            int res = pc * ps;
            int nLayers = det.prototypes.Length;
            int per = ps * ps;
            var grids = new int[nLayers][,];
            for (int l = 0; l < nLayers; l++) grids[l] = new int[res, res];

            foreach (PatchEntry e in pp.entries)
            {
                if (e.counts == null || e.layers == null || e.counts.Length == 0) continue;
                int px = e.index % pc;
                int py = e.index / pc;
                for (int s = 0; s < e.counts.Length; s++)
                {
                    int ordinal = s / per;                 // block index within the patch
                    if (ordinal >= e.layers.Length) continue;
                    int layerId = e.layers[ordinal];       // actual detail layer id
                    if (layerId < 0 || layerId >= nLayers) continue;
                    int j = s % per;
                    int x = px * ps + (j % ps);
                    int y = py * ps + (j / ps);
                    if (x < res && y < res) grids[layerId][y, x] = e.counts[s];
                }
            }

            td.detailResolution = res;
            td.detailResolutionPerPatch = ps;
            for (int l = 0; l < nLayers; l++)
            {
                bool any = false;
                int[,] g = grids[l];
                for (int y = 0; y < res && !any; y++)
                    for (int x = 0; x < res; x++)
                        if (g[y, x] != 0) { any = true; break; }
                if (any) td.SetDetailLayer(0, 0, l, g);
            }
        }
        catch (Exception e)
        {
            log.Append("  ! detail layers failed: ").AppendLine(e.Message);
        }
    }

    /// <summary>
    /// Create (once) a prefab asset for a mesh-based detail prototype from the
    /// exported grass meshes under Assets/ImportedMeshes.
    /// </summary>
    private static GameObject EnsurePrototypePrefab(DetailProto p, System.Text.StringBuilder log)
    {
        if (string.IsNullOrEmpty(p.mesh)) return null;
        BuildCaches();
        string folder = "Assets/ImportedTerrain/Prototypes";
        if (!AssetDatabase.IsValidFolder(folder))
        {
            AssetDatabase.CreateFolder("Assets/ImportedTerrain", "Prototypes");
        }
        string goName = string.IsNullOrEmpty(p.name) ? p.mesh : p.name;
        string path = folder + "/" + Sanitize(goName) + ".prefab";
        GameObject existing = AssetDatabase.LoadAssetAtPath<GameObject>(path);
        if (existing != null) return existing;

        Mesh mesh = FindMesh(p.mesh);
        if (mesh == null)
        {
            log.Append("  ! detail prototype mesh missing: ").AppendLine(p.mesh);
            return null;
        }

        GameObject go = new GameObject(goName);
        go.AddComponent<MeshFilter>().sharedMesh = mesh;
        MeshRenderer r = go.AddComponent<MeshRenderer>();
        var me = new MatEntry
        {
            material = (p.materials != null && p.materials.Length > 0) ? p.materials[0] : null,
            texture = p.texture
        };
        Material mat = FindMaterial(me);
        if (mat != null)
        {
            if (string.IsNullOrEmpty(AssetDatabase.GetAssetPath(mat)))
            {
                string mp = folder + "/" + Sanitize(mat.name) + ".mat";
                if (AssetDatabase.LoadAssetAtPath<Material>(mp) == null)
                {
                    AssetDatabase.CreateAsset(mat, mp);
                }
                else
                {
                    mat = AssetDatabase.LoadAssetAtPath<Material>(mp);
                }
            }
            r.sharedMaterial = mat;
        }

        GameObject prefab = PrefabUtility.SaveAsPrefabAsset(go, path);
        UnityEngine.Object.DestroyImmediate(go);
        return prefab != null ? prefab : AssetDatabase.LoadAssetAtPath<GameObject>(path);
    }

    /// <summary>Load a texture with isReadable enabled (needed for alphamaps).</summary>
    private static Texture2D EnsureReadable(string name)
    {
        Texture2D tex = FindTexture(name);
        if (tex == null) return null;
        string path = AssetDatabase.GetAssetPath(tex);
        if (string.IsNullOrEmpty(path)) return tex;
        TextureImporter imp = AssetImporter.GetAtPath(path) as TextureImporter;
        if (imp != null && !imp.isReadable)
        {
            imp.isReadable = true;
            imp.SaveAndReimport();
            tex = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (tex != null && textureCache != null) textureCache[name] = tex;
        }
        return tex;
    }

    // ----------------------------------------------------------------- helpers --

    private static Vector3 ToVec3(float[] a, Vector3 fallback)
    {
        if (a == null || a.Length < 3) return fallback;
        return new Vector3(a[0], a[1], a[2]);
    }

    private static Vector2 ToVec2(float[] a, Vector2 fallback)
    {
        if (a == null || a.Length < 2) return fallback;
        return new Vector2(a[0], a[1]);
    }

    private static Quaternion ToQuat(float[] a, Quaternion fallback)
    {
        if (a == null || a.Length < 4) return fallback;
        return new Quaternion(a[0], a[1], a[2], a[3]);
    }

    private static Color ToColor(float[] a, Color fallback)
    {
        if (a == null || a.Length < 3) return fallback;
        return new Color(a[0], a[1], a[2], a.Length > 3 ? a[3] : 1f);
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
