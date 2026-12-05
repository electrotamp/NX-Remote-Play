#version 400 compatibility
// The network's planar result (red rows, green rows, blue rows in one single-channel texture) -> an RGB picture.
uniform sampler2D planes;
uniform vec2 sizeF;   // the result picture's size
out vec4 o;
void main()
{
    ivec2 size = ivec2(sizeF);
    ivec2 p = ivec2(gl_FragCoord.xy);
    o = vec4(clamp(vec3(texelFetch(planes, p, 0).r, texelFetch(planes, p + ivec2(0, size.y), 0).r, texelFetch(planes, p + ivec2(0, 2 * size.y), 0).r), 0.0, 1.0), 1.0);
}
