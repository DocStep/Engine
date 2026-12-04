#version 330 core

in vec2 vUV;
out vec4 FragColor;

uniform sampler2D uSceneColor; /// HDR scene color (before tonemap)
uniform vec2 uTexelSize;       /// 1 / full-resolution scene size
uniform float uThreshold;      /// luminance where the glow starts
uniform float uKnee;           /// soft transition width, 0..1 of the threshold

/// 4 bilinear taps cover 16 source texels: the threshold pass doubles as the downsample.
vec3 SampleBox (vec2 uv) {
    vec3 color = texture(uSceneColor, uv + vec2(-uTexelSize.x, -uTexelSize.y)).rgb;
    color += texture(uSceneColor, uv + vec2(uTexelSize.x, -uTexelSize.y)).rgb;
    color += texture(uSceneColor, uv + vec2(-uTexelSize.x, uTexelSize.y)).rgb;
    color += texture(uSceneColor, uv + vec2(uTexelSize.x, uTexelSize.y)).rgb;
    return color*0.25;
}

void main () {
    vec3 color = SampleBox(vUV);
    float luminance = dot(color, vec3(0.2126, 0.7152, 0.0722));

    /// Soft-knee threshold (Unity/Unreal style): values below the knee do not glow, values
    /// above the threshold fully do, and the knee fades in between so the glow has no hard edge.
    float knee = uThreshold*uKnee + 1e-5;
    float soft = clamp(luminance - uThreshold + knee, 0.0, 2.0*knee);
    soft = soft*soft/(4.0*knee);
    float contribution = max(soft, luminance - uThreshold)/max(luminance, 1e-5);

    FragColor = vec4(color*contribution, 1.0);
}
