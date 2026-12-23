#import <UIKit/UIKit.h>
#include <stdint.h>
#include "LifeCycleListener.h"

// Item 42。アプリのライフサイクル、データ保護（ロック）、UIScreen の通知を受け、C# の SrdDisplaySwitch のコールバックに渡す。
// SrdDisplaySwitch は、ロックの間だけ ELF-MN1 を黒一色にし、通知ごとにログを出す。表示モードの読み書きは、C# が
// SRD プラグインの公開の API（PortraitSRDManager.GetScreenDisplayMode、SetScreenDisplayMode）で行う。
// C# の OnApplicationPause を使わないのは、このアプリの Behavior in Background が Custom（ProjectConfig.cs）で、
// iOS では送られないため（SrdSentryFlush.mm と同じ）。
//
// observer の中では C# を呼ばず、通知の時点の isProtectedDataAvailable と applicationState を読んで、メインキューに積むだけで戻る。
// 同じ通知を受ける SrdSentryFlush.mm を、呼ばれる順序によって遅らせないためである。
// UIScreenDidConnectNotification などは Apple が deprecated にしているが、SRD プラグインのネイティブが判定に使うのが
// [UIScreen screens] なので、SrdScreenLog.mm と同じ通知を受ける。

typedef void (*SrdScreenDisplayCallback)(int32_t kind, int32_t protectedDataAvailable, int32_t applicationState);

// C# の SrdDisplaySwitch.Notice と同じ順序。
enum
{
    kSrdNoticeDidEnterBackground = 0,
    kSrdNoticeWillEnterForeground,
    kSrdNoticeDidBecomeActive,
    kSrdNoticeProtectedDataWillBecomeUnavailable,
    kSrdNoticeProtectedDataDidBecomeAvailable,
    kSrdNoticeScreenDidConnect,
    kSrdNoticeScreenDidDisconnect,
};

// 読み書きは、どれもメインスレッドで行う（通知の observer、メインキュー、Unity の C#）。
static SrdScreenDisplayCallback noticeCallback;

static void SrdScreenDisplayNotify(int32_t kind)
{
    if (noticeCallback == NULL)
        return;
    UIApplication* application = UIApplication.sharedApplication;
    int32_t available = application.isProtectedDataAvailable ? 1 : 0;
    int32_t state = (int32_t)application.applicationState;
    dispatch_async(dispatch_get_main_queue(), ^{
        if (noticeCallback != NULL)
            noticeCallback(kind, available, state);
    });
}

@interface SrdScreenDisplay : NSObject<LifeCycleListener>
@end

@implementation SrdScreenDisplay

+ (void)load
{
    static SrdScreenDisplay* listener;
    listener = [SrdScreenDisplay new];
    UnityRegisterLifeCycleListener(listener);
    // Unity の LifeCycleListener と AppDelegateListener は、データ保護と UIScreen の通知を扱わない。
    // UIScreen の通知を出すスレッドは Apple の文書に無いので、メインキューで受ける。
    NSDictionary<NSNotificationName, NSNumber*>* notices = @{
        UIApplicationProtectedDataWillBecomeUnavailable: @(kSrdNoticeProtectedDataWillBecomeUnavailable),
        UIApplicationProtectedDataDidBecomeAvailable: @(kSrdNoticeProtectedDataDidBecomeAvailable),
        UIScreenDidConnectNotification: @(kSrdNoticeScreenDidConnect),
        UIScreenDidDisconnectNotification: @(kSrdNoticeScreenDidDisconnect),
    };
    for (NSNotificationName name in notices)
    {
        int32_t kind = notices[name].intValue;
        [NSNotificationCenter.defaultCenter addObserverForName: name object: nil queue: NSOperationQueue.mainQueue usingBlock: ^(NSNotification* notification) {
            SrdScreenDisplayNotify(kind);
        }];
    }
}

- (void)didEnterBackground:(NSNotification*)notification
{
    SrdScreenDisplayNotify(kSrdNoticeDidEnterBackground);
}

- (void)willEnterForeground:(NSNotification*)notification
{
    SrdScreenDisplayNotify(kSrdNoticeWillEnterForeground);
}

- (void)didBecomeActive:(NSNotification*)notification
{
    SrdScreenDisplayNotify(kSrdNoticeDidBecomeActive);
}

@end

extern "C" void SrdScreenDisplay_SetCallback(SrdScreenDisplayCallback callback)
{
    noticeCallback = callback;
}

// Item 92。ELF-MN1 の画面のウィンドウを隠すか、隠したものを戻す。Unity にも SRD プラグインにも、作った外部の画面のウィンドウを
// 外す公開の API が無い。戻すのは、ここで隠したウィンドウだけにする。メインスレッドで呼ぶ。
extern "C" void SrdScreenDisplay_SetExternalWindowsHidden(int32_t hidden)
{
    static NSMutableArray<UIWindow*>* hiddenWindows;
    if (hiddenWindows == nil)
        hiddenWindows = [NSMutableArray new];
    if (hidden == 0)
    {
        for (UIWindow* window in hiddenWindows)
            window.hidden = NO;
        [hiddenWindows removeAllObjects];
        return;
    }
    NSMutableArray<UIWindow*>* windows = [UIApplication.sharedApplication.windows mutableCopy];
    for (UIScene* scene in UIApplication.sharedApplication.connectedScenes)
    {
        if (![scene isKindOfClass: UIWindowScene.class])
            continue;
        for (UIWindow* window in ((UIWindowScene*)scene).windows)
        {
            if (![windows containsObject: window])
                [windows addObject: window];
        }
    }
    for (UIWindow* window in windows)
    {
        if (window.screen == UIScreen.mainScreen || window.hidden)
            continue;
        window.hidden = YES;
        [hiddenWindows addObject: window];
    }
    NSLog(@"[SRD] 隠した ELF-MN1 のウィンドウ: %lu 個", (unsigned long)hiddenWindows.count);
}
