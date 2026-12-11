using System.Linq;
using Silk.NET.OpenGL;
using static Engine.Graphics.Shader;

namespace Engine.Graphics;

public enum AmbientMode { Color, Gradient, Skybox }


public static class Lighting {

    [Hide] public static List<LightSource> LightSources = new List<LightSource>();

    [Hide] public static List<SunLight> SunLights = new List<SunLight>();
    [Hide] public static List<PointLight> PointLights = new List<PointLight>();

    /// <summary>
    /// Editor thumbnails render with one fixed sun instead of the scene's lights, so an asset
    /// preview reads the same no matter which scene is open. Set only around a preview render.
    /// </summary>
    [Hide, Newtonsoft.Json.JsonIgnore] public static bool PreviewSunEnabled;
    [Hide, Newtonsoft.Json.JsonIgnore] public static Vector3 PreviewSunDirection = new Vector3(-0.45f, -0.7f, -0.55f);
    [Hide, Newtonsoft.Json.JsonIgnore] public static Vector3 PreviewSunColor = new Vector3(1f, 0.97f, 0.92f);
    [Hide, Newtonsoft.Json.JsonIgnore] public static float PreviewSunIntensity = 3f;

    [Hide] public static SunLight? mainLight ;
    [Hide] public static SunLight? MainLight {
        get => 0 < SunLights.Count ? SunLights[0] : null;
        set {
            LightSources.Remove(value!);
            LightSources.Insert(0, value!);
            SunLights.Remove(value!);
            SunLights.Insert(0, value!);
        }
    }

    public static bool UseShadow = true;
    [Hide, Newtonsoft.Json.JsonIgnore] public static int ShadowLayer = -1; /// set every frame by Lighting.AssignShadowLayers
    [Range(0, int.MaxValue)] public static int SunLights_Max = 32;
    [Range(0, int.MaxValue)] public static int PointLights_Max = 32;

    public static Skybox? Skybox => Renderer.Instance?.Skybox;

    public static AmbientMode Ambient = AmbientMode.Color;
    public static Vector3 AmbientColor = new Vector3(0.2f, 0.225f, 0.25f);
    public static Vector3 AmbientTop = new Vector3(0.5f, 0.7f, 1f);
    public static Vector3 AmbientMiddle = new Vector3(0.4f, 0.4f, 0.4f);
    public static Vector3 AmbientBottom = new Vector3(0.15f, 0.12f, 0.1f);
    [Range(0, 1)] public static float AmbientIntensity = 1.0f;
    [Range(0, 1)] public static float ReflectionIntensity = 1f;

    public static float Light_Radius = 50f;
    public static float Light_Pad = 100f;
    public static float Light_Bias = 0.02f;


    public static void RegisterLightSource (LightSource lightSource) {
        LightSources.Add(lightSource);
        switch (lightSource) {
            case SunLight sun:
                SunLights.Add(sun);
                break;
            case PointLight point:
                PointLights.Add(point);
                break;
        }
    }
    public static void UnregisterLightSource (LightSource lightSource) {
        LightSources.Remove(lightSource);
        switch (lightSource) {
            case SunLight sun:
                SunLights.Remove(sun);
                break;
            case PointLight point:
                PointLights.Remove(point);
                break;
        }
    }

    /// Lighting
    public static SunLight? GetShadowSun () {
        if (!UseShadow) return null;
        for (int i = 0; i < SunLights.Count; i++) {
            SunLight l = SunLights[i];
            if (l.Enabled && l.CastShadows) return l;
        }
        return null;
    }

    /// Fills slots with the nearest shadow-casting point lights (null = unused)
    public static void PickPointShadowLights (PointLight?[] slots, Vector3 camPos) {
        Array.Clear(slots);
        if (!UseShadow) return;

        for (int s = 0; s < slots.Length; s++) {
            PointLight? best = null;
            float bestD = float.MaxValue;
            for (int i = 0; i < PointLights.Count; i++) {
                PointLight l = PointLights[i];
                if (!l.Enabled || !l.CastShadows) continue;
                if (0 <= Array.IndexOf(slots, l)) continue;
                float d = Vector3.DistanceSquared(l.Position, camPos);
                if (d < bestD) { bestD = d; best = l; }
            }
            slots[s] = best;
        }
    }

