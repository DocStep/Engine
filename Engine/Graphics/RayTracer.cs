using System.Numerics;
using Silk.NET.OpenGL;

namespace Engine.Graphics;

/// <summary>
/// Lightweight analytic ray tracer used as an alternative scene view (Graphics tab -> Ray tracing).
///
/// It replaces the raster scene pass with a fullscreen trace over one proxy per scene mesh:
/// sphere, box, cylinder, torus or infinite plane, chosen from the built-in primitive meshes
/// (unknown meshes fall back to their oriented bounding box). Materials come from the same
/// Material instances the raster pass uses, so albedo/smoothness/metallic/emissive edits show up.
///
/// The trace runs at <see cref="RenderSettings.RTScale"/> resolution into an HDR target, is
/// denoised during the upscale, and then goes through the normal tonemap/FXAA chain.
/// </summary>
public sealed class RayTracer : IDisposable {

    /// <summary>
    /// Proxy limit. Proxies live in a float texture rather than uniform arrays, so the only
    /// real cost is the per-pixel loop; the material grid alone is 100 objects.
    /// </summary>
    private const int MaxObjects = 1024;
    /// <summary>RGBA32F texels per proxy: kind/center, extents/smoothness, color/metallic,
    /// emissive/world radius, world center, the four inverse-model rows, the local AABB
    /// (min with texture slot in w) and its size, used to project texture UVs, then the mesh
    /// proxy slot / node base / node count and triangle count for triangle-traced meshes.</summary>
    private const int ProxyFields = 12;

    /// <summary>Distinct albedo textures the tracer can sample; extras fall back to flat color.</summary>
    private const int MaxProxyTextures = 8;
    private readonly uint[] _proxyTextures = new uint[MaxProxyTextures];
    /// <summary>Sampler unit of the optional raster fallback, past the per-frame proxy slots.</summary>
    private const int FallbackTextureUnit = 10;
    private int _proxyTextureCount;

    /// <summary>
    /// Unknown meshes (models that are neither a built-in primitive nor name-matched) have no
    /// analytic shape; they are triangle-traced through a per-mesh BVH, or trace as their box
    /// when their data is unavailable or too large.
    /// </summary>
    [Flags] private enum Primitive { Box = 0, Sphere = 1, Cylinder = 2, Torus = 3, Plane = 4, Capsule = 5, Cone = 6, Mesh = 7, Unknown = 8 }

    private readonly Shader _shader;
    private readonly Shader _resolveShader;

    private uint _fbo, _color, _depth;
    private int _width, _height;

    private readonly float[] _proxyData = new float[MaxObjects*ProxyFields*4];
    private uint _proxyTexture;

    /// <summary>Mesh proxies: arbitrary triangle meshes traced through a BVH stored in a float
    /// texture. Distinct meshes (per index range) get their own texture, up to the sampler
    /// slot budget; the rest stay box proxies.</summary>
    private const int MaxMeshTriangles = 32768;
    private const int MeshTextureWidth = 1024;
    private const int MeshLeafSize = 4;
    private const int MaxMeshTextures = 8;
    private const int MeshTextureUnit = 11;

    private sealed class MeshProxy {
        public uint Texture;
        /// <summary>Sampler slot for the current frame (assigned when activated); the texture
        /// itself is permanent and cached.</summary>
        public int Slot;
        public int TriangleCount;
        public int NodeBase;
        public int NodeCount;
        /// <summary>Frame the proxy was last used, so a cached proxy re-binds its slot each
        /// frame without rebuilding the texture.</summary>
        public int LastFrame;
    }
    private readonly Dictionary<(Mesh Mesh, uint Offset, uint Count), MeshProxy?> _meshProxies = [];
    private readonly List<MeshProxy> _activeMeshProxies = [];
    private int _frame = 1;

    /// <summary>Attended-benchmark overrides, read once: debug view (0 off, 1 ray dir, 2 hit distance), proxy cap, single-proxy index.</summary>
    private static readonly int DebugView = int.TryParse(Environment.GetEnvironmentVariable("ENGINE_RT_DEBUG"), out int debug) ? debug : 0;
    private static readonly int ProxyCap = int.TryParse(Environment.GetEnvironmentVariable("ENGINE_RT_MAX"), out int cap) ? Math.Clamp(cap, 0, MaxObjects) : MaxObjects;
    private static readonly int ProxyOnly = int.TryParse(Environment.GetEnvironmentVariable("ENGINE_RT_ONLY"), out int only) ? only : -1;

    private static readonly string VertexSource = """
#version 330 core
out vec2 vUV;
void main () {
    vec2 positions[3] = vec2[](vec2(-1.0, -1.0), vec2(3.0, -1.0), vec2(-1.0, 3.0));
    vec2 uvs[3] = vec2[](vec2(0.0, 0.0), vec2(2.0, 0.0), vec2(0.0, 2.0));
    gl_Position = vec4(positions[gl_VertexID], 0.0, 1.0);
    vUV = uvs[gl_VertexID];
}
""";

