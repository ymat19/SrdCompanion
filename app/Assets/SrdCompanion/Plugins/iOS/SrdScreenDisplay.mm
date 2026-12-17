#import <UIKit/UIKit.h>
#include <stdint.h>
#include "LifeCycleListener.h"

// Item 42。アプリがバックグラウンドに回ったら、ELF-MN1 の表示を黒一色にする。
// C# の PortraitSRDManager.SetScreenDisplayMode を使わないのは、didEnterBackground の時点で C# が動かないため。
// このアプリは Behavior in Background が Custom（ProjectConfig.cs）で、Trampoline は willResignActive で UnityPause を呼ばず、
// didEnterBackground で display link を止める（UnityAppController.mm の applicationDidEnterBackground）。
// willResignActive で黒にすると、コントロールセンターを開いただけでも、前面にあるアプリのアバターが消える。
// そこで Unity の LifeCycleListener で didEnterBackground を受け、SetScreenDisplayMode が iOS で最終的に呼ぶ
// ネイティブの関数を、同じ引数で呼ぶ（SRD プラグイン v3.0.0.11040 の SRDMobileRuntimeAdapter.SetScreenDisplaySelect）。
// SRD プラグインを更新したら、SRDMobileRuntimeAdapter.cs の DllImport の宣言と、引数と戻り値を読み比べる。
extern "C" int32_t SrdXrSetScreenDisplaySelect(uint32_t select_mode);

// PortraitSRDManager.SRDScreenDisplayMode.BlackScreen の値。
static const uint32_t kSrdBlackScreen = 1;

// SrdDisplaySwitch が、PortraitSRDManager.IsConnectionActive に合わせて知らせる。PortraitSRDManager は Session が無いと
// SetScreenDisplayMode を呼ぶ前に例外を投げるので、ここでも Session が無いときは呼ばない。
// 読み書きは、どれもメインスレッドで行う（LifeCycleListener の通知と、Unity の C#）。
static bool srdConnected;
static bool srdBlackSent;
static int32_t srdBlackResult;
static double srdBlackMs;

@interface SrdScreenDisplay : NSObject<LifeCycleListener>
@end

@implementation SrdScreenDisplay

+ (void)load
{
    static SrdScreenDisplay* listener;
    listener = [SrdScreenDisplay new];
    UnityRegisterLifeCycleListener(listener);
}

- (void)didEnterBackground:(NSNotification*)notification
{
    if (!srdConnected)
        return;
    NSTimeInterval startedAt = NSProcessInfo.processInfo.systemUptime;
    srdBlackResult = SrdXrSetScreenDisplaySelect(kSrdBlackScreen);
    srdBlackMs = (NSProcessInfo.processInfo.systemUptime - startedAt) * 1000;
    srdBlackSent = true;
}

@end

extern "C" void SrdScreenDisplay_SetConnected(int32_t connected)
{
    srdConnected = connected != 0;
}

// BlackScreen を送っていれば 1 を返し、結果を渡して、保持した値を消す。送っていなければ 0 を返す。
extern "C" int32_t SrdScreenDisplay_TakeBlackResult(int32_t* result, double* milliseconds)
{
    if (!srdBlackSent)
        return 0;
    *result = srdBlackResult;
    *milliseconds = srdBlackMs;
    srdBlackSent = false;
    return 1;
}
