cbuffer VideoParams : register(b0) {
    int2 srcSize;
    int exactOneToOne;
    int scalingFilter;
    float4 viewMap; // xy = source offset, zw = source pixels per destination pixel
    int4 destRect;  // left, top, right, bottom
    int4 sourceRect; // bounds of the display region in the shared frame
};
Texture2D<float>  texY  : register(t0);
Texture2D<float2> texUV : register(t1);

float4 vs(uint id : SV_VertexID) : SV_Position {
    float2 p = id == 0 ? float2(-1.0, -1.0) : id == 1 ? float2(-1.0, 3.0) : float2(3.0, -1.0);
    return float4(p, 0.0, 1.0);
}

float3 sample_nv12_bilateral(int2 sp) {
    sp = clamp(sp, sourceRect.xy, sourceRect.zw - 1);
    float curY = texY.Load(int3(sp, 0)) * 255.0;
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
            texY.Load(int3(yb, 0)) +
            texY.Load(int3(yb + int2(1, 0), 0)) +
            texY.Load(int3(yb + int2(0, 1), 0)) +
            texY.Load(int3(yb + int2(1, 1), 0))) * 255.0;
        float dy = curY - yBlock;
        float rw = 1.0 / (1.0 + (dy * dy) / (14.0 * 14.0));
        float w = sw[k] * rw + 1e-5;
        uvSum += texUV.Load(int3(pts[k], 0)) * 255.0 * w;
        wSum += w;
    }
    float2 uv = uvSum / wSum;
    float yLin = (curY - 16.0) * (1.0 / 219.0);
    float2 cbcr = (uv - 128.0) * (1.0 / 224.0);
    float3 rgb;
    rgb.r = yLin + 1.5748 * cbcr.y;
    rgb.g = yLin - 0.187324 * cbcr.x - 0.468124 * cbcr.y;
    rgb.b = yLin + 1.8556 * cbcr.x;
    return saturate(rgb);
}

float catmull_rom(float x) {
    x = abs(x);
    if (x <= 1.0) return 1.5 * x * x * x - 2.5 * x * x + 1.0;
    if (x < 2.0) return -0.5 * x * x * x + 2.5 * x * x - 4.0 * x + 2.0;
    return 0.0;
}

float4 ps(float4 pos : SV_Position) : SV_Target {
    int2 dp = int2(pos.xy);
    if (dp.x < destRect.x || dp.y < destRect.y || dp.x >= destRect.z || dp.y >= destRect.w)
        return float4(0.0, 0.0, 0.0, 1.0);

    // Exact 1:1 physical pixel path: zero spatial interpolation blur.
    if (exactOneToOne != 0) {
        int2 sp = int2(round(viewMap.xy)) + (dp - destRect.xy);
        return float4(sample_nv12_bilateral(sp), 1.0);
    }

    // Scaled viewport path: anti-ringing clamped Bicubic Catmull-Rom over bilateral-reconstructed RGB.
    float2 srcPos = viewMap.xy + (float2(dp - destRect.xy) + 0.5) * viewMap.zw - 0.5;
    int2 baseP = int2(floor(srcPos));
    float2 fracP = srcPos - float2(baseP);
    if (scalingFilter == 2)
        return float4(sample_nv12_bilateral(int2(floor(srcPos + 0.5))), 1.0);
    if (scalingFilter == 1) {
        float3 top = lerp(sample_nv12_bilateral(baseP), sample_nv12_bilateral(baseP + int2(1, 0)), fracP.x);
        float3 bottom = lerp(sample_nv12_bilateral(baseP + int2(0, 1)), sample_nv12_bilateral(baseP + int2(1, 1)), fracP.x);
        return float4(lerp(top, bottom, fracP.y), 1.0);
    }
    float3 sum = 0.0;
    float wTotal = 0.0;
    float3 minNbr = 1.0, maxNbr = 0.0;
    [unroll]
    for (int j = -1; j <= 2; ++j) {
        float wy = catmull_rom(float(j) - fracP.y);
        [unroll]
        for (int i = -1; i <= 2; ++i) {
            float wx = catmull_rom(float(i) - fracP.x);
            float w = wx * wy;
            float3 c = sample_nv12_bilateral(baseP + int2(i, j));
            if (i >= 0 && i <= 1 && j >= 0 && j <= 1) {
                minNbr = min(minNbr, c);
                maxNbr = max(maxNbr, c);
            }
            sum += c * w;
            wTotal += w;
        }
    }
    return float4(clamp(sum / wTotal, minNbr, maxNbr), 1.0);
}