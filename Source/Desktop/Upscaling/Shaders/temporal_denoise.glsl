#version 400 compatibility
// Motion-guided temporal noise reduction. For every pixel the previous output is searched within +-2 pixels for the best match
// (sum of luma differences over a five-tap cross, with a small preference for no motion); that match is blended into the current
// picture in proportion to how well it matched, and only after being limited to the range of the current pixel's 3x3
// neighbourhood so a wrong match cannot leave a ghost. It smooths the flicker and block shimmer that video compression adds
// to still areas without softening moving ones. The result is also the history for the next picture.
uniform sampler2D cur;
uniform sampler2D hist;
uniform vec2 size;
uniform float strength;   // 0..1
uniform int haveHistory;
out vec4 o;

float luma(vec3 c) { return dot(c, vec3(0.2126, 0.7152, 0.0722)); }

void main()
{
    ivec2 p = ivec2(gl_FragCoord.xy);
    ivec2 last = ivec2(size) - 1;
    vec3 c = texelFetch(cur, p, 0).rgb;
    if (haveHistory == 0) { o = vec4(c, 1.0); return; }

    vec3 lo = c, hi = c;
    for (int j = -1; j <= 1; j++)
        for (int i = -1; i <= 1; i++)
        {
            vec3 n = texelFetch(cur, clamp(p + ivec2(i, j), ivec2(0), last), 0).rgb;
            lo = min(lo, n); hi = max(hi, n);
        }
    float lc = luma(c);
    float ln = luma(texelFetch(cur, clamp(p + ivec2(0, -1), ivec2(0), last), 0).rgb);
    float ls = luma(texelFetch(cur, clamp(p + ivec2(0, 1), ivec2(0), last), 0).rgb);
    float lw = luma(texelFetch(cur, clamp(p + ivec2(-1, 0), ivec2(0), last), 0).rgb);
    float le = luma(texelFetch(cur, clamp(p + ivec2(1, 0), ivec2(0), last), 0).rgb);

    float best = 1e9;
    ivec2 bestOffset = ivec2(0);
    for (int dy = -2; dy <= 2; dy++)
        for (int dx = -2; dx <= 2; dx++)
        {
            ivec2 q = p + ivec2(dx, dy);
            float sad = abs(lc - luma(texelFetch(hist, clamp(q, ivec2(0), last), 0).rgb))
                      + abs(ln - luma(texelFetch(hist, clamp(q + ivec2(0, -1), ivec2(0), last), 0).rgb))
                      + abs(ls - luma(texelFetch(hist, clamp(q + ivec2(0, 1), ivec2(0), last), 0).rgb))
                      + abs(lw - luma(texelFetch(hist, clamp(q + ivec2(-1, 0), ivec2(0), last), 0).rgb))
                      + abs(le - luma(texelFetch(hist, clamp(q + ivec2(1, 0), ivec2(0), last), 0).rgb))
                      + 0.004 * float(abs(dx) + abs(dy));
            if (sad < best) { best = sad; bestOffset = ivec2(dx, dy); }
        }

    vec3 h = texelFetch(hist, clamp(p + bestOffset, ivec2(0), last), 0).rgb;
    float margin = 0.04;
    h = clamp(h, lo - margin, hi + margin);
    float confidence = 1.0 - smoothstep(0.03, 0.10, best / 5.0);
    o = vec4(mix(c, h, strength * 0.8 * confidence), 1.0);
}
