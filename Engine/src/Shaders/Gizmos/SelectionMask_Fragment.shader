#version 330 core

out vec4 FragColor;

/// Coverage-only pass: the R8 mask target keeps the red channel and drops the rest.
void main () {
    FragColor = vec4(1.0);
}
