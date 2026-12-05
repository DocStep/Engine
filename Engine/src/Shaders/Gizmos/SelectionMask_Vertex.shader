#version 330 core

layout (location = 0) in vec3 aPosition;

uniform mat4 uView;
uniform mat4 uProjection;
uniform mat4 uModel;

void main () {
    gl_Position = uProjection*uView*uModel*vec4(aPosition, 1.0);
    /// A hair toward the camera so the mask draw wins the Lequal test against the scene
    /// pass's identical geometry even when the two programs interpolate depth differently.
    gl_Position.z -= 0.0001*gl_Position.w;
}
