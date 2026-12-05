#version 330 core

/// Stylized "ambient" render mode: flat smooth lighting, no shadow maps, no specular lobe.
/// Same vertex contract as Lit_Vertex/Lit3_Fragment and the same material-visible uniforms,
/// so the renderer can draw any lit material through this program.

in vec3 vNormal;
in vec3 vFragPos;
in vec2 vUV;
in vec3 vViewNormal;

out vec4 FragColor;

#define MAX_SUN_LIGHTS 32

uniform vec3 uColor = vec3(1.0);
uniform sampler2D uTexture;
uniform int uHasTexture = 0;
uniform float uSmoothness = 0.5;
uniform float uMetallic = 0.0;
uniform float uAlpha = 1.0;
uniform vec3 uEmissive = vec3(0.0);

uniform int uSunLightCount = 0;
uniform vec3 uSunLightColor[MAX_SUN_LIGHTS];
uniform float uSunLightIntensity[MAX_SUN_LIGHTS];
uniform vec3 uSunLightDir[MAX_SUN_LIGHTS]; /// direction the light travels (sun -> scene)

uniform vec3 uViewPos;
uniform int uAmbientMode = 2; /// 0 = flat color, anything else = sky/ground gradient
uniform vec3 uAmbientColor = vec3(0.2);
uniform vec3 uAmbientTop = vec3(0.5, 0.7, 1.0);
uniform vec3 uAmbientMiddle = vec3(0.4);
uniform vec3 uAmbientBottom = vec3(0.15);
uniform float uAmbientIntensity = 1.0;

void main () {
    vec3 albedo = uColor;
    float alpha = uAlpha;
    if (uHasTexture == 1) {
        vec4 texel = texture(uTexture, vUV);
        albedo *= texel.rgb;
        alpha *= texel.a;
    }

    vec3 N = normalize(vNormal);
    if (!gl_FrontFacing) N = -N;
    vec3 V = normalize(uViewPos - vFragPos);

    /// Hemisphere ambient: soft sky above, dim ground bounce below.
    vec3 skyColor = uAmbientMode == 0 ? uAmbientColor : uAmbientTop;
    vec3 groundColor = uAmbientMode == 0 ? uAmbientColor : uAmbientBottom;
    vec3 ambient = mix(groundColor, skyColor, N.y*0.5 + 0.5)*uAmbientIntensity;

    /// Wrapped sun term: the terminator is widened so faces shade gradually — the
    /// "smooth lighting" look — instead of Lambert's hard day/night edge.
    vec3 sunlight = vec3(0.0);
    for (int i = 0; i < uSunLightCount; i++) {
        vec3 L = normalize(-uSunLightDir[i]);
        float wrap = clamp(dot(N, L)*0.5 + 0.5, 0.0, 1.0);
        wrap *= wrap;
        sunlight += uSunLightColor[i]*uSunLightIntensity[i]*wrap*0.55;
    }

    vec3 color = albedo*(ambient + sunlight);

    /// Flat sky sheen for metals and glossy surfaces: keeps the material showcase readable
    /// without any specular highlight (ambient mode has none by design). It follows the
    /// surface orientation, never the view vector: a fresnel term here made the same sphere
    /// change between metallic and matte while orbiting, which is not what a flat stylized
    /// mode should do (the raster shader owns view-dependent shading).
    float sheen = uMetallic*0.55 + uSmoothness*0.12;
    color += sheen*mix(groundColor, skyColor, N.y*0.5 + 0.5)*uAmbientIntensity;

    color += uEmissive;
    FragColor = vec4(color, alpha);
}
