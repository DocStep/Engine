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
    /// emissive/world radius, world center, then the four inverse-model rows.</summary>
    private const int ProxyFields = 9;

    [Flags] private enum Primitive { Box = 0, Sphere = 1, Cylinder = 2, Torus = 3, Plane = 4 }

    private readonly Shader _shader;
    private readonly Shader _resolveShader;

    private uint _fbo, _color, _depth;
    private int _width, _height;

    private readonly float[] _proxyData = new float[MaxObjects*ProxyFields*4];
    private uint _proxyTexture;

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
const float EPS = 1e-3;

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

uniform vec3 uSunDir;
uniform vec3 uSunColor;
uniform float uSunIntensity;
uniform vec3 uAmbientColor;
uniform float uAmbientIntensity;
uniform int uMaxBounces;
uniform int uSamples;
uniform int uDebug;

uniform sampler2D uSkybox;
uniform float uMaxReflectionLod;
uniform float uSkyIntensity;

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
    vec3 albedo;
    vec3 emissive;
    float smoothness;
    float metallic;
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
    float a = dot(rd.xz, rd.xz);
    float b = dot(o.xz, rd.xz);
    float c = dot(o.xz, o.xz) - radius*radius;

    if (abs(a) > 1e-8) {
        float disc = b*b - a*c;
        if (disc >= 0.0) {
            float root = sqrt(disc);
            float t0 = (-b - root)/a;
            float t1 = (-b + root)/a;
            for (int i = 0; i < 2; i++) {
                float candidate = i == 0 ? t0 : t1;
                if (candidate < EPS) continue;
                float y = o.y + rd.y*candidate;
                if (abs(y) > halfHeight) continue;
                t = candidate;
                vec3 p = o + rd*t;
                normal = normalize(vec3(p.x, 0.0, p.z));
                return true;
            }
        }
    }

    if (abs(rd.y) > 1e-8) {
        float capY = rd.y > 0.0 ? -halfHeight : halfHeight;
        float candidate = (capY - o.y)/rd.y;
        if (candidate > EPS) {
            vec3 p = o + rd*candidate;
            if (dot(p.xz, p.xz) <= radius*radius) {
                t = candidate;
                normal = vec3(0.0, sign(capY), 0.0);
                return true;
            }
        }
    }
    return false;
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

    float march = tEnter + 1e-3;
    for (int i = 0; i < 96; i++) {
        vec3 p = o + rd*march;
        float d = SdTorus(p, major, tube);
        if (d < 1e-3) {
            t = march;
            normal = TorusNormal(p, major);
            return true;
        }
        march += max(d, 5e-4);
        if (march > tExit) break;
    }
    return false;
}

bool IntersectLocal (int kind, vec3 ro, vec3 rd, vec3 center, vec3 extents, out float t, out vec3 normal) {
    t = -1.0; normal = vec3(0.0);
    if (kind == KIND_SPHERE) return IntersectSphere(ro, rd, center, extents.x, t, normal);
    if (kind == KIND_BOX) return IntersectBox(ro, rd, center, extents, t, normal);
    if (kind == KIND_CYLINDER) return IntersectCylinder(ro, rd, center, extents.x, extents.y, t, normal);
    if (kind == KIND_TORUS) return IntersectTorus(ro, rd, center, extents.x, extents.y, t, normal);
    if (kind == KIND_PLANE) {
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
        return true;
    }
    return false;
}

Hit TraceScene (Ray ray) {
    Hit best;
    best.hit = false;
    best.t = 1e20;
    best.position = vec3(0.0);
    best.normal = vec3(0.0, 1.0, 0.0);
    best.albedo = vec3(0.0);
    best.emissive = vec3(0.0);
    best.smoothness = 0.0;
    best.metallic = 0.0;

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
        if (!IntersectLocal(kind, ro, rd, center, extents, t, localNormal)) continue;
        t /= directionLength;
        if (t <= EPS || t >= best.t) continue;

        best.hit = true;
        best.t = t;
        best.position = ray.origin + ray.direction*t;
        /// (M^-1)^T maps local normals to world space for any affine transform
        best.normal = normalize(transpose(mat3(invModel))*localNormal);
        best.albedo = ProxyColor(i);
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
        if (IntersectLocal(ProxyKind(i), ro, rd, center, extents, t, localNormal) && t > EPS) return true;
    }
    return false;
}

vec3 Shade (Hit hit, Ray ray, vec3 normal) {
    /// uSunDir is the direction the light travels (sun -> scene), same convention as uSunLightDir
    vec3 toLight = normalize(-uSunDir);
    float ndl = max(dot(normal, toLight), 0.0);
    float shadow = 1.0;
    if (ndl > 0.0) {
        Ray shadowRay = Ray(hit.position + normal*EPS*4.0, toLight);
        if (Occluded(shadowRay)) shadow = 0.0;
    }

    vec3 sun = uSunColor*uSunIntensity;
    vec3 ambient = uAmbientColor*uAmbientIntensity;
    vec3 diffuse = hit.albedo*(ambient + sun*ndl*shadow)*(1.0 - hit.metallic);

    vec3 halfway = normalize(toLight - ray.direction);
    float specPower = mix(8.0, 512.0, hit.smoothness*hit.smoothness);
    float specular = pow(max(dot(normal, halfway), 0.0), specPower)*hit.smoothness;
    return diffuse + sun*specular*shadow*(1.0 - hit.metallic);
}

