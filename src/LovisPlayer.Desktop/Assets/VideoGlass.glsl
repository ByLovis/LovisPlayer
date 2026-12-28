//!PARAM lv_frame
//!TYPE DYNAMIC int
0

//!PARAM lv_scale
//!TYPE DYNAMIC float
1.0

//!PARAM lv_badge_scale
//!TYPE DYNAMIC float
1.0

//!PARAM lv_a0
//!TYPE DYNAMIC int
0

//!PARAM lv_b0
//!TYPE DYNAMIC int
0

//!PARAM lv_r0
//!TYPE DYNAMIC float
0.0

//!PARAM lv_a1
//!TYPE DYNAMIC int
0

//!PARAM lv_b1
//!TYPE DYNAMIC int
0

//!PARAM lv_r1
//!TYPE DYNAMIC float
0.0

//!PARAM lv_a2
//!TYPE DYNAMIC int
0

//!PARAM lv_b2
//!TYPE DYNAMIC int
0

//!PARAM lv_r2
//!TYPE DYNAMIC float
0.0

//!PARAM lv_a3
//!TYPE DYNAMIC int
0

//!PARAM lv_b3
//!TYPE DYNAMIC int
0

//!PARAM lv_r3
//!TYPE DYNAMIC float
0.0

//!PARAM lv_a4
//!TYPE DYNAMIC int
0

//!PARAM lv_b4
//!TYPE DYNAMIC int
0

//!PARAM lv_r4
//!TYPE DYNAMIC float
0.0

//!PARAM lv_a5
//!TYPE DYNAMIC int
0

//!PARAM lv_b5
//!TYPE DYNAMIC int
0

//!PARAM lv_r5
//!TYPE DYNAMIC float
0.0

//!PARAM lv_a6
//!TYPE DYNAMIC int
0

//!PARAM lv_b6
//!TYPE DYNAMIC int
0

//!PARAM lv_r6
//!TYPE DYNAMIC float
0.0

//!PARAM lv_a7
//!TYPE DYNAMIC int
0

//!PARAM lv_b7
//!TYPE DYNAMIC int
0

//!PARAM lv_r7
//!TYPE DYNAMIC float
0.0

//!PARAM lv_a8
//!TYPE DYNAMIC int
0

//!PARAM lv_b8
//!TYPE DYNAMIC int
0

//!PARAM lv_r8
//!TYPE DYNAMIC float
0.0

//!PARAM lv_a9
//!TYPE DYNAMIC int
0

//!PARAM lv_b9
//!TYPE DYNAMIC int
0

//!PARAM lv_r9
//!TYPE DYNAMIC float
0.0

//!PARAM lv_a10
//!TYPE DYNAMIC int
0

//!PARAM lv_b10
//!TYPE DYNAMIC int
0

//!PARAM lv_r10
//!TYPE DYNAMIC float
0.0

//!PARAM lv_a11
//!TYPE DYNAMIC int
0

//!PARAM lv_b11
//!TYPE DYNAMIC int
0

//!PARAM lv_r11
//!TYPE DYNAMIC float
0.0

//!PARAM lv_a12
//!TYPE DYNAMIC int
0

//!PARAM lv_b12
//!TYPE DYNAMIC int
0

//!PARAM lv_r12
//!TYPE DYNAMIC float
0.0

//!PARAM lv_a13
//!TYPE DYNAMIC int
0

//!PARAM lv_b13
//!TYPE DYNAMIC int
0

//!PARAM lv_r13
//!TYPE DYNAMIC float
0.0

//!PARAM lv_free_y
//!TYPE DYNAMIC int
0

//!PARAM lv_free_x
//!TYPE DYNAMIC int
0

//!HOOK OUTPUT
//!BIND HOOKED
//!DESC LovisPlayer video glass
//!WHEN lv_frame

// Each a/b pair holds the pixel bounds relative to the picture. The r
// uniform is the WPF radius in DIP, scaled with the rest of the pane.
// Rectangles may extend into the letterbox. No pixels leave the video device.
vec2 lv_point(int p)
{
    return vec2(float((p << 16) >> 16), float(p >> 16));
}

bool lv_contains(vec2 p, int a, int b)
{
    return all(greaterThanEqual(p, lv_point(a))) && all(lessThan(p, lv_point(b)));
}

