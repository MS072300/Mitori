// Layouts.cpp の構造体と比べるシェーダー。
struct SunLightData {
    float4 color;
    float3 direction;
    float intensity;
    int isEnabled;
    float3 padding;
};

struct AmbientData {
    float3 color;
    float intensity;
};

struct SceneLightData {
    SunLightData sun;
    AmbientData ambient;
    float3 cameraPosition;
    float cameraPadding;
};

ConstantBuffer<SceneLightData> gSceneLight : register(b0);

cbuffer Wind : register(b1) {
    float3 windDirection;
    float3 windOrigin;
};

float4 main() : SV_TARGET {
    return float4(gSceneLight.sun.color.rgb + windDirection + windOrigin, 1.0f);
}