    private static readonly string TraceSource = $$"""
#version 330 core

in vec2 vUV;
out vec4 FragColor;
/// Window-space depth of the primary hit, so the editor can copy it into the composite
/// and have gizmos (grid, axes) occluded by traced geometry just like in the raster path.
layout (location = 1) out float FragDepth;

const int KIND_BOX = 0;
const int KIND_SPHERE = 1;
const int KIND_CYLINDER = 2;
const int KIND_TORUS = 3;
const int KIND_PLANE = 4;
const int KIND_CAPSULE = 5;
const int KIND_CONE = 6;
const int KIND_MESH = 7;
const int MESH_TEXEL_WIDTH = 1024;
const float EPS = 1e-3;
const float PI = 3.14159265;

uniform vec2 uResolution;
uniform vec3 uCamPos;
uniform mat4 uInvViewProj;
uniform mat4 uViewProj;

uniform int uObjectCount;
/// Proxies are stored in a float texture (field, proxy) instead of uniform arrays: the
/// scene queue easily exceeds the uniform-array budget that a hundred materials need.
uniform sampler2D uObjects;

vec4 ProxyField (int index, int field) {
    return texelFetch(uObjects, ivec2(field, index), 0);
}
int ProxyKind (int index) { return int(ProxyField(index, 0).w + 0.5); }
vec3 ProxyCenter (int index) { return ProxyField(index, 0).xyz; }
vec3 ProxyExtents (int index) { return ProxyField(index, 1).xyz; }
float ProxySmoothness (int index) { return ProxyField(index, 1).w; }
vec3 ProxyColor (int index) { return ProxyField(index, 2).xyz; }
float ProxyMetallic (int index) { return ProxyField(index, 2).w; }
vec3 ProxyEmissive (int index) { return ProxyField(index, 3).xyz; }
vec3 ProxyWorldCenter (int index) { return ProxyField(index, 4).xyz; }
float ProxyWorldRadius (int index) { return ProxyField(index, 3).w; }
/// Stored rows are the same 16 floats glUniformMatrix4fv receives, read back as columns.
mat4 ProxyInvModel (int index) {
    return mat4(ProxyField(index, 5), ProxyField(index, 6), ProxyField(index, 7), ProxyField(index, 8));
}
/// Local-space AABB of the proxy's sub-mesh: min.xyz, texture slot in w, then the size.
vec3 ProxyLocalMin (int index) { return ProxyField(index, 9).xyz; }
/// -1 means "no texture"; test before rounding, because int(-1.0 + 0.5) truncates to 0.
int ProxyTextureSlot (int index) {
    float slot = ProxyField(index, 9).w;
    return slot < 0.0 ? -1 : int(slot + 0.5);
}
vec3 ProxyLocalSize (int index) { return ProxyField(index, 10).xyz; }
/// 1 for materials drawn in the transparent pass: their texture alpha cuts or blends the ray.
float ProxyTransparent (int index) { return ProxyField(index, 4).w; }
/// Material opacity (`uAlpha`) for transparent proxies; 1 for everything else.
float ProxyAlpha (int index) { return ProxyField(index, 10).w; }
/// Triangle-mesh proxies: sampler slot (-1 when not a mesh), BVH node base and triangle start.
int ProxyMeshSlot (int index) {
    float slot = ProxyField(index, 11).x;
    return slot < 0.0 ? -1 : int(slot + 0.5);
}
int ProxyMeshNodeBase (int index) { return int(ProxyField(index, 11).y + 0.5); }
int ProxyMeshNodes (int index) { return int(ProxyField(index, 11).z + 0.5); }
int ProxyMeshTriangles (int index) { return int(ProxyField(index, 11).w + 0.5); }

/// Mesh proxy data textures: triangles first (two texels per vertex: position + u, normal + v),
/// then BVH nodes (two texels: bounds min + left/start, bounds max + right/count).
uniform sampler2D uMesh0;
uniform sampler2D uMesh1;
uniform sampler2D uMesh2;
uniform sampler2D uMesh3;
uniform sampler2D uMesh4;
uniform sampler2D uMesh5;
uniform sampler2D uMesh6;
uniform sampler2D uMesh7;

vec4 MeshTexel (int slot, int index) {
    ivec2 coord = ivec2(index % MESH_TEXEL_WIDTH, index / MESH_TEXEL_WIDTH);
    if (slot == 0) return texelFetch(uMesh0, coord, 0);
    if (slot == 1) return texelFetch(uMesh1, coord, 0);
    if (slot == 2) return texelFetch(uMesh2, coord, 0);
    if (slot == 3) return texelFetch(uMesh3, coord, 0);
    if (slot == 4) return texelFetch(uMesh4, coord, 0);
    if (slot == 5) return texelFetch(uMesh5, coord, 0);
    if (slot == 6) return texelFetch(uMesh6, coord, 0);
    return texelFetch(uMesh7, coord, 0);
}

/// Albedo textures for proxies. GLSL 330 cannot index a sampler array dynamically, so the
/// fixed slots are unrolled here; materials past the slot budget render with their flat color.
uniform sampler2D uProxyTex0;
uniform sampler2D uProxyTex1;
uniform sampler2D uProxyTex2;
uniform sampler2D uProxyTex3;
uniform sampler2D uProxyTex4;
uniform sampler2D uProxyTex5;
uniform sampler2D uProxyTex6;
uniform sampler2D uProxyTex7;

/// textureLod 0 on purpose: implicit-LOD `texture()` takes screen-space derivatives, and in a
/// ray tracer neighbouring pixels rarely lie on the same surface, so the LOD explodes and the
/// sample collapses to the 1x1 mip (a blurry flat color).
vec4 SampleProxyTexture (int slot, vec2 uv) {
    if (slot == 0) return textureLod(uProxyTex0, uv, 0.0);
    if (slot == 1) return textureLod(uProxyTex1, uv, 0.0);
    if (slot == 2) return textureLod(uProxyTex2, uv, 0.0);
    if (slot == 3) return textureLod(uProxyTex3, uv, 0.0);
    if (slot == 4) return textureLod(uProxyTex4, uv, 0.0);
    if (slot == 5) return textureLod(uProxyTex5, uv, 0.0);
    if (slot == 6) return textureLod(uProxyTex6, uv, 0.0);
    return textureLod(uProxyTex7, uv, 0.0);
}

/// Analytic UVs: there are no vertex UVs in a proxy hit, so project the local hit point onto
/// the surface (spherical for spheres, tangent-plane for the rest) within the sub-mesh AABB.
vec2 ProxyUV (int index, vec3 localPoint, vec3 localNormal) {
    vec3 minPoint = ProxyLocalMin(index);
    vec3 size = max(ProxyLocalSize(index), vec3(1e-5));
    int kind = ProxyKind(index);
    if (kind == KIND_SPHERE) {
        /// Equirectangular mapping, same formula as SampleSphericalMap (defined below).
        vec3 dir = normalize(localPoint - ProxyCenter(index));
        vec2 uv = vec2(atan(dir.z, dir.x), asin(clamp(dir.y, -1.0, 1.0)));
        uv *= vec2(0.1591, 0.3183);
        return uv + 0.5;
    }
    vec2 uv;
    if (kind == KIND_PLANE) {
        /// Mesh UVs run v = 0 at max z (the FBX importer flips V); without the same flip
        /// here the traced plane shows its texture upside down. The raster path is the
        /// reference for every projected UV.
        uv = vec2((localPoint.x - minPoint.x)/size.x, 1.0 - (localPoint.z - minPoint.z)/size.z);
        return uv;
    }
    vec3 n = abs(localNormal);
    if (n.y >= n.x && n.y >= n.z)
        uv = vec2((localPoint.x - minPoint.x)/size.x, 1.0 - (localPoint.z - minPoint.z)/size.z);
    else if (n.x >= n.z)
        uv = vec2((localPoint.z - minPoint.z)/size.z, (localPoint.y - minPoint.y)/size.y);
    else
        uv = vec2((localPoint.x - minPoint.x)/size.x, (localPoint.y - minPoint.y)/size.y);
    return uv;
}

uniform vec3 uSunDir;
uniform vec3 uSunColor;
uniform float uSunIntensity;
uniform vec3 uAmbientColor;
uniform float uAmbientIntensity;
uniform int uAmbientMode;
uniform vec3 uAmbientTop;
uniform vec3 uAmbientBottom;
uniform int uMaxBounces;
uniform int uSamples;
uniform int uDebug;

uniform sampler2D uSkybox;
uniform float uMaxReflectionLod;
uniform float uSkyIntensity;

/// Raster fallback: when the view keeps a raster render underneath, rays that see nothing
/// take the raster pixel instead of the (often black) background — the "RT falls back to
/// raster" toggle. Reflections always use the sky; only the camera ray samples this.
uniform sampler2D uFallback;
uniform int uUseFallback;
vec2 gScreenUV = vec2(0.0);

struct Ray { vec3 origin; vec3 direction; };

/// Bounding-sphere rejection against the whole proxy. Runs before the matrix fetches and
/// skips most of the scene for any given ray.
bool ProxyMissed (Ray ray, int index) {
    vec3 oc = ray.origin - ProxyWorldCenter(index);
    float r = ProxyWorldRadius(index);
    float b = dot(oc, ray.direction);
    float discriminant = b*b - (dot(oc, oc) - r*r);
    /// t_far = -b + sqrt(disc): negative means the sphere is entirely behind the origin
    return discriminant < 0.0 || (-b + sqrt(max(discriminant, 0.0)) < EPS);
}

struct Hit {
    bool hit;
    float t;
    vec3 position;
    vec3 normal;
    /// True surface normal for ray offsets; equals normal except on meshes, where it is the
    /// hit triangle's face normal.
    vec3 biasNormal;
    vec3 albedo;
    vec3 emissive;
    float smoothness;
    float metallic;
    /// 1 for opaque materials; transparent proxies carry material alpha * texture alpha.
    float alpha;
};

float Hash (vec2 p) {
    return fract(sin(dot(p, vec2(12.9898, 78.233)))*43758.5453);
}

vec2 SampleSphericalMap (vec3 v) {
    const vec2 invAtan = vec2(0.1591, 0.3183);
    vec2 uv = vec2(atan(v.z, v.x), asin(clamp(v.y, -1.0, 1.0)));
    uv *= invAtan;
    uv += 0.5;
    return uv;
}

vec3 SkyColor (vec3 direction) {
    if (uSkyIntensity <= 0.0) return uAmbientColor*uAmbientIntensity;
    /// Miss rays are the sky itself: sample the base level. A mid-mip sample here turned
    /// the whole sky into a flat, equally blurred band in both hemispheres.
    vec3 sky = textureLod(uSkybox, SampleSphericalMap(direction), 0.0).rgb;
    return sky*uSkyIntensity;
}

/// Ambient term, mirroring the raster Lit shaders: constant color, vertical gradient, or the
/// skybox irradiance (the raster path uses the sky probe's SH; the highest prefiltered mip is
/// the sky's direction-averaged radiance, which is the same quantity at far less cost).
vec3 Ambient (vec3 normal) {
    if (uAmbientMode == 2 && uSkyIntensity > 0.0)
        return textureLod(uSkybox, SampleSphericalMap(normal), uMaxReflectionLod).rgb*uSkyIntensity*uAmbientIntensity;
    if (uAmbientMode == 1)
        return mix(uAmbientBottom, uAmbientTop, clamp(normal.y*0.5 + 0.5, 0.0, 1.0))*uAmbientIntensity;
    return uAmbientColor*uAmbientIntensity;
}

bool IntersectSphere (vec3 ro, vec3 rd, vec3 center, float radius, out float t, out vec3 normal) {
    t = -1.0; normal = vec3(0.0);
    vec3 oc = ro - center;
    float b = dot(oc, rd);
    float c = dot(oc, oc) - radius*radius;
    float disc = b*b - c;
    if (disc < 0.0) return false;
    float root = sqrt(disc);
    t = -b - root;
    if (t < EPS) t = -b + root;
    if (t < EPS) return false;
    normal = normalize(ro + rd*t - center);
    return true;
}

bool IntersectBox (vec3 ro, vec3 rd, vec3 center, vec3 halfSize, out float t, out vec3 normal) {
    t = -1.0; normal = vec3(0.0);
    vec3 inv = 1.0/rd;
    vec3 t0 = (center - halfSize - ro)*inv;
    vec3 t1 = (center + halfSize - ro)*inv;
    vec3 tMin = min(t0, t1);
    vec3 tMax = max(t0, t1);
    float near = max(max(tMin.x, tMin.y), tMin.z);
    float far = min(min(tMax.x, tMax.y), tMax.z);
    if (far < EPS || near > far) return false;
    t = near > EPS ? near : far;
    vec3 p = ro + rd*t - center;
    vec3 a = abs(p);
    if (a.x >= a.y && a.x >= a.z) normal = vec3(sign(p.x), 0.0, 0.0);
    else if (a.y >= a.z) normal = vec3(0.0, sign(p.y), 0.0);
    else normal = vec3(0.0, 0.0, sign(p.z));
    return true;
}

bool IntersectCylinder (vec3 ro, vec3 rd, vec3 center, float radius, float halfHeight, out float t, out vec3 normal) {
    t = -1.0; normal = vec3(0.0);
    vec3 o = ro - center;
    /// Nearest of every candidate, not "side first, then the near cap". Viewing the platform
    /// from above, the infinite cylinder's exit through the wall was accepted before the much
    /// closer top cap, so the cap surface was never hit — the platform looked hollow.
    float nearest = 1e20;
    bool found = false;

    float a = dot(rd.xz, rd.xz);
    float b = dot(o.xz, rd.xz);
    float c = dot(o.xz, o.xz) - radius*radius;

    if (abs(a) > 1e-8) {
        float disc = b*b - a*c;
        if (disc >= 0.0) {
            float root = sqrt(disc);
            for (int i = 0; i < 2; i++) {
                float candidate = (-b - root)/a;
                if (i == 1) candidate = (-b + root)/a;
                if (candidate < EPS) continue;
                float y = o.y + rd.y*candidate;
                if (abs(y) > halfHeight) continue;
                if (candidate < nearest) {
                    nearest = candidate;
                    vec3 p = o + rd*candidate;
                    normal = normalize(vec3(p.x, 0.0, p.z));
                    found = true;
                }
                /// roots are ordered, so the second one is always farther
                break;
            }
        }
    }

    if (abs(rd.y) > 1e-8) {
        for (int i = 0; i < 2; i++) {
            float capY = i == 0 ? -halfHeight : halfHeight;
            float candidate = (capY - o.y)/rd.y;
            if (candidate < EPS || nearest <= candidate) continue;
            vec3 p = o + rd*candidate;
            if (dot(p.xz, p.xz) > radius*radius) continue;
            nearest = candidate;
            normal = vec3(0.0, sign(capY), 0.0);
            found = true;
        }
    }

    if (found) t = nearest;
    return found;
}

float SdTorus (vec3 p, float major, float tube) {
    vec2 q = vec2(length(p.xz) - major, p.y);
    return length(q) - tube;
}

vec3 TorusNormal (vec3 p, float major) {
    vec3 radial = length(p.xz) > 1e-6 ? normalize(vec3(p.x, 0.0, p.z)) : vec3(1.0, 0.0, 0.0);
    return normalize(p - radial*major);
}

bool IntersectTorus (vec3 ro, vec3 rd, vec3 center, float major, float tube, out float t, out vec3 normal) {
    t = -1.0; normal = vec3(0.0);
    vec3 o = ro - center;
    float bounding = major + tube;
    float b = dot(o, rd);
    float c = dot(o, o) - bounding*bounding;
    float disc = b*b - c;
    if (disc < 0.0) return false;
    float root = sqrt(disc);
    float tEnter = max(-b - root, EPS);
    float tExit = -b + root;
    if (tExit < tEnter) return false;

    /// Fixed-density march with a step below the tube radius instead of sphere tracing.
    /// Near tangency the SDF distance shrinks far faster than the budget allows, so grazing
    /// rays ran out of steps before reaching a thin tube and the ring broke into arcs.
    /// The marched span is only the bounding sphere's inside chord, so the loop stays short.
    float span = tExit - tEnter;
    if (span <= 0.0) return false;
    float stepLength = max(tube*0.5, 1e-4);
    int steps = int(clamp(span/stepLength, 64.0, 1024.0));
    stepLength = span/float(steps);
    /// Strictly inside the tube. An epsilon tolerance counted rays that merely hug the
    /// surface as hits, so shadow rays at shallow angles to the sun self-occluded and the
    /// torus picked up a moiré banding.
    float march = tEnter + stepLength*0.5;
    float previousT = tEnter;
    for (int i = 0; i < steps; i++) {
        vec3 p = o + rd*march;
        float d = SdTorus(p, major, tube);
        if (d < 0.0) {
            /// Refine where the ray actually entered the tube: a hit up to half a step deep
            /// gives a visibly wrong normal and leaves the point inside the solid, where the
            /// shadow ray immediately self-occludes (banded shading around the tube).
            vec3 surfacePoint = p;
            for (int k = 0; k < 8; k++) {
                float mid = (previousT + march)*0.5;
                vec3 midPoint = o + rd*mid;
                if (SdTorus(midPoint, major, tube) < 0.0) {
                    march = mid;
                } else {
                    previousT = mid;
                    surfacePoint = midPoint;
                }
            }
            t = previousT;
            normal = TorusNormal(surfacePoint, major);
            return true;
        }
        previousT = march;
        march += stepLength;
    }
    return false;
}

/// Capsule: the cylinder segment [-halfHeight, halfHeight] along local y, capped by two
/// hemispheres of `radius` (extents.y is the segment's half height, not the full capsule's).
bool IntersectCapsule (vec3 ro, vec3 rd, vec3 center, float radius, float halfHeight, out float t, out vec3 normal) {
    t = -1.0; normal = vec3(0.0);
    vec3 o = ro - center;
    float nearest = 1e20;
    bool found = false;

    /// Side wall, same quadratic as the cylinder but shifted to the capsule axis and with
    /// per-hit rejection outside the segment so the caps can win.
    float a = dot(rd.xz, rd.xz);
    float b = dot(o.xz, rd.xz);
    float c = dot(o.xz, o.xz) - radius*radius;
    if (abs(a) > 1e-8) {
        float disc = b*b - a*c;
        if (disc >= 0.0) {
            float root = sqrt(disc);
            float candidate = (-b - root)/a;
            if (candidate >= EPS) {
                float y = o.y + rd.y*candidate;
                if (abs(y) <= halfHeight) {
                    vec3 p = o + rd*candidate;
                    nearest = candidate;
                    normal = normalize(vec3(p.x, 0.0, p.z));
                    found = true;
                }
            }
        }
    }

    /// Cap hemispheres: only the halves beyond the segment belong to the capsule surface.
    for (int i = 0; i < 2; i++) {
        float capY = i == 0 ? -halfHeight : halfHeight;
        vec3 capCenter = vec3(0.0, capY, 0.0);
        float capT;
        vec3 capNormal;
        if (!IntersectSphere(o, rd, capCenter, radius, capT, capNormal)) continue;
        if (capT < EPS || capT >= nearest) continue;
        vec3 p = o + rd*capT;
        if (i == 0 ? p.y > -halfHeight : p.y < halfHeight) continue;
        nearest = capT;
        normal = capNormal;
        found = true;
    }

    if (found) t = nearest;
    return found;
}

/// Cone: apex on the local +y end, circular base of `radius` at -halfHeight. Closed with a
/// base disc, so a view from below does not see through the primitive.
bool IntersectCone (vec3 ro, vec3 rd, vec3 center, float radius, float halfHeight, out float t, out vec3 normal) {
    t = -1.0; normal = vec3(0.0);
    vec3 o = ro - center;
    float nearest = 1e20;
    bool found = false;

    /// Side: x^2 + z^2 = (k*(halfHeight - y))^2, k = radius / (2*halfHeight).
    float height = max(halfHeight, 1e-4);
    float k = radius/(2.0*height);
    float k2 = k*k;
    float a = dot(rd.xz, rd.xz) - k2*rd.y*rd.y;
    float b = dot(o.xz, rd.xz) + k2*rd.y*(height - o.y);
    float c = dot(o.xz, o.xz) - k2*(height - o.y)*(height - o.y);
    if (abs(a) > 1e-8) {
        float disc = b*b - a*c;
        if (disc >= 0.0) {
            float root = sqrt(disc);
            for (int i = 0; i < 2; i++) {
                float candidate = i == 0 ? (-b - root)/a : (-b + root)/a;
                if (candidate < EPS || candidate >= nearest) continue;
                float y = o.y + rd.y*candidate;
                if (abs(y) > height) continue;
                vec3 p = o + rd*candidate;
                nearest = candidate;
                normal = normalize(vec3(p.x, k2*(height - y), p.z));
                found = true;
            }
        }
    }

    /// Base disc at y = -halfHeight.
    if (abs(rd.y) > 1e-8) {
        float candidate = (-height - o.y)/rd.y;
        if (candidate >= EPS && candidate < nearest) {
            vec3 p = o + rd*candidate;
            if (dot(p.xz, p.xz) <= radius*radius) {
                nearest = candidate;
                normal = vec3(0.0, -1.0, 0.0);
                found = true;
            }
        }
    }

    if (found) t = nearest;
    return found;
}

/// Slab test of the ray against a BVH node's box; `maxT` prunes boxes the ray only reaches
/// behind an already found hit.
bool RayBox (vec3 ro, vec3 rd, vec3 bmin, vec3 bmax, float maxT) {
    vec3 inv = 1.0/rd;
    vec3 t0 = (bmin - ro)*inv;
    vec3 t1 = (bmax - ro)*inv;
    vec3 near3 = min(t0, t1);
    vec3 far3 = max(t0, t1);
    float near = max(max(near3.x, near3.y), near3.z);
    float far = min(min(far3.x, far3.y), far3.z);
    return far >= max(near, 0.0) && near <= maxT;
}

/// Triangle mesh: walk the mesh's BVH in local space and return the nearest triangle hit.
/// The barycentric normal is interpolated, matching the raster path's smooth shading; the
/// interpolated vertex UV is returned through `uv` so textured models sample real UVs
/// instead of the analytic projection.
bool IntersectMesh (vec3 ro, vec3 rd, int slot, int nodeBase,
    out float t, out vec3 normal, out vec3 biasNormal, out vec2 uv) {
    t = -1.0; normal = vec3(0.0); biasNormal = vec3(0.0); uv = vec2(0.0);
    int stack[40];
    int stackCount = 0;
    int node = nodeBase;
    float best = 1e20;
    int bestTriangle = -1;
    float bestU = 0.0;
    float bestV = 0.0;

    for (int iteration = 0; iteration < 1024; iteration++) {
        vec4 nodeMin = MeshTexel(slot, node);
        vec4 nodeMax = MeshTexel(slot, node + 1);
        if (RayBox(ro, rd, nodeMin.xyz, nodeMax.xyz, best)) {
            /// A negative w marks a leaf carrying its (negated) triangle count; a positive w is
            /// the right child index of an internal node.
            if (nodeMax.w < 0.0) {
                int count = int(-nodeMax.w + 0.5);
                int start = int(nodeMin.w + 0.5);
                for (int k = 0; k < count; k++) {
                    int triangle = start + k;
                    int base = triangle*6;
                    vec3 p0 = MeshTexel(slot, base + 0).xyz;
                    vec3 p1 = MeshTexel(slot, base + 2).xyz;
                    vec3 p2 = MeshTexel(slot, base + 4).xyz;
                    /// Moller-Trumbore, two-sided: proxies never cull, so a model with flipped
                    /// winding still traces correctly and the normal is flipped after the hit.
                    vec3 edge1 = p1 - p0;
                    vec3 edge2 = p2 - p0;
                    vec3 h = cross(rd, edge2);
                    float determinant = dot(edge1, h);
                    if (abs(determinant) < 1e-10) continue;
                    float inverse = 1.0/determinant;
                    vec3 s = ro - p0;
                    float u = inverse*dot(s, h);
                    if (u < 0.0 || u > 1.0) continue;
                    vec3 q = cross(s, edge1);
                    float v = inverse*dot(rd, q);
                    if (v < 0.0 || u + v > 1.0) continue;
                    float candidate = inverse*dot(edge2, q);
                    if (candidate <= EPS || candidate >= best) continue;
                    best = candidate;
                    bestTriangle = triangle;
                    bestU = u;
                    bestV = v;
                }
            } else {
                if (stackCount < 40) stack[stackCount++] = int(nodeMax.w + 0.5);
                node = int(nodeMin.w + 0.5);
                continue;
            }
        }
        if (stackCount == 0) break;
        node = stack[--stackCount];
    }

    if (bestTriangle < 0) return false;
    int base = bestTriangle*6;
    vec4 position0 = MeshTexel(slot, base + 0);
    vec4 normal0 = MeshTexel(slot, base + 1);
    vec4 position1 = MeshTexel(slot, base + 2);
    vec4 normal1 = MeshTexel(slot, base + 3);
    vec4 position2 = MeshTexel(slot, base + 4);
    vec4 normal2 = MeshTexel(slot, base + 5);
    float w = 1.0 - bestU - bestV;
    normal = normalize(normal0.xyz*w + normal1.xyz*bestU + normal2.xyz*bestV);
    /// Offset normal (ray origins only): the interpolated shading normal can point well off
    /// the surface around sharp features, so a shadow/reflection ray started along it can
    /// begin below a neighbouring triangle (dark acne patches). The geometric face normal
    /// always leaves the surface.
    biasNormal = normalize(cross(position1.xyz - position0.xyz, position2.xyz - position0.xyz));
    if (dot(biasNormal, rd) > 0.0) biasNormal = -biasNormal;
    uv = vec2(position0.w, normal0.w)*w + vec2(position1.w, normal1.w)*bestU + vec2(position2.w, normal2.w)*bestV;
    t = best;
    return true;
}

bool IntersectLocal (int kind, vec3 ro, vec3 rd, vec3 center, vec3 extents,
    int meshSlot, int meshNodeBase, out float t, out vec3 normal, out vec3 biasNormal, out vec2 uv, out bool hasUV) {
    t = -1.0; normal = vec3(0.0); biasNormal = vec3(0.0); uv = vec2(0.0); hasUV = false;
    bool hit;
    if (kind == KIND_SPHERE) hit = IntersectSphere(ro, rd, center, extents.x, t, normal);
    else if (kind == KIND_BOX) hit = IntersectBox(ro, rd, center, extents, t, normal);
    else if (kind == KIND_CYLINDER) hit = IntersectCylinder(ro, rd, center, extents.x, extents.y, t, normal);
    else if (kind == KIND_TORUS) hit = IntersectTorus(ro, rd, center, extents.x, extents.y, t, normal);
    else if (kind == KIND_CAPSULE) hit = IntersectCapsule(ro, rd, center, extents.x, extents.y, t, normal);
    else if (kind == KIND_CONE) hit = IntersectCone(ro, rd, center, extents.x, extents.y, t, normal);
    else if (kind == KIND_MESH) {
        if (!IntersectMesh(ro, rd, meshSlot, meshNodeBase, t, normal, biasNormal, uv)) return false;
        hasUV = true;
        return true;
    } else if (kind == KIND_PLANE) {
        if (abs(rd.y) < 1e-8) return false;
        float planeT = (center.y - ro.y)/rd.y;
        if (planeT <= EPS) return false;
        /// The local plane is finite: without this a small quad would swallow the whole
        /// lower half of the frame as an endless ground plane.
        vec3 planePoint = ro + rd*planeT;
        if (extents.x < abs(planePoint.x - center.x)) return false;
        if (extents.z < abs(planePoint.z - center.z)) return false;
        t = planeT;
        normal = vec3(0.0, rd.y < 0.0 ? 1.0 : -1.0, 0.0);
        hit = true;
    } else {
        return false;
    }
    if (!hit) return false;
    biasNormal = normal; /// Analytic surfaces: the shading normal is the true surface normal.
    return true;
}

Hit TraceScene (Ray ray) {
    Hit best;
    best.hit = false;
    best.t = 1e20;
    best.position = vec3(0.0);
    best.normal = vec3(0.0, 1.0, 0.0);
    best.biasNormal = vec3(0.0, 1.0, 0.0);
    best.albedo = vec3(0.0);
    best.emissive = vec3(0.0);
    best.smoothness = 0.0;
    best.metallic = 0.0;
    best.alpha = 1.0;

    for (int i = 0; i < uObjectCount; i++) {
        if (ProxyMissed(ray, i)) continue;

        int kind = ProxyKind(i);
        vec3 center = ProxyCenter(i);
        vec3 extents = ProxyExtents(i);
        mat4 invModel = ProxyInvModel(i);

        /// Transform into the object's local space and normalize there: every intersection
        /// routine assumes a unit direction. The result is scaled back to world distance, which
        /// keeps `t` comparable across objects with different model scales.
        vec3 ro = (invModel*vec4(ray.origin, 1.0)).xyz;
        vec3 rawDirection = (invModel*vec4(ray.direction, 0.0)).xyz;
        float directionLength = length(rawDirection);
        if (directionLength < 1e-8) continue;
        vec3 rd = rawDirection/directionLength;
        float t;
        vec3 localNormal;
        vec3 localBiasNormal;
        vec2 localUV;
        bool hasUV;
        if (!IntersectLocal(kind, ro, rd, center, extents,
                ProxyMeshSlot(i), ProxyMeshNodeBase(i), t, localNormal, localBiasNormal, localUV, hasUV)) continue;
        vec3 localHit = ro + rd*t;
        t /= directionLength;
        /// Ties go to the later proxy: the raster path draws with GL_LEQUAL, so a decal or
        /// material tile lying exactly on another surface replaces it by draw order. The
        /// offsets baked into decal meshes are far below depth-buffer precision but float32
        /// rays resolve them, so anything within a relative epsilon also counts as a tie —
        /// otherwise the multi-material plane traced as its black base sub-mesh everywhere.
        if (t <= EPS) continue;
        if (best.hit && t - best.t > 1e-5*max(t, 1.0)) continue;

        best.hit = true;
        best.t = t;
        best.position = ray.origin + ray.direction*t;
        /// (M^-1)^T maps local normals to world space for any affine transform
        best.normal = normalize(transpose(mat3(invModel))*localNormal);
        best.biasNormal = normalize(transpose(mat3(invModel))*localBiasNormal);
        best.albedo = ProxyColor(i);
        /// Same combine as Lit3: albedo = uColor * texture sample.
        int textureSlot = ProxyTextureSlot(i);
        float texelAlpha = 1.0;
        if (textureSlot >= 0) {
            vec2 uv = hasUV ? localUV : ProxyUV(i, localHit, localNormal);
            vec4 texel = SampleProxyTexture(textureSlot, uv);
            best.albedo *= texel.rgb;
            texelAlpha = texel.a;
        }
        best.alpha = ProxyTransparent(i) > 0.5 ? clamp(ProxyAlpha(i)*texelAlpha, 0.0, 1.0) : 1.0;
        best.emissive = ProxyEmissive(i);
        best.smoothness = ProxySmoothness(i);
        best.metallic = ProxyMetallic(i);
    }
    return best;
}

bool Occluded (Ray ray) {
    for (int i = 0; i < uObjectCount; i++) {
        if (ProxyMissed(ray, i)) continue;
        if (ProxyKind(i) == KIND_PLANE) continue;

        vec3 center = ProxyCenter(i);
        vec3 extents = ProxyExtents(i);
        mat4 invModel = ProxyInvModel(i);

        vec3 ro = (invModel*vec4(ray.origin, 1.0)).xyz;
        vec3 rawDirection = (invModel*vec4(ray.direction, 0.0)).xyz;
        float directionLength = length(rawDirection);
        if (directionLength < 1e-8) continue;
        vec3 rd = rawDirection/directionLength;
        float t;
        vec3 localNormal;
        vec3 localBiasNormal;
        vec2 localUV;
        bool hasUV;
        if (!IntersectLocal(ProxyKind(i), ro, rd, center, extents,
                ProxyMeshSlot(i), ProxyMeshNodeBase(i), t, localNormal, localBiasNormal, localUV, hasUV) || t <= EPS) continue;

        /// Transparent materials cast shadows only where they are actually opaque: sample the
        /// texture alpha the same way the primary hit does, so the holes in a cut-out plane
        /// let the sun through like the raster path's blended surface suggests.
        if (ProxyTransparent(i) > 0.5) {
            vec3 localHit = ro + rd*t;
            int slot = ProxyTextureSlot(i);
            float alpha = ProxyAlpha(i);
            vec2 uv = hasUV ? localUV : ProxyUV(i, localHit, localNormal);
            if (slot >= 0) alpha *= SampleProxyTexture(slot, uv).a;
            if (alpha < 0.5) continue;
        }
        return true;
    }
    return false;
}

vec3 Shade (Hit hit, Ray ray, vec3 normal) {
    /// uSunDir is the direction the light travels (sun -> scene), same convention as uSunLightDir
    vec3 toLight = normalize(-uSunDir);
    float ndl = max(dot(normal, toLight), 0.0);
    float shadow = 1.0;
    if (ndl > 0.0) {
        /// Offset along the geometric normal (== shading normal except on meshes, where the
        /// interpolated normal can dip below the surface and cause acne), scaled with the hit
        /// distance so grazing rays on distant geometry clear the surface too.
        Ray shadowRay = Ray(hit.position + hit.biasNormal*max(EPS*4.0, hit.t*1e-3), toLight);
        if (Occluded(shadowRay)) shadow = 0.0;
    }

    /// Same smoothness -> roughness mapping as the raster shader. The old mapping put all
    /// reflection below smoothness 0.5 at exactly zero, which turned the materials grid into
    /// flat black cells instead of following the smooth/matte row.
    float rough = clamp(1.0 - hit.smoothness, 0.045, 1.0);
    float alpha = rough*rough;
    vec3 V = -ray.direction;
    float NoV = max(dot(normal, V), 1e-3);
    vec3 F0 = mix(vec3(0.04), hit.albedo, hit.metallic);

    vec3 sun = uSunColor*uSunIntensity;
    vec3 ambient = Ambient(normal);
    vec3 diffuse = hit.albedo*(ambient + sun*ndl*shadow)*(1.0 - hit.metallic);

    /// Single-sample GGX: no area-light widening, but the highlight responds to smoothness
    /// the same way the raster shader does.
    vec3 halfway = normalize(toLight + V);
    float NoH = max(dot(normal, halfway), 0.0);
    float denom = NoH*NoH*(alpha*alpha - 1.0) + 1.0;
    float D = alpha*alpha/(PI*denom*denom + 1e-6);
    float Vis = 0.25/max(NoV*max(ndl, 1e-4), 1e-4);
    float VoH = max(dot(V, halfway), 0.0);
    vec3 F = F0 + (1.0 - F0)*pow(1.0 - VoH, 5.0);
    vec3 specular = D*Vis*F*(ndl > 0.0 ? ndl : 0.0)*sun*shadow;

    return diffuse + specular;
}

/// Distance to the primary (camera) hit, or -1 when the primary ray misses the scene.
float gPrimaryHitT = -1.0;

vec3 Trace (Ray initialRay) {
    vec3 radiance = vec3(0.0);
    vec3 throughput = vec3(1.0);
    Ray ray = initialRay;
    bool primaryHitFound = false;

    for (int bounce = 0; bounce < 4; bounce++) {
        if (bounce >= uMaxBounces) break;

        /// Semi-transparent surfaces (the textured plane, glass) blend front to back before
        /// the ray reaches an opaque surface. Fully transparent texels are simply skipped.
        Hit hit;
        bool missed = false;
        for (int pass = 0; pass < 8; pass++) {
            hit = TraceScene(ray);
            if (!hit.hit) { missed = true; break; }
            if (hit.alpha >= 0.999) break;

            vec3 alphaNormal = hit.normal;
            if (dot(alphaNormal, ray.direction) > 0.0) alphaNormal = -alphaNormal;
            radiance += throughput*Shade(hit, ray, alphaNormal)*hit.alpha;
            throughput *= (1.0 - hit.alpha);
            if (max(throughput.r, max(throughput.g, throughput.b)) < 0.02) { missed = true; break; }
            /// Step past the surface without treating it as a reflection bounce.
            ray = Ray(hit.position + ray.direction*EPS*4.0, ray.direction);
        }
        /// A stack of transparent surfaces that never reaches an opaque one behaves like a miss.
        if (!missed && hit.alpha < 0.999) missed = true;

        /// Only opaque hits write depth: raster transparents have DepthWrite off, so gizmos
        /// stay visible through them in both render paths.
        if (bounce == 0 && !missed && !primaryHitFound) {
            gPrimaryHitT = hit.t;
            primaryHitFound = true;
        }
        if (missed) {
            if (bounce == 0 && uUseFallback == 1)
                radiance += throughput*textureLod(uFallback, gScreenUV, 0.0).rgb;
            else
                radiance += throughput*SkyColor(ray.direction);
            break;
        }

        vec3 normal = hit.normal;
        if (dot(normal, ray.direction) > 0.0) normal = -normal;

        vec3 view = -ray.direction;
        float cosView = max(dot(normal, view), 0.0);
        float fresnel = 0.04 + 0.96*pow(1.0 - cosView, 5.0);
        /// Smoothness scales the mirror response instead of clipping it at 0.5: a 0-smoothness
        /// surface keeps its diffuse color, a 1-smoothness surface reflects like the raster path.
        float reflectionWeight = clamp(mix(fresnel, 1.0, hit.metallic)*hit.smoothness, 0.0, 0.95);

        radiance += throughput*(Shade(hit, ray, normal)*(1.0 - reflectionWeight) + hit.emissive);

        if (reflectionWeight < 0.02) break;

        vec3 reflected = reflect(ray.direction, normal);
        throughput *= mix(vec3(1.0), hit.albedo, hit.metallic)*reflectionWeight;
        ray = Ray(hit.position + hit.biasNormal*EPS*2.0, reflected);

        if (max(throughput.r, max(throughput.g, throughput.b)) < 0.02) break;
    }
    return radiance;
}

void main () {
    vec2 uv = (gl_FragCoord.xy/uResolution)*2.0 - 1.0;
    int samples = max(uSamples, 1);
    vec3 color = vec3(0.0);
    vec3 lastDir = vec3(0.0, 0.0, 1.0);

    FragDepth = 1.0;
    for (int s = 0; s < 4; s++) {
        if (s >= samples) break;
        vec2 jitter = samples == 1
            ? vec2(0.0)
            : vec2(Hash(gl_FragCoord.xy + float(s)*7.3), Hash(gl_FragCoord.xy + float(s)*3.1 + 1.7))*2.0 - 1.0;
        vec2 ndc = uv + jitter*0.5/uResolution;
        /// Same math as Raycast.ScreenPointToRay: unproject near/far and take the difference.
        /// The projection uses a [0,1] depth range (D3D-style), unlike the OpenGL [-1,1] default.
        vec4 nearPoint = uInvViewProj*vec4(ndc, 0.0, 1.0);
        vec4 farPoint = uInvViewProj*vec4(ndc, 1.0, 1.0);
        nearPoint /= nearPoint.w;
        farPoint /= farPoint.w;
        vec3 dir = normalize(farPoint.xyz - nearPoint.xyz);
        lastDir = dir;
        if (uDebug == 1) { FragColor = vec4(dir*0.5 + 0.5, 1.0); return; }
        if (uDebug == 2) {
            Hit hit = TraceScene(Ray(uCamPos, dir));
            FragColor = vec4(vec3(hit.hit ? hit.t/40.0 : 0.0), 1.0);
            return;
        }
        if (uDebug == 3) {
            /// Albedo after texture sampling, to check projected UVs.
            Hit hit = TraceScene(Ray(uCamPos, dir));
            FragColor = vec4(hit.hit ? hit.albedo : vec3(0.0), 1.0);
            return;
        }
        if (uDebug == 4) {
            /// Raw sample of proxy texture slot 0 across the screen: shows which texture unit
            /// the sampler actually reads.
            FragColor = vec4(SampleProxyTexture(0, vUV).rgb, 1.0);
            return;
        }
        color += Trace(Ray(uCamPos, dir));
    }

    /// The depth attachment must hold the same value the rasterizer would write for that
    /// surface: clip z/w in [0,1] (this projection's range) remapped through the default
    /// glDepthRange of [0,1]. Mismatch here makes gizmos float in front of geometry.
    if (0.0 < gPrimaryHitT) {
        vec4 clip = uViewProj*vec4(uCamPos + lastDir*gPrimaryHitT, 1.0);
        FragDepth = clamp(clip.z/clip.w*0.5 + 0.5, 0.0, 1.0);
    }

    FragColor = vec4(max(color/samples, vec3(0.0)), 1.0);
}
""";

