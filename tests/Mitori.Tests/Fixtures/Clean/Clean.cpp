// 気になる所（描画・メモリ・通信）が 1 件も出ないはずの、正しく書いた D3D12 のコード。
// 誤検出が増えていないかを確かめるのに使う（tests/Mitori.Tests/PitfallCheckerTests.cs）。
#include <d3d12.h>
#include <dxgi1_6.h>
#include <wrl.h>
#include <winhttp.h>
#include <cstring>
#include <string>
#include <thread>
#include <vector>
#pragma comment(lib, "winhttp.lib")
using Microsoft::WRL::ComPtr;

struct Matrix4x4 { float m[4][4]; };
struct TransformationMatrix { Matrix4x4 WVP; Matrix4x4 World; };
struct VertexData { float x, y, z, w; float u, v; };
Matrix4x4 Multiply(const Matrix4x4& a, const Matrix4x4& b) { return a; }
ID3D12Resource* CreateBufferResource(ID3D12Device* device, size_t size) { return nullptr; }

ID3D12GraphicsCommandList* commandList;
ID3D12CommandQueue* queue;
ID3D12CommandAllocator* allocator;
ID3D12Device* device;
ID3D12DescriptorHeap* srvHeap;
ID3D12Fence* fence;
HANDLE fenceEvent;
UINT64 fenceValue;
IDXGISwapChain4* swapChain;
ID3D12Resource* swapChainResources[2];
D3D12_CPU_DESCRIPTOR_HANDLE rtvHandle;
D3D12_CPU_DESCRIPTOR_HANDLE dsvHandle;

struct Object {
    Matrix4x4 world;
    ID3D12Resource* wvpResource;
    TransformationMatrix* wvpData;
};

void CreateObject(Object& object) {
    object.wvpResource = CreateBufferResource(device, sizeof(TransformationMatrix));
    object.wvpResource->Map(0, nullptr, reinterpret_cast<void**>(&object.wvpData));
}

void Vertices() {
    ID3D12Resource* vertexResource = CreateBufferResource(device, sizeof(VertexData) * 3);
    VertexData* vertexData = nullptr;
    vertexResource->Map(0, nullptr, reinterpret_cast<void**>(&vertexData));
    vertexData[0] = {};
    vertexData[2] = {};
    std::vector<VertexData> v(3);
    std::memcpy(vertexData, v.data(), sizeof(VertexData) * v.size());
}

void PreDraw(UINT backBufferIndex) {
    D3D12_RESOURCE_BARRIER barrier{};
    barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    barrier.Transition.pResource = swapChainResources[backBufferIndex];
    barrier.Transition.StateBefore = D3D12_RESOURCE_STATE_PRESENT;
    barrier.Transition.StateAfter = D3D12_RESOURCE_STATE_RENDER_TARGET;
    commandList->ResourceBarrier(1, &barrier);

    commandList->OMSetRenderTargets(1, &rtvHandle, FALSE, &dsvHandle);
    commandList->ClearDepthStencilView(dsvHandle, D3D12_CLEAR_FLAG_DEPTH, 1.0f, 0, 0, nullptr);

    D3D12_VIEWPORT viewport{};
    viewport.Width = 1280;
    viewport.Height = 720;
    viewport.MinDepth = 0.0f;
    viewport.MaxDepth = 1.0f;
    commandList->RSSetViewports(1, &viewport);
    D3D12_RECT scissor{0, 0, 1280, 720};
    commandList->RSSetScissorRects(1, &scissor);

    ID3D12DescriptorHeap* heaps[] = {srvHeap};
    commandList->SetDescriptorHeaps(1, heaps);
    commandList->SetGraphicsRootDescriptorTable(1, srvHeap->GetGPUDescriptorHandleForHeapStart());
}

void DrawAll(std::vector<Object>& objects, const Matrix4x4& viewProjection) {
    for (auto& object : objects) {
        object.wvpData->WVP = Multiply(object.world, viewProjection);
        commandList->SetGraphicsRootConstantBufferView(0, object.wvpResource->GetGPUVirtualAddress());
        commandList->DrawInstanced(6, 1, 0, 0);
    }
}

void PostDraw(UINT backBufferIndex) {
    D3D12_RESOURCE_BARRIER barrier{};
    barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    barrier.Transition.pResource = swapChainResources[backBufferIndex];
    barrier.Transition.StateBefore = D3D12_RESOURCE_STATE_RENDER_TARGET;
    barrier.Transition.StateAfter = D3D12_RESOURCE_STATE_PRESENT;
    commandList->ResourceBarrier(1, &barrier);

    commandList->Close();
    ID3D12CommandList* lists[] = {commandList};
    queue->ExecuteCommandLists(1, lists);
    swapChain->Present(1, 0);

    fenceValue++;
    queue->Signal(fence, fenceValue);
    if (fence->GetCompletedValue() < fenceValue) {
        fence->SetEventOnCompletion(fenceValue, fenceEvent);
        WaitForSingleObject(fenceEvent, INFINITE);
    }

    allocator->Reset();
    commandList->Reset(allocator, nullptr);
}

void CreatePipeline() {
    D3D12_GRAPHICS_PIPELINE_STATE_DESC desc{};
    desc.DepthStencilState.DepthEnable = TRUE;
    desc.DepthStencilState.DepthFunc = D3D12_COMPARISON_FUNC_LESS_EQUAL;
}

std::string FetchRanking() {
    HINTERNET session = WinHttpOpen(L"Game/1.0", WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    HINTERNET connect = WinHttpConnect(session, L"example.com", INTERNET_DEFAULT_HTTPS_PORT, 0);
    HINTERNET request = WinHttpOpenRequest(connect, L"GET", L"/ranking", nullptr, WINHTTP_NO_REFERER, WINHTTP_DEFAULT_ACCEPT_TYPES, WINHTTP_FLAG_SECURE);
    WinHttpSendRequest(request, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0, 0, 0);
    WinHttpReceiveResponse(request, nullptr);
    WinHttpCloseHandle(request);
    WinHttpCloseHandle(connect);
    WinHttpCloseHandle(session);
    return "https://example.com/ranking";
}

class Game {
public:
    void Initialize() {
        worker_ = std::thread([this] { ranking_ = FetchRanking(); });
    }
    void Update() {}
    void Draw() {
        PreDraw(0);
        DrawAll(objects_, viewProjection_);
        PostDraw(0);
    }
    std::thread worker_;
    std::string ranking_;
    std::vector<Object> objects_;
    Matrix4x4 viewProjection_{};
};

int WINAPI WinMain(HINSTANCE, HINSTANCE, LPSTR, int) {
    Game game;
    game.Initialize();
    MSG msg{};
    while (msg.message != WM_QUIT) {
        if (PeekMessage(&msg, nullptr, 0, 0, PM_REMOVE)) {
            TranslateMessage(&msg);
            DispatchMessage(&msg);
        } else {
            game.Update();
            game.Draw();
        }
    }
    game.worker_.join();
    return 0;
}
