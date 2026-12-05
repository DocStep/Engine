#version 330 core

in vec2 vUV;
out vec4 FragColor;

uniform sampler2D uSceneColor;
uniform sampler2D uSelectionMask;
uniform vec2 uInvResolution;

uniform vec3 uColor;
uniform float uAlpha;
/// Ring width in pixels.
uniform float uThickness;

/// Max coverage within <paramref name="radius"/> pixels. The mask target uses bilinear taps,
/// so the rim of the dilated disc lands between texels and reads as an antialiased edge.
float Dilation (vec2 uv, float radius) {
    int r = int(ceil(radius));
    float result = 0.0;
    for (int y = -r; y <= r; y++) {
        for (int x = -r; x <= r; x++) {
            float distance = length(vec2(float(x), float(y)));
            if (radius < distance) continue;
            float coverage = texture(uSelectionMask, uv + vec2(float(x), float(y))*uInvResolution).r;
            result = max(result, coverage*(1.0 - smoothstep(radius - 1.0, radius, distance)));
        }
    }
    return result;
}

void main () {
    vec3 scene = texture(uSceneColor, vUV).rgb;
    float coverage = texture(uSelectionMask, vUV).r;

    /// Dilate, then subtract the object's own pixels: only the ring *outside* the silhouette
    /// is drawn, never a tint over the selected object.
    float ring = Dilation(vUV, uThickness);
    float outline = clamp(ring*(1.0 - coverage), 0.0, 1.0);

    FragColor = vec4(mix(scene, uColor, outline*uAlpha), 1.0);
}
