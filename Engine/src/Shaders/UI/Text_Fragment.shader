#version 330 core
in vec2 vUV;

uniform vec3 uColor;
uniform float uAlpha;
uniform float uAlphaCutoff;
uniform sampler2D uTexture;

out vec4 FragColor;

void main() {
    float alpha = texture(uTexture, vUV).a;
    if (alpha < uAlphaCutoff) discard;
    // The UI is blended in the default framebuffer's display color space.
    // Raise antialias coverage to compensate for the dark fringe from
    // blending fractional coverage directly in gamma-encoded space.
    alpha = pow(alpha, 1.0 / 2.2);
    FragColor = vec4(uColor, alpha * uAlpha);
}
