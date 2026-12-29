Texture2D<float4> srcBgra : register(t0);
#ifdef USE_TEX_ARRAY
Texture2DArray<float>  texY    : register(t0);
Texture2DArray<float2> texUV   : register(t1);
#define LOAD_Y(p)  texY.Load(int4((p), 0, 0))
#define LOAD_UV(p) texUV.Load(int4((p), 0, 0))
#else
Texture2D<float>  texY    : register(t0);
Texture2D<float2> texUV   : register(t1);
#define LOAD_Y(p)  texY.Load(int3((p), 0))
#define LOAD_UV(p) texUV.Load(int3((p), 0))
#endif

cbuffer CodecColorParams : register(b0) {
    int2 srcSize;
    int2 hdrSize; // zero for the existing SDR shaders
};

float4 vs(uint id : SV_VertexID) : SV_Position {
    float2 p = id == 0 ? float2(-1.0, -1.0) : id == 1 ? float2(-1.0, 3.0) : float2(3.0, -1.0);
    return float4(p, 0.0, 1.0);
}

// scRGB is linear RGB709, 1.0 = 80 nits. Convert before clipping wide gamut
// values. P010 stores the 10-bit limited-range codes in the high ten bits.
float3 hdr_pixel(int2 p) {
    float2 xy = clamp((float2(p) + 0.5) * float2(srcSize) / max(float2(hdrSize), 1.0) - 0.5,
                      0.0, float2(srcSize - 1));
    int2 a = int2(xy), b = min(a + 1, srcSize - 1);
    float2 f = frac(xy);
    float3 rgb = lerp(
        lerp(srcBgra.Load(int3(a,0)).rgb, srcBgra.Load(int3(b.x,a.y,0)).rgb, f.x),
        lerp(srcBgra.Load(int3(a.x,b.y,0)).rgb, srcBgra.Load(int3(b,0)).rgb, f.x), f.y);
    float3 wide = mul(float3x3(0.627404,0.329283,0.043313,
                              0.069097,0.919540,0.011363,
                              0.016391,0.088013,0.895596), rgb);
    float3 m = pow(saturate(wide * (80.0 / 10000.0)), 2610.0 / 16384.0);
    return pow((3424.0 / 4096.0 + (2413.0 / 128.0) * m) /
               (1.0 + (2392.0 / 128.0) * m), 2523.0 / 32.0);
}

float hdr_y(float3 rgb) { return dot(rgb, float3(0.2627, 0.6780, 0.0593)); }

float ps_encode_y(float4 pos : SV_Position) : SV_Target {
    int2 p = clamp(int2(pos.xy), int2(0, 0), srcSize - 1);
    if (hdrSize.x > 0)
        return round(64.0 + 876.0 * hdr_y(hdr_pixel(p))) * (64.0 / 65535.0);
    float3 rgb = srcBgra.Load(int3(p, 0)).rgb;
    float y0 = dot(rgb, float3(0.2126, 0.7152, 0.0722));
    return (16.0 + 219.0 * y0) / 255.0;
}

float2 ps_encode_uv(float4 pos : SV_Position) : SV_Target {
    int2 baseP = int2(pos.xy) * 2;
    if (hdrSize.x > 0) {
        float3 rgb = (hdr_pixel(baseP) + hdr_pixel(baseP + int2(1,0)) +
                      hdr_pixel(baseP + int2(0,1)) + hdr_pixel(baseP + int2(1,1))) * 0.25;
        float2 cbcr = (rgb.br - hdr_y(rgb)) / float2(1.8814, 1.4746);
        return round(512.0 + 896.0 * cbcr) * (64.0 / 65535.0);
    }
    float2 uSum = 0.0;
    float wSum = 0.0;
    [unroll]
    for (int dy = 0; dy < 2; ++dy) {
        int py = min(baseP.y + dy, srcSize.y - 1);
        float2 uvRow[6];
        float magRow[6];
        [unroll]
        for (int k = 0; k < 6; ++k) {
            int sx = clamp(baseP.x - 2 + k, 0, srcSize.x - 1);
            float3 c = srcBgra.Load(int3(sx, py, 0)).rgb;
            float y0 = dot(c, float3(0.2126, 0.7152, 0.0722));
            float2 uv = float2((c.b - y0) / 1.8556, (c.r - y0) / 1.5748);
            uvRow[k] = uv;
            magRow[k] = length(uv);
        }
        [unroll]
        for (int dx = 0; dx < 2; ++dx) {
            float2 net5 = uvRow[dx] + uvRow[dx+1] + uvRow[dx+2] + uvRow[dx+3] + uvRow[dx+4];
            float abs5 = magRow[dx] + magRow[dx+1] + magRow[dx+2] + magRow[dx+3] + magRow[dx+4];
            float coh = abs5 > (3.0 / 255.0) ? length(net5) / abs5 : 1.0;
            float keep = saturate((coh - 0.28) / (0.62 - 0.28));
            float2 uv = uvRow[2 + dx] * keep;
            float w = 1.0 + keep * (magRow[2 + dx] * keep * 20.0);
            uSum += (float2(128.0, 128.0) + 224.0 * uv) * w;
            wSum += w;
        }
    }
    return (uSum / wSum) / 255.0;
}

float4 ps_decode_bgra(float4 pos : SV_Position) : SV_Target {
    int2 sp = clamp(int2(pos.xy), int2(0, 0), srcSize - 1);
    float curY = LOAD_Y(sp) * 255.0;
    float2 uvCoord = (float2(sp) + 0.5) * 0.5 - 0.5;
    int2 c0 = int2(floor(uvCoord));
    float2 f = uvCoord - float2(c0);
    int2 uvMax = (srcSize / 2) - 1;
    int2 pts[4] = {
        clamp(c0, int2(0, 0), uvMax),
        clamp(c0 + int2(1, 0), int2(0, 0), uvMax),
        clamp(c0 + int2(0, 1), int2(0, 0), uvMax),
        clamp(c0 + int2(1, 1), int2(0, 0), uvMax)
    };
    float sw[4] = { (1.0 - f.x) * (1.0 - f.y), f.x * (1.0 - f.y), (1.0 - f.x) * f.y, f.x * f.y };
    float2 uvSum = 0.0;
    float wSum = 0.0;
    [unroll]
    for (int k = 0; k < 4; ++k) {
        int2 yb = pts[k] * 2;
        float yBlock = 0.25 * (
            LOAD_Y(yb) +
            LOAD_Y(yb + int2(1, 0)) +
            LOAD_Y(yb + int2(0, 1)) +
            LOAD_Y(yb + int2(1, 1))) * 255.0;
        float dy = curY - yBlock;
        float rw = 1.0 / (1.0 + (dy * dy) / (14.0 * 14.0));
        float w = sw[k] * rw + 1e-5;
        uvSum += LOAD_UV(pts[k]) * 255.0 * w;
        wSum += w;
    }
    float2 uv = uvSum / wSum;
    float yLin = (curY - 16.0) * (1.0 / 219.0);
    float2 cbcr = (uv - 128.0) * (1.0 / 224.0);
    float3 rgb;
    rgb.r = yLin + 1.5748 * cbcr.y;
    rgb.g = yLin - 0.187324 * cbcr.x - 0.468124 * cbcr.y;
    rgb.b = yLin + 1.8556 * cbcr.x;
    return float4(saturate(rgb), 1.0);
}