    public static void SetMainSunLight (SunLight sun) {
        //if (!LightSources.Contains(sun)) return;
        LightSources.Remove(sun);
        LightSources.Insert(0, sun);
    }


    /// <summary>Reused upload buffers — this runs once per view per lit shader, never per material</summary>
    [Hide] private static Vector3[] _sunDir = [], _sunColor = [], _pointPos = [], _pointColor = [];
    [Hide] private static float[] _sunIntensity = [], _sunShadow = [], _pointIntensity = [], _pointRange = [], _pointSlot = [];

    private static void EnsureCapacity<T> (ref T[] buffer, int count) {
        if (buffer.Length < count) buffer = new T[Math.Max(count, 8)];
    }

    public static void SetSceneUniformsLit (Shader shader) {
        if (!shader.isLit) return;

        Renderer renderer = Renderer.Instance;
        if (renderer.Camera is null) return;

        //Log.log(shader.Name, shader.Id_Renderer);
        int maxSun = Math.Min(SunLights.Count, SunLights_Max);
        EnsureCapacity(ref _sunDir, maxSun);
        EnsureCapacity(ref _sunColor, maxSun);
        EnsureCapacity(ref _sunIntensity, maxSun);
        EnsureCapacity(ref _sunShadow, maxSun);

        int count = 0;
        float sunLightIntensityAvg = 0;
        for (int i = 0; i < SunLights.Count && count < maxSun; i++) {
            SunLight light = SunLights[i];
            if (!light.Enabled) continue;

            _sunDir[count] = Mathf.QuaternionToDirection(light.Rotation);
            _sunColor[count] = light.Color;
            _sunIntensity[count] = light.Intensity;
            _sunShadow[count] = light == renderer.SunShadowLight ? light.ShadowStrength : 0f; /// only the sun that was really rendered
            sunLightIntensityAvg += light.Intensity;
            count++;
        }

        /// Previews ignore the scene's suns and use the fixed thumbnail sun instead.
        if (PreviewSunEnabled) {
            EnsureCapacity(ref _sunDir, 1);
            EnsureCapacity(ref _sunColor, 1);
            EnsureCapacity(ref _sunIntensity, 1);
            EnsureCapacity(ref _sunShadow, 1);
            Vector3 direction = PreviewSunDirection;
            _sunDir[0] = 0.0001f < direction.LengthSquared() ? Vector3.Normalize(direction) : -Vector3.UnitY;
            _sunColor[0] = PreviewSunColor;
            _sunIntensity[0] = PreviewSunIntensity;
            _sunShadow[0] = 0f;
            count = 1;
            sunLightIntensityAvg = PreviewSunIntensity;
        }

        sunLightIntensityAvg /= Math.Max(1, count);

        if (0 < count) {
            shader.SetVector3Array(uSunLightDir, _sunDir, count);
            shader.SetVector3Array(uSunLightColor, _sunColor, count);
            shader.SetFloatArray(uSunLightIntensity, _sunIntensity, count);
            shader.SetFloatArray(uSunShadow, _sunShadow, count);
        }
        shader.SetInt(uSunLightCount, count);

        int maxPoint = Math.Min(PointLights.Count, PointLights_Max);
        EnsureCapacity(ref _pointPos, maxPoint);
        EnsureCapacity(ref _pointColor, maxPoint);
        EnsureCapacity(ref _pointIntensity, maxPoint);
        EnsureCapacity(ref _pointRange, maxPoint);
        EnsureCapacity(ref _pointSlot, maxPoint);

        int pointCount = 0;
        for (int i = 0; i < PointLights.Count && pointCount < maxPoint; i++) {
            PointLight light = PointLights[i];
            if (!light.Enabled) continue;

            _pointPos[pointCount] = light.Position;
            _pointColor[pointCount] = light.Color;
            _pointIntensity[pointCount] = light.Intensity;
            _pointRange[pointCount] = light.Range;
            _pointSlot[pointCount] = Array.IndexOf(renderer.PointShadows.Slots, light); /// -1 = no cube for this light
            pointCount++;
        }

        if (0 < pointCount) {
            shader.SetVector3Array(uPointLightColor, _pointColor, pointCount);
            shader.SetFloatArray(uPointLightIntensity, _pointIntensity, pointCount);
            shader.SetVector3Array(uPointLightPos, _pointPos, pointCount);
            shader.SetFloatArray(uPointLightRange, _pointRange, pointCount);
            shader.SetFloatArray(uPointShadowSlot, _pointSlot, pointCount);
        }
        shader.SetInt(uPointLightCount, pointCount);

        /// General
        //shader.SetFloat(uEnvIntensity, sunLightIntensityAvg/Constants.Light_Intensity);
        shader.SetFloat(uEnvIntensity, sunLightIntensityAvg);
        //if (sunLightIntensityAvg != 5) 
        //Log.log("sunLightIntensityAvg", sunLightIntensityAvg);
        //shader.SetVector3(uAmbientColor, Constants.Ambient_Color);
        //shader.SetFloat(uAmbientColorIntensity, Constants.Ambient_Intensity);

        shader.SetInt(uAmbientMode, (int)Ambient);
        shader.SetVector3(uAmbientColor, AmbientColor);
        shader.SetVector3(uAmbientTop, AmbientTop);
        shader.SetVector3(uAmbientMiddle, AmbientMiddle);
        shader.SetVector3(uAmbientBottom, AmbientBottom);
        shader.SetFloat(uAmbientIntensity, AmbientIntensity);

        /// metal reflection: 0 with no sun, capped at 1 (test hack, replace with time of day later)
        float envReflection = sunLightIntensityAvg;
        shader.SetFloat(uReflectionIntensity, Constants.renderSkyboxReflection ? ReflectionIntensity*envReflection : 0f);

        if (Ambient == AmbientMode.Skybox) { 
            if (renderer.Skybox is not null) {
                //if (renderer.Skybox.HdrTexture is not null)
                    SetSHAmbient(shader, renderer.Skybox.Probe);
            }
            
        }


        /// Shadows: always bound, even when off, so the samplers never fall back to unit 0 (skybox)
        renderer.Shadow.Bind(TextureUnit.Texture5);
        shader.SetInt(uShadowMap, 5);
        shader.SetMatrix4x4(uLightSpace, renderer.Shadow.LightSpace);
        shader.SetFloat(uShadowTexelWorld, renderer.Shadow.TexelWorld);
        shader.SetFloat(uShadowBias, renderer.Shadow.Bias);
        //shader.SetFloat(uShadowNormalOffset, 3.0f);
        //shader.SetFloat(uShadowAmbientSpecular, 0.6f);
        //shader.SetFloat(uShadowAmbientDiffuse, 0.1f);

        renderer.PointShadows.Bind(TextureUnit.Texture6);
        shader.SetInt(uPointShadowMap, 6);
        Renderer.GL.ActiveTexture(TextureUnit.Texture0);
    }

    public static void SetSHAmbient (Shader shader, in SHAmbientProbe probe) {
        shader.SetVector4(uSHAr, probe.SHAr);
        shader.SetVector4(uSHAg, probe.SHAg);
        shader.SetVector4(uSHAb, probe.SHAb);
        shader.SetVector4(uSHBr, probe.SHBr);
        shader.SetVector4(uSHBg, probe.SHBg);
        shader.SetVector4(uSHBb, probe.SHBb);
        shader.SetVector4(uSHC, probe.SHC);
    }

}