vec4 lv_glass(vec2 p, int a, int b, float radius, float scale, bool drawer)
{
    vec2 lo = lv_point(a);
    vec2 hi = lv_point(b);
    vec2 mid = (lo + hi) * 0.5;
    vec2 halfSize = (hi - lo) * (0.5 / scale);
    vec2 local = (p - mid) / scale;
    float r = min(radius, min(halfSize.x, halfSize.y));
    vec2 dir = local - clamp(local, r - halfSize, halfSize - r);
    float dist = length(dir);
    if (dist >= r) return HOOKED_tex(HOOKED_pos);
    float t = dist / max(1.0, r);
    // Refraction at the rim. Keep the wide drawer's blur centred on the
    // original video pixel even when a change of menu moves its midpoint.
    vec2 normal = dir / max(dist, 0.001);
    vec2 offset = normal * (t * t * (4.3 * t - 3.55) * r);
    if (!drawer) offset -= clamp(local * 0.035, vec2(-2.2), vec2(2.2));
    vec2 stepUV = scale * HOOKED_pt;
    vec2 uv = HOOKED_pos + stepUV * offset;
    vec2 d = stepUV * mix(1.9, 0.48, t);
    vec2 m = d * vec2(1.0, -1.0);
    vec4 soft = HOOKED_tex(uv + d) + HOOKED_tex(uv - d)
              + HOOKED_tex(uv + m) + HOOKED_tex(uv - m);
    return HOOKED_tex(uv) * 0.44 + soft * 0.14;
}

vec4 hook()
{
    // A resize can precede the next UI layout. Never project old glass onto
    // a frame whose dimensions have already changed.
    vec2 p = HOOKED_pos * HOOKED_size;
    if (any(greaterThan(abs(lv_point(lv_frame) - HOOKED_size), vec2(0.5))))
        return HOOKED_tex(HOOKED_pos);
    // Reject the clear centre of the picture before decoding individual panes.
    vec2 gap = lv_point(lv_free_y);
    if (p.x < float(lv_free_x) && p.y >= gap.x && p.y < gap.y)
        return HOOKED_tex(HOOKED_pos);
    int a, b;
    float r;
    float scale = lv_scale;
    bool drawer = lv_contains(p, lv_a0, lv_b0);
    if (drawer) { a = lv_a0; b = lv_b0; r = lv_r0; }
    else if (lv_contains(p, lv_a1, lv_b1)) { a = lv_a1; b = lv_b1; r = lv_r1; } // Status
    else if (lv_contains(p, lv_a2, lv_b2)) { a = lv_a2; b = lv_b2; r = lv_r2; } // Skip
    else if (lv_contains(p, lv_a3, lv_b3)) { a = lv_a3; b = lv_b3; r = lv_r3; } // Message
    else if (lv_contains(p, lv_a4, lv_b4)) { a = lv_a4; b = lv_b4; r = lv_r4; } // Network
    else if (lv_contains(p, lv_a5, lv_b5)) { a = lv_a5; b = lv_b5; r = lv_r5; } // Pinned
    else if (lv_contains(p, lv_a6, lv_b6)) { a = lv_a6; b = lv_b6; r = lv_r6; } // Back
    else if (lv_contains(p, lv_a7, lv_b7)) { a = lv_a7; b = lv_b7; r = lv_r7; } // Title
    else if (lv_contains(p, lv_a8, lv_b8)) { a = lv_a8; b = lv_b8; r = lv_r8; } // Playback
    else if (lv_contains(p, lv_a9, lv_b9)) { a = lv_a9; b = lv_b9; r = lv_r9; } // Volume
    else if (lv_contains(p, lv_a10, lv_b10)) { a = lv_a10; b = lv_b10; r = lv_r10; } // Media
    else if (lv_contains(p, lv_a11, lv_b11)) { a = lv_a11; b = lv_b11; r = lv_r11; } // Screen
    else if (lv_contains(p, lv_a12, lv_b12)) { a = lv_a12; b = lv_b12; r = lv_r12; scale = lv_badge_scale; } // Video format
    else if (lv_contains(p, lv_a13, lv_b13)) { a = lv_a13; b = lv_b13; r = lv_r13; scale = lv_badge_scale; } // Audio format
    else return HOOKED_tex(HOOKED_pos);
    return lv_glass(p, a, b, r, scale, drawer);
}
