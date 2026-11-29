#version 330 core
in vec2 vUV;

uniform vec3 uColor;
uniform float uAlpha;
uniform float uAlphaCutoff;
uniform sampler2D uTexture;
uniform sampler2D uBackgroundTexture;
uniform vec2 uViewportSize;
uniform int uCompositeWithBackground;

out vec4 FragColor;

vec3 SrgbToLinear (vec3 color) {
    vec3 low = color / 12.92;
    vec3 high = pow((color + 0.055) / 1.055, vec3(2.4));
    return mix(high, low, lessThanEqual(color, vec3(0.04045)));
}

vec3 LinearToSrgb (vec3 color) {
    vec3 low = color * 12.92;
    vec3 high = 1.055 * pow(max(color, vec3(0.0)), vec3(1.0 / 2.4)) - 0.055;
    return mix(high, low, lessThanEqual(color, vec3(0.0031308)));
}

void main() {
    float alpha = texture(uTexture, vUV).a;
    if (alpha < uAlphaCutoff) discard;

    if (uCompositeWithBackground != 0) {
        if (alpha <= 0.0001) discard;
        vec2 screenUv = gl_FragCoord.xy / uViewportSize;
        vec3 background = texture(uBackgroundTexture, screenUv).rgb;
        vec3 foregroundLinear = SrgbToLinear(uColor);
        vec3 backgroundLinear = SrgbToLinear(background);
        vec3 result = LinearToSrgb(mix(backgroundLinear, foregroundLinear, alpha * uAlpha));
        FragColor = vec4(result, 1.0);
        return;
    }

    FragColor = vec4(uColor, alpha * uAlpha);
}