    private static readonly string ResolveSource = """
#version 330 core
in vec2 vUV;
out vec4 FragColor;
uniform sampler2D uScene;
uniform sampler2D uDepth;
uniform vec2 uTexel;
void main () {
    /// Upscale the traced depth so overlays (gizmo grid/axes) depth-test against geometry.
    /// Sampled with nearest filtering: interpolating across a silhouette would invent
    /// surfaces between the object and the background.
    gl_FragDepth = clamp(texture(uDepth, vUV).r, 0.0, 1.0);

    /// Edge-aware 5x5 denoise; the linear texture filter does the upscale.
    vec3 center = texture(uScene, vUV).rgb;
    vec3 sum = center;
    float weightSum = 1.0;
    for (int y = -2; y <= 2; y++) {
        for (int x = -2; x <= 2; x++) {
            if (x == 0 && y == 0) continue;
            vec3 sampleColor = texture(uScene, vUV + vec2(x, y)*uTexel).rgb;
            vec3 difference = sampleColor - center;
            float spatial = exp(-0.35*float(x*x + y*y));
            float range = exp(-dot(difference, difference)*25.0);
            float weight = spatial*range;
            sum += sampleColor*weight;
            weightSum += weight;
        }
    }
    FragColor = vec4(sum/weightSum, 1.0);
}
""";

