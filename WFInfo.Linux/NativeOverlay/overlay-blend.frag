#version 450

/* Overlay blend fragment shader.
 *
 * SDR: manual premultiplied alpha blend via input attachment readback.
 * HDR PQ: manual blend in linear BT.2020 via input attachment readback.
 * Tile mode (flags bit 0): texture wraps with animated offset.
 * flags bit 1: HDR PQ path.
 * flags bit 4: write premul fg; hardware color-blend composites. */

layout(location = 0) in vec2 vUV;
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D overlay_tex;

/* Input attachment for framebuffer readback (HDR PQ blending) */
layout(input_attachment_index = 0, set = 0, binding = 1) uniform subpassInput background;

layout(push_constant) uniform PC {
    vec2 offset;
    vec2 size;
    vec2 screen;
    int flags;
    int tex_offset;
    float paper_white;
};

/* ---- PQ / sRGB / gamut conversion ---- */

const float pq_m1 = 0.1593017578125;
const float pq_m2 = 78.84375;
const float pq_c1 = 0.8359375;
const float pq_c2 = 18.8515625;
const float pq_c3 = 18.6875;

float pq_oetf(float Y)
{
    float Ym1 = pow(Y, pq_m1);
    return pow((pq_c1 + pq_c2 * Ym1) / (1.0 + pq_c3 * Ym1), pq_m2);
}
vec3 pq_oetf(vec3 v) { return vec3(pq_oetf(v.r), pq_oetf(v.g), pq_oetf(v.b)); }

float pq_eotf(float N)
{
    float Np = pow(N, 1.0 / pq_m2);
    float num = max(Np - pq_c1, 0.0);
    float den = max(pq_c2 - pq_c3 * Np, 1e-12);
    return pow(num / den, 1.0 / pq_m1);
}
vec3 pq_eotf(vec3 v) { return vec3(pq_eotf(v.r), pq_eotf(v.g), pq_eotf(v.b)); }

float srgb_eotf(float v)
{
    if (v <= 0.04045)
        return v / 12.92;
    return pow((v + 0.055) / 1.055, 2.4);
}
vec3 srgb_eotf(vec3 v) { return vec3(srgb_eotf(v.r), srgb_eotf(v.g), srgb_eotf(v.b)); }

vec3 bt709_to_bt2020(vec3 c)
{
    return vec3(
        0.6274 * c.r + 0.3293 * c.g + 0.0433 * c.b,
        0.0691 * c.r + 0.9195 * c.g + 0.0114 * c.b,
        0.0164 * c.r + 0.0880 * c.g + 0.8956 * c.b
    );
}

void main()
{
    ivec2 tex_size = textureSize(overlay_tex, 0);
    vec2 tc;

    if ((flags & 1) != 0) {
        /* Tile mode: wrap with animation offset */
        ivec2 px = ivec2(vUV * size);
        tc = (vec2((px + tex_offset) % tex_size) + 0.5) / vec2(tex_size);
    } else {
        tc = vUV;
    }

    vec4 fg = texture(overlay_tex, tc);

    if ((flags & 4) != 0) {
        outColor = fg;
        return;
    }

    if ((flags & 2) != 0) {
        /* HDR PQ mode: preserve the game's wide gamut and luminance. */
        vec4 bg = subpassLoad(background);
        float a = fg.a;
        if (a < 0.001) {
            outColor = bg;
            return;
        }

        vec3 bg_lin2020 = pq_eotf(bg.rgb);
        /* Cairo stores premultiplied sRGB. Undo that before decoding the
         * transfer function, then premultiply again in linear light. */
        vec3 fg_lin709 = srgb_eotf(clamp(fg.rgb / a, 0.0, 1.0));
        vec3 fg_lin2020 = bt709_to_bt2020(fg_lin709) * (paper_white / 10000.0);
        vec3 blended = fg_lin2020 * a + bg_lin2020 * (1.0 - a);
        outColor = vec4(pq_oetf(blended), bg.a);
    } else {
        /* SDR: manual premultiplied alpha blend via input attachment */
        float a = fg.a;
        if (a < 0.001) {
            outColor = subpassLoad(background);
            return;
        }
        vec4 bg = subpassLoad(background);
        outColor = vec4(fg.rgb + bg.rgb * (1.0 - a), bg.a);
    }
}
