#version 330 core

in vec2 vUV;
out vec4 FragColor;

uniform sampler2D uSceneColor; /// bloom pyramid level being blurred
uniform vec2 uTexelSize;       /// 1 / bloom target size
uniform vec2 uDirection;       /// (1,0) horizontal or (0,1) vertical
uniform float uRadius;         /// tap spacing in texels

/// Separable gaussian, 9 taps (1 + 2*4). Two H/V iterations are run from the stack,
/// which widens the halo without widening this kernel.
const float Weights[5] = float[](0.227027, 0.1945946, 0.1216216, 0.054054, 0.016216);

void main () {
    vec3 result = texture(uSceneColor, vUV).rgb*Weights[0];
    for (int i = 1; i < 5; i++) {
        vec2 offset = uDirection*uTexelSize*float(i)*uRadius;
        result += texture(uSceneColor, vUV + offset).rgb*Weights[i];
        result += texture(uSceneColor, vUV - offset).rgb*Weights[i];
    }
    FragColor = vec4(result, 1.0);
}