    public RayTracer () {
        _shader = new Shader(VertexSource, TraceSource, "RayTrace", false, true);
        _resolveShader = new Shader(VertexSource, ResolveSource, "RayTraceResolve", false, true);

        GL gl = Renderer.GL;
        _proxyTexture = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, _proxyTexture);
        unsafe {
            gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba32f, ProxyFields, MaxObjects, 0,
                PixelFormat.Rgba, PixelType.Float, null);
        }
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.Nearest);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Nearest);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)GLEnum.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)GLEnum.ClampToEdge);
        gl.BindTexture(TextureTarget.Texture2D, 0);

        /// Give the sampler uniforms explicit units: the default material path is not used here.
        _shader.Use();
        _shader.SetInt("uSkybox", 0);
        _shader.SetInt("uObjects", 1);
        /// Proxy albedo textures take the units after the skybox and the proxy field texture.
        /// SetInt takes the *unit index* here, not the GL_TEXTURE2 constant.
        for (int i = 0; i < MaxProxyTextures; i++)
            _shader.SetInt("uProxyTex" + i, 2 + i);
    }

    /// <param name="fallbackTexture">Optional raster scene color drawn underneath this frame;
    /// rays that miss the proxy scene take that pixel instead of the background. 0 = sky.</param>
    public void Render (PostProcessStack stack, IReadOnlyList<RenderData> items, int itemLimit, int width, int height, RenderSettings settings, uint fallbackTexture = 0) {
        if (width <= 0 || height <= 0) return;

        EnsureTargets(width, height, settings.RTScale);
        /// With the raster fallback underneath, models the tracer can only approximate as a
        /// box step out of the proxy scene: the ray passes through and the fallback shows
        /// their real rendering instead of a black box.
        int objectCount = CollectProxies(items, itemLimit, settings.RTRasterFallback);

        GL gl = Renderer.GL;
        gl.Disable(EnableCap.DepthTest);
        gl.Disable(EnableCap.CullFace);
        gl.Disable(EnableCap.Blend);
        gl.Disable(EnableCap.ScissorTest);
        gl.ColorMask(true, true, true, true);
        gl.DepthMask(false);

        /// Rays are built from the same view*projection the raster pass uses, so the traced
        /// image lines up with gizmos and picking without touching the camera component.
        Matrix4x4 view = Renderer.Instance.m4x4_View;
        Matrix4x4 projection = Renderer.Instance.m4x4_Projection;
        Matrix4x4.Invert(view*projection, out Matrix4x4 invViewProjection);
        Matrix4x4.Invert(view, out Matrix4x4 invView);
        Vector3 cameraPosition = Vector3.Transform(Vector3.Zero, invView);

        _shader.Use();
        /// Sampler units are set every frame: if the shader program was ever recompiled (the
        /// editor reloads changed shaders), the constructor-time values would be gone and every
        /// sampler would fall back to unit 0 — the skybox. The value is the texture *unit index*,
        /// not the GL_TEXTURE2 constant (33986 would be out of range and clamp to 0).
        _shader.SetInt("uSkybox", 0);
        _shader.SetInt("uObjects", 1);
        for (int i = 0; i < MaxProxyTextures; i++)
            _shader.SetInt("uProxyTex" + i, 2 + i);
        _shader.SetVector2("uResolution", _width, _height);
        _shader.SetVector3("uCamPos", cameraPosition);
        _shader.SetMatrix4x4("uInvViewProj", invViewProjection);
        _shader.SetMatrix4x4("uViewProj", view*projection);

        _shader.SetInt("uObjectCount", objectCount);
        if (0 < objectCount) {
            /// Upload only the filled proxies. Field-major layout: 9 RGBA texels per proxy,
            /// indexed as texelFetch(field, proxy) in the trace shader.
            gl.ActiveTexture(TextureUnit.Texture1);
            gl.BindTexture(TextureTarget.Texture2D, _proxyTexture);
            unsafe {
                fixed (float* data = _proxyData) {
                    gl.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, ProxyFields, (uint)objectCount,
                        PixelFormat.Rgba, PixelType.Float, data);
                }
            }
            _shader.SetInt("uObjects", 1);
        }

        SunLight? sun = Lighting.MainLight;
        Vector3 sunDirection = sun is not null ? Mathf.QuaternionToDirection(sun.Rotation) : new Vector3(0f, 1f, 0f);
        _shader.SetVector3("uSunDir", sunDirection);
        _shader.SetVector3("uSunColor", sun?.Color ?? Vector3.One);
        _shader.SetFloat("uSunIntensity", sun?.Enabled == true ? sun.Intensity : 0f);
        _shader.SetVector3("uAmbientColor", Lighting.AmbientColor);
        _shader.SetFloat("uAmbientIntensity", Lighting.AmbientIntensity);
        _shader.SetInt("uAmbientMode", (int)Lighting.Ambient);
        _shader.SetVector3("uAmbientTop", Lighting.AmbientTop);
        _shader.SetVector3("uAmbientBottom", Lighting.AmbientBottom);
        _shader.SetInt("uMaxBounces", Math.Clamp(settings.RTBounces, 1, 4));
        _shader.SetInt("uSamples", Math.Clamp(settings.RTSamples, 1, 4));
        _shader.SetInt("uDebug", DebugView);

        Skybox? sky = Renderer.Instance.Skybox;
        bool hasSky = sky is not null && sky.PrefilteredHandle != 0 && Constants.renderSkybox;
        if (hasSky) {
            gl.ActiveTexture(TextureUnit.Texture0);
            gl.BindTexture(TextureTarget.Texture2D, sky!.PrefilteredHandle);
            _shader.SetFloat("uMaxReflectionLod", sky.MaxLod);
            float intensity = sun is not null && sun.Enabled ? sun.Intensity : 1f;
            _shader.SetFloat("uSkyIntensity", Lighting.ReflectionIntensity*intensity);
        } else {
            _shader.SetFloat("uSkyIntensity", 0f);
        }

        /// Proxy albedo textures, in the order CollectProxies assigned their slots.
        for (int i = 0; i < _proxyTextureCount; i++) {
            gl.ActiveTexture((TextureUnit)((int)TextureUnit.Texture2 + i));
            gl.BindTexture(TextureTarget.Texture2D, _proxyTextures[i]);
        }

        /// Mesh proxy BVH textures. A slot keeps its texture every frame; slots that were not
        /// used this frame still bind their (persistent) texture, which is only sampled for
        /// proxies whose mesh slot matches.
        for (int i = 0; i < MaxMeshTextures; i++) {
            gl.ActiveTexture((TextureUnit)((int)TextureUnit.Texture0 + MeshTextureUnit + i));
            gl.BindTexture(TextureTarget.Texture2D, i < _activeMeshProxies.Count ? _activeMeshProxies[i].Texture : 0);
            _shader.SetInt("uMesh" + i, MeshTextureUnit + i);
        }

        /// Raster fallback (unit 10 is past the proxy slot range). Binding 0 still samples
        /// black, but the shader only reads it when the toggle is on.
        gl.ActiveTexture((TextureUnit)((int)TextureUnit.Texture0 + FallbackTextureUnit));
        gl.BindTexture(TextureTarget.Texture2D, fallbackTexture);
        _shader.SetInt("uFallback", FallbackTextureUnit);
        _shader.SetInt("uUseFallback", fallbackTexture != 0 ? 1 : 0);
        gl.ActiveTexture(TextureUnit.Texture0);

        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        gl.Viewport(0, 0, (uint)_width, (uint)_height);
        gl.BindVertexArray(PostProcessStack.QuadVAO);
        gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
        gl.BindVertexArray(0);

        /// Resolve + denoise into the view's scene color target (the full-res HDR buffer that the
        /// tonemap pass reads). Depth is cleared so leftover raster depth can't leak into overlays,
        /// then rebuilt from the traced primary hits so gizmos are occluded with RT on too.
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, stack.SceneFbo);
        gl.DrawBuffer(GLEnum.ColorAttachment0);
        gl.Viewport(0, 0, (uint)width, (uint)height);
        gl.Clear((uint)ClearBufferMask.DepthBufferBit);

        _resolveShader.Use();
        gl.ActiveTexture(TextureUnit.Texture0);
        gl.BindTexture(TextureTarget.Texture2D, _color);
        gl.ActiveTexture(TextureUnit.Texture1);
        gl.BindTexture(TextureTarget.Texture2D, _depth);
        _resolveShader.SetInt("uScene", 0);
        _resolveShader.SetInt("uDepth", 1);
        _resolveShader.SetVector2("uTexel", 1f/_width, 1f/_height);

        /// gl_FragDepth only reaches the buffer while depth writes are on; depth testing can
        /// stay "always pass" since the resolve covers every pixel anyway.
        gl.Enable(EnableCap.DepthTest);
        gl.DepthFunc(DepthFunction.Always);
        gl.DepthMask(true);
        gl.BindVertexArray(PostProcessStack.QuadVAO);
        gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
        gl.BindVertexArray(0);
        gl.DepthMask(false);
        gl.Disable(EnableCap.DepthTest);
        /// The resolve wrote depth with "always pass"; restore the engine-wide default or the
        /// gizmo pass inherits "always" and draws the grid and axes through every object (RT only).
        gl.DepthFunc(DepthFunction.Lequal);

        Renderer.Instance.Stats.DrawCalls += 2;
    }

    private void EnsureTargets (int width, int height, float scale) {
        int w = Math.Max(8, (int)MathF.Round(width*Math.Clamp(scale, 0.1f, 1f)));
        int h = Math.Max(8, (int)MathF.Round(height*Math.Clamp(scale, 0.1f, 1f)));
        if (_fbo != 0 && w == _width && h == _height) return;

        DisposeTargets();
        _width = w;
        _height = h;

        GL gl = Renderer.GL;
        _color = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, _color);
        unsafe {
            gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba16f, (uint)w, (uint)h, 0,
                PixelFormat.Rgba, PixelType.Float, null);
        }
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)GLEnum.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)GLEnum.ClampToEdge);

        /// Primary-hit depth as a second color output; the resolve pass turns it into real
        /// depth in the editor's scene target, where gizmos depth-test against it.
        _depth = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, _depth);
        unsafe {
            gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.R32f, (uint)w, (uint)h, 0,
                PixelFormat.Red, PixelType.Float, null);
        }
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.Nearest);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Nearest);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)GLEnum.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)GLEnum.ClampToEdge);

        _fbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, _color, 0);
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment1,
            TextureTarget.Texture2D, _depth, 0);
        gl.DrawBuffers(new[] { GLEnum.ColorAttachment0, GLEnum.ColorAttachment1 });
        if (gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer) != GLEnum.FramebufferComplete)
            Log.log("RayTrace FBO incomplete");
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    /// <summary>Fills the proxy arrays from the frame's render queue; returns the object count.</summary>
    private int CollectProxies (IReadOnlyList<RenderData> items, int itemLimit, bool skipUnknown = false) {
        int count = 0;
        _proxyTextureCount = 0;
        _frame++;
        _activeMeshProxies.Clear();
        int limit = ProxyOnly >= 0 ? Math.Min(itemLimit, items.Count) : Math.Min(Math.Min(itemLimit, items.Count), ProxyCap);
        for (int i = 0; i < limit; i++) {
            if (ProxyOnly >= 0 && i != ProxyOnly) continue;
            RenderData data = items[i];
            Mesh? mesh = data.mesh;
            Material? material = data.material;
            if (mesh is null || material is null) continue;
            if (material.shader is null) continue;
            /// UI/gizmo passes are drawn as overlays on top of the traced image, never as scene
            /// proxies. Transparent materials have no alpha in the tracer, but leaving them out
            /// made whole objects (the textured plane, reflection-group meshes) vanish.
            if (material.Pass is RenderPass.UI or RenderPass.Gizmo) continue;

            /// The reflection material is an unlit skybox mirror in the raster path; in the
            /// tracer the equivalent is a white, fully metallic, nearly smooth surface.
            bool mirror = material.shader.Name.Contains("Reflection", StringComparison.OrdinalIgnoreCase)
                || (material.Path?.Contains("Reflection", StringComparison.OrdinalIgnoreCase) ?? false);
            Vector3 proxyColor = mirror ? Vector3.One : material.Get(Shader.uColor, Vector3.One);
            float proxySmoothness = mirror ? 0.98f : material.Get(Shader.uSmoothness, 0.5f);
            float proxyMetallic = mirror ? 1f : material.Get(Shader.uMetallic, 0f);

            /// Albedo texture in one of the tracer's fixed sampler slots. The slot is stored in
            /// the proxy and sampled with projected UVs, so the textured plane no longer traces
            /// as a flat white rectangle.
            int textureSlot = -1;
            if (material.textures.TryGetValue(Shader.uTexture, out Texture? texture)
                && texture is not null && texture.Handle != 0)
                textureSlot = FindProxyTextureSlot(texture.Handle);

            /// Sub-mesh items (OBJ usemtl groups) each need their own proxy volume. Sharing the
            /// whole-mesh AABB made every sub-mesh a duplicate of the same primitive, so a
            /// multi-material plane traced as one material across the entire surface.
            AABB bounds = data.indexCount > 0 && data.indexCount < mesh.IndexCount
                ? SubMeshBounds(mesh, data.indexOffset, data.indexCount)
                : mesh.LocalAABB;
            Vector3 size = bounds.Max - bounds.Min;
            if (size.X <= 0f && size.Y <= 0f && size.Z <= 0f) continue;

            Primitive kind = Classify(mesh);
            /// Meshes with no analytic shape are traced as real triangles when their BVH fits
            /// in a proxy texture. Only without that data does the raster fallback own them.
            MeshProxy? meshProxy = null;
            if (kind == Primitive.Unknown) {
                meshProxy = GetMeshProxy(mesh, data);
                if (meshProxy is not null) kind = Primitive.Mesh;
                else if (skipUnknown) continue;
            }
            Vector3 center = (bounds.Min + bounds.Max)*0.5f;
            Vector3 half = size*0.5f;
            Vector3 extents;
            switch (kind) {
                case Primitive.Sphere:
                    extents = new Vector3(MathF.Max(half.X, MathF.Max(half.Y, half.Z)));
                    break;
                case Primitive.Cylinder:
                    extents = new Vector3(MathF.Max(half.X, half.Z), half.Y, 0f);
                    break;
                case Primitive.Capsule: {
                    /// extents.x = radius, extents.y = the cylinder segment's half height; the
                    /// source mesh's AABB half height includes the two hemispherical caps.
                    float radius = MathF.Max(half.X, half.Z);
                    extents = new Vector3(radius, MathF.Max(half.Y - radius, 0f), 0f);
                    break;
                }
                case Primitive.Cone:
                    extents = new Vector3(MathF.Max(half.X, half.Z), half.Y, 0f);
                    break;
                case Primitive.Torus: {
                    float tube = half.Y;
                    float major = MathF.Max(half.X, half.Z) - tube;
                    extents = new Vector3(MathF.Max(major, tube*0.05f), MathF.Max(tube, 0.001f), 0f);
                    break;
                }
                case Primitive.Plane:
                    extents = half;
                    break;
                default:
                    extents = half;
                    break;
            }

            if (!Matrix4x4.Invert(data.model, out Matrix4x4 inverse)) continue;

            WorldBounds(bounds, data.model, out Vector3 worldCenter, out float worldRadius);

            int field = count*ProxyFields*4;
            _proxyData[field + 0] = center.X;
            _proxyData[field + 1] = center.Y;
            _proxyData[field + 2] = center.Z;
            /// Unknown meshes trace as their box fallback when the raster fallback is off.
            /// Meshes without proxy data fall back to their box.
            _proxyData[field + 3] = (int)(kind == Primitive.Unknown ? Primitive.Box : kind);

            _proxyData[field + 4] = extents.X;
            _proxyData[field + 5] = extents.Y;
            _proxyData[field + 6] = extents.Z;
            _proxyData[field + 7] = proxySmoothness;

            _proxyData[field + 8] = proxyColor.X;
            _proxyData[field + 9] = proxyColor.Y;
            _proxyData[field + 10] = proxyColor.Z;
            _proxyData[field + 11] = proxyMetallic;

            Vector3 emissive = material.Get(Shader.uEmissive, Vector3.Zero);
            _proxyData[field + 12] = emissive.X;
            _proxyData[field + 13] = emissive.Y;
            _proxyData[field + 14] = emissive.Z;
            _proxyData[field + 15] = worldRadius;

            /// Transparent-pass materials blend in the tracer; the flag lives in the unused
            /// w of the world-center texel.
            bool transparent = material.Pass == RenderPass.Transparent;
            float proxyAlpha = transparent ? Math.Clamp(material.Get(Shader.uAlpha, 1f), 0f, 1f) : 1f;

            _proxyData[field + 16] = worldCenter.X;
            _proxyData[field + 17] = worldCenter.Y;
            _proxyData[field + 18] = worldCenter.Z;
            _proxyData[field + 19] = transparent ? 1f : 0f;

            /// Rows, not columns: these sixteen floats are exactly what glUniformMatrix4fv
            /// would receive, which the shader reads back as columns.
            _proxyData[field + 20] = inverse.M11;
            _proxyData[field + 21] = inverse.M12;
            _proxyData[field + 22] = inverse.M13;
            _proxyData[field + 23] = inverse.M14;
            _proxyData[field + 24] = inverse.M21;
            _proxyData[field + 25] = inverse.M22;
            _proxyData[field + 26] = inverse.M23;
            _proxyData[field + 27] = inverse.M24;
            _proxyData[field + 28] = inverse.M31;
            _proxyData[field + 29] = inverse.M32;
            _proxyData[field + 30] = inverse.M33;
            _proxyData[field + 31] = inverse.M34;
            _proxyData[field + 32] = inverse.M41;
            _proxyData[field + 33] = inverse.M42;
            _proxyData[field + 34] = inverse.M43;
            _proxyData[field + 35] = inverse.M44;

            /// Local AABB of the sub-mesh and the texture slot, used to project UVs.
            _proxyData[field + 36] = bounds.Min.X;
            _proxyData[field + 37] = bounds.Min.Y;
            _proxyData[field + 38] = bounds.Min.Z;
            _proxyData[field + 39] = textureSlot;

            _proxyData[field + 40] = size.X;
            _proxyData[field + 41] = size.Y;
            _proxyData[field + 42] = size.Z;
            _proxyData[field + 43] = proxyAlpha;

            /// Triangle-mesh proxy: sampler slot, BVH node base and count, triangle count.
            _proxyData[field + 44] = meshProxy?.Slot ?? -1;
            _proxyData[field + 45] = meshProxy?.NodeBase ?? 0;
            _proxyData[field + 46] = meshProxy?.NodeCount ?? 0;
            _proxyData[field + 47] = meshProxy?.TriangleCount ?? 0;

            count++;
            if (count >= MaxObjects) break;
        }
        return count;
    }

    /// <summary>Deduplicated texture slot for this frame, or -1 when the slot budget is full.</summary>
    private int FindProxyTextureSlot (uint handle) {
        for (int i = 0; i < _proxyTextureCount; i++)
            if (_proxyTextures[i] == handle) return i;
        if (_proxyTextureCount >= MaxProxyTextures) return -1;
        _proxyTextures[_proxyTextureCount] = handle;
        return _proxyTextureCount++;
    }

    /// <summary>Per-mesh triangle BVH texture, built on first use and cached until the tracer
    /// is disposed. Null when the mesh has no usable data or exceeds the proxy triangle cap.</summary>
    private MeshProxy? GetMeshProxy (Mesh mesh, in RenderData data) {
        MeshData? meshData = mesh.Data;
        if (meshData?.Vertices is null || meshData.Indices is null) return null;
        uint total = (uint)meshData.Indices.Length;
        if (total < 3) return null;

        uint offset = 0;
        uint count = total;
        if (data.indexCount > 0 && data.indexCount < total) {
            offset = data.indexOffset;
            count = data.indexCount;
        }
        if (offset > total || count > total - offset) {
            offset = 0;
            count = total;
        }
        count -= count % 3;
        if (count < 3) return null;

        var key = (mesh, offset, count);
        if (!_meshProxies.TryGetValue(key, out MeshProxy? proxy)) {
            proxy = BuildMeshProxy(meshData, offset, count);
            _meshProxies[key] = proxy;
        }
        return ActivateMeshProxy(proxy);
    }

    /// <summary>Binds a cached mesh proxy to one of the frame's sampler slots. Slots start
    /// from zero every frame, so meshes that leave the scene free theirs for others; the
    /// texture itself is built once and kept.</summary>
    private MeshProxy? ActivateMeshProxy (MeshProxy? proxy) {
        if (proxy is null || proxy.LastFrame == _frame) return proxy;
        if (_activeMeshProxies.Count >= MaxMeshTextures) return null;
        proxy.Slot = _activeMeshProxies.Count;
        proxy.LastFrame = _frame;
        _activeMeshProxies.Add(proxy);
        return proxy;
    }

    /// <summary>One BVH node: box bounds, then either (left child, right child) for an internal
    /// node or (triangle start, -triangle count) for a leaf.</summary>
    private struct MeshNode {
        public Vector3 Min;
        public Vector3 Max;
        public int LeftOrStart;
        /// <summary>Right child index when positive (children are never the root), negated
        /// triangle count when negative. Decoded from the sign in the trace shader.</summary>
        public int RightOrCount;
    }

    private sealed class CentroidComparer (Vector3[] centroids, int axis) : IComparer<int> {
        public int Compare (int a, int b) {
            float ca = axis switch { 0 => centroids[a].X, 1 => centroids[a].Y, _ => centroids[a].Z, };
            float cb = axis switch { 0 => centroids[b].X, 1 => centroids[b].Y, _ => centroids[b].Z, };
            return ca.CompareTo(cb);
        }
    }

    private MeshProxy? BuildMeshProxy (MeshData data, uint offset, uint count) {
        int triangleCount = (int)(count/3);
        if (triangleCount > MaxMeshTriangles) return null;

        Vertex[] vertices = data.Vertices;
        uint[] indices = data.Indices;
        Vector3[] triMin = new Vector3[triangleCount];
        Vector3[] triMax = new Vector3[triangleCount];
        Vector3[] centroids = new Vector3[triangleCount];
        for (int i = 0; i < triangleCount; i++) {
            uint i0 = indices[offset + (uint)i*3];
            uint i1 = indices[offset + (uint)i*3 + 1];
            uint i2 = indices[offset + (uint)i*3 + 2];
            if (i0 >= vertices.Length || i1 >= vertices.Length || i2 >= vertices.Length) continue;
            Vector3 p0 = vertices[i0].Position;
            Vector3 p1 = vertices[i1].Position;
            Vector3 p2 = vertices[i2].Position;
            triMin[i] = Vector3.Min(p0, Vector3.Min(p1, p2));
            triMax[i] = Vector3.Max(p0, Vector3.Max(p1, p2));
            centroids[i] = (p0 + p1 + p2)/3f;
        }

        List<MeshNode> nodes = new(triangleCount*2);
        int[] order = new int[triangleCount];
        for (int i = 0; i < triangleCount; i++) order[i] = i;
        BuildMeshNode(order, triMin, triMax, centroids, 0, triangleCount, 0, nodes);

        int triTexels = triangleCount*6;
        int nodeBase = triTexels;
        int totalTexels = nodeBase + nodes.Count*2;
        int height = Math.Max(1, (totalTexels + MeshTextureWidth - 1)/MeshTextureWidth);
        float[] buffer = new float[MeshTextureWidth*height*4];

        /// Triangles are written in BVH leaf order, so a leaf's range is contiguous.
        int texel = 0;
        for (int k = 0; k < triangleCount; k++) {
            int triangle = order[k];
            uint i0 = indices[offset + (uint)triangle*3];
            uint i1 = indices[offset + (uint)triangle*3 + 1];
            uint i2 = indices[offset + (uint)triangle*3 + 2];
            if (i0 >= vertices.Length || i1 >= vertices.Length || i2 >= vertices.Length) {
                texel += 6;
                continue;
            }
            /// Two texels per vertex (position + u, normal + v): advance by two, not one.
            WriteMeshVertex(buffer, texel, vertices[i0]); texel += 2;
            WriteMeshVertex(buffer, texel, vertices[i1]); texel += 2;
            WriteMeshVertex(buffer, texel, vertices[i2]); texel += 2;
        }

        for (int n = 0; n < nodes.Count; n++) {
            MeshNode node = nodes[n];
            bool leaf = node.RightOrCount < 0;
            int start = (nodeBase + n*2)*4;
            buffer[start + 0] = node.Min.X;
            buffer[start + 1] = node.Min.Y;
            buffer[start + 2] = node.Min.Z;
            /// Leaves keep the triangle start; internal nodes store their children as texel
            /// indices, which is what the shader walks with.
            buffer[start + 3] = leaf ? node.LeftOrStart : nodeBase + node.LeftOrStart*2;
            buffer[start + 4] = node.Max.X;
            buffer[start + 5] = node.Max.Y;
            buffer[start + 6] = node.Max.Z;
            buffer[start + 7] = leaf ? node.RightOrCount : nodeBase + node.RightOrCount*2;
        }

        GL gl = Renderer.GL;
        MeshProxy proxy = new() {
            Texture = gl.GenTexture(),
            TriangleCount = triangleCount,
            NodeBase = nodeBase,
            NodeCount = nodes.Count,
        };
        gl.BindTexture(TextureTarget.Texture2D, proxy.Texture);
        unsafe {
            fixed (float* pointer = buffer) {
                gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba32f, MeshTextureWidth, (uint)height, 0,
                    PixelFormat.Rgba, PixelType.Float, pointer);
            }
        }
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.Nearest);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Nearest);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)GLEnum.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)GLEnum.ClampToEdge);
        gl.BindTexture(TextureTarget.Texture2D, 0);
        return proxy;
    }

    /// <summary>Two texels per vertex: position + u, normal + v.</summary>
    private static void WriteMeshVertex (float[] buffer, int texel, Vertex vertex) {
        int at = texel*4;
        buffer[at + 0] = vertex.Position.X;
        buffer[at + 1] = vertex.Position.Y;
        buffer[at + 2] = vertex.Position.Z;
        buffer[at + 3] = vertex.UV.X;
        buffer[at + 4] = vertex.Normal.X;
        buffer[at + 5] = vertex.Normal.Y;
        buffer[at + 6] = vertex.Normal.Z;
        buffer[at + 7] = vertex.UV.Y;
    }

    /// <summary>Median-split BVH; the longest centroid axis halves the triangle set each level.</summary>
    private static int BuildMeshNode (int[] order, Vector3[] triMin, Vector3[] triMax, Vector3[] centroids,
        int start, int length, int depth, List<MeshNode> nodes) {
        int nodeIndex = nodes.Count;
        nodes.Add(default);

        Vector3 min = new(float.MaxValue);
        Vector3 max = new(float.MinValue);
        Vector3 centroidMin = new(float.MaxValue);
        Vector3 centroidMax = new(float.MinValue);
        for (int i = start; i < start + length; i++) {
            int triangle = order[i];
            min = Vector3.Min(min, triMin[triangle]);
            max = Vector3.Max(max, triMax[triangle]);
            centroidMin = Vector3.Min(centroidMin, centroids[triangle]);
            centroidMax = Vector3.Max(centroidMax, centroids[triangle]);
        }

        MeshNode node = new() { Min = min, Max = max, };
        if (length <= MeshLeafSize || depth >= 30) {
            node.LeftOrStart = start;
            node.RightOrCount = -length;
            nodes[nodeIndex] = node;
            return nodeIndex;
        }

        Vector3 extent = centroidMax - centroidMin;
        int axis = extent.X >= extent.Y && extent.X >= extent.Z ? 0 : (extent.Y >= extent.Z ? 1 : 2);
        order.AsSpan(start, length).Sort(new CentroidComparer(centroids, axis));

        int middle = length/2;
        int left = BuildMeshNode(order, triMin, triMax, centroids, start, middle, depth + 1, nodes);
        int right = BuildMeshNode(order, triMin, triMax, centroids, start + middle, length - middle, depth + 1, nodes);
        node.LeftOrStart = left;
        node.RightOrCount = right;
        nodes[nodeIndex] = node;
        return nodeIndex;
    }

    /// <summary>Local-space AABB of one sub-mesh's index range, inflated a little so a flat
    /// sub-mesh (e.g. one cube face) never becomes a zero-thickness box proxy.</summary>
    private static AABB SubMeshBounds (Mesh mesh, uint indexOffset, uint indexCount) {
        MeshData? data = mesh.Data;
        if (data?.Indices is null || data.Indices.Length == 0) return mesh.LocalAABB;

        Vertex[] vertices = data.Vertices;
        uint end = Math.Min((uint)data.Indices.Length, indexOffset + indexCount);
        Vector3 min = new(float.MaxValue);
        Vector3 max = new(float.MinValue);
        bool any = false;
        for (uint i = indexOffset; i < end; i++) {
            uint index = data.Indices[i];
            if (index >= vertices.Length) continue;
            Vector3 position = vertices[index].Position;
            min = Vector3.Min(min, position);
            max = Vector3.Max(max, position);
            any = true;
        }
        if (!any) return mesh.LocalAABB;

        float inflate = MathF.Max((max - min).Length()*0.002f, 1e-3f);
        return new AABB(min - new Vector3(inflate), max + new Vector3(inflate));
    }

    /// <summary>World-space bounding sphere of the mesh's local AABB under the item's model matrix.</summary>
    private static void WorldBounds (AABB bounds, Matrix4x4 model, out Vector3 center, out float radius) {
        Vector3 min = new(float.MaxValue);
        Vector3 max = new(float.MinValue);
        for (int corner = 0; corner < 8; corner++) {
            Vector3 point = new(
                (corner & 1) == 0 ? bounds.Min.X : bounds.Max.X,
                (corner & 2) == 0 ? bounds.Min.Y : bounds.Max.Y,
                (corner & 4) == 0 ? bounds.Min.Z : bounds.Max.Z);
            point = Vector3.Transform(point, model);
            min = Vector3.Min(min, point);
            max = Vector3.Max(max, point);
        }
        center = (min + max)*0.5f;
        /// Half the diagonal covers the whole AABB from its center, so the proxy is never
        /// rejected while it still intersects the ray.
        radius = (max - min).Length()*0.5f + 1e-3f;
    }

    private static Primitive Classify (Mesh mesh) {
        if (ReferenceEquals(mesh, AssetsEngine._mesh_Sphere)) return Primitive.Sphere;
        if (ReferenceEquals(mesh, AssetsEngine._mesh_Plane) || ReferenceEquals(mesh, AssetsEngine._mesh_PlaneQuad)) return Primitive.Plane;
        if (ReferenceEquals(mesh, AssetsEngine._mesh_Cube)) return Primitive.Box;
        if (ReferenceEquals(mesh, AssetsEngine._mesh_Cylinder)) return Primitive.Cylinder;
        if (ReferenceEquals(mesh, AssetsEngine._mesh_Cone)) return Primitive.Cone;
        if (ReferenceEquals(mesh, AssetsEngine._mesh_Capsule)) return Primitive.Capsule;
        if (ReferenceEquals(mesh, AssetsEngine._mesh_Torus)) return Primitive.Torus;

        string key = (mesh.Path ?? mesh.Name ?? "").ToLowerInvariant();
        /// Capsule and cone before cylinder: "capsule"/"cone" files are cones/capsule-shaped,
        /// and a cylinder proxy made them trace as plain cylinders.
        if (key.Contains("capsule")) return Primitive.Capsule;
        if (key.Contains("cone")) return Primitive.Cone;
        if (key.Contains("cylinder")) return Primitive.Cylinder;
        if (key.Contains("sphere")) return Primitive.Sphere;
        if (key.Contains("plane")) return Primitive.Plane;
        if (key.Contains("torus") || key.Contains("ring")) return Primitive.Torus;
        /// Not an analytic shape: traces as a box unless the raster fallback replaces it.
        return Primitive.Unknown;
    }

    private void DisposeTargets () {
        if (_fbo != 0) { Renderer.GL.DeleteFramebuffer(_fbo); _fbo = 0; }
        if (_color != 0) { Renderer.GL.DeleteTexture(_color); _color = 0; }
        if (_depth != 0) { Renderer.GL.DeleteTexture(_depth); _depth = 0; }
        _width = _height = 0;
    }

    public void Dispose () {
        DisposeTargets();
        if (_proxyTexture != 0) { Renderer.GL.DeleteTexture(_proxyTexture); _proxyTexture = 0; }
        foreach (MeshProxy? proxy in _meshProxies.Values) {
            if (proxy is not null && proxy.Texture != 0) Renderer.GL.DeleteTexture(proxy.Texture);
        }
        _meshProxies.Clear();
        _activeMeshProxies.Clear();
        _shader?.Dispose();
        _resolveShader?.Dispose();
    }

}
