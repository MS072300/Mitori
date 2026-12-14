// 「GPU」タブ（シェーダーのバッファと C++ の構造体の比較）を確かめる材料（tests/Mitori.Tests/GpuLayoutTests.cs）。
// 相手のシェーダーは同じフォルダの Light.hlsl。
struct Vector3 { float x, y, z; };
struct Vector4 { float x, y, z, w; };

// 合っている。HLSL の float3 padding と C++ の float padding[3] は、同じ位置・同じ大きさ。
// 名前に padding を含む別のメンバ（cameraPadding）があっても、そちらと取り違えないこと。
struct SunLightData {
    Vector4 color;
    Vector3 direction;
    float intensity;
    int isEnabled;
    float padding[3];
};

// Vector3 + float のように同じ型の数値だけが並ぶ小さな構造体は、C++ の側では 1 つのメンバ（ambient）にまとめて扱う。
// HLSL の ambient.color を、別の親の同じ名前（sun.color）と取り違えないこと。
struct AmbientData {
    Vector3 color;
    float intensity;
};

struct SceneLightData {
    SunLightData sun;
    AmbientData ambient;
    Vector3 cameraPosition;
    float cameraPadding;
};

// ずれている。HLSL は float3 の後の float3 を 16 バイト目に送るが、C++ は 12 バイト目に詰める。
struct WindData {
    Vector3 windDirection;
    Vector3 windOrigin;
};

SceneLightData sceneLight;
WindData wind;
