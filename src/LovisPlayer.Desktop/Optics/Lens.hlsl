// The library supplies the pane's background plus a small perimeter.
// Only that input is displaced. Foreground labels and icons are separate.
sampler2D art : register(s0);
float4 shape : register(c0);  // width, height, bevel width, inverse bevel width (DIP)
float4 optics : register(c1); // inverse source size, strength, blur
float4 light : register(c2);  // light x/y, transmission, dispersion
float4 profile : register(c3); // half flat extent, pane to source scale

float4 main(float2 uv : TEXCOORD0) : COLOR0
{
    float2 p = (uv - .5) * shape.xy;
    float2 v = p - clamp(p, -profile.xy, profile.xy);
    float len2 = max(dot(v, v), .001);
    float2 normal = v * rsqrt(len2);
    float slope = saturate(1 - (shape.z - sqrt(len2)) * shape.w);
    float2 bend = normal * (slope * slope) * optics.xy;
    // A smooth inward shoulder followed by an outward roll at the very
    // edge. Only neighboring artwork can produce a bright or dark rim.
    float2 q = (uv - .5) * profile.zw + .5 + bend * ((slope * 56 - 46) * optics.z);
    float2 spread = bend * light.w;
    // Keep the transmitted edge clearer than the middle of the lens.
    float2 taps = optics.xy * (optics.w * (1 - .82 * slope));
    float4 a = tex2D(art, q + spread);
    float4 b = tex2D(art, q - spread);
    float4 soft = tex2D(art, q + taps) + tex2D(art, q - taps)
                + tex2D(art, q + taps * float2(1, -1)) + tex2D(art, q - taps * float2(1, -1));
    float4 sample = lerp(soft * .25, float4(a.r, (a.g + b.g) * .5, b.b, a.a), .40);
    // Slight saturation and grazing light. Preserve premultiplied alpha outside the artwork.
    float luma = dot(sample.rgb, float3(.2126, .7152, .0722));
    float3 color = (sample.rgb + .30 * (sample.rgb - luma)) * (1 - .29 * luma);
    // The light is bounded in DIP space. At rest only actual image contrast
    // reveals a refracted edge.
    float2 dist = (uv - light.xy) * shape.xy * float2(.026, .036);
    float nearLight = saturate(1 - dot(dist, dist));
    float glint = nearLight * nearLight * slope;
    float3 transmitted = saturate(color * light.z + glint * .14 * sample.a);
    return float4(min(transmitted, sample.a), sample.a);
}
