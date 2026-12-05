#version 400 compatibility
// Lanczos-3 resampling: the classic windowed-sinc filter, 6x6 taps per output pixel. `sharpness` lets a little ringing through
// (0 = clamped to the neighbouring pixels, so no halos).
uniform sampler2D src;
uniform vec2 srcSize;
uniform vec2 outSize;
uniform float sharpness;
out vec4 o;

float lanczos(float x)
{
    x = abs(x);
    if (x < 1e-4) return 1.0;
    if (x >= 3.0) return 0.0;
    float px = 3.14159265 * x;
    return 3.0 * sin(px) * sin(px / 3.0) / (px * px);
}

void main()
{
    vec2 p = gl_FragCoord.xy / outSize * srcSize - 0.5;
    vec2 base = floor(p);
    vec2 f = p - base;
    ivec2 last = ivec2(srcSize) - 1;
    vec3 sum = vec3(0.0), lo = vec3(1.0), hi = vec3(0.0);
    float weights = 0.0;
    for (int j = -2; j <= 3; j++)
        for (int i = -2; i <= 3; i++)
        {
            vec3 s = texelFetch(src, clamp(ivec2(base) + ivec2(i, j), ivec2(0), last), 0).rgb;
            float w = lanczos(float(i) - f.x) * lanczos(float(j) - f.y);
            sum += s * w;
            weights += w;
            if (i >= 0 && i <= 1 && j >= 0 && j <= 1) { lo = min(lo, s); hi = max(hi, s); }
        }
    vec3 c = sum / weights;
    o = vec4(clamp(mix(clamp(c, lo, hi), c, sharpness * 0.5), 0.0, 1.0), 1.0);
}
