cbuffer Pointer : register(b0) { float4 pointerRect; int4 clipRect; uint4 details; };
Texture2D<float4> shape : register(t0);
Texture2D<float4> background : register(t1);
float4 vs(uint id : SV_VertexID) : SV_Position {
    float2 p = id==0 ? float2(-1,-1) : id==1 ? float2(-1,3) : float2(3,-1);
    return float4(p,0,1);
}
float4 ps(float4 position : SV_Position) : SV_Target {
    int2 local = int2(position.xy)-clipRect.xy;
    int2 source = clamp(int2((position.xy-pointerRect.xy)*float2(details.yz)/pointerRect.zw),int2(0,0),int2(details.yz)-1);
    uint3 b = (uint3)round(saturate(background.Load(int3(local,0)).rgb)*255);
    uint4 s = (uint4)round(saturate(shape.Load(int3(source,0)))*255);
    uint3 rgb;
    // Match the CPU compositor's neutral reverse-video cursor over colored text edges.
    if((details.x==1 && s.r==255 && s.g==255) || (details.x==4 && s.a==255 && all(s.rgb==255))) {
        uint gray=255-((54*b.r+183*b.g+19*b.b+128)>>8);
        rgb=uint3(gray,gray,gray);
    }
    else if(details.x==1) rgb=(b & s.r)^s.g;
    else if(details.x==4) rgb=s.a==0?s.rgb:(b^s.rgb);
    else rgb=(s.rgb*s.a+b*(255-s.a)+127)/255;
    return float4(float3(rgb)/255,1);
}
float4 ps_blend(float4 position : SV_Position) : SV_Target {
    int2 source = clamp(int2((position.xy-pointerRect.xy)*float2(details.yz)/pointerRect.zw),int2(0,0),int2(details.yz)-1);
    return shape.Load(int3(source,0));
}