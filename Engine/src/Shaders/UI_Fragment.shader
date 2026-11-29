#version 330 core
in vec2 vUV;

uniform sampler2D uTexture;
uniform vec4 uTint;
uniform float uAlphaCutoff;

out vec4 FragColor;

void main () {
    vec4 texel = texture(uTexture, vUV);
    float alpha = texel.a * uTint.a;
    if (alpha < uAlphaCutoff) discard;
    if (uAlphaCutoff > 0.0) alpha = 1.0;
    FragColor = vec4(texel.rgb * uTint.rgb, alpha);
}
