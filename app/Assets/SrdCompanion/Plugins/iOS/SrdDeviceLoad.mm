#import <Foundation/Foundation.h>
#import <Metal/Metal.h>
#include <os/proc.h>
#include <stdint.h>

// 端末の熱の状態と、このアプリが使えるメモリを、C# の FrameRateLog に返す。Apple の API（ProcessInfo の thermalState と
// os_proc_available_memory、MTLDevice の currentAllocatedSize）をそのまま読む。SrdSpeech.swift の deviceState は、聞き取りの異常の行だけに付く。

// NSProcessInfoThermalState の値（0 nominal、1 fair、2 serious、3 critical）。
extern "C" int32_t SrdDeviceLoad_ThermalState()
{
    return (int32_t)NSProcessInfo.processInfo.thermalState;
}

extern "C" int32_t SrdDeviceLoad_AvailableMemoryMB()
{
    return (int32_t)(os_proc_available_memory() / (1024 * 1024));
}

// iOS の端末の GPU は 1 つで、Unity が描画に使う MTLDevice も、MTLCreateSystemDefaultDevice が返すものである。
extern "C" int32_t SrdDeviceLoad_GraphicsMemoryMB()
{
    static id<MTLDevice> device = MTLCreateSystemDefaultDevice();
    return (int32_t)(device.currentAllocatedSize / (1024 * 1024));
}
