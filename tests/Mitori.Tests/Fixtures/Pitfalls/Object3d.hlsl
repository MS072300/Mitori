struct TransformationMatrix {
    float4x4 WVP;
    float4x4 World;
};
ConstantBuffer<TransformationMatrix> gTransformationMatrix : register(b0);
float4 main(float4 position : POSITION) : SV_POSITION {
    return mul(position, gTransformationMatrix.WVP);
}