/// Distance to the primary (camera) hit, or -1 when the primary ray misses the scene.
float gPrimaryHitT = -1.0;

vec3 Trace (Ray initialRay) {
    vec3 radiance = vec3(0.0);
    vec3 throughput = vec3(1.0);
    Ray ray = initialRay;

    for (int bounce = 0; bounce < 4; bounce++) {
        if (bounce >= uMaxBounces) break;
        Hit hit = TraceScene(ray);
        if (bounce == 0) gPrimaryHitT = hit.hit ? hit.t : -1.0;
        if (!hit.hit) {
            radiance += throughput*SkyColor(ray.direction);
            break;
        }

        vec3 normal = hit.normal;
        if (dot(normal, ray.direction) > 0.0) normal = -normal;

        vec3 view = -ray.direction;
        float cosView = max(dot(normal, view), 0.0);
        float fresnel = 0.04 + 0.96*pow(1.0 - cosView, 5.0);
        float gloss = clamp(1.0 - (1.0 - hit.smoothness)*2.0, 0.0, 1.0);
        float reflectionWeight = clamp(mix(fresnel, 1.0, hit.metallic)*gloss, 0.0, 0.95);

        radiance += throughput*(Shade(hit, ray, normal)*(1.0 - reflectionWeight) + hit.emissive);

        if (reflectionWeight < 0.02) break;

        vec3 reflected = reflect(ray.direction, normal);
        throughput *= mix(vec3(1.0), hit.albedo, hit.metallic)*reflectionWeight;
        ray = Ray(hit.position + normal*EPS*2.0, reflected);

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
    }

    public void Render (PostProcessStack stack, IReadOnlyList<RenderData> items, int itemLimit, int width, int height, RenderSettings settings) {
        if (width <= 0 || height <= 0) return;

        EnsureTargets(width, height, settings.RTScale);
        int objectCount = CollectProxies(items, itemLimit);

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
        _shader.SetFloat("uAmbientIntensity", Lighting.AmbientIntensity*0.6f);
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
    private int CollectProxies (IReadOnlyList<RenderData> items, int itemLimit) {
        int count = 0;
        int limit = ProxyOnly >= 0 ? Math.Min(itemLimit, items.Count) : Math.Min(Math.Min(itemLimit, items.Count), ProxyCap);
        for (int i = 0; i < limit; i++) {
            if (ProxyOnly >= 0 && i != ProxyOnly) continue;
            RenderData data = items[i];
            Mesh? mesh = data.mesh;
            Material? material = data.material;
            if (mesh is null || material is null) continue;
            if (material.shader is null || !material.shader.isLit) continue;
            if (material.Pass != RenderPass.Opaque) continue;

            AABB bounds = mesh.LocalAABB;
            Vector3 size = bounds.Max - bounds.Min;
            if (size.X <= 0f && size.Y <= 0f && size.Z <= 0f) continue;

            Primitive kind = Classify(mesh);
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
            _proxyData[field + 3] = (int)kind;

            _proxyData[field + 4] = extents.X;
            _proxyData[field + 5] = extents.Y;
            _proxyData[field + 6] = extents.Z;
            _proxyData[field + 7] = material.Get(Shader.uSmoothness, 0.5f);

            Vector3 color = material.Get(Shader.uColor, Vector3.One);
            _proxyData[field + 8] = color.X;
            _proxyData[field + 9] = color.Y;
            _proxyData[field + 10] = color.Z;
            _proxyData[field + 11] = material.Get(Shader.uMetallic, 0f);

            Vector3 emissive = material.Get(Shader.uEmissive, Vector3.Zero);
            _proxyData[field + 12] = emissive.X;
            _proxyData[field + 13] = emissive.Y;
            _proxyData[field + 14] = emissive.Z;
            _proxyData[field + 15] = worldRadius;

            _proxyData[field + 16] = worldCenter.X;
            _proxyData[field + 17] = worldCenter.Y;
            _proxyData[field + 18] = worldCenter.Z;
            _proxyData[field + 19] = 0f;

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

            count++;
            if (count >= MaxObjects) break;
        }
        return count;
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
        if (ReferenceEquals(mesh, AssetsEngine._mesh_Cone)) return Primitive.Cylinder;
        if (ReferenceEquals(mesh, AssetsEngine._mesh_Torus)) return Primitive.Torus;

        string key = (mesh.Path ?? mesh.Name ?? "").ToLowerInvariant();
        if (key.Contains("sphere")) return Primitive.Sphere;
        if (key.Contains("plane")) return Primitive.Plane;
        if (key.Contains("cylinder") || key.Contains("capsule") || key.Contains("cone")) return Primitive.Cylinder;
        if (key.Contains("torus") || key.Contains("ring")) return Primitive.Torus;
        return Primitive.Box;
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
        _shader?.Dispose();
        _resolveShader?.Dispose();
    }

}
