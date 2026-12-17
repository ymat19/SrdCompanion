#import <UIKit/UIKit.h>
#include "LifeCycleListener.h"

// Item 57。アプリがバックグラウンドに回ったら、C# の SentryFlushOnBackground に Sentry の Flush を呼ばせる。
// C# の OnApplicationPause を使わないのは、このアプリの Behavior in Background が Custom（ProjectConfig.cs）で、
// Trampoline が iOS では UnityWillPause と UnityPause を呼ばず、OnApplicationPause(true) が送られないため
// （UnityAppController.mm の applicationWillResignActive と applicationDidEnterBackground）。
//
// didEnterBackground の中で C# を呼ばず、メインキューに積んでから呼ぶのは、次の 2 つのため。
// - NSNotificationCenter は observer を呼ぶ順序を文書で決めていない。observer の中で Flush すると、あとに呼ばれる
//   observer（SrdSpeech.swift の「バックグラウンドに回った」のログ）が Flush に含まれないことがある。
// - SrdScreenDisplay.mm も同じ didEnterBackground で ELF-MN1 を黒一色にする。Flush（最大 2 秒）がその前に走ると、黒になるのが遅れる。
// メインキューに積んだ処理は、didEnterBackground の observer がすべて戻ってから実行される。Flush の間はメインスレッドが止まるが、
// applicationDidEnterBackground(_:) に Apple の文書が書いている 5 秒の上限は、observer が戻った時点で関係しなくなる。
// バックグラウンドで実行を続けるため、observer の中で beginBackgroundTask を呼んでおく。

typedef void (*SrdSentryFlushCallback)(void);

// 読み書きは、どれもメインスレッドで行う（LifeCycleListener の通知、メインキュー、expirationHandler、Unity の C#）。
static SrdSentryFlushCallback flushCallback;
static UIBackgroundTaskIdentifier flushTask = UIBackgroundTaskInvalid;

static void SrdSentryFlushEndTask(void)
{
    if (flushTask == UIBackgroundTaskInvalid)
        return;
    [UIApplication.sharedApplication endBackgroundTask: flushTask];
    flushTask = UIBackgroundTaskInvalid;
}

@interface SrdSentryFlush : NSObject<LifeCycleListener>
@end

@implementation SrdSentryFlush

+ (void)load
{
    static SrdSentryFlush* listener;
    listener = [SrdSentryFlush new];
    UnityRegisterLifeCycleListener(listener);
}

- (void)didEnterBackground:(NSNotification*)notification
{
    if (flushCallback == NULL)
        return;
    // expirationHandler はメインスレッドで呼ばれるので、Flush の最中には呼ばれない。呼ばれるのは、Flush を始める前に
    // 期限が来た場合と、システムがタスクを許可しなかった場合だけである。そのときはタスクを終えるだけにし、Flush は止めない
    // （iOS がその前にアプリを止めれば、Flush は前面に戻ったときに走る）。
    flushTask = [UIApplication.sharedApplication beginBackgroundTaskWithName: @"SentryFlush" expirationHandler: ^{
        SrdSentryFlushEndTask();
    }];
    dispatch_async(dispatch_get_main_queue(), ^{
        flushCallback();
        SrdSentryFlushEndTask();
    });
}

@end

extern "C" void SrdSentryFlush_SetCallback(SrdSentryFlushCallback callback)
{
    flushCallback = callback;
}
