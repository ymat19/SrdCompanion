#import <UIKit/UIKit.h>
#include <stdint.h>
#include "LifeCycleListener.h"

// Item 57。アプリがバックグラウンドに回ったら、C# の SentryFlushOnBackground に Sentry の Flush を始めさせる。
// C# の OnApplicationPause を使わないのは、このアプリの Behavior in Background が Custom（ProjectConfig.cs）で、
// Trampoline が iOS では UnityWillPause と UnityPause を呼ばず、OnApplicationPause(true) が送られないため
// （UnityAppController.mm の applicationWillResignActive と applicationDidEnterBackground）。
//
// observer の中では C# を呼ばず、メインキューに積むだけで戻る。observer の中で待つと、同じ通知を受ける
// SrdScreenDisplay.mm（ELF-MN1 を黒一色にする処理）が、呼ばれる順序によって遅れるため。
// Flush の完了は C# がスレッドプールで受け、SrdSentryFlush_EndTask でタスクを終える。
//
// バックグラウンドのタスクは、始めるたびに識別子を集合に入れ、Flush の完了か expirationHandler の早い方で 1 回だけ終える。
// 1 つの static 変数で持たないのは、バックグラウンドと前面を短い間隔で繰り返したときに、前のタスクを終えないまま
// 上書きしないため（Apple の endBackgroundTask(_:) の文書は、終えないとアプリを終了させることがあると書いている）。

typedef void (*SrdSentryFlushCallback)(int32_t background, uint64_t task);

// 読み書きは、どれもメインスレッドで行う（LifeCycleListener の通知、メインキュー、expirationHandler、Unity の C#）。
static SrdSentryFlushCallback stateCallback;
static NSMutableSet<NSNumber*>* activeTasks;
static bool inBackground;

static void SrdSentryFlushEndTaskOnMain(UIBackgroundTaskIdentifier task)
{
    NSNumber* key = @(task);
    if (![activeTasks containsObject: key])
        return;
    [activeTasks removeObject: key];
    [UIApplication.sharedApplication endBackgroundTask: task];
}

static UIBackgroundTaskIdentifier SrdSentryFlushBeginTask(void)
{
    __block UIBackgroundTaskIdentifier task = UIBackgroundTaskInvalid;
    __block bool expired = false;
    task = [UIApplication.sharedApplication beginBackgroundTaskWithName: @"SentryFlush" expirationHandler: ^{
        expired = true;
        SrdSentryFlushEndTaskOnMain(task);
    }];
    if (task == UIBackgroundTaskInvalid)
        return task;
    // Apple の文書は、システムがタスクを許可できないときに expirationHandler を呼ぶと書いている。それが
    // beginBackgroundTask から戻る前だった場合、その時点では識別子が集合に無く、終えられていないので、ここで終える。
    if (expired)
    {
        [UIApplication.sharedApplication endBackgroundTask: task];
        return UIBackgroundTaskInvalid;
    }
    [activeTasks addObject: @(task)];
    return task;
}

@interface SrdSentryFlush : NSObject<LifeCycleListener>
@end

@implementation SrdSentryFlush

+ (void)load
{
    static SrdSentryFlush* listener;
    activeTasks = [NSMutableSet new];
    listener = [SrdSentryFlush new];
    UnityRegisterLifeCycleListener(listener);
}

- (void)didEnterBackground:(NSNotification*)notification
{
    inBackground = true;
    if (stateCallback == NULL)
        return;
    UIBackgroundTaskIdentifier task = SrdSentryFlushBeginTask();
    dispatch_async(dispatch_get_main_queue(), ^{
        stateCallback(1, task);
    });
}

- (void)willEnterForeground:(NSNotification*)notification
{
    inBackground = false;
    if (stateCallback == NULL)
        return;
    dispatch_async(dispatch_get_main_queue(), ^{
        stateCallback(0, UIBackgroundTaskInvalid);
    });
}

@end

extern "C" void SrdSentryFlush_SetCallback(SrdSentryFlushCallback callback)
{
    stateCallback = callback;
}

// LateUpdate から呼ぶ（メインスレッド）。
extern "C" uint64_t SrdSentryFlush_BeginTask(void)
{
    return SrdSentryFlushBeginTask();
}

extern "C" int32_t SrdSentryFlush_InBackground(void)
{
    return inBackground ? 1 : 0;
}

// Flush の完了を受けたスレッド（スレッドプール）から呼ぶ。集合はメインスレッドだけで読み書きするので、メインキューに積む。
extern "C" void SrdSentryFlush_EndTask(uint64_t task)
{
    dispatch_async(dispatch_get_main_queue(), ^{
        SrdSentryFlushEndTaskOnMain((UIBackgroundTaskIdentifier)task);
    });
}
