#version 400 compatibility
// RGB picture -> the planar layout the networks read: one single-channel texture, the red rows, then the green rows, then the blue rows.
// The network's input size can differ from the picture's (the chosen output size, or frame interpolation's small motion size): then
// the picture is resampled here, bilinearly, and when it is made smaller by averaging four bilinear samples spread over the area each
// network pixel covers (fewer jagged edges for the network to mistake for detail or motion).
// At equal sizes every sample lands on a texel centre, so the picture passes through unchanged.
uniform sampler2D src;
uniform vec2 sizeF;      // the network's input size
uniform vec2 srcSizeF;   // the picture's size
out vec4 o;

float bilinear(vec2 at, int plane)
{
    ivec2 hi = ivec2(srcSizeF) - 1, a = ivec2(floor(at));
    vec2 f = at - vec2(a);
    float v00 = texelFetch(src, clamp(a, ivec2(0), hi), 0)[plane];
    float v10 = texelFetch(src, clamp(a + ivec2(1, 0), ivec2(0), hi), 0)[plane];
    float v01 = texelFetch(src, clamp(a + ivec2(0, 1), ivec2(0), hi), 0)[plane];
    float v11 = texelFetch(src, clamp(a + ivec2(1, 1), ivec2(0), hi), 0)[plane];
    return mix(mix(v00, v10, f.x), mix(v01, v11, f.x), f.y);
}

void main()
{
    ivec2 size = ivec2(sizeF);
    ivec2 p = ivec2(gl_FragCoord.xy);
    int plane = p.y / size.y;
    vec2 ratio = srcSizeF / sizeF;
    vec2 at = (vec2(p.x, p.y - plane * size.y) + 0.5) * ratio - 0.5;
    float v;
    if (ratio.x <= 1.01 && ratio.y <= 1.01)
        v = bilinear(at, plane);
    else
    {
        vec2 d = max(ratio * 0.25, vec2(0.0));
        v = 0.25 * (bilinear(at + vec2(-d.x, -d.y), plane) + bilinear(at + vec2(d.x, -d.y), plane) + bilinear(at + vec2(-d.x, d.y), plane) + bilinear(at + vec2(d.x, d.y), plane));
    }
    o = vec4(v, 0.0, 0.0, 1.0);
}
