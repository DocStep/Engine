#version 330 core

/// Reflect_Fragment.shader: unlit, full mirror reflection of the skybox

in vec3 vNormal;
in vec3 vFragPos;
in vec2 vUV;
in vec3 vViewNormal;

uniform vec3 uViewPos;
uniform sampler2D uSkybox;

layout (location = 0) out vec4 FragColor;
layout (location = 1) out vec4 FragNormal;

const vec2 INV_ATAN = vec2(0.15915494, 0.31830989);

vec2 SampleSphericalMap(vec3 v) {
    return vec2(atan(v.z, v.x), asin(clamp(v.y, -1.0, 1.0)))*INV_ATAN + 0.5;
}

void main() {
    vec3 N = normalize(vNormal);
    if (!gl_FrontFacing) N = -N;

    vec3 V = normalize(uViewPos - vFragPos);
    vec3 R = normalize(reflect(-V, N));
    //vec3 R = refract(-V, N, 1.0/1.5); /// Glass

    //vec3 color = textureLod(uSkybox, SampleSphericalMap(R), 0.0).rgb;
    vec2 uv = SampleSphericalMap(R);
    vec3 color = textureLod(uSkybox, uv, 0.0).rgb;

    FragColor = vec4(color, 1.0);
    FragNormal = vec4(vViewNormal, 1.0);
}