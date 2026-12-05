#version 400 compatibility
// The in-between picture from RIFE's motion (make_rife_motion.py): the network works the motion out on a small copy of the two
// pictures; here it is enlarged and the two full-size pictures are warped by it and blended, as the network's own last step does
// (warp with bilinear sampling, edges clamped). So the result keeps the full pictures' detail.
// motion: one single-channel texture of five planes at the small size (rows of plane 0, then 1, ...): motion into the earlier picture
// (x, y in small pixels), motion into the later picture, the earlier picture's weight.
//
// The small motion is coarse (one value per 2x2 to 6x6 pixels), so enlarging it smoothly smeared a moving character's motion onto
// the background around it and the scenery's motion onto a still HUD: a ghost around the character and a wobbling HUD in some
// games. So each pixel tries a few motions and keeps the one under which both pictures agree best around it:
//   - the smooth enlargement (kept unless another is clearly better, so even motion stays as before),
//   - each of the four nearest small-motion values as they are (so an edge takes the motion of its own side),
//   - no motion (a HUD or anything else that stands still; preferred when the pixel did not change at all).
// Where even the best motion leaves the pictures disagreeing (something uncovered or covered, seen in only one of them) a half-and-half
// blend shows both as a see-through ghost, so there the picture RIFE trusts more is taken nearly alone.
uniform sampler2D earlier;
uniform sampler2D later;
uniform sampler2D motion;
uniform vec2 sizeF;         // the pictures' size
uniform vec2 motionSizeF;   // the motion's size
out vec4 o;

float planeAt(int k, ivec2 a)
{
    ivec2 size = ivec2(motionSizeF);
    return texelFetch(motion, clamp(a, ivec2(0), size - 1) + ivec2(0, k * size.y), 0).r;
}

vec3 sampleAt(sampler2D picture, vec2 at)
{
    ivec2 hi = ivec2(sizeF) - 1;
    at = clamp(at, vec2(0.0), vec2(hi));
    ivec2 a = ivec2(floor(at));
    vec2 f = at - vec2(a);
    vec3 c00 = texelFetch(picture, a, 0).rgb;
    vec3 c10 = texelFetch(picture, min(a + ivec2(1, 0), hi), 0).rgb;
    vec3 c01 = texelFetch(picture, min(a + ivec2(0, 1), hi), 0).rgb;
    vec3 c11 = texelFetch(picture, min(a + ivec2(1, 1), hi), 0).rgb;
    return mix(mix(c00, c10, f.x), mix(c01, c11, f.x), f.y);
}

vec3 nearestAt(sampler2D picture, vec2 at)
{
    return texelFetch(picture, clamp(ivec2(floor(at + 0.5)), ivec2(0), ivec2(sizeF) - 1), 0).rgb;
}

// how far apart the two pictures are around p when warped by (toEarlier, toLater): the mean colour difference over a small cross,
// whose arms grow with the picture so they reach past a motion value's own pixels
float mismatch(vec2 p, vec2 toEarlier, vec2 toLater, float arm)
{
    float sum = 0.0;
    for (int i = 0; i < 5; i++)
    {
        vec2 d = i == 0 ? vec2(0.0) : i == 1 ? vec2(arm, 0.0) : i == 2 ? vec2(-arm, 0.0) : i == 3 ? vec2(0.0, arm) : vec2(0.0, -arm);
        vec3 e = nearestAt(earlier, p + d + toEarlier), l = nearestAt(later, p + d + toLater);
        vec3 diff = abs(e - l);
        sum += diff.r + diff.g + diff.b;
    }
    return sum / 15.0;
}

