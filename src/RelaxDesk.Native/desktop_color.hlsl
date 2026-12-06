// FP16 duplication is linear scRGB, 1.0 = 80 nits.
// Convert relative to Windows SDR reference white, then map highlights and encode sRGB.
cbuffer Settings : register(b0) { uint kind; float whiteNits; float shoulder; float headroom; };
Texture2D<float4> image : register(t0);
float4 vs(uint id : SV_VertexID) : SV_Position {
    return float4(id==0?float2(-1,-1):id==1?float2(-1,3):float2(3,-1),0,1);
}
float3 srgb(float3 v) { return lerp(12.92*v,1.055*pow(max(v,0),1.0/2.4)-.055,step(.0031308,v)); }
float4 ps(float4 position : SV_Position) : SV_Target {
    float3 v=image.Load(int3(int2(position.xy),0)).rgb;
    v=float3(isfinite(v.r)?v.r:0,isfinite(v.g)?v.g:0,isfinite(v.b)?v.b:0);
    if(kind==0) return float4(saturate(v),1); // encoded SDR UNORM, no second gamma
    if(kind==3) return float4(saturate(srgb(max(v,0))),1); // sRGB view decoded by hardware
    v=v*80/max(whiteNits,1); // scRGB
    v=max(v,0);
    float peak=max(v.r,max(v.g,v.b));
    if(peak>shoulder) {
        float x=peak-shoulder;
        float mapped=shoulder+x/(1+x/headroom);
        v*=mapped/peak;
    }
    return float4(saturate(srgb(v)),1);
}
