#version 330 core

layout (location = 0) in vec3 aPosition;
layout (location = 1) in vec3 aNormal;

uniform mat4 uView;
uniform mat4 uProjection;
uniform mat4 uModel;

/// World-space center of the selected object: every vertex grows away from it in screen
/// space. A normal offset (the old approach) vanishes on flat meshes and its width scales
/// with the object, so the outline disappeared or changed thickness with distance.
uniform vec3 uCenter;
uniform vec2 uResolution;
/// Outline thickness in pixels.
uniform float uPixels;
/// Clip-space nudge away from the camera. The hull is coplanar with the object it wraps,
/// so it must lose the depth test inside the silhouette and win only outside of it.
uniform float uDepthBias;

void main () {
    vec4 clip = uProjection*uView*uModel*vec4(aPosition, 1.0);

    if (uPixels > 0.0 && clip.w > 0.0) {
        vec4 centerClip = uProjection*uView*vec4(uCenter, 1.0);
        if (centerClip.w > 0.0) {
            vec2 ndc = clip.xy/clip.w;
            vec2 centerNdc = centerClip.xy/centerClip.w;
            vec2 direction = ndc - centerNdc;
            float distance2 = dot(direction, direction);
            if (distance2 > 1e-10) {
                /// Constant width in pixels: the same NDC offset on every vertex keeps the
                /// ring even across the screen, independent of model scale and camera depth.
                vec2 pixelSize = 2.0/uResolution;
                ndc += direction*inversesqrt(distance2)*uPixels*pixelSize;
                clip.xy = ndc*clip.w;
            }
        }
    }

    clip.z += uDepthBias*clip.w;
    gl_Position = clip;
}