// the pixel and most of its direct neighbours are the same in both pictures: a still HUD stroke or still scenery. Thin HUD strokes
// have moving scenery right beside them, which is why this looks only one pixel away and lets one neighbour differ; needing the
// pixel and three neighbours to match keeps a moving texture from matching by chance (with two, specks showed in the test scenery).
bool unchanged(ivec2 c)
{
    ivec2 hi = ivec2(sizeF) - 1;
    c = clamp(c, ivec2(0), hi);
    vec3 d = abs(texelFetch(earlier, c, 0).rgb - texelFetch(later, c, 0).rgb);
    if (d.r + d.g + d.b > 0.03) return false;
    int same = 0;
    for (int i = 0; i < 4; i++)
    {
        ivec2 n = clamp(c + (i == 0 ? ivec2(1, 0) : i == 1 ? ivec2(-1, 0) : i == 2 ? ivec2(0, 1) : ivec2(0, -1)), ivec2(0), hi);
        vec3 dn = abs(texelFetch(earlier, n, 0).rgb - texelFetch(later, n, 0).rgb);
        if (dn.r + dn.g + dn.b <= 0.03) same++;
    }
    return same >= 3;
}

// a pixel that changed between the pictures fetching both its colours from pixels that did not: scenery moving behind a still HUD
// would otherwise take the HUD's colour (both pictures agree there, so the mismatch alone accepts it), filling the gaps between
// hearts with red in the test picture
bool takesFromStill(vec2 p, vec4 m)
{
    ivec2 c = ivec2(p);
    vec3 d = abs(texelFetch(earlier, c, 0).rgb - texelFetch(later, c, 0).rgb);
    if (d.r + d.g + d.b < 0.09) return false;
    return unchanged(ivec2(floor(p + m.xy + 0.5))) && unchanged(ivec2(floor(p + m.zw + 0.5)));
}

void main()
{
    vec2 p = floor(gl_FragCoord.xy);                       // this pixel's index
    vec2 at = (p + 0.5) * motionSizeF / sizeF - 0.5;       // the same place in the motion
    vec2 scale = sizeF / motionSizeF;
    float arm = max(1.0, floor(scale.y * 0.5 + 0.5));

    // the smooth enlargement of the four nearest values
    ivec2 a = ivec2(floor(at));
    vec2 f = at - vec2(a);
    vec4 m[4];   // toEarlier.xy, toLater.xy per neighbour
    float w[4];
    for (int i = 0; i < 4; i++)
    {
        ivec2 c = a + ivec2(i & 1, i >> 1);
        m[i] = vec4(planeAt(0, c), planeAt(1, c), planeAt(2, c), planeAt(3, c)) * vec4(scale, scale);
        w[i] = clamp(planeAt(4, c), 0.0, 1.0);
    }
    vec4 smoothM = mix(mix(m[0], m[1], f.x), mix(m[2], m[3], f.x), f.y);
    float smoothW = mix(mix(w[0], w[1], f.x), mix(w[2], w[3], f.x), f.y);

    // a motion that takes a changed pixel's colours from still ones counts as a plain disagreement
    const float Rejected = 1.0;
    vec4 bestM = smoothM;
    float bestW = smoothW;
    float best = takesFromStill(p, smoothM) ? Rejected : mismatch(p, smoothM.xy, smoothM.zw, arm);
    // another motion replaces the smooth one only when it is clearly better, so a small difference cannot make neighbouring pixels
    // pick differently from picture to picture and flicker
    for (int i = 0; i < 4; i++)
    {
        float c = takesFromStill(p, m[i]) ? Rejected : mismatch(p, m[i].xy, m[i].zw, arm);
        if (c < best * 0.7 - 0.004) { best = c; bestM = m[i]; bestW = w[i]; }
    }
    float still = mismatch(p, vec2(0.0), vec2(0.0), arm);
    if (unchanged(ivec2(p)) || still < best * 0.7 - 0.004 || best >= Rejected) { best = min(best, still); bestM = vec4(0.0); bestW = 0.5; }

    vec3 fromEarlier = sampleAt(earlier, p + bestM.xy), fromLater = sampleAt(later, p + bestM.zw);
    // seen in only one picture: lean the blend towards the side RIFE weights more. Not all the way: RIFE's weight is as coarse as its
    // motion, and a hard choice tore the character's outline into jagged pieces in the test picture.
    float covered = smoothstep(0.06, 0.2, best) * 0.75;
    float weight = mix(bestW, bestW > 0.5 ? 1.0 : 0.0, covered);
    o = vec4(mix(fromLater, fromEarlier, weight), 1.0);
}
